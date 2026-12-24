#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using TradersPost.Model;

namespace TradersPost.Streaming;

/// <summary>What the stream does when the reader is slower than the server and the queue of messages is full.</summary>
public enum StreamBackpressure
{
    /// <summary>The stream stops reading the socket until there is room (nothing is lost; a reader that stays behind long enough is closed by the server with 4509 and the stream reconnects with fresh snapshots). The default.</summary>
    Wait,

    /// <summary>The oldest queued quote is dropped to make room (quotes are conflated by the server anyway). Nothing else is ever dropped: with no quote waiting the stream stops reading until there is room, as with <see cref="Wait"/>.</summary>
    DropOldest,
}

/// <summary>How a <see cref="TradersPostStream"/> behaves. Every member has a default.</summary>
public sealed class StreamOptions
{
    /// <summary>What to subscribe to. A subscription of quotes opens the market endpoint, one of orders or positions the trading endpoint; each socket subscribes again after every reconnect.</summary>
    public IList<StreamSubscription> Subscriptions { get; } = new List<StreamSubscription>();

    /// <summary>How often a ping is sent, 20 seconds by default. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> turns the pings off, and nothing else.</summary>
    public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>How long a socket may be silent before it is closed and opened again, 60 seconds by default. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> turns it off.</summary>
    public TimeSpan SilenceTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long before the session ends it is renewed, 3 minutes by default.</summary>
    public TimeSpan RenewBefore { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>The shortest <see cref="BaseBackoff"/> there can be: a stream waits at least a second before every reconnect.</summary>
    public static readonly TimeSpan MinimumBackoff = TimeSpan.FromSeconds(1);

    /// <summary>The first wait before a reconnect, 1 second by default and never less (a <see cref="TradersPostConfigurationException"/>); it doubles for each attempt up to <see cref="MaxBackoff"/>, with up to the same again as random jitter.</summary>
    public TimeSpan BaseBackoff { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait before a reconnect, 30 seconds by default.</summary>
    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>A connection that stayed up this long starts the back-off again from <see cref="BaseBackoff"/>, 30 seconds by default.</summary>
    public TimeSpan StableAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a connection attempt may take, 10 seconds by default.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How many messages wait for the reader, 1024 by default.</summary>
    public int QueueCapacity { get; set; } = 1024;

    /// <summary>What happens when the queue is full, <see cref="StreamBackpressure.Wait"/> by default.</summary>
    public StreamBackpressure Backpressure { get; set; } = StreamBackpressure.Wait;

    /// <summary>
    /// False by default: a socket closed with 4409 (a newer connection of the same credential replaced it) is not opened again, so two programs
    /// do not take the slot from each other for ever. The stream reports the close (<see cref="ClosedMessage"/>) and then ends, both endpoints, with a
    /// <see cref="TradersPostStreamException"/> whose <see cref="TradersPostStreamException.Reason"/> is <see cref="StreamEndReason.Replaced"/>.
    /// </summary>
    public bool ReconnectWhenReplaced { get; set; }

    /// <summary>
    /// Connects to this host instead of the one the session names: the scheme (<c>wss</c>, <c>ws</c>, or <c>https</c>, <c>http</c> for the same), host and port of
    /// the address replace those of the session's <c>url</c>, and its path, if it has one (<c>https://proxy.example/tp</c>), is kept in front of the path of the session, as the path of
    /// <see cref="TradersPostClientOptions.BaseUrl"/> is for the REST calls; the query of the session stays. For a gateway behind your own proxy or a local or staging
    /// environment whose session answers an address you cannot reach. Production needs none: use the address the session gives. It is an explicit option only: the stream never reads it from the environment, so a stray variable cannot send a ticket to another host. An address with a query, fragment or credentials throws a <see cref="TradersPostConfigurationException"/>.
    /// </summary>
    public Uri? GatewayUri { get; set; }

    /// <summary>
    /// Sets up the <see cref="System.Net.WebSockets.ClientWebSocketOptions"/> of each connection before it connects: a proxy, client certificates, or
    /// <c>RemoteCertificateValidationCallback</c> to trust your own certificate authority (<see cref="TradersPostTls.TrustCertificateAuthority"/>). The stream sets the
    /// subprotocol and the ticket itself afterwards. Ignored when <see cref="SocketFactory"/> is set.
    /// </summary>
    /// <remarks>Synchronous only: an <c>async</c> lambda or <c>async void</c> method is refused with an <see cref="ArgumentException"/> when it is set.</remarks>
    public Action<System.Net.WebSockets.ClientWebSocketOptions>? ConfigureWebSocket
    {
        get => this.configureWebSocket;
        set => this.configureWebSocket = Callbacks.Synchronous(value, nameof(this.ConfigureWebSocket));
    }

    private Action<System.Net.WebSockets.ClientWebSocketOptions>? configureWebSocket;

    /// <summary>Makes the socket of a connection. A test passes a fake; the default is a <c>ClientWebSocket</c> set up by <see cref="ConfigureWebSocket"/>.</summary>
    public Func<IStreamSocket>? SocketFactory { get; set; }

    /// <summary>The clock of the stream (timers, waits, expiry); <see cref="TimeProvider.System"/> by default. A test passes its own.</summary>
    public TimeProvider? TimeProvider { get; set; }

    /// <summary>A random number in [0, 1) for the jitter of the back-off; a test passes a constant.</summary>
    public Func<double>? Jitter { get; set; }
}

/// <summary>What to receive on one socket. Make one with <see cref="Quotes"/> or <see cref="Trading"/>.</summary>
public sealed class StreamSubscription
{
    private readonly List<string> symbols;

    private StreamSubscription(StreamEndpoint endpoint, IEnumerable<string> channels, IEnumerable<string> symbols, JsonObject extra)
    {
        this.Endpoint = endpoint;
        this.Channels = channels.ToList();
        this.symbols = symbols.ToList();
        this.Extra = extra;
    }

    /// <summary>The endpoint that carries what this subscribes to.</summary>
    public StreamEndpoint Endpoint { get; }

    /// <summary>The channels: <c>quotes</c>, or <c>orders</c> and <c>positions</c>.</summary>
    public IReadOnlyList<string> Channels { get; }

    /// <summary>The symbols of a quotes subscription, as they are now (<see cref="TradersPostStream.ModifyAsync"/> changes them).</summary>
    public IReadOnlyList<string> Symbols
    {
        get
        {
            lock (this.symbols)
            {
                return this.symbols.ToList();
            }
        }
    }

    /// <summary>The id the server gave the subscription on the current connection, null until it answered.</summary>
    public string? SubscriptionId { get; internal set; }

    internal string ClientId { get; set; } = string.Empty;

    /// <summary>True from the server's refusal of the subscribe until it is sent again.</summary>
    internal bool Refused { get; set; }

    private JsonObject Extra { get; }

    internal bool NamesSources => this.Extra.ContainsKey("sources");

    /// <summary>Quotes of symbols, from your broker accounts (<paramref name="accounts"/>: ids, default all of them) or from TradersPost's own market data sources (<paramref name="sources"/>).</summary>
    /// <param name="symbols">The symbols, in the spellings of the REST routes (<c>AAPL</c>, <c>BTC-USD</c>).</param>
    /// <param name="minInterval">The most often a quote of one symbol is sent, 0 to 60 seconds; null for every quote.</param>
    /// <param name="accounts">Connection account ids; null for all of them.</param>
    /// <param name="sources">Market data sources (<c>massive</c>); naming only these leaves the accounts out.</param>
    public static StreamSubscription Quotes(IEnumerable<string> symbols, TimeSpan? minInterval = null, IEnumerable<string>? accounts = null, IEnumerable<string>? sources = null)
    {
        if (symbols == null)
        {
            throw new TradersPostInvalidArgumentException("The symbols are required.", nameof(symbols));
        }

        var list = symbols.ToList();

        // The gateway refuses it; one emptied later by ModifyAsync is held back until it has a symbol again.
        if (list.Count == 0)
        {
            throw new TradersPostInvalidArgumentException("At least one symbol is required.", nameof(symbols));
        }

        var extra = new JsonObject();

        if (minInterval is { } interval)
        {
            extra["min_interval_ms"] = (long)interval.TotalMilliseconds;
        }

        if (accounts != null)
        {
            extra["accounts"] = AccountIds(accounts);
        }

        if (sources != null)
        {
            // With no accounts named, the gateway takes this to mean the sources alone; it refuses an empty list.
            extra["sources"] = new JsonArray(sources.Select(source => (JsonNode?)JsonValue.Create(source)).ToArray());
        }

        return new StreamSubscription(StreamEndpoint.Market, new[] { "quotes" }, list, extra);
    }

    // The API takes an id in any case, the gateway compares it as it is written: in lower case.
    private static JsonArray AccountIds(IEnumerable<string> accounts) => new JsonArray(accounts.Select(account => (JsonNode?)JsonValue.Create(account?.ToLowerInvariant())).ToArray());

    /// <summary>The orders and the positions of your broker accounts: a snapshot first, then each change.</summary>
    /// <param name="orders">Receive orders.</param>
    /// <param name="positions">Receive positions.</param>
    /// <param name="accounts">Connection account ids; null for all of them (accounts added later included).</param>
    /// <param name="assetClasses">Only these asset classes.</param>
    /// <param name="events">Only these order events (<c>filled</c>, <c>canceled</c>...); null for all.</param>
    public static StreamSubscription Trading(bool orders = true, bool positions = true, IEnumerable<string>? accounts = null, IEnumerable<string>? assetClasses = null, IEnumerable<string>? events = null)
    {
        var channels = new List<string>();

        if (orders)
        {
            channels.Add("orders");
        }

        if (positions)
        {
            channels.Add("positions");
        }

        if (channels.Count == 0)
        {
            throw new TradersPostInvalidArgumentException("Subscribe to orders, positions or both.");
        }

        var extra = new JsonObject();

        if (accounts != null)
        {
            extra["accounts"] = AccountIds(accounts);
        }

        if (assetClasses != null)
        {
            extra["asset_classes"] = new JsonArray(assetClasses.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray());
        }

        if (events != null)
        {
            extra["events"] = new JsonArray(events.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray());
        }

        return new StreamSubscription(StreamEndpoint.Trading, channels, Array.Empty<string>(), extra);
    }

    /// <summary>Changes the symbols and answers what really changed, so that a refused change can be undone.</summary>
    internal (IReadOnlyList<string> Added, IReadOnlyList<string> Removed) ChangeSymbols(IEnumerable<string> add, IEnumerable<string> remove)
    {
        lock (this.symbols)
        {
            var removed = this.symbols.Where(remove.Contains).ToList();
            this.symbols.RemoveAll(removed.Contains);
            var added = add.Where(symbol => !this.symbols.Contains(symbol)).Distinct().ToList();
            this.symbols.AddRange(added);

            return (added, removed);
        }
    }

    internal JsonObject Command()
    {
        var command = new JsonObject
        {
            ["op"] = "subscribe",
            ["id"] = this.ClientId,
            ["channels"] = new JsonArray(this.Channels.Select(channel => (JsonNode?)JsonValue.Create(channel)).ToArray()),
        };

        if (this.Endpoint == StreamEndpoint.Market)
        {
            command["symbols"] = new JsonArray(this.Symbols.Select(symbol => (JsonNode?)JsonValue.Create(symbol)).ToArray());
        }

        foreach (var pair in this.Extra)
        {
            command[pair.Key] = pair.Value?.DeepClone();
        }

        return command;
    }
}

/// <summary>Why a stream ended with a <see cref="TradersPostStreamException"/>.</summary>
public enum StreamEndReason
{
    /// <summary>The API refused to open a session (<c>no_streamable_accounts</c>, <c>streaming_not_available</c>, <c>insufficient_scope</c>, a bad token...). Nothing the stream can retry: fix the cause, then start a new stream.</summary>
    SessionRefused,

    /// <summary>The session has no endpoint for what was subscribed to: no market endpoint (the token lacks <c>stream:market</c>) or no trading endpoint (the token lacks <c>stream:trading</c>, or none of its accounts carries orders and positions: TradersPost Paper carries quotes only).</summary>
    MissingScope,

    /// <summary>The gateway refused the WebSocket handshake with an HTTP 4xx that repeating cannot fix (any except 408 and 429; a 401 only the second time in a row).</summary>
    HandshakeRefused,

    /// <summary>The socket closed with 4403: the token was revoked, or lost the scope, or the ticket was used on the wrong endpoint.</summary>
    AccessRemoved,

    /// <summary>The socket closed with 4400: the client sent a frame the protocol does not allow.</summary>
    ProtocolError,

    /// <summary>The socket closed with 4409: a newer connection replaced this one, and <see cref="StreamOptions.ReconnectWhenReplaced"/> is false.</summary>
    Replaced,

    /// <summary>The server refused a subscription and no other one was accepted or waiting for its answer. <see cref="TradersPostStreamException.Subscription"/> says which.</summary>
    SubscriptionRefused,
}

/// <summary>
/// The stream cannot go on and will not try again: the session was refused (no scope, no account that streams orders and positions for a trading-only token, streaming not enabled, a bad token),
/// access was removed (4403), the client broke the protocol (4400), or a newer connection replaced this one (4409, unless <see cref="StreamOptions.ReconnectWhenReplaced"/>). <see cref="Reason"/> and <see cref="Code"/> say which, and <see cref="TradersPostException.Retryable"/> is always false
/// (4400, 4403 and an unopted 4409 are final, a refused session is a 4xx answer); the stream has already retried everything that can pass (a 429, a 5xx, a dropped connection, any other close code) with a
/// back-off, so an unattended program that gets this must fix the cause or restart the stream (open a new one) after a pause.
/// </summary>
public sealed class TradersPostStreamException : TradersPostException
{
    /// <summary>An error that ends one endpoint of a stream.</summary>
    public TradersPostStreamException(string message, StreamEndpoint endpoint, int? closeCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        this.Endpoint = endpoint;
        this.CloseCode = closeCode;
        this.Reason = closeCode switch
        {
            4403 => StreamEndReason.AccessRemoved,
            4400 => StreamEndReason.ProtocolError,
            4409 => StreamEndReason.Replaced,
            _ => innerException is TradersPostApiException ? StreamEndReason.SessionRefused : innerException is HttpRequestException ? StreamEndReason.HandshakeRefused : StreamEndReason.MissingScope,
        };
        this.Code = (innerException as TradersPostApiException)?.Code ?? this.Reason switch
        {
            StreamEndReason.AccessRemoved => "access_removed",
            StreamEndReason.ProtocolError => "protocol_error",
            StreamEndReason.Replaced => "replaced",
            StreamEndReason.MissingScope => "missing_scope",
            StreamEndReason.HandshakeRefused => "handshake_refused",
            _ => "session_refused",
        };
    }

    internal TradersPostStreamException(string message, StreamEndpoint endpoint, string code, StreamSubscription subscription)
        : base(message)
    {
        this.Endpoint = endpoint;
        this.Reason = StreamEndReason.SubscriptionRefused;
        this.Code = code;
        this.Subscription = subscription;
    }

    /// <summary>The subscription the server refused, when that is why the stream ended; else null.</summary>
    public StreamSubscription? Subscription { get; }

    /// <summary>The endpoint that failed.</summary>
    public StreamEndpoint Endpoint { get; }

    /// <summary>The WebSocket close code that ended it (4400, 4403, 4409), null when the session was refused.</summary>
    public int? CloseCode { get; }

    /// <summary>Why the stream ended.</summary>
    public StreamEndReason Reason { get; }

    /// <summary>
    /// A stable name for what happened: the <c>code</c> of the API's problem when the session was refused (<c>no_streamable_accounts</c>,
    /// <c>streaming_not_available</c>, <c>insufficient_scope</c>...), the <c>code</c> of the gateway's error when a subscription was refused, else <c>access_removed</c>, <c>protocol_error</c> or <c>missing_scope</c>. Branch on it, not on the message.
    /// </summary>
    public string Code { get; }

    /// <summary>The HTTP status of the refused session, null for a close code.</summary>
    public int? Status => (this.InnerException as TradersPostApiException)?.Status ?? (int?)(this.InnerException as HttpRequestException)?.StatusCode;

    /// <summary>The request id of the refused session, to give to support.</summary>
    public string? RequestId => (this.InnerException as TradersPostApiException)?.RequestId;
}
