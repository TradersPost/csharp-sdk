#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using TradersPost.Client;

namespace TradersPost;

/// <summary>
/// What a call answered and how: the model, the HTTP status and the headers (<c>X-Request-Id</c>, <c>Idempotent-Replayed</c>,
/// <c>RateLimit-*</c>). The <c>...WithResponseAsync</c> methods return it; the plain methods return the model only.
/// </summary>
/// <typeparam name="T">The model the call answers.</typeparam>
public class TradersPostResponse<T>
{
    /// <summary>A response, for a test double of a <c>...WithResponseAsync</c> method.</summary>
    /// <param name="data">The model.</param>
    /// <param name="status">The HTTP status, 200 by default.</param>
    /// <param name="headers">The headers of the answer, by name.</param>
    public TradersPostResponse(T data, int status = 200, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null)
    {
        this.Data = data;
        this.Status = status;

        var copy = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        if (headers != null)
        {
            foreach (var header in headers)
            {
                copy[header.Key] = header.Value;
            }
        }

        this.Headers = copy;
    }

    internal TradersPostResponse(T data, IApiResponse response)
        : this(data, (int)response.StatusCode, Copy(response.Headers))
    {
    }

    /// <summary>What the call answers, as the plain method returns it.</summary>
    public T Data { get; }

    /// <summary>The HTTP status of the answer: 200, or 201 for something that was created.</summary>
    public int Status { get; }

    /// <summary>The headers of the answer, by name (case-insensitive).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Headers { get; }

    /// <summary>The id of the request (the <c>X-Request-Id</c> header): give it to TradersPost support.</summary>
    public string? RequestId => this.Header("X-Request-Id");

    /// <summary>True when the API did not do the write again but answered what the same <c>Idempotency-Key</c> did before (the <c>Idempotent-Replayed</c> header).</summary>
    public bool IdempotentReplayed => string.Equals(this.Header("Idempotent-Replayed"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>How many calls the token may still make in the window (the <c>RateLimit-Remaining</c> header), when the API said.</summary>
    public int? RateLimitRemaining => int.TryParse(this.Header("RateLimit-Remaining"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>How many calls the token may make in the window (the <c>RateLimit-Limit</c> header), when the API said.</summary>
    public int? RateLimit => int.TryParse(this.Header("RateLimit-Limit"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>The first value of a header of the answer, else null.</summary>
    /// <param name="name">The name of the header, in any case.</param>
    public string? Header(string name)
    {
        return this.Headers.TryGetValue(name, out var values) && values.Count > 0 ? values[0] : null;
    }

    private static Dictionary<string, IReadOnlyList<string>> Copy(Multimap<string, string>? headers)
    {
        var copy = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        if (headers != null)
        {
            foreach (var header in headers)
            {
                copy[header.Key] = new List<string>(header.Value);
            }
        }

        return copy;
    }
}
