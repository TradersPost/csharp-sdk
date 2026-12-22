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
    private int counter;
    private bool started;
    private int disposed;
    private int open;

    /// <summary>A stream. Use <see cref="TradersPostStreamExtensions.OpenStream"/>.</summary>
    public TradersPostStream(ITradersPostClient client, StreamOptions options)
    {
        this.client = client ?? throw new TradersPostInvalidArgumentException("The client is required.", nameof(client));
        this.options = options ?? throw new TradersPostInvalidArgumentException("The options are required.", nameof(options));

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
        this.queue = Channel.CreateBounded<StreamMessage>(new BoundedChannelOptions(options.QueueCapacity)
        {
            FullMode = options.Backpressure == StreamBackpressure.Wait ? BoundedChannelFullMode.Wait : BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        foreach (var subscription in options.Subscriptions)
        {
            this.Register(subscription);
        }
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
    /// The messages, in the order they arrived, until the stream is disposed, every endpoint has ended (4410) or one failed for good (4409 unless you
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

    /// <summary>Adds a subscription. It is sent when the socket says hello (at once when it is already connected) and again after every reconnect.</summary>
    public async Task SubscribeAsync(StreamSubscription subscription, CancellationToken cancellationToken = default)
    {
        this.ThrowIfDisposed();
        this.Register(subscription);

        EndpointRunner? runner;
        lock (this.gate)
        {
            runner = this.started ? this.EnsureEndpointRunner(subscription.Endpoint) : null;
        }

        // Before the hello of the connection nothing is sent here: the hello sends every subscription.
        if (runner != null && this.ClaimSubscribe(runner, subscription) is { } command)
        {
            await runner.TrySendAsync(command, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Stops a subscription and forgets it (it is not sent again after a reconnect).</summary>
    public async Task UnsubscribeAsync(StreamSubscription subscription, CancellationToken cancellationToken = default)
    {
        string? id;

        lock (this.gate)
        {
            this.subscriptions.Remove(subscription);
            id = subscription.SubscriptionId;
        }

        // A subscription that is not answered yet is unsubscribed when its answer arrives.
        if (id != null && this.RunnerFor(subscription.Endpoint) is { } runner)
        {
            await runner.TrySendAsync(new JsonObject { ["op"] = "unsubscribe", ["id"] = this.NextId("u"), ["subscription_id"] = id }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Adds and removes symbols of a quotes subscription, for now and for every reconnect.</summary>
    public async Task ModifyAsync(StreamSubscription subscription, IEnumerable<string>? addSymbols = null, IEnumerable<string>? removeSymbols = null, CancellationToken cancellationToken = default)
    {
        var add = (addSymbols ?? Array.Empty<string>()).ToList();
        var remove = (removeSymbols ?? Array.Empty<string>()).ToList();
        subscription.ChangeSymbols(add, remove);

        string? id;

        lock (this.gate)
        {
            // Not answered yet: the answer to the subscribe brings it up to date.
            id = subscription.SubscriptionId;
        }

        if (id != null && this.RunnerFor(subscription.Endpoint) is { } runner)
        {
            await runner.TrySendAsync(this.ModifyCommand(id, add, remove), cancellationToken).ConfigureAwait(false);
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
            if (runner.Sent == null || (!runner.Sent.Add(subscription.ClientId) && !subscription.Refused))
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
            subscription.Refused = false;
            var symbols = command["symbols"] is JsonArray sent ? sent.Select(symbol => symbol!.GetValue<string>()).ToList() : new List<string>();
            this.unanswered[subscription.ClientId] = (subscription, symbols);

            return command;
        }
    }

    /// <summary>
    /// The server answered a subscribe: remembers its id for <c>unsubscribe</c>, <c>modify</c> and <c>resync</c>, and answers what to send now to catch up
    /// with what was changed (or withdrawn) while the answer was on its way.
    /// </summary>
    private JsonObject? Answered(SubscribedMessage answer)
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
                return new JsonObject { ["op"] = "unsubscribe", ["id"] = this.NextId("u"), ["subscription_id"] = answer.SubscriptionId };
            }

            subscription.SubscriptionId = answer.SubscriptionId;
            var now = subscription.Symbols;
            var add = now.Except(sent.Symbols).ToList();
            var remove = sent.Symbols.Except(now).ToList();

            return add.Count > 0 || remove.Count > 0 ? this.ModifyCommand(answer.SubscriptionId, add, remove) : null;
        }
    }

    /// <summary>
    /// The server refused a command. For a subscribe: names the subscription in the message, and answers the failure that ends the stream when no other
    /// subscription is accepted or waiting for its answer.
    /// </summary>
    private (StreamErrorMessage Message, TradersPostStreamException? Fatal) Refused(StreamErrorMessage error)
    {
        lock (this.gate)
        {
            if (error.Id == null || !this.unanswered.Remove(error.Id, out var sent))
            {
                return (error, null);
            }

            var subscription = sent.Subscription;
            var held = this.subscriptions.Contains(subscription) && subscription.ClientId == error.Id;
            subscription.Refused = true;
            var named = error with { Subscription = subscription };

            // One that was withdrawn since is no reason to end anything.
            if (!held || this.subscriptions.Any(other => !other.Refused && !(this.runners.TryGetValue(other.Endpoint, out var runner) && runner.Done)))
            {
                return (named, null);
            }

            var what = string.Join(" and ", subscription.Channels) + (subscription.Symbols.Count > 0 ? " " + string.Join(", ", subscription.Symbols) : string.Empty);

            return (named, new TradersPostStreamException("The server refused the " + what + " subscription (" + error.Code + "): " + error.Text, error.Endpoint, error.Code, subscription));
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
                command["connection_account_id"] = connectionAccountId;
            }

            await runner.TrySendAsync(command, cancellationToken).ConfigureAwait(false);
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

            var session = await this.client.Streaming.OpenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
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
            source = "TradersPostClientOptions.GatewayUrl";

            if (!Uri.TryCreate(configured, UriKind.Absolute, out uri))
            {
                throw new TradersPostConfigurationException(source + " is not an address.");
            }
        }

        if (uri == null)
        {
            return null;
        }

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
        if (this.runners.TryGetValue(endpoint, out var existing))
        {
            return existing;
        }

        var runner = new EndpointRunner(this, endpoint);
        this.runners[endpoint] = runner;
        Interlocked.Increment(ref this.open);
        this.tasks.Add(Task.Run(() => this.Run(runner)));

        return runner;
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
            runner.Done = true;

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
            else if (Interlocked.Decrement(ref this.open) == 0)
            {
                this.queue.Writer.TryComplete();
            }
        }
    }

    private sealed class EndpointRunner
    {
        private readonly TradersPostStream owner;
        private readonly StreamEndpoint endpoint;
        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        private volatile IStreamSocket? current;
        private TimeSpan uptime;

        // Some connection of this endpoint has said hello.
        private bool greeted;
        private int handshake401;

        /// <summary>The ids of the subscriptions the connection in use was sent, null until its hello. Read and changed under the lock of the stream.</summary>
        internal HashSet<string>? Sent;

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
                catch (TradersPostApiException exception) when (exception.Status is >= 400 and < 500 and not (408 or 429))
                {
                    throw new TradersPostStreamException("The " + this.endpoint + " stream was refused: " + exception.Message + (exception.Code != null ? " (" + exception.Code + ")" : string.Empty), this.endpoint, null, exception);
                }
                catch (TradersPostApiException exception)
                {
                    retryAfter = exception.RetryAfter;
                    error = exception;
                }
                catch (TokenProviderException exception) when (this.greeted)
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

                    if (refused != System.Net.HttpStatusCode.Unauthorized || this.handshake401++ > 0)
                    {
                        throw new TradersPostStreamException("The gateway refused the " + this.endpoint + " stream with HTTP " + (int)refused + ".", this.endpoint, null, exception);
                    }
                }
                catch (Exception exception) when (exception is WebSocketException or HttpRequestException or System.IO.IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
                {
                    error = exception;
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

                var finished = code == 4410;

                // Only a connection that stayed up (not the time spent opening a session or failing to connect) starts the back-off again.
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
            var delay = TimeSpan.FromSeconds(step + (jitter * baseSeconds));

            if (wait is { } given)
            {
                // A Retry-After is honoured up to LongestRetryAfter: a hostile one of ten years must not stall the stream.
                if (!fromGoodbye && given > LongestRetryAfter)
                {
                    given = LongestRetryAfter;
                }

                // goodbye.reconnect_after_ms: add jitter of up to 1.5 times it, so the clients that were connected do not return together.
                var asked = fromGoodbye ? given + TimeSpan.FromTicks((long)(given.Ticks * 1.5 * jitter)) : given + TimeSpan.FromSeconds(jitter);
                delay = fromGoodbye ? asked : (asked > delay ? asked : delay);

                if (fromGoodbye && delay < this.Options.BaseBackoff)
                {
                    delay = this.Options.BaseBackoff;
                }
            }

            return delay;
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
                using (var timeout = new CancellationTokenSource(this.Options.ConnectTimeout, this.Time))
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
                var connected = this.Time.GetTimestamp();

                try
                {
                    return await this.ReadAsync(socket, outer).ConfigureAwait(false);
                }
                finally
                {
                    this.uptime = this.Time.GetElapsedTime(connected);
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
            DateTimeOffset? renewAt = null;
            var renewNotBefore = DateTimeOffset.MinValue;
            var renewFailures = 0;
            TimeSpan? wait = null;
            // 1 while a message waits for the reader to take it: nothing is read meanwhile, so that wait is no silence of the server.
            var delivering = 0;

            // A cancelled receive aborts the socket: so the stream closes it from here and the receive returns the close.
            var done = new TaskCompletionSource();
            using var closing = outer.Register(() => _ = this.CloseGracefullyAsync(socket, done.Task));

            var heartbeat = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(this.Options.PingInterval, this.Time);

                try
                {
                    while (await timer.WaitForNextTickAsync(connection.Token).ConfigureAwait(false))
                    {
                        if (Volatile.Read(ref delivering) == 0 && this.Time.GetElapsedTime(Volatile.Read(ref lastSeen)) > this.Options.SilenceTimeout)
                        {
                            socket.Abort();

                            return;
                        }

                        await this.TrySendAsync(new JsonObject { ["op"] = "ping", ["id"] = "p" }, connection.Token).ConfigureAwait(false);

                        if (renewAt is { } at && this.Time.GetUtcNow() >= at - this.Options.RenewBefore && this.Time.GetUtcNow() >= renewNotBefore)
                        {
                            renewAt = null;

                            try
                            {
                                var (_, _, ticket) = await this.OpenSessionAsync(connection.Token).ConfigureAwait(false);
                                await this.TrySendAsync(new JsonObject { ["op"] = "reauthorize", ["id"] = "r1", ["ticket"] = ticket }, connection.Token).ConfigureAwait(false);
                                renewFailures = 0;
                            }
                            catch (Exception exception) when (exception is TradersPostException or HttpRequestException or TimeoutException or TradersPostStreamException)
                            {
                                // The renewal failed. A refusal that repeating cannot fix is not repeated (the session ends with its time and the stream reconnects,
                                // and that is where the refusal ends the stream); any other failure waits what the API asked, or a back-off that doubles, before the next try.
                                if (exception is not (TradersPostStreamException or TradersPostApiException { Status: >= 400 and < 500 and not (408 or 429) }))
                                {
                                    renewAt = at;
                                    var pause = this.Delay(renewFailures++, (exception as TradersPostApiException)?.RetryAfter, false);
                                    renewNotBefore = this.Time.GetUtcNow() + pause;
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, CancellationToken.None);

            var code = 1006;

            try
            {
                while (true)
                {
                    var frame = await socket.ReceiveAsync().ConfigureAwait(false);

                    if (frame.Text == null)
                    {
                        code = frame.CloseCode;

                        break;
                    }

                    Volatile.Write(ref lastSeen, this.Time.GetTimestamp());

                    var message = Decode(this.endpoint, frame.Text);

                    TradersPostStreamException? fatal = null;

                    switch (message)
                    {
                        case HelloMessage hello:
                            this.handshake401 = 0;
                            this.greeted = true;
                            renewAt = hello.ExpiresAt;

                            lock (this.owner.gate)
                            {
                                this.Sent = new HashSet<string>();
                            }

                            foreach (var subscription in this.owner.Subscriptions.Where(item => item.Endpoint == this.endpoint))
                            {
                                if (this.owner.ClaimSubscribe(this, subscription) is { } subscribe)
                                {
                                    await this.TrySendAsync(subscribe, connection.Token).ConfigureAwait(false);
                                }
                            }

                            break;
                        case ReauthorizedMessage reauthorized:
                            renewAt = reauthorized.ExpiresAt;

                            break;
                        case SubscribedMessage answer:
                            if (this.owner.Answered(answer) is { } catchUp)
                            {
                                await this.TrySendAsync(catchUp, connection.Token).ConfigureAwait(false);
                            }

                            break;
                        case StreamErrorMessage refusal:
                            (message, fatal) = this.owner.Refused(refusal);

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
                done.TrySetResult();
            }

            return (code, wait);
        }

        private async Task CloseNowAsync(IStreamSocket socket)
        {
            try
            {
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(3), this.Time);
                await socket.CloseAsync(1000, "bye", grace.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                socket.Abort();
            }
        }

        private async Task CloseGracefullyAsync(IStreamSocket socket, Task closed)
        {
            try
            {
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(3), this.Time);
                await socket.CloseAsync(1000, "bye", grace.Token).ConfigureAwait(false);

                // A server that does not answer the close does not hold the stream: after the grace the connection is dropped.
                using var wait = new CancellationTokenSource();

                if (await Task.WhenAny(closed, Task.Delay(TimeSpan.FromSeconds(3), this.Time, wait.Token)).ConfigureAwait(false) != closed)
                {
                    socket.Abort();
                }

                wait.Cancel();
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                socket.Abort();
            }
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
