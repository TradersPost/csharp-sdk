#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using TradersPost.Model;

namespace TradersPost.Streaming;

/// <summary>The endpoint of a stream: market data (<c>quotes</c>) or trading (<c>orders</c> and <c>positions</c>).</summary>
public enum StreamEndpoint
{
    /// <summary>Quotes.</summary>
    Market,

    /// <summary>Orders and positions.</summary>
    Trading,
}

/// <summary>
/// A message of a stream. Decimals are strings, as in REST. <see cref="Raw"/> is the whole JSON frame, whatever this version understands of it:
/// a message type or a field the SDK does not know is never an error (an unknown type is an <see cref="UnknownMessage"/>).
/// </summary>
/// <param name="Endpoint">The endpoint the message arrived on.</param>
/// <param name="Raw">The JSON of the message.</param>
public abstract record StreamMessage(StreamEndpoint Endpoint, JsonElement Raw)
{
    /// <summary>The <c>type</c> of the message as the API writes it.</summary>
    public string Type => this.Raw.ValueKind == JsonValueKind.Object && this.Raw.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() ?? string.Empty : string.Empty;

    /// <summary>When the server sent the message, when it says.</summary>
    public DateTimeOffset? Timestamp => this.Raw.ValueKind == JsonValueKind.Object && this.Raw.TryGetProperty("ts", out var ts) && ts.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(ts.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var moment) ? moment : null;
}

/// <summary>An account as a message names it.</summary>
/// <param name="ConnectionAccountId">The id of the connection account.</param>
/// <param name="Mode">Paper or live.</param>
/// <param name="BrokerSlug">The broker the user sees.</param>
/// <param name="PlatformBrokerSlug">The platform that carries the stream (the same as the broker when none other does).</param>
public sealed record StreamAccountKey(string ConnectionAccountId, TradingMode Mode, string BrokerSlug, string PlatformBrokerSlug);

/// <summary>An account a socket may stream, with the channels this endpoint carries for it (empty when none).</summary>
/// <param name="Account">The account.</param>
/// <param name="Channels">The channels.</param>
public sealed record StreamAccountInfo(StreamAccountKey Account, IReadOnlyList<StreamChannel> Channels);

/// <summary>Where a quote came from: an account, or a market data source (<see cref="SourceId"/>).</summary>
/// <param name="Account">The account, null for a market data source.</param>
/// <param name="SourceId">The id of the market data source (<c>massive</c>), null for an account.</param>
public sealed record StreamQuoteSource(StreamAccountKey? Account, string? SourceId);

/// <summary>A symbol a subscription refused.</summary>
/// <param name="Symbol">The symbol as it was sent.</param>
/// <param name="Code">Why (<c>invalid_symbol</c>).</param>
public sealed record RejectedSymbol(string Symbol, string Code);

/// <summary>The state of one account or source of a subscription.</summary>
/// <param name="Account">The account, null for a source.</param>
/// <param name="SourceId">The source id, null for an account.</param>
/// <param name="Active">True when it is <c>active</c>, false when it is <c>unavailable</c>.</param>
/// <param name="Reason">Why it is unavailable.</param>
public sealed record SubscribedTarget(StreamAccountKey? Account, string? SourceId, bool Active, StreamFailureReason? Reason);

/// <summary>The first message of a socket. After it the stream subscribes, so <see cref="Accounts"/> and <see cref="Sources"/> say what may be subscribed.</summary>
public sealed record HelloMessage(StreamEndpoint Endpoint, JsonElement Raw, string SessionId, DateTimeOffset ExpiresAt, TimeSpan HeartbeatInterval, IReadOnlyList<StreamAccountInfo> Accounts, IReadOnlyList<string> Sources) : StreamMessage(Endpoint, Raw);

/// <summary>The answer to a subscribe: keep <see cref="SubscriptionId"/> for <c>modify</c>, <c>unsubscribe</c> and <c>resync</c>.</summary>
public sealed record SubscribedMessage(StreamEndpoint Endpoint, JsonElement Raw, string? Id, string SubscriptionId, IReadOnlyList<StreamChannel> Channels, IReadOnlyList<SubscribedTarget> Targets, IReadOnlyList<RejectedSymbol> RejectedSymbols) : StreamMessage(Endpoint, Raw);

/// <summary>A subscription ended (the answer to an unsubscribe, or the server ended it: then <see cref="Id"/> is null).</summary>
public sealed record UnsubscribedMessage(StreamEndpoint Endpoint, JsonElement Raw, string? Id, string SubscriptionId) : StreamMessage(Endpoint, Raw);

/// <summary>The answer to a modify.</summary>
public sealed record ModifiedMessage(StreamEndpoint Endpoint, JsonElement Raw, string? Id, string SubscriptionId, IReadOnlyList<RejectedSymbol> RejectedSymbols) : StreamMessage(Endpoint, Raw);

/// <summary>The session was renewed. The stream does this by itself.</summary>
public sealed record ReauthorizedMessage(StreamEndpoint Endpoint, JsonElement Raw, DateTimeOffset ExpiresAt) : StreamMessage(Endpoint, Raw);

/// <summary>The answer to a ping.</summary>
public sealed record PongMessage(StreamEndpoint Endpoint, JsonElement Raw, string? Id) : StreamMessage(Endpoint, Raw);

/// <summary>The latest quote of a symbol (conflated), with where it came from.</summary>
public sealed record QuoteMessage(StreamEndpoint Endpoint, JsonElement Raw, IReadOnlyList<string> Subscriptions, StreamQuoteSource Source, Quote Data) : StreamMessage(Endpoint, Raw);

/// <summary>The complete order after a change, in the shape REST uses.</summary>
public sealed record OrderMessage(StreamEndpoint Endpoint, JsonElement Raw, IReadOnlyList<string> Subscriptions, StreamAccountKey Account, long Seq, OrderEvent Event, Order Data) : StreamMessage(Endpoint, Raw)
{
    /// <summary>The execution that caused a <c>partially_filled</c> or <c>filled</c>, as JSON.</summary>
    public JsonElement? Fill => this.Raw.TryGetProperty("fill", out var fill) && fill.ValueKind == JsonValueKind.Object ? fill : null;
}

/// <summary>The size of a position after a change.</summary>
/// <param name="Symbol">The symbol.</param>
/// <param name="AssetClass">The asset class as the API writes it.</param>
/// <param name="Side">long or short.</param>
/// <param name="Quantity">A decimal string, negative for a short.</param>
/// <param name="Closed">True when the position is gone.</param>
/// <param name="AverageEntryPrice">A decimal string, null when the broker does not say.</param>
public sealed record PositionChange(string Symbol, string? AssetClass, string Side, string Quantity, bool Closed, string? AverageEntryPrice);

/// <summary>A change to one position.</summary>
public sealed record PositionMessage(StreamEndpoint Endpoint, JsonElement Raw, IReadOnlyList<string> Subscriptions, StreamAccountKey Account, long Seq, PositionChange Data) : StreamMessage(Endpoint, Raw);

/// <summary>The whole state of the orders or the positions of an account (or a chunk of it: it is whole when <see cref="Parts"/> chunks arrived). Replace what you hold.</summary>
public sealed record SnapshotMessage(StreamEndpoint Endpoint, JsonElement Raw, string SubscriptionId, StreamAccountKey Account, string Stream, long Seq, DateTimeOffset? AsOf, SnapshotReason Reason, int Part, int Parts, IReadOnlyList<Order> Orders, IReadOnlyList<Position> Positions) : StreamMessage(Endpoint, Raw);

/// <summary>One broker's quote, orders or positions connection changed state. A failing broker never closes the socket.</summary>
public sealed record AccountStatusMessage(StreamEndpoint Endpoint, JsonElement Raw, StreamAccountKey Account, StreamChannel Channel, StreamState State, StreamFailureReason? Reason) : StreamMessage(Endpoint, Raw)
{
    /// <summary>When the channel entered this state, when the server says.</summary>
    public DateTimeOffset? Since => this.Raw.TryGetProperty("since", out var since) && since.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(since.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
}

/// <summary>A market data feed changed state.</summary>
public sealed record SourceStatusMessage(StreamEndpoint Endpoint, JsonElement Raw, string SourceId, StreamChannel Channel, StreamState State, StreamFailureReason? Reason) : StreamMessage(Endpoint, Raw);

/// <summary>The accounts the credential may stream changed.</summary>
public sealed record AccessChangedMessage(StreamEndpoint Endpoint, JsonElement Raw, IReadOnlyList<StreamAccountInfo> Added, IReadOnlyList<string> RemovedAccountIds, long GrantVersion) : StreamMessage(Endpoint, Raw);

/// <summary>A command was refused; the socket stays open.</summary>
public sealed record StreamErrorMessage(StreamEndpoint Endpoint, JsonElement Raw, string? Id, string Code, string Text) : StreamMessage(Endpoint, Raw)
{
    /// <summary>
    /// The subscription of the refused command, when that was a subscribe or a modify; else null. After a refused subscribe nothing arrives for it.
    /// After a refused modify it goes on, with the symbols it had before.
    /// </summary>
    public StreamSubscription? Subscription { get; init; }
}

/// <summary>The server is about to close the socket. The stream handles it (back-off, <c>reconnect_after_ms</c>); this tells you why.</summary>
public sealed record GoodbyeMessage(StreamEndpoint Endpoint, JsonElement Raw, GoodbyeReason Reason, TimeSpan? ReconnectAfter) : StreamMessage(Endpoint, Raw);

/// <summary>
/// A socket closed. <see cref="Code"/> is the WebSocket close code (1006 when the connection dropped without one). When <see cref="Reconnecting"/> is true the
/// stream opens a new session and subscribes again after <see cref="Delay"/>; when false this endpoint is finished (4410 idle with nothing subscribed, or the stream was
/// disposed) or the whole stream is about to end with a <see cref="TradersPostStreamException"/> (4400, 4403, and 4409 replaced unless
/// <see cref="StreamOptions.ReconnectWhenReplaced"/>). An endpoint only <c>SubscribeAsync</c> asked for, that the session has no address for, ends alone while
/// something else is subscribed: <see cref="Code"/> is 0 (no socket was opened), <see cref="Error"/> says why and its subscriptions are dropped.
/// </summary>
public sealed record ClosedMessage(StreamEndpoint Endpoint, JsonElement Raw, int Code, bool Reconnecting, TimeSpan Delay) : StreamMessage(Endpoint, Raw)
{
    /// <summary>What failed, when the session could not be opened or the socket could not connect (an untrusted certificate, a refused connection, or a session with no address for an endpoint that ended alone); null for a socket that was closed.</summary>
    public Exception? Error { get; init; }
}

/// <summary>
/// A message of a type this version does not know, or one it could not read: <see cref="StreamMessage.Raw"/> has it whole. <see cref="Problem"/> is null for a type that
/// is not known, and says what was wrong when a known type was malformed (a frame without a valid account, a field of another shape, text that is not JSON), so that an
/// order or position is never delivered with empty ids.
/// </summary>
public sealed record UnknownMessage(StreamEndpoint Endpoint, JsonElement Raw, string? Problem = null) : StreamMessage(Endpoint, Raw);

internal static class StreamParser
{
    internal static StreamMessage Parse(StreamEndpoint endpoint, JsonElement raw)
    {
        try
        {
            return Build(endpoint, raw) ?? new UnknownMessage(endpoint, raw);
        }
        catch (Exception exception) when (exception is JsonException or Newtonsoft.Json.JsonException or InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException or InvalidCastException or OverflowException)
        {
            // A message that does not have the shape this version reads (a field changed) is passed on whole: a stream never stops for one.
            return new UnknownMessage(endpoint, raw, exception.Message);
        }
    }

    private static StreamMessage? Build(StreamEndpoint endpoint, JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object || !raw.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        switch (typeElement.GetString())
        {
            case "hello":
                return new HelloMessage(endpoint, raw, Str(raw, "session_id") ?? string.Empty, Time(raw, "expires_at") ?? DateTimeOffset.MaxValue, TimeSpan.FromMilliseconds(Long(raw, "heartbeat_interval_ms") ?? 25000), Accounts(raw, "accounts"), Array(raw, "sources").Select(source => Str(source, "source") ?? string.Empty).ToList());
            case "subscribed":
                return new SubscribedMessage(endpoint, raw, Str(raw, "id"), Str(raw, "subscription_id") ?? string.Empty, Channels(raw, "channels"), Array(raw, "accounts").Where(IsAccount).Select(Target).Concat(Array(raw, "sources").Select(Target)).ToList(), Rejected(raw));
            case "unsubscribed":
                return new UnsubscribedMessage(endpoint, raw, Str(raw, "id"), Str(raw, "subscription_id") ?? string.Empty);
            case "modified":
                return new ModifiedMessage(endpoint, raw, Str(raw, "id"), Str(raw, "subscription_id") ?? string.Empty, Rejected(raw));
            case "reauthorized":
                return new ReauthorizedMessage(endpoint, raw, Time(raw, "expires_at") ?? DateTimeOffset.MaxValue);
            case "pong":
                return new PongMessage(endpoint, raw, Str(raw, "id"));
            case "quote":
                return new QuoteMessage(endpoint, raw, Strings(raw, "subscriptions"), Source(raw.GetProperty("source")), Model<Quote>(raw.GetProperty("data")));
            case "order":
                return new OrderMessage(endpoint, raw, Strings(raw, "subscriptions"), Key(raw), Long(raw, "seq") ?? 0, new OrderEvent(Str(raw, "event") ?? string.Empty), Model<Order>(raw.GetProperty("data")));
            case "position":
                var data = raw.GetProperty("data");

                return new PositionMessage(endpoint, raw, Strings(raw, "subscriptions"), Key(raw), Long(raw, "seq") ?? 0, new PositionChange(Str(data, "symbol") ?? string.Empty, Str(data, "asset_class"), Str(data, "side") ?? string.Empty, Str(data, "quantity") ?? "0", data.TryGetProperty("closed", out var closed) && closed.ValueKind == JsonValueKind.True, Str(data, "average_entry_price")));
            case "snapshot":
                var stream = Str(raw, "stream") ?? string.Empty;
                var items = Array(raw, "data").ToList();

                return new SnapshotMessage(endpoint, raw, Str(raw, "subscription_id") ?? string.Empty, Key(raw), stream, Long(raw, "seq") ?? 0, Time(raw, "as_of"), new SnapshotReason(Str(raw, "reason") ?? string.Empty), (int)(Long(raw, "part") ?? 1), (int)(Long(raw, "parts") ?? 1), stream == "orders" ? items.Select(Model<Order>).ToList() : new List<Order>(), stream == "positions" ? items.Select(Model<Position>).ToList() : new List<Position>());
            case "account.status":
                return new AccountStatusMessage(endpoint, raw, Key(raw), new StreamChannel(Str(raw, "channel") ?? string.Empty), new StreamState(Str(raw, "state") ?? string.Empty), Why(Str(raw, "reason")));
            case "source.status":
                return new SourceStatusMessage(endpoint, raw, Str(raw, "source") ?? string.Empty, new StreamChannel(Str(raw, "channel") ?? string.Empty), new StreamState(Str(raw, "state") ?? string.Empty), Why(Str(raw, "reason")));
            case "access.changed":
                return new AccessChangedMessage(endpoint, raw, Accounts(raw, "added"), Array(raw, "removed").Select(removed => Str(removed, "connection_account_id") ?? string.Empty).ToList(), Long(raw, "grant_version") ?? 0);
            case "error":
                return new StreamErrorMessage(endpoint, raw, Str(raw, "id"), Str(raw, "code") ?? string.Empty, Str(raw, "message") ?? string.Empty);
            case "goodbye":
                return new GoodbyeMessage(endpoint, raw, new GoodbyeReason(Str(raw, "reason") ?? string.Empty), Long(raw, "reconnect_after_ms") is { } after ? TimeSpan.FromMilliseconds(Math.Min(after, int.MaxValue)) : null);
            default:
                return null;
        }
    }

    private static StreamFailureReason? Why(string? reason)
    {
        if (reason == null)
        {
            return null;
        }

        return new StreamFailureReason(reason);
    }

    private static T Model<T>(JsonElement element)
    {
        return Newtonsoft.Json.JsonConvert.DeserializeObject<T>(element.GetRawText(), Transport.Settings) ?? throw new JsonException("The message has no " + typeof(T).Name + ".");
    }

    private static string? Str(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Long(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private static DateTimeOffset? Time(JsonElement element, string name) => Str(element, name) is { } text && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var moment) ? moment : null;

    private static IEnumerable<JsonElement> Array(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : new List<JsonElement>();

    private static IReadOnlyList<string> Strings(JsonElement element, string name) => Array(element, name).Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString() ?? string.Empty).ToList();

    private static IReadOnlyList<StreamChannel> Channels(JsonElement element, string name) => Strings(element, name).Select(channel => new StreamChannel(channel)).ToList();

    /// <summary>The account a message names. A message of an account without its id, mode or broker is malformed: it is not delivered with empty values (the parser turns the exception into an <see cref="UnknownMessage"/> that says why).</summary>
    private static StreamAccountKey Key(JsonElement element)
    {
        var id = Str(element, "connection_account_id");
        var mode = Str(element, "mode");
        var broker = Str(element, "broker_slug");

        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(mode) || string.IsNullOrEmpty(broker))
        {
            throw new FormatException("The message has no valid account: connection_account_id, mode and broker_slug are required.");
        }

        return new StreamAccountKey(id, new TradingMode(mode), broker, Str(element, "platform_broker_slug") ?? broker);
    }

    /// <summary>The accounts of a list (<c>hello.accounts</c>, <c>access.changed.added</c>); an entry that is not a valid account is left out, so one bad entry does not hide the rest (and the hello that makes the stream subscribe).</summary>
    private static IReadOnlyList<StreamAccountInfo> Accounts(JsonElement element, string name) => Array(element, name).Where(IsAccount).Select(account => new StreamAccountInfo(Key(account), Channels(account, "channels"))).ToList();

    private static bool IsAccount(JsonElement element) => !string.IsNullOrEmpty(Str(element, "connection_account_id")) && !string.IsNullOrEmpty(Str(element, "mode")) && !string.IsNullOrEmpty(Str(element, "broker_slug"));

    private static StreamQuoteSource Source(JsonElement source) => Str(source, "connection_account_id") != null ? new StreamQuoteSource(Key(source), null) : new StreamQuoteSource(null, Str(source, "source"));

    private static SubscribedTarget Target(JsonElement target) => new SubscribedTarget(Str(target, "connection_account_id") != null ? Key(target) : null, Str(target, "source"), Str(target, "state") == "active", Why(Str(target, "reason")));

    private static IReadOnlyList<RejectedSymbol> Rejected(JsonElement element) => Array(element, "rejected_symbols").Select(rejected => new RejectedSymbol(Str(rejected, "symbol") ?? string.Empty, Str(rejected, "code") ?? string.Empty)).ToList();
}
