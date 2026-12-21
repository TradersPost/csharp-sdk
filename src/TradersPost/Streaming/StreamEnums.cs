#nullable enable

using System;

namespace TradersPost.Streaming;

/// <summary>The health of one upstream connection (<c>account.status</c>, <c>source.status</c>). Open: a value this version does not know is kept as the API sent it (<see cref="Value"/>, <see cref="IsKnown"/> is false).</summary>
public readonly struct StreamState : IEquatable<StreamState>
{
    /// <summary>The value <c>connecting</c>.</summary>
    public static readonly StreamState Connecting = new StreamState("connecting");

    /// <summary>The value <c>open</c>.</summary>
    public static readonly StreamState Open = new StreamState("open");

    /// <summary>The value <c>reconnecting</c>.</summary>
    public static readonly StreamState Reconnecting = new StreamState("reconnecting");

    /// <summary>The value <c>closed</c>.</summary>
    public static readonly StreamState Closed = new StreamState("closed");

    private static readonly string[] KnownValues = { "connecting", "open", "reconnecting", "closed" };

    private readonly string? text;

    /// <summary>A value as the API writes it.</summary>
    /// <param name="value">The value as the API writes it.</param>
    public StreamState(string value)
    {
        this.text = value ?? throw new TradersPostInvalidArgumentException("The value is required.", nameof(value));
    }

    /// <summary>The value as the API writes it.</summary>
    public string Value => this.text ?? string.Empty;

    /// <summary>Whether this version of the SDK knows the value.</summary>
    public bool IsKnown => Array.IndexOf(KnownValues, this.Value) >= 0;

    /// <summary>A value from its text.</summary>
    public static implicit operator StreamState(string value) => new StreamState(value);

    /// <summary>Whether two values are the same text.</summary>
    public static bool operator ==(StreamState left, StreamState right) => left.Equals(right);

    /// <summary>Whether two values are different texts.</summary>
    public static bool operator !=(StreamState left, StreamState right) => !left.Equals(right);

    /// <inheritdoc/>
    public bool Equals(StreamState other) => string.Equals(this.Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is StreamState other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => this.Value.GetHashCode();

    /// <summary>The value as the API writes it.</summary>
    public override string ToString() => this.Value;
}

/// <summary>What happened to an order (<c>order</c> messages). Open: a value this version does not know is kept as the API sent it (<see cref="Value"/>, <see cref="IsKnown"/> is false).</summary>
public readonly struct OrderEvent : IEquatable<OrderEvent>
{
    /// <summary>The value <c>created</c>.</summary>
    public static readonly OrderEvent Created = new OrderEvent("created");

    /// <summary>The value <c>updated</c>.</summary>
    public static readonly OrderEvent Updated = new OrderEvent("updated");

    /// <summary>The value <c>partially_filled</c>.</summary>
    public static readonly OrderEvent PartiallyFilled = new OrderEvent("partially_filled");

    /// <summary>The value <c>filled</c>.</summary>
    public static readonly OrderEvent Filled = new OrderEvent("filled");

    /// <summary>The value <c>canceled</c>.</summary>
    public static readonly OrderEvent Canceled = new OrderEvent("canceled");

    /// <summary>The value <c>rejected</c>.</summary>
    public static readonly OrderEvent Rejected = new OrderEvent("rejected");

    /// <summary>The value <c>expired</c>.</summary>
    public static readonly OrderEvent Expired = new OrderEvent("expired");

    /// <summary>The value <c>replaced</c>.</summary>
    public static readonly OrderEvent Replaced = new OrderEvent("replaced");

    private static readonly string[] KnownValues = { "created", "updated", "partially_filled", "filled", "canceled", "rejected", "expired", "replaced" };

    private readonly string? text;

    /// <summary>A value as the API writes it.</summary>
    /// <param name="value">The value as the API writes it.</param>
    public OrderEvent(string value)
    {
        this.text = value ?? throw new TradersPostInvalidArgumentException("The value is required.", nameof(value));
    }

    /// <summary>The value as the API writes it.</summary>
    public string Value => this.text ?? string.Empty;

    /// <summary>Whether this version of the SDK knows the value.</summary>
    public bool IsKnown => Array.IndexOf(KnownValues, this.Value) >= 0;

    /// <summary>A value from its text.</summary>
    public static implicit operator OrderEvent(string value) => new OrderEvent(value);

    /// <summary>Whether two values are the same text.</summary>
    public static bool operator ==(OrderEvent left, OrderEvent right) => left.Equals(right);

    /// <summary>Whether two values are different texts.</summary>
    public static bool operator !=(OrderEvent left, OrderEvent right) => !left.Equals(right);

    /// <inheritdoc/>
    public bool Equals(OrderEvent other) => string.Equals(this.Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is OrderEvent other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => this.Value.GetHashCode();

    /// <summary>The value as the API writes it.</summary>
    public override string ToString() => this.Value;
}

/// <summary>Why an upstream or a subscribed account is not working. Open: a value this version does not know is kept as the API sent it (<see cref="Value"/>, <see cref="IsKnown"/> is false).</summary>
public readonly struct StreamFailureReason : IEquatable<StreamFailureReason>
{
    /// <summary>The value <c>auth_failed</c>.</summary>
    public static readonly StreamFailureReason AuthFailed = new StreamFailureReason("auth_failed");

    /// <summary>The value <c>connection_limit</c>.</summary>
    public static readonly StreamFailureReason ConnectionLimit = new StreamFailureReason("connection_limit");

    /// <summary>The value <c>insufficient_subscription</c>.</summary>
    public static readonly StreamFailureReason InsufficientSubscription = new StreamFailureReason("insufficient_subscription");

    /// <summary>The value <c>symbol_limit</c>.</summary>
    public static readonly StreamFailureReason SymbolLimit = new StreamFailureReason("symbol_limit");

    /// <summary>The value <c>misconfigured</c>.</summary>
    public static readonly StreamFailureReason Misconfigured = new StreamFailureReason("misconfigured");

    /// <summary>The value <c>invalid_message</c>.</summary>
    public static readonly StreamFailureReason InvalidMessage = new StreamFailureReason("invalid_message");

    /// <summary>The value <c>upstream</c>.</summary>
    public static readonly StreamFailureReason Upstream = new StreamFailureReason("upstream");

    /// <summary>The value <c>session_unavailable</c>.</summary>
    public static readonly StreamFailureReason SessionUnavailable = new StreamFailureReason("session_unavailable");

    /// <summary>The value <c>access_revoked</c>.</summary>
    public static readonly StreamFailureReason AccessRevoked = new StreamFailureReason("access_revoked");

    private static readonly string[] KnownValues = { "auth_failed", "connection_limit", "insufficient_subscription", "symbol_limit", "misconfigured", "invalid_message", "upstream", "session_unavailable", "access_revoked" };

    private readonly string? text;

    /// <summary>A value as the API writes it.</summary>
    /// <param name="value">The value as the API writes it.</param>
    public StreamFailureReason(string value)
    {
        this.text = value ?? throw new TradersPostInvalidArgumentException("The value is required.", nameof(value));
    }

    /// <summary>The value as the API writes it.</summary>
    public string Value => this.text ?? string.Empty;

    /// <summary>Whether this version of the SDK knows the value.</summary>
    public bool IsKnown => Array.IndexOf(KnownValues, this.Value) >= 0;

    /// <summary>A value from its text.</summary>
    public static implicit operator StreamFailureReason(string value) => new StreamFailureReason(value);

    /// <summary>Whether two values are the same text.</summary>
    public static bool operator ==(StreamFailureReason left, StreamFailureReason right) => left.Equals(right);

    /// <summary>Whether two values are different texts.</summary>
    public static bool operator !=(StreamFailureReason left, StreamFailureReason right) => !left.Equals(right);

    /// <inheritdoc/>
    public bool Equals(StreamFailureReason other) => string.Equals(this.Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is StreamFailureReason other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => this.Value.GetHashCode();

    /// <summary>The value as the API writes it.</summary>
    public override string ToString() => this.Value;
}

/// <summary>Why a snapshot was sent. Open: a value this version does not know is kept as the API sent it (<see cref="Value"/>, <see cref="IsKnown"/> is false).</summary>
public readonly struct SnapshotReason : IEquatable<SnapshotReason>
{
    /// <summary>The value <c>subscribe</c>.</summary>
    public static readonly SnapshotReason Subscribe = new SnapshotReason("subscribe");

    /// <summary>The value <c>upstream_reconnected</c>.</summary>
    public static readonly SnapshotReason UpstreamReconnected = new SnapshotReason("upstream_reconnected");

    /// <summary>The value <c>client_requested</c>.</summary>
    public static readonly SnapshotReason ClientRequested = new SnapshotReason("client_requested");

    /// <summary>The value <c>access_changed</c>.</summary>
    public static readonly SnapshotReason AccessChanged = new SnapshotReason("access_changed");

    private static readonly string[] KnownValues = { "subscribe", "upstream_reconnected", "client_requested", "access_changed" };

    private readonly string? text;

    /// <summary>A value as the API writes it.</summary>
    /// <param name="value">The value as the API writes it.</param>
    public SnapshotReason(string value)
    {
        this.text = value ?? throw new TradersPostInvalidArgumentException("The value is required.", nameof(value));
    }

    /// <summary>The value as the API writes it.</summary>
    public string Value => this.text ?? string.Empty;

    /// <summary>Whether this version of the SDK knows the value.</summary>
    public bool IsKnown => Array.IndexOf(KnownValues, this.Value) >= 0;

    /// <summary>A value from its text.</summary>
    public static implicit operator SnapshotReason(string value) => new SnapshotReason(value);

    /// <summary>Whether two values are the same text.</summary>
    public static bool operator ==(SnapshotReason left, SnapshotReason right) => left.Equals(right);

    /// <summary>Whether two values are different texts.</summary>
    public static bool operator !=(SnapshotReason left, SnapshotReason right) => !left.Equals(right);

    /// <inheritdoc/>
    public bool Equals(SnapshotReason other) => string.Equals(this.Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is SnapshotReason other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => this.Value.GetHashCode();

    /// <summary>The value as the API writes it.</summary>
    public override string ToString() => this.Value;
}

/// <summary>Why the server is closing the stream. Open: a value this version does not know is kept as the API sent it (<see cref="Value"/>, <see cref="IsKnown"/> is false).</summary>
public readonly struct GoodbyeReason : IEquatable<GoodbyeReason>
{
    /// <summary>The value <c>going_away</c>.</summary>
    public static readonly GoodbyeReason GoingAway = new GoodbyeReason("going_away");

    /// <summary>The value <c>replaced</c>.</summary>
    public static readonly GoodbyeReason Replaced = new GoodbyeReason("replaced");

    /// <summary>The value <c>session_expired</c>.</summary>
    public static readonly GoodbyeReason SessionExpired = new GoodbyeReason("session_expired");

    /// <summary>The value <c>access_removed</c>.</summary>
    public static readonly GoodbyeReason AccessRemoved = new GoodbyeReason("access_removed");

    /// <summary>The value <c>idle</c>.</summary>
    public static readonly GoodbyeReason Idle = new GoodbyeReason("idle");

    private static readonly string[] KnownValues = { "going_away", "replaced", "session_expired", "access_removed", "idle" };

    private readonly string? text;

    /// <summary>A value as the API writes it.</summary>
    /// <param name="value">The value as the API writes it.</param>
    public GoodbyeReason(string value)
    {
        this.text = value ?? throw new TradersPostInvalidArgumentException("The value is required.", nameof(value));
    }

    /// <summary>The value as the API writes it.</summary>
    public string Value => this.text ?? string.Empty;

    /// <summary>Whether this version of the SDK knows the value.</summary>
    public bool IsKnown => Array.IndexOf(KnownValues, this.Value) >= 0;

    /// <summary>A value from its text.</summary>
    public static implicit operator GoodbyeReason(string value) => new GoodbyeReason(value);

    /// <summary>Whether two values are the same text.</summary>
    public static bool operator ==(GoodbyeReason left, GoodbyeReason right) => left.Equals(right);

    /// <summary>Whether two values are different texts.</summary>
    public static bool operator !=(GoodbyeReason left, GoodbyeReason right) => !left.Equals(right);

    /// <inheritdoc/>
    public bool Equals(GoodbyeReason other) => string.Equals(this.Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is GoodbyeReason other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => this.Value.GetHashCode();

    /// <summary>The value as the API writes it.</summary>
    public override string ToString() => this.Value;
}
