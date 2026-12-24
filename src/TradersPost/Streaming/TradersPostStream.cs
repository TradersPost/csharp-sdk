#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TradersPost.Streaming;

/// <summary>Opens streams from a client: <c>await using var stream = client.OpenStream(options)</c>.</summary>
public static class TradersPostStreamExtensions
{
    /// <summary>A stream of the quotes, orders and positions the options subscribe to. Nothing is opened until you read it.</summary>
    /// <param name="client">The client whose token opens the sessions.</param>
    /// <param name="options">What to subscribe to and how the stream behaves.</param>
    public static TradersPostStream OpenStream(this ITradersPostClient client, StreamOptions options)
    {
        return new TradersPostStream(client, options);
    }
}

/// <summary>
/// Real-time quotes (market endpoint) and orders and positions (trading endpoint), over one WebSocket for each endpoint the subscriptions need.
/// Read the messages with <c>await foreach (var message in stream.ReadAllAsync(token))</c>. The stream does everything the protocol asks: a new session for
/// every connection, <c>hello</c> then the subscriptions (again after every reconnect), a JSON ping every 20 s, a reconnect after 60 s of silence,
/// <c>reauthorize</c> before the session ends, a back-off with jitter that honours <c>goodbye.reconnect_after_ms</c> and <c>Retry-After</c> and that
/// <see cref="DisposeAsync"/> or the token interrupts. Unknown messages and fields never stop it. It never writes a ticket or a token anywhere.
/// </summary>
public sealed class TradersPostStream : IAsyncDisposable
{
    private readonly ITradersPostClient client;
    private readonly StreamOptions options;
    private readonly TimeProvider time;
    private readonly Channel<StreamMessage> queue;
    private readonly CancellationTokenSource stop = new CancellationTokenSource();
    private readonly object gate = new object();
    private readonly List<StreamSubscription> subscriptions = new List<StreamSubscription>();
    private readonly Dictionary<StreamEndpoint, EndpointRunner> runners = new Dictionary<StreamEndpoint, EndpointRunner>();
    private readonly List<Task> tasks = new List<Task>();
    private readonly Func<double> jitter;
    private readonly Uri? gateway;
    private readonly SemaphoreSlim sessionGate = new SemaphoreSlim(1, 1);
    private readonly HashSet<StreamEndpoint> sessionTaken = new HashSet<StreamEndpoint>();
    private TradersPost.Model.StreamingSession? sharedSession;
    private long sharedSessionAt;
    // What each subscribe that is not answered yet was sent with, by the id of the command: what changed since is caught up when the answer arrives.
    private readonly Dictionary<string, (StreamSubscription Subscription, IReadOnlyList<string> Symbols)> unanswered = new Dictionary<string, (StreamSubscription, IReadOnlyList<string>)>();
    /// <summary>The changes of symbols that were sent, by the id of their command, for as long as the gateway may still refuse them.</summary>
    private readonly Dictionary<string, (StreamSubscription Subscription, IReadOnlyList<string> Added, IReadOnlyList<string> Removed)> modifies = new Dictionary<string, (StreamSubscription, IReadOnlyList<string>, IReadOnlyList<string>)>();
    // The account filter each subscription that names accounts is asked for with, less what was revoked: the caller's object is left as it is.
    private readonly Dictionary<StreamSubscription, AccountFilter> filters = new Dictionary<StreamSubscription, AccountFilter>();
    private int counter;
    private bool started;
    private int disposed;
    private int open;

    // True once every endpoint has ended, or one failed (set as soon as that is known, before its socket is closed): nothing more is read, so nothing
    // more can be subscribed. Read and changed under the gate.
    private bool ended;

    // Some connection, of either endpoint, has said hello: the client has made its calls, so one that fails now is made again.
    private volatile bool greeted;

    // The endpoints of the options: a session without one of them ends the stream. One only SubscribeAsync asked for may end alone.
    private readonly HashSet<StreamEndpoint> built = new HashSet<StreamEndpoint>();

    /// <summary>A stream. Use <see cref="TradersPostStreamExtensions.OpenStream"/>.</summary>
    public TradersPostStream(ITradersPostClient client, StreamOptions options)
    {
        this.client = client ?? throw new TradersPostInvalidArgumentException("The client is required.", nameof(client));
        this.options = options ?? throw new TradersPostInvalidArgumentException("The options are required.", nameof(options));

        if (options.PingInterval <= TimeSpan.Zero && options.PingInterval != System.Threading.Timeout.InfiniteTimeSpan || options.SilenceTimeout <= TimeSpan.Zero && options.SilenceTimeout != System.Threading.Timeout.InfiniteTimeSpan)
        {
            throw new TradersPostConfigurationException("PingInterval and SilenceTimeout must be positive.");
        }

        if (options.QueueCapacity < 1)
        {
            throw new TradersPostConfigurationException("QueueCapacity must be at least 1.");
        }

        if (options.BaseBackoff < StreamOptions.MinimumBackoff || options.MaxBackoff < options.BaseBackoff)
        {
            throw new TradersPostConfigurationException("BaseBackoff must be at least one second (it is the shortest wait before a reconnect) and MaxBackoff at least as long.");
        }

        this.gateway = ResolveGateway(options, client);

        this.time = options.TimeProvider ?? TimeProvider.System;
        this.jitter = options.Jitter ?? (() => Random.Shared.NextDouble());
        this.queue = options.Backpressure == StreamBackpressure.Wait
            ? Channel.CreateBounded<StreamMessage>(new BoundedChannelOptions(options.QueueCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false })
            : new DropQuotesChannel(options.QueueCapacity);

        foreach (var subscription in options.Subscriptions)
        {
            this.Register(subscription);
            this.built.Add(subscription.Endpoint);
        }

        // Last, so that only a stream that was made is closed with its client.
        (client as TradersPostClient)?.Track(this);
    }

    /// <summary>The subscriptions the stream holds.</summary>
    public IReadOnlyList<StreamSubscription> Subscriptions
    {
        get
        {
            lock (this.gate)
            {
                return this.subscriptions.ToList();
            }
        }
    }

    /// <summary>
    /// The messages, in the order they arrived, until the stream is disposed, every endpoint has ended (4410 with nothing subscribed) or one failed for good (4409 unless you
    /// asked to reconnect, among others). The first call starts the sockets. A fatal condition ends the sequence with a <see cref="TradersPostStreamException"/> after the
    /// messages that came before it. Cancelling <paramref name="cancellationToken"/> ends your loop and not the stream: dispose it to close the sockets.
    /// One reader only.
    /// </summary>
    public async IAsyncEnumerable<StreamMessage> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        this.Start();

        await using var messages = this.queue.Reader.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);

        while (true)
        {
            // The channel hands out what is queued without looking at the token, and the writer may keep it filled.
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (!await messages.MoveNextAsync().ConfigureAwait(false))
                {
                    yield break;
                }
            }
            catch (ChannelClosedException exception) when (exception.InnerException != null)
            {
                // The channel wraps the failure that ended the stream: the reader gets the failure itself.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            }

            yield return messages.Current;
        }
    }

    /// <summary>
    /// Adds a subscription. It is sent when the socket says hello (at once when it is already connected) and again after every reconnect. An endpoint that
    /// ended as idle is opened again. A stream that has ended takes none (a <see cref="TradersPostInvalidArgumentException"/>): open a new one. An endpoint
    /// the session has no address for, that the options did not ask for, ends alone while something else is subscribed (a <see cref="ClosedMessage"/>).
    /// Cancelling stops the wait: the stream holds the subscription either way, and calling again sends it if it was not sent.
    /// </summary>
    public async Task SubscribeAsync(StreamSubscription subscription, CancellationToken cancellationToken = default)
    {
        this.ThrowIfDisposed();

        EndpointRunner? runner;
        lock (this.gate)
        {
            if (this.ended)
            {
                throw new TradersPostInvalidArgumentException("The stream has ended: open a new one with client.OpenStream.", nameof(subscription));
            }

            this.Register(subscription);
            runner = this.started ? this.EnsureEndpointRunner(subscription.Endpoint) : null;
        }

        // Before the hello of the connection nothing is sent here: the hello sends every subscription.
        if (runner != null)
        {
            await runner.SendForCallerAsync(() => this.ClaimSubscribe(runner, subscription), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Stops a subscription and forgets it (it is not sent again after a reconnect).</summary>
    public async Task UnsubscribeAsync(StreamSubscription subscription, CancellationToken cancellationToken = default)
    {
        string? id;

        lock (this.gate)
        {
            this.subscriptions.Remove(subscription);
            this.filters.Remove(subscription);
            id = subscription.SubscriptionId;
        }

        // A subscription that is not answered yet is unsubscribed when its answer arrives.
        if (id != null && this.RunnerFor(subscription.Endpoint) is { } runner)
        {
            // The subscription is forgotten already, so the server is told even when the caller stops waiting.
            var command = new JsonObject { ["op"] = "unsubscribe", ["id"] = this.NextId("u"), ["subscription_id"] = id };
            await runner.SendForCallerAsync(() => command, CancellationToken.None).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Adds and removes symbols of a quotes subscription, for now and for every reconnect. Cancelled before the change could be sent, it changes nothing;
    /// cancelled after, only the wait ends.
    /// </summary>
    public async Task ModifyAsync(StreamSubscription subscription, IEnumerable<string>? addSymbols = null, IEnumerable<string>? removeSymbols = null, CancellationToken cancellationToken = default)
    {
        var add = (addSymbols ?? Array.Empty<string>()).ToList();
        var remove = (removeSymbols ?? Array.Empty<string>()).ToList();

        if (this.RunnerFor(subscription.Endpoint) is { } runner)
        {
            await runner.SendForCallerAsync(() => this.ChangeCommand(subscription, add, remove), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            this.ChangeCommand(subscription, add, remove);
        }
    }

    /// <summary>Changes the symbols and answers what to send for it now, null when nothing.</summary>
    private JsonObject? ChangeCommand(StreamSubscription subscription, IReadOnlyList<string> add, IReadOnlyList<string> remove)
    {
        lock (this.gate)
        {
            var (added, removed) = subscription.ChangeSymbols(add, remove);

            if (subscription.SubscriptionId is { } id)
            {
                var command = this.ModifyCommand(id, add, remove);
                this.Remember(command, subscription, added, removed);

                return command;
            }

            // One that had no symbols was not sent after the last reconnect: it is subscribed now that it has one. One the gateway refused is asked
            // again with what it has now. One not answered yet is brought up to date by its answer.
            return (added.Count > 0 || (removed.Count > 0 && subscription.Refused)) && this.started && !this.ended && this.subscriptions.Contains(subscription)
                ? this.ClaimSubscribe(this.EnsureEndpointRunner(subscription.Endpoint), subscription)
                : null;
        }
    }

    // The server's ids are those of one socket, so the endpoint is part of the name.
    private void Ended(StreamEndpoint endpoint, string subscriptionId)
    {
        lock (this.gate)
        {
            foreach (var subscription in this.subscriptions.Where(item => item.Endpoint == endpoint && item.SubscriptionId == subscriptionId).ToList())
            {
                this.subscriptions.Remove(subscription);
                this.filters.Remove(subscription);
                subscription.SubscriptionId = null;
            }
        }
    }

    private void Forget(string command)
    {
        lock (this.gate)
        {
            this.modifies.Remove(command);
        }
    }

    private void Remember(JsonObject command, StreamSubscription subscription, IReadOnlyList<string> added, IReadOnlyList<string> removed)
    {
        lock (this.gate)
        {
            this.modifies[command["id"]!.GetValue<string>()] = (subscription, added, removed);
        }
    }

    private JsonObject ModifyCommand(string subscriptionId, IReadOnlyList<string> add, IReadOnlyList<string> remove)
    {
        var command = new JsonObject { ["op"] = "modify", ["id"] = this.NextId("m"), ["subscription_id"] = subscriptionId };

        if (add.Count > 0)
        {
            command["add_symbols"] = new JsonArray(add.Select(symbol => (JsonNode?)JsonValue.Create(symbol)).ToArray());
        }

        if (remove.Count > 0)
        {
            command["remove_symbols"] = new JsonArray(remove.Select(symbol => (JsonNode?)JsonValue.Create(symbol)).ToArray());
        }

        return command;
    }

    /// <summary>The subscribe to send now on the connection of the runner: null before its hello, and for one the connection was sent already (unless it was refused).</summary>
    private JsonObject? ClaimSubscribe(EndpointRunner runner, StreamSubscription subscription)
    {
        lock (this.gate)
        {
            // The gateway takes no quotes subscription without a symbol: it is sent once it has one.
            var empty = subscription.Endpoint == StreamEndpoint.Market && subscription.Symbols.Count == 0;

            // One that was withdrawn while it waited its turn was never written: it needs no command at all.
            if (runner.Sent == null || empty || !this.subscriptions.Contains(subscription) || (!runner.Sent.Add(subscription.ClientId) && !subscription.Refused))
            {
                return null;
            }

            return this.SubscribeCommand(subscription);
        }
    }

    /// <summary>The subscribe of a subscription, remembering what it was sent with.</summary>
    private JsonObject SubscribeCommand(StreamSubscription subscription)
    {
        lock (this.gate)
        {
            var command = subscription.Command();
            this.Filter(subscription, command);
            subscription.Refused = false;
            var symbols = command["symbols"] is JsonArray sent ? sent.Select(symbol => symbol!.GetValue<string>()).ToList() : new List<string>();
            this.unanswered[subscription.ClientId] = (subscription, symbols);

            // A new subscribe carries the symbols as they are: the answers to older changes no longer matter.
            foreach (var key in this.modifies.Where(pair => pair.Value.Subscription == subscription).Select(pair => pair.Key).ToList())
            {
                this.modifies.Remove(key);
            }

            return command;
        }
    }

    /// <summary>What a subscription that names accounts is asked for with.</summary>
    private sealed class AccountFilter
    {
        internal List<string> Accounts = new List<string>();

        /// <summary>What the last subscribe named: the list to compare with when the gateway refuses it.</summary>
        internal List<string> Sent = new List<string>();

        /// <summary>Revoked altogether while disconnected: sent once more, so that the refusal tells the caller, and then let go.</summary>
        internal bool Revoked;
    }

    /// <summary>Notes the accounts of a subscription that waits to be written, so that a revoked one is taken out of it too.</summary>
    private void Due(StreamSubscription subscription)
    {
        lock (this.gate)
        {
            if (!this.filters.ContainsKey(subscription) && subscription.Command()["accounts"] is JsonArray { Count: > 0 } named)
            {
                this.filters[subscription] = new AccountFilter { Accounts = named.Select(account => account!.GetValue<string>()).ToList() };
            }
        }
    }

    private void Filter(StreamSubscription subscription, JsonObject command)
    {
        if (command["accounts"] is not JsonArray named || named.Count == 0)
        {
            return;
        }

        if (!this.filters.TryGetValue(subscription, out var filter))
        {
            filter = this.filters[subscription] = new AccountFilter { Accounts = named.Select(account => account!.GetValue<string>()).ToList() };
        }

        filter.Sent = filter.Accounts.ToList();

        // Empty only with sources, where leaving the list out asks for those alone; an empty list is refused.
        command.Remove("accounts");

        if (filter.Accounts.Count > 0)
        {
            command["accounts"] = new JsonArray(filter.Accounts.Select(account => (JsonNode?)JsonValue.Create(account)).ToArray());
        }
    }

    /// <summary>
    /// Takes revoked accounts out of what the subscriptions of an endpoint are asked for with. Only one that was sent is narrowed, never one without
    /// a list. With no account and no source left it has ended (<paramref name="endEmpty"/>), or, when the gateway never said so, is sent as it was.
    /// </summary>
    private void Narrow(StreamEndpoint endpoint, IReadOnlyCollection<string> gone, bool endEmpty)
    {
        lock (this.gate)
        {
            foreach (var subscription in this.subscriptions.Where(item => item.Endpoint == endpoint).ToList())
            {
                if (!this.filters.TryGetValue(subscription, out var filter))
                {
                    continue;
                }

                var left = filter.Accounts.Where(account => !gone.Contains(account)).ToList();

                if (left.Count == filter.Accounts.Count)
                {
                    continue;
                }

                if (left.Count > 0 || subscription.NamesSources)
                {
                    filter.Accounts = left;
                }
                else if (endEmpty)
                {
                    // The filter stays, emptied, so that the refusal of a subscribe on its way is seen for what it is.
                    filter.Accounts = left;
                    this.subscriptions.Remove(subscription);
                    subscription.SubscriptionId = null;
                }
                else
                {
                    filter.Revoked = true;
                }
            }
        }
    }

    /// <summary>
    /// The server answered a subscribe: remembers its id for <c>unsubscribe</c>, <c>modify</c> and <c>resync</c>, and answers what to send now to catch up
    /// with what was changed (or withdrawn) while the answer was on its way.
    /// </summary>
    private Func<JsonObject?>? Answered(SubscribedMessage answer)
    {
        lock (this.gate)
        {
            if (answer.Id == null || !this.unanswered.Remove(answer.Id, out var sent))
            {
                return null;
            }

            var subscription = sent.Subscription;

            if (!this.subscriptions.Contains(subscription) || subscription.ClientId != answer.Id)
            {
                var unsubscribe = new JsonObject { ["op"] = "unsubscribe", ["id"] = this.NextId("u"), ["subscription_id"] = answer.SubscriptionId };

                return () => unsubscribe;
            }

            subscription.SubscriptionId = answer.SubscriptionId;

            return subscription.Symbols.ToHashSet().SetEquals(sent.Symbols) ? null : () => this.CatchUp(subscription, answer.SubscriptionId, sent.Symbols);
        }
    }

    private JsonObject? CatchUp(StreamSubscription subscription, string id, IReadOnlyList<string> sent)
    {
        lock (this.gate)
        {
            if (!this.subscriptions.Contains(subscription) || subscription.SubscriptionId != id)
            {
                return null;
            }

            var now = subscription.Symbols;
            var add = now.Except(sent).ToList();
            var remove = sent.Except(now).ToList();

            if (add.Count == 0 && remove.Count == 0)
            {
                return null;
            }

            var command = this.ModifyCommand(id, add, remove);
            this.Remember(command, subscription, add, remove);

            return command;
        }
    }

    /// <summary>
    /// The server refused a command. For a subscribe: names the subscription in the message, and answers the failure that ends the stream when no other
    /// subscription is accepted or waiting for its answer.
    /// </summary>
    private (StreamErrorMessage? Message, TradersPostStreamException? Fatal, StreamSubscription? Again) Refused(StreamErrorMessage error)
    {
        lock (this.gate)
        {
            if (error.Id != null && this.modifies.Remove(error.Id, out var change))
            {
                // A refused change did not happen: a reconnect must not subscribe it.
                change.Subscription.ChangeSymbols(change.Removed, change.Added);

                return (error with { Subscription = change.Subscription }, null, null);
            }

            if (error.Id == null || !this.unanswered.Remove(error.Id, out var sent))
            {
                return (error, null, null);
            }

            var subscription = sent.Subscription;
            var held = this.subscriptions.Contains(subscription) && subscription.ClientId == error.Id;

            // Sent before the change that took an account away and read after it: asked again with what is left, or nothing when it has ended.
            if (error.Code == "not_found" && this.filters.TryGetValue(subscription, out var filter) && !filter.Sent.SequenceEqual(filter.Accounts))
            {
                if (!held)
                {
                    return (null, null, null);
                }

                subscription.ClientId = this.NextId("s");

                return (null, null, subscription);
            }

            if (held && this.filters.TryGetValue(subscription, out var revoked) && revoked.Revoked)
            {
                this.subscriptions.Remove(subscription);
                this.filters.Remove(subscription);
            }

            subscription.Refused = true;
            var named = error with { Subscription = subscription };

            // One that was withdrawn since is no reason to end anything.
            if (!held || this.subscriptions.Any(this.IsLive))
            {
                return (named, null, null);
            }

            // Under the lock of the decision: a subscribe from here on is refused, not accepted and lost.
            this.ended = true;

            var what = string.Join(" and ", subscription.Channels) + (subscription.Symbols.Count > 0 ? " " + string.Join(", ", subscription.Symbols) : string.Empty);

            return (named, new TradersPostStreamException("The server refused the " + what + " subscription (" + error.Code + "): " + error.Text, error.Endpoint, error.Code, subscription), null);
        }
    }

    /// <summary>Accepted or waiting for its answer, on an endpoint that goes on. Read under the gate.</summary>
    private bool IsLive(StreamSubscription subscription) => !subscription.Refused && !(this.runners.TryGetValue(subscription.Endpoint, out var runner) && runner.Done);

    /// <summary>
    /// Ends an endpoint the session has no address for without ending the stream: one that only <see cref="SubscribeAsync"/> asked for, while another
    /// endpoint still has a subscription. Its subscriptions go with it.
    /// </summary>
    private bool Drop(EndpointRunner runner)
    {
        lock (this.gate)
        {
            if (this.built.Contains(runner.Endpoint) || !this.subscriptions.Any(other => other.Endpoint != runner.Endpoint && this.IsLive(other)))
            {
                return false;
            }

            this.subscriptions.RemoveAll(subscription => subscription.Endpoint == runner.Endpoint);
            runner.Done = true;

            return true;
        }
    }

    private void End()
    {
        lock (this.gate)
        {
            this.ended = true;
        }
    }

    /// <summary>Asks for a new snapshot of the orders or positions of a subscription, after a gap in <c>seq</c>.</summary>
    public async Task ResyncAsync(StreamSubscription subscription, string? connectionAccountId = null, CancellationToken cancellationToken = default)
    {
        if (subscription.SubscriptionId is { } id && this.RunnerFor(subscription.Endpoint) is { } runner)
        {
            var command = new JsonObject { ["op"] = "resync", ["id"] = this.NextId("r"), ["subscription_id"] = id };

            if (connectionAccountId != null)
            {
                command["connection_account_id"] = connectionAccountId.ToLowerInvariant();
            }

            await runner.SendForCallerAsync(() => command, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Closes the sockets with a normal close, interrupts every wait and releases everything. Safe to call twice.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 1)
        {
            return;
        }

        this.stop.Cancel();

        Task[] pending;
        lock (this.gate)
        {
            pending = this.tasks.ToArray();
        }

        try
        {
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or TradersPostStreamException)
        {
        }

        this.queue.Writer.TryComplete();
        this.stop.Dispose();
    }

    /// <summary>A session has two tickets, one for each endpoint, that last 60 s: the endpoints that connect (or renew) within this window share one session.</summary>
    private static readonly TimeSpan SessionShareWindow = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The session an endpoint connects or renews with: one request opens a session that carries a ticket for each endpoint, so the second endpoint that asks within
    /// <see cref="SessionShareWindow"/> takes the ticket of the first one's session instead of opening another. An endpoint never takes two tickets of one session (a ticket is single-use).
    /// </summary>
    private async Task<TradersPost.Model.StreamingSession> SessionForAsync(StreamEndpoint endpoint, CancellationToken cancellationToken)
    {
        await this.sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (this.sharedSession != null && !this.sessionTaken.Contains(endpoint) && this.time.GetElapsedTime(this.sharedSessionAt) < SessionShareWindow)
            {
                this.sessionTaken.Add(endpoint);

                return this.sharedSession;
            }

            // Opening a session is a write to the API but places nothing: it carries its own key, so a client that requires keys can still stream.
            var key = new TradersPostRequestOptions { IdempotencyKey = Guid.NewGuid().ToString() };
            var session = await this.client.Streaming.OpenAsync(cancellationToken: cancellationToken, options: key).ConfigureAwait(false);

            // An answer with no endpoints at all says nothing of the token's scopes: it is no session, and is asked for again.
            if (session.Endpoints == null)
            {
                throw new TradersPostConnectionException("The answer to the request for a session has no endpoints.");
            }

            this.sharedSession = session;
            this.sharedSessionAt = this.time.GetTimestamp();
            this.sessionTaken.Clear();
            this.sessionTaken.Add(endpoint);

            return session;
        }
        finally
        {
            this.sessionGate.Release();
        }
    }

    private void Register(StreamSubscription subscription)
    {
        lock (this.gate)
        {
            if (this.subscriptions.Contains(subscription))
            {
                return;
            }

            subscription.ClientId = this.NextId("s");
            subscription.SubscriptionId = null;
            subscription.Refused = false;
            this.subscriptions.Add(subscription);
            this.filters.Remove(subscription);
        }
    }

    private string NextId(string prefix) => prefix + Interlocked.Increment(ref this.counter).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private EndpointRunner? RunnerFor(StreamEndpoint endpoint)
    {
        lock (this.gate)
        {
            return this.runners.TryGetValue(endpoint, out var runner) ? runner : null;
        }
    }

    internal Uri? Gateway => this.gateway;
    /// <summary>What every socket is set up with: the certificate authority of the client first, then <see cref="StreamOptions.ConfigureWebSocket"/>.</summary>
    private Action<System.Net.WebSockets.ClientWebSocketOptions>? ConfigureFor(Action<System.Net.WebSockets.ClientWebSocketOptions>? configure)
    {
        var trust = (this.client as TradersPostClient)?.Trust;

        if (trust == null)
        {
            return configure;
        }

        return socket =>
        {
            socket.RemoteCertificateValidationCallback = trust;
            configure?.Invoke(socket);
        };
    }


    /// <summary>
    /// <see cref="StreamOptions.GatewayUri"/>, else the <see cref="TradersPostClientOptions.GatewayUrl"/> of the client (the environment only through
    /// <see cref="TradersPostClient.FromEnvironment"/>), as a web address with an optional path (no query, fragment or credentials) or a <see cref="TradersPostConfigurationException"/>.
    /// </summary>
    private static Uri? ResolveGateway(StreamOptions options, ITradersPostClient client)
    {
        var source = "StreamOptions.GatewayUri";
        var uri = options.GatewayUri;

        if (uri == null && client is TradersPostClient { GatewayUrl: { } configured })
        {
            return ParseGateway(configured);
        }

        return uri == null ? null : CheckGateway(source, uri);
    }

    /// <summary>The <see cref="TradersPostClientOptions.GatewayUrl"/> of a client; the address is not shown, as it may carry credentials.</summary>
    internal static Uri ParseGateway(string configured)
    {
        const string source = "TradersPostClientOptions.GatewayUrl";

        return Uri.TryCreate(configured, UriKind.Absolute, out var uri) ? CheckGateway(source, uri) : throw new TradersPostConfigurationException(source + " is not an address.");
    }

    private static Uri CheckGateway(string source, Uri uri)
    {
        if (uri.Scheme is not ("ws" or "wss" or "http" or "https"))
        {
            throw new TradersPostConfigurationException(source + " must be a ws, wss, http or https address.");
        }

        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new TradersPostConfigurationException(source + " must be a scheme, host, port and an optional path only: no query, fragment or credentials (the session names the rest, and the ticket is never put in an address).");
        }

        return uri;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref this.disposed) == 1)
        {
            throw new ObjectDisposedException(nameof(TradersPostStream));
        }
    }

    private void Start()
    {
        this.ThrowIfDisposed();

        lock (this.gate)
        {
            if (this.started)
            {
                return;
            }

            if (this.subscriptions.Count == 0)
            {
                throw new TradersPostConfigurationException("The stream has nothing to subscribe to: add a StreamSubscription to the options before reading.");
            }

            this.started = true;

            foreach (var endpoint in this.subscriptions.Select(subscription => subscription.Endpoint).Distinct().ToList())
            {
                this.EnsureEndpointRunner(endpoint);
            }
        }
    }

    private EndpointRunner EnsureEndpointRunner(StreamEndpoint endpoint)
    {
        if (this.runners.TryGetValue(endpoint, out var existing) && !existing.Done)
        {
            return existing;
        }

        var runner = new EndpointRunner(this, endpoint);
        this.runners[endpoint] = runner;
        this.open++;
        this.tasks.Add(Task.Run(() => this.Run(runner)));

        return runner;
    }

    /// <summary>Marks the endpoint done unless a subscription of it is live. Under one lock, so a subscribe sees either a runner that goes on or one that is done.</summary>
    private bool EndIfIdle(EndpointRunner runner)
    {
        lock (this.gate)
        {
            runner.Done = !this.subscriptions.Any(subscription => subscription.Endpoint == runner.Endpoint && !subscription.Refused);

            return runner.Done;
        }
    }

    private async Task Run(EndpointRunner runner)
    {
        Exception? failure = null;

        try
        {
            await runner.RunAsync(this.stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (this.stop.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            bool last;

            lock (this.gate)
            {
                runner.Done = true;
                // One that failed stays counted, so no other one completes the queue without its failure.
                last = failure == null && --this.open == 0;
                this.ended |= failure != null || last;
            }

            if (failure != null)
            {
                // An endpoint failed for good: the stream ends with the failure, after the messages that came before it, and the other endpoint is closed.
                this.queue.Writer.TryComplete(failure);

                try
                {
                    this.stop.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            else if (last)
            {
                this.queue.Writer.TryComplete();
            }
        }
    }

    private sealed class EndpointRunner
    {
        private readonly TradersPostStream owner;
        private readonly StreamEndpoint endpoint;

        internal StreamEndpoint Endpoint => this.endpoint;
        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);

        /// <summary>What waits to be written on the connection in use, null when there is none.</summary>
        private volatile Outbox? outbox;
        private volatile IStreamSocket? current;
        private TimeSpan uptime;

        /// <summary>When the connection of the current socket said hello, null before it does.</summary>
        private long? helloAt;

        private int handshake401;

        /// <summary>The ids of the subscriptions the connection in use was sent, null until its hello. Read and changed under the lock of the stream.</summary>
        internal HashSet<string>? Sent;

        /// <summary>The accounts (id and mode) the credential may stream on this endpoint, as the last <c>hello</c> and the changes since listed them.</summary>
        private HashSet<(string Id, string Mode)> granted = new HashSet<(string, string)>();

        /// <summary>True once this endpoint has ended: what it subscribed to is no longer live.</summary>
        internal volatile bool Done;

        internal EndpointRunner(TradersPostStream owner, StreamEndpoint endpoint)
        {
            this.owner = owner;
            this.endpoint = endpoint;
        }

        private StreamOptions Options => this.owner.options;

        private TimeProvider Time => this.owner.time;

        internal async Task TrySendAsync(JsonObject command, CancellationToken cancellationToken)
        {
            var socket = this.current;

            if (socket == null)
            {
                return;
            }

            await this.sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                await socket.SendAsync(command.ToJsonString(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or InvalidOperationException)
            {
                // The socket is going: the subscription is in the list and is sent again on the next hello.
            }
            finally
            {
                this.sendLock.Release();
            }
        }

        /// <summary>
        /// Sends for a call of the application. <paramref name="claim"/> makes the command, and records it, only once it is this call's turn to be written:
        /// cancelled before that, nothing is recorded. A send that began is not cancelled, only the wait for it, as cancelling one aborts the socket of
        /// every subscription.
        /// </summary>
        internal async Task SendForCallerAsync(Func<JsonObject?> claim, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (this.outbox?.Add(claim) is not { } item)
            {
                claim();

                return;
            }

            using (cancellationToken.Register(() => item.Withdraw(cancellationToken)))
            {
                await item.Done.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>Puts a command in line without waiting for it: the reading of messages never waits for the allowance.</summary>
        private void Post(Func<JsonObject?> claim, bool first = false) => this.outbox?.Add(claim, first);

        /// <summary>
        /// The commands of one connection, written in turn. The gateway takes 20 at once, then 10 a second, refuses the rest and closes a socket that keeps
        /// asking, so this writes <see cref="Burst"/> at once and then one each <see cref="Interval"/>, as the network bunches them. Pings are free.
        /// </summary>
        private sealed class Outbox
        {
            private const int Burst = 15;
            private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(125);

            private readonly EndpointRunner runner;
            private readonly object gate = new object();
            private readonly LinkedList<Item> items = new LinkedList<Item>();
            private readonly SemaphoreSlim added = new SemaphoreSlim(0);
            private bool closed;

            internal Outbox(EndpointRunner runner) => this.runner = runner;

            /// <summary>Null once the connection is over.</summary>
            internal Item? Add(Func<JsonObject?> claim, bool first = false)
            {
                var item = new Item(claim);

                lock (this.gate)
                {
                    if (this.closed)
                    {
                        return null;
                    }

                    if (first)
                    {
                        this.items.AddFirst(item);
                    }
                    else
                    {
                        this.items.AddLast(item);
                    }
                }

                this.added.Release();

                return item;
            }

            internal async Task RunAsync(IStreamSocket socket, CancellationToken cancellationToken)
            {
                var time = this.runner.Time;
                var start = time.GetTimestamp();
                // When the allowance is full again, from the start of the connection: each command puts it one interval further.
                var full = TimeSpan.Zero;

                try
                {
                    while (true)
                    {
                        await this.added.WaitAsync(cancellationToken).ConfigureAwait(false);
                        var wait = full - (Interval * (Burst - 1)) - time.GetElapsedTime(start);

                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(wait, time, cancellationToken).ConfigureAwait(false);
                        }

                        // Taken only now, so that what went to the front meanwhile goes first.
                        Item item;
                        lock (this.gate)
                        {
                            item = this.items.First!.Value;
                            this.items.RemoveFirst();
                        }

                        if (await this.runner.WriteAsync(socket, item, cancellationToken).ConfigureAwait(false))
                        {
                            var now = time.GetElapsedTime(start);
                            full = (full > now ? full : now) + Interval;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
            }

            /// <summary>Drops what still waits: each change is made where it is kept, and nothing is written.</summary>
            internal void Close()
            {
                List<Item> left;
                lock (this.gate)
                {
                    this.closed = true;
                    left = this.items.ToList();
                    this.items.Clear();
                }

                foreach (var item in left)
                {
                    item.Claim();
                }
            }
        }

        private sealed class Item
        {
            private readonly Func<JsonObject?> claim;
            private readonly TaskCompletionSource done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            private int taken;

            internal Item(Func<JsonObject?> claim) => this.claim = claim;

            internal Task Done => this.done.Task;

            /// <summary>A caller that stops waiting before the item is taken changes nothing.</summary>
            internal void Withdraw(CancellationToken cancellationToken)
            {
                if (Interlocked.Exchange(ref this.taken, 1) == 0)
                {
                    this.done.TrySetCanceled(cancellationToken);
                }
            }

            /// <summary>The command to write, null for none. What the claim throws is the caller's.</summary>
            internal JsonObject? Claim()
            {
                if (Interlocked.Exchange(ref this.taken, 1) == 1)
                {
                    return null;
                }

                try
                {
                    return this.claim();
                }
                catch (Exception exception)
                {
                    this.done.TrySetException(exception);

                    return null;
                }
                finally
                {
                    this.done.TrySetResult();
                }
            }

            internal async Task<bool> WriteAsync(Func<JsonObject, Task> send)
            {
                if (Interlocked.Exchange(ref this.taken, 1) == 1)
                {
                    return false;
                }

                try
                {
                    if (this.claim() is not { } command)
                    {
                        return false;
                    }

                    await send(command).ConfigureAwait(false);

                    return true;
                }
                catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
                {
                    // The socket is going: what was claimed is in the list and is sent again on the next hello.
                    return false;
                }
                catch (Exception exception)
                {
                    this.done.TrySetException(exception);

                    return false;
                }
                finally
                {
                    this.done.TrySetResult();
                }
            }
        }

        private async Task<bool> WriteAsync(IStreamSocket socket, Item item, CancellationToken cancellationToken)
        {
            try
            {
                await this.sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                item.Claim();

                throw;
            }

            try
            {
                // A send that began is not cancelled: that would abort the socket.
                return await item.WriteAsync(command => socket.SendAsync(command.ToJsonString(), CancellationToken.None).AsTask()).ConfigureAwait(false);
            }
            finally
            {
                this.sendLock.Release();
            }
        }

        internal async Task RunAsync(CancellationToken cancellationToken)
        {
            TimeSpan? serverWait = null;
            Exception? error = null;

            for (var attempt = 0; !cancellationToken.IsCancellationRequested; attempt++)
            {
                this.uptime = TimeSpan.Zero;
                error = null;
                var code = 1006;
                TimeSpan? retryAfter = null;

                try
                {
                    var outcome = await this.ConnectOnceAsync(cancellationToken).ConfigureAwait(false);
                    code = outcome.Code;
                    serverWait = outcome.Wait;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (TradersPostStreamException exception) when (exception.Reason == StreamEndReason.MissingScope)
                {
                    // Dropped before the event, so that its reader may subscribe the endpoint again.
                    if (!this.owner.Drop(this))
                    {
                        throw;
                    }

                    await this.Emit(new ClosedMessage(this.endpoint, Empty, 0, false, TimeSpan.Zero) { Error = exception }, cancellationToken).ConfigureAwait(false);

                    return;
                }
                catch (TradersPostApiException exception) when (exception.Status is >= 400 and < 500 and not (408 or 429))
                {
                    throw new TradersPostStreamException("The " + this.endpoint + " stream was refused: " + exception.Message + (exception.Code != null ? " (" + exception.Code + ")" : string.Empty), this.endpoint, null, exception);
                }
                catch (TradersPostApiException exception)
                {
                    retryAfter = exception.RetryAfter;
                    error = exception;
                }
                catch (TokenProviderException exception) when (this.owner.greeted)
                {
                    // Before the stream was ever connected a failing provider ends it, as it fails any first call.
                    error = exception;
                }
                catch (TradersPostConnectionException exception)
                {
                    error = exception;
                    // No answer to the request for a session (a connection that failed, a timeout): back off and try again.
                }
                catch (HttpRequestException exception) when (exception.StatusCode is { } refused && (int)refused is >= 400 and < 500 and not (408 or 429))
                {
                    // The gateway refused the handshake. A 401 may be a ticket that went stale: one more try with a fresh session, the second one in a row ends the stream.
                    // Any other 4xx (except 408 and 429, which wait and try again) is not fixed by trying again.
                    error = exception;
                    retryAfter = (exception as HandshakeRefusedException)?.RetryAfter;

                    if (refused != System.Net.HttpStatusCode.Unauthorized || this.handshake401++ > 0)
                    {
                        throw new TradersPostStreamException("The gateway refused the " + this.endpoint + " stream with HTTP " + (int)refused + ".", this.endpoint, null, exception);
                    }
                }
                catch (Exception exception) when (exception is WebSocketException or HttpRequestException or System.IO.IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
                {
                    error = exception;
                    retryAfter = (exception as HandshakeRefusedException)?.RetryAfter;
                    // The connection failed (a handshake answered 503 or 429, the network): back off and try again.
                }

                if (code is 4403 or 4400)
                {
                    await this.Emit(new ClosedMessage(this.endpoint, Empty, code, false, TimeSpan.Zero), cancellationToken).ConfigureAwait(false);

                    throw new TradersPostStreamException(code == 4403 ? "Access to the " + this.endpoint + " stream was removed (4403): the token lost the scope or was revoked." : "The " + this.endpoint + " stream closed with 4400: the client sent something the protocol does not allow.", this.endpoint, code);
                }

                if (code == 4409 && !this.Options.ReconnectWhenReplaced)
                {
                    await this.Emit(new ClosedMessage(this.endpoint, Empty, code, false, TimeSpan.Zero), cancellationToken).ConfigureAwait(false);

                    throw new TradersPostStreamException("A newer connection replaced the " + this.endpoint + " stream (4409).", this.endpoint, code);
                }

                // An idle close with something still subscribed is a connection to open again; with nothing, this endpoint is done.
                var finished = code == 4410 && this.owner.EndIfIdle(this);

                // Only a connection that stayed up after its hello (not the time spent opening a session, failing to connect or waiting on a silent socket) starts the back-off again.
                if (this.uptime > this.Options.StableAfter)
                {
                    attempt = 0;
                }

                var delay = this.Delay(attempt, serverWait ?? retryAfter, serverWait != null);
                serverWait = null;

                await this.Emit(new ClosedMessage(this.endpoint, Empty, code, !finished && !cancellationToken.IsCancellationRequested, finished ? TimeSpan.Zero : delay) { Error = error }, cancellationToken).ConfigureAwait(false);

                if (finished)
                {
                    return;
                }

                try
                {
                    await Task.Delay(delay, this.Time, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private static JsonElement Empty { get; } = JsonDocument.Parse("{}").RootElement.Clone();

        /// <summary>A <c>Retry-After</c> is honoured up to this (one hour).</summary>
        private static readonly TimeSpan LongestRetryAfter = TimeSpan.FromHours(1);

        /// <summary>
        /// The wait before the next connection: never shorter than <see cref="StreamOptions.BaseBackoff"/> (a clean close, an immediate close or a
        /// <c>reconnect_after_ms</c> of 0 included, so there is no tight loop), doubling with each attempt up to <see cref="StreamOptions.MaxBackoff"/> with jitter, and at
        /// least what <c>goodbye.reconnect_after_ms</c> or <c>Retry-After</c> asked for.
        /// </summary>
        private TimeSpan Delay(int attempt, TimeSpan? wait, bool fromGoodbye)
        {
            var jitter = this.owner.jitter();
            var baseSeconds = this.Options.BaseBackoff.TotalSeconds;
            var step = Math.Min(this.Options.MaxBackoff.TotalSeconds, baseSeconds * Math.Pow(2, Math.Min(attempt, 16)));
            var delay = TimeSpan.FromSeconds(Math.Min(step + (jitter * baseSeconds), Durations.Longest.TotalSeconds));

            if (wait is { } given)
            {
                // What the server asks is honoured up to LongestRetryAfter: a hostile wait of ten years must not stall the stream.
                if (given > LongestRetryAfter)
                {
                    given = LongestRetryAfter;
                }

                // goodbye.reconnect_after_ms: add jitter of up to 1.5 times it, so the clients that were connected do not return together.
                var asked = fromGoodbye ? given + TimeSpan.FromTicks((long)(given.Ticks * 1.5 * jitter)) : given + TimeSpan.FromSeconds(jitter);

                if (fromGoodbye && asked > LongestRetryAfter)
                {
                    asked = LongestRetryAfter;
                }

                // What the server asked can only make the wait longer: a short one does not undo the back-off.
                delay = asked > delay ? asked : delay;
            }

            return Durations.Bounded(delay);
        }

        private async ValueTask Emit(StreamMessage message, CancellationToken cancellationToken)
        {
            try
            {
                await this.owner.queue.Writer.WriteAsync(message, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException)
            {
            }
        }

        private async Task<(int Code, TimeSpan? Wait)> ConnectOnceAsync(CancellationToken outer)
        {
            var (url, subprotocol, ticket) = await this.OpenSessionAsync(outer).ConfigureAwait(false);
            var socket = (this.Options.SocketFactory ?? (() => new ClientWebSocketAdapter(this.owner.ConfigureFor(this.Options.ConfigureWebSocket))))();

            try
            {
                using (var timeout = new CancellationTokenSource(Durations.Bounded(this.Options.ConnectTimeout), this.Time))
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(outer, timeout.Token))
                {
                    try
                    {
                        await socket.ConnectAsync(url, subprotocol, ticket, linked.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (timeout.IsCancellationRequested && !outer.IsCancellationRequested)
                    {
                        throw new TimeoutException("The stream did not connect in time.");
                    }
                }

                this.current = socket;
                this.helloAt = null;

                try
                {
                    return await this.ReadAsync(socket, outer).ConfigureAwait(false);
                }
                finally
                {
                    this.uptime = this.helloAt is { } hello ? this.Time.GetElapsedTime(hello) : TimeSpan.Zero;
                }
            }
            finally
            {
                this.current = null;
                await socket.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>The address of the session, on <see cref="StreamOptions.GatewayUri"/> when that is set: its scheme, host and port, its path (if it has one) as a prefix of the path of the session, and the query of the session.</summary>
        private Uri Gateway(Uri url)
        {
            if (this.owner.Gateway is not { } gateway)
            {
                return url;
            }

            var scheme = gateway.Scheme switch
            {
                "https" or "wss" => "wss",
                "http" or "ws" => "ws",
                _ => throw new TradersPostConfigurationException("StreamOptions.GatewayUri must be a ws, wss, http or https address."),
            };

            // The path of the gateway is a prefix, as the path of the base URL is for the REST calls; a slash at its end does not double the one of the session's path.
            var prefix = gateway.AbsolutePath.TrimEnd('/');

            return new Uri(scheme + "://" + gateway.Authority + prefix + url.PathAndQuery);
        }

        private async Task<(Uri Url, string Subprotocol, string Ticket)> OpenSessionAsync(CancellationToken cancellationToken)
        {
            var session = await this.owner.SessionForAsync(this.endpoint, cancellationToken).ConfigureAwait(false);
            var endpoint = this.endpoint == StreamEndpoint.Market ? session.Endpoints?.Market : session.Endpoints?.Trading;

            if (endpoint == null)
            {
                throw new TradersPostStreamException(
                    this.endpoint == StreamEndpoint.Market
                        ? "The session has no market endpoint: the token needs the stream:market scope."
                        : "The session has no trading endpoint, so orders and positions cannot be streamed: the token needs the stream:trading scope and at least one account that carries orders and positions (TradersPost Paper carries quotes only; a broker's own paper account streams orders). Poll orders and positions over REST, or subscribe to quotes only.",
                    this.endpoint);
            }

            return (this.Gateway(new Uri(endpoint.Url)), session.Subprotocol, endpoint.Ticket);
        }

        private async Task<(int Code, TimeSpan? Wait)> ReadAsync(IStreamSocket socket, CancellationToken outer)
        {
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(outer);
            var lastSeen = this.Time.GetTimestamp();
            // When the session is renewed, in UTC ticks; 0 when nothing is scheduled.
            long renewDue = 0;
            TimeSpan? wait = null;
            // 1 while a message waits for the reader to take it: nothing is read meanwhile, so that wait is no silence of the server.
            var delivering = 0;

            // A cancelled receive aborts the socket: so the stream closes it from here and the receive returns the close.
            var done = new TaskCompletionSource();
            using var closing = outer.Register(() => _ = this.CloseGracefullyAsync(socket, done.Task));

            // Pings, the silence check and the renewal each keep their own time: none waits for another, and turning the pings off stops only them.
            var pings = this.Options.PingInterval == Timeout.InfiniteTimeSpan
                ? Task.CompletedTask
                : this.EveryAsync(Durations.Bounded(this.Options.PingInterval), async () =>
                {
                    await this.TrySendAsync(new JsonObject { ["op"] = "ping", ["id"] = "p" }, connection.Token).ConfigureAwait(false);

                    return true;
                }, connection.Token);

            // Looked at four times in the limit, so a silent socket is dropped at most a quarter of it late.
            var silence = this.Options.SilenceTimeout == Timeout.InfiniteTimeSpan
                ? Task.CompletedTask
                : this.EveryAsync(TimeSpan.FromTicks(Math.Max(Durations.Bounded(this.Options.SilenceTimeout).Ticks / 4, TimeSpan.TicksPerMillisecond)), () =>
                {
                    if (Volatile.Read(ref delivering) == 0 && this.Time.GetElapsedTime(Volatile.Read(ref lastSeen)) > this.Options.SilenceTimeout)
                    {
                        socket.Abort();

                        return Task.FromResult(false);
                    }

                    return Task.FromResult(true);
                }, connection.Token);

            var renewFailures = 0;
            var renewals = this.EveryAsync(TimeSpan.FromSeconds(1), async () =>
            {
                var due = Interlocked.Read(ref renewDue);

                if (due == 0 || this.Time.GetUtcNow().UtcTicks < due || Interlocked.CompareExchange(ref renewDue, 0, due) != due)
                {
                    return true;
                }

                try
                {
                    var (_, _, ticket) = await this.OpenSessionAsync(connection.Token).ConfigureAwait(false);
                    this.Post(() => new JsonObject { ["op"] = "reauthorize", ["id"] = "r1", ["ticket"] = ticket }, first: true);
                    renewFailures = 0;
                }
                catch (Exception exception) when (exception is TradersPostException or HttpRequestException or TimeoutException or TradersPostStreamException)
                {
                    // The renewal failed. A refusal that repeating cannot fix is not repeated (the session ends with its time and the stream reconnects,
                    // and that is where the refusal ends the stream); any other failure waits what the API asked, or a back-off that doubles, before the next try.
                    if (exception is not (TradersPostStreamException or TradersPostApiException { Status: >= 400 and < 500 and not (408 or 429) }))
                    {
                        var pause = this.Delay(renewFailures++, (exception as TradersPostApiException)?.RetryAfter, false);
                        Interlocked.CompareExchange(ref renewDue, (this.Time.GetUtcNow() + pause).UtcTicks, 0);
                    }
                }

                return true;
            }, connection.Token);

            var commands = new Outbox(this);
            var writing = commands.RunAsync(socket, connection.Token);
            this.outbox = commands;

            var heartbeat = Task.WhenAll(pings, silence, renewals, writing);

            var code = 1006;

            try
            {
                while (true)
                {
                    var frame = await socket.ReceiveAsync().ConfigureAwait(false);

                    if (frame.Text == null)
                    {
                        code = frame.CloseCode;

                        // These end the stream (see RunAsync): nothing is accepted while the socket is still being disposed.
                        if (code is 4403 or 4400 || (code == 4409 && !this.Options.ReconnectWhenReplaced))
                        {
                            this.owner.End();
                        }

                        break;
                    }

                    Volatile.Write(ref lastSeen, this.Time.GetTimestamp());

                    var message = Decode(this.endpoint, frame.Text);

                    TradersPostStreamException? fatal = null;

                    switch (message)
                    {
                        case HelloMessage hello:
                            this.handshake401 = 0;
                            this.helloAt ??= this.Time.GetTimestamp();
                            this.owner.greeted = true;
                            Interlocked.Exchange(ref renewDue, this.RenewalDue(hello.ExpiresAt));

                            lock (this.owner.gate)
                            {
                                this.Sent = new HashSet<string>();
                            }

                            this.Listed(hello.Raw);

                            foreach (var subscription in this.owner.Subscriptions.Where(item => item.Endpoint == this.endpoint))
                            {
                                this.owner.Due(subscription);
                                this.Post(() => this.owner.ClaimSubscribe(this, subscription));
                            }

                            break;
                        case ReauthorizedMessage reauthorized:
                            Interlocked.Exchange(ref renewDue, this.RenewalDue(reauthorized.ExpiresAt));

                            break;
                        case SubscribedMessage answer:
                            if (this.owner.Answered(answer) is { } catchUp)
                            {
                                this.Post(catchUp);
                            }

                            break;
                        case UnsubscribedMessage ended:
                            // The answer to an unsubscribe, or the gateway ending a subscription the token no longer covers: either way it is not asked for again.
                            this.owner.Ended(this.endpoint, ended.SubscriptionId);

                            break;
                        case ModifiedMessage { Id: { } modified }:
                            this.owner.Forget(modified);

                            break;
                        case AccessChangedMessage changed:
                            this.Changed(changed.Raw);

                            break;
                        case StreamErrorMessage refusal:
                            var (named, ends, again) = this.owner.Refused(refusal);
                            fatal = ends;

                            if (again != null)
                            {
                                this.Post(() => this.owner.ClaimSubscribe(this, again));
                            }

                            if (named == null)
                            {
                                continue;
                            }

                            message = named;

                            break;
                        case GoodbyeMessage goodbye:
                            wait = goodbye.ReconnectAfter;

                            break;
                    }

                    Volatile.Write(ref delivering, 1);
                    await this.Emit(message, outer).ConfigureAwait(false);
                    Volatile.Write(ref lastSeen, this.Time.GetTimestamp());
                    Volatile.Write(ref delivering, 0);

                    if (fatal != null)
                    {
                        await this.CloseNowAsync(socket).ConfigureAwait(false);
                        await this.Emit(new ClosedMessage(this.endpoint, Empty, 1000, false, TimeSpan.Zero), outer).ConfigureAwait(false);

                        throw fatal;
                    }
                }
            }
            finally
            {
                connection.Cancel();

                lock (this.owner.gate)
                {
                    this.Sent = null;
                }

                foreach (var subscription in this.owner.Subscriptions.Where(item => item.Endpoint == this.endpoint))
                {
                    subscription.SubscriptionId = null;
                }

                await heartbeat.ConfigureAwait(false);
                this.outbox = null;
                commands.Close();
                done.TrySetResult();
            }

            return (code, wait);
        }

        private static IEnumerable<(string Id, string Mode)> AccountsOf(JsonElement message, string name)
        {
            if (!message.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array)
            {
                yield break;
            }

            foreach (var account in list.EnumerateArray())
            {
                if (account.ValueKind == JsonValueKind.Object && account.TryGetProperty("connection_account_id", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    yield return (id.GetString()!, account.TryGetProperty("mode", out var mode) ? mode.ToString() : string.Empty);
                }
            }
        }

        /// <summary>A <c>hello</c> lists what may be streamed now: an account an earlier one listed and this one does not was revoked in between.</summary>
        private void Listed(JsonElement hello)
        {
            if (!hello.TryGetProperty("accounts", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var now = new HashSet<(string Id, string Mode)>(AccountsOf(hello, "accounts"));
            var gone = this.granted.Select(account => account.Id).Except(now.Select(account => account.Id)).ToList();
            this.granted = now;
            this.owner.Narrow(this.endpoint, gone, false);
        }

        private void Changed(JsonElement message)
        {
            var removed = AccountsOf(message, "removed").ToList();
            this.granted.ExceptWith(removed);
            this.granted.UnionWith(AccountsOf(message, "added"));

            // An id that is still granted in another mode stays: a filter names ids, not modes.
            this.owner.Narrow(this.endpoint, removed.Select(account => account.Id).Except(this.granted.Select(account => account.Id)).ToList(), true);
        }

        /// <summary>Runs <paramref name="step"/> at each period, on its own, until it says to stop or the connection is over.</summary>
        private async Task EveryAsync(TimeSpan period, Func<Task<bool>> step, CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(period, this.Time);

            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (!await step().ConfigureAwait(false))
                    {
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>
        /// When to renew a session that ends at <paramref name="expiresAt"/>, in UTC ticks, 0 for never: an end that is missing, unreadable or not ahead
        /// has nothing to renew before it (the gateway closes the connection at the end and the reconnect takes over). The lead ahead of the end, but never
        /// sooner than half the time left or ten seconds from now, so a session shorter than the lead is not renewed in a loop.
        /// </summary>
        private long RenewalDue(DateTimeOffset expiresAt)
        {
            var now = this.Time.GetUtcNow();

            // The parser gives the last moment there is for an end it could not read.
            if (expiresAt == DateTimeOffset.MaxValue || expiresAt <= now)
            {
                return 0;
            }

            var left = expiresAt - now;
            var half = TimeSpan.FromTicks(left.Ticks / 2);
            var wait = left - Durations.Bounded(this.Options.RenewBefore);
            wait = wait > half ? wait : half;

            return (now + (wait > MinimumRenewWait ? wait : MinimumRenewWait)).UtcTicks;
        }

        private static readonly TimeSpan MinimumRenewWait = TimeSpan.FromSeconds(10);

        /// <summary>The most a close waits for the gateway before it drops the socket.</summary>
        private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(1);

        private async Task CloseNowAsync(IStreamSocket socket) => await this.CloseGracefullyAsync(socket, Task.CompletedTask).ConfigureAwait(false);

        private async Task CloseGracefullyAsync(IStreamSocket socket, Task closed)
        {
            using var wait = new CancellationTokenSource();
            var limit = Task.Delay(CloseLimit, this.Time, wait.Token);

            try
            {
                using var grace = new CancellationTokenSource(CloseLimit, this.Time);
                var close = socket.CloseAsync(1000, "bye", grace.Token);

                // A server that does not take or answer the close does not hold the stream: after the limit the connection is dropped.
                if (await Task.WhenAny(close, limit).ConfigureAwait(false) != close || await Task.WhenAny(closed, limit).ConfigureAwait(false) != closed)
                {
                    socket.Abort();
                }

                if (close.IsCompleted)
                {
                    await close.ConfigureAwait(false);
                }
                else
                {
                    _ = close.ContinueWith(failed => failed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                }
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                socket.Abort();
            }

            wait.Cancel();
        }

        private static StreamMessage Decode(StreamEndpoint endpoint, string text)
        {
            try
            {
                using var document = JsonDocument.Parse(text);

                return StreamParser.Parse(endpoint, document.RootElement.Clone());
            }
            catch (JsonException)
            {
                return new UnknownMessage(endpoint, JsonSerializer.SerializeToElement(new { raw = text }), "The frame is not JSON.");
            }
        }
    }
}
