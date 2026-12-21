#nullable enable

using System;
using System.Collections.Generic;

namespace TradersPost;

/// <summary>
/// What one call can override: the last argument of every operation (<c>client.Orders.GetAsync(id, options: new TradersPostRequestOptions { Timeout = ... })</c>).
/// Cancellation is the <see cref="System.Threading.CancellationToken"/> of the call, as everywhere in .NET. There is no retry option: the SDK never retries.
/// </summary>
public sealed class TradersPostRequestOptions
{
    /// <summary>This call's deadline, covering the headers and the body of the answer; the <see cref="TradersPostClientOptions.Timeout"/> of the client when it is not set.</summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>
    /// For a write: the <c>Idempotency-Key</c> to send instead of the random one (the same as the <c>idempotencyKey</c> argument, which wins when both are given and
    /// must then be the same). A read or a preview refuses it with a <see cref="TradersPostInvalidArgumentException"/>.
    /// </summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>
    /// Extra request headers (a trace id, for example). <c>Authorization</c>, <c>Content-Type</c>, <c>Accept</c>, <c>User-Agent</c> and <c>Idempotency-Key</c> (any case) are set by the SDK
    /// and refused with a <see cref="TradersPostInvalidArgumentException"/> (use <see cref="IdempotencyKey"/>).
    /// </summary>
    public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Called with the status, headers and request id of the final response of the call, success or failure (not when there was no answer).</summary>
    public Action<TradersPostResponseInfo>? OnResponse { get; set; }
}

/// <summary>The final response of a call, as <see cref="TradersPostRequestOptions.OnResponse"/> receives it.</summary>
public sealed class TradersPostResponseInfo
{
    internal TradersPostResponseInfo(int status, IReadOnlyDictionary<string, IReadOnlyList<string>> headers)
    {
        this.Status = status;
        this.Headers = headers;
    }

    /// <summary>The HTTP status.</summary>
    public int Status { get; }

    /// <summary>The headers of the answer, by name (case-insensitive).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Headers { get; }

    /// <summary>The id of the request (the <c>X-Request-Id</c> header): give it to TradersPost support.</summary>
    public string? RequestId => this.Headers.TryGetValue("X-Request-Id", out var values) && values.Count > 0 ? values[0] : null;
}
