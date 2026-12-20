#nullable enable

using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TradersPost.Client;
using TradersPost.Model;

namespace TradersPost;

/// <summary>
/// What every call of the client throws when it does not succeed: the API refused the call (a subclass tells the kind: 401, 403 and 402,
/// 404, 409, 422, 429, 5xx) or there was no answer (<see cref="TradersPostConnectionException"/>). Catch this type to handle all of them,
/// or a subclass to handle one. The message is the <c>detail</c> of the problem the API answered, never the body or the headers.
/// </summary>
public class TradersPostException : Exception
{
    /// <summary>An exception for a failed call; the members are what the API answered, when it answered.</summary>
    public TradersPostException(
        string message,
        int status = 0,
        string? code = null,
        Problem? problem = null,
        string? requestId = null,
        TimeSpan? retryAfter = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        this.Status = status;
        this.Code = code;
        this.Problem = problem;
        this.RequestId = requestId;
        this.RetryAfter = retryAfter;
        this.Headers = headers ?? new Dictionary<string, IReadOnlyList<string>>();
    }

    /// <summary>The HTTP status of the answer, 0 when there was none.</summary>
    public int Status { get; }

    /// <summary>The stable name of the problem (<c>not_found</c>, <c>validation_failed</c>, <c>rate_limited</c>...): branch on it, not on the message.</summary>
    public string? Code { get; }

    /// <summary>The <c>application/problem+json</c> body the API answered, when it answered one.</summary>
    public Problem? Problem { get; }

    /// <summary>The id of the request (the <c>request_id</c> of the problem, else the <c>X-Request-Id</c> header): give it to TradersPost support.</summary>
    public string? RequestId { get; }

    /// <summary>How long the API asked to wait before the call is tried again (<c>Retry-After</c>), when it said.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>The headers of the answer, by name (case-insensitive).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Headers { get; }

    /// <summary>
    /// The <c>Idempotency-Key</c> the failed write was sent with: the one you passed, or the random one the client made. When a write fails with no answer
    /// (a timeout, a broken connection, a bare 502 or 504) it may have been executed: read the state, or send it again with
    /// <b>this</b> key (<c>idempotencyKey: error.IdempotencyKey</c>) and the API answers the first call instead of doing it twice. A call retried with a new key
    /// is a new call: an order placed twice. Null for a read.
    /// </summary>
    public string? IdempotencyKey { get; internal set; }

    /// <summary>Whether the same call may succeed when it is sent again (429, 502, 503, 504 and a call that got no answer). The client has already retried <c>MaxRetries</c> times.</summary>
    public virtual bool Retryable => this.Status is 429 or 502 or 503 or 504;

    internal static TradersPostException FromResponse(int status, string? body, IDictionary<string, IList<string>>? rawHeaders)
    {
        var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        if (rawHeaders != null)
        {
            foreach (var header in rawHeaders)
            {
                headers[header.Key] = new List<string>(header.Value);
            }
        }

        var problem = ParseProblem(body, out var fieldErrors);
        var message = FirstText(problem?.Detail) ?? FirstText(problem?.Title) ?? "The API answered HTTP " + status + ".";
        var requestId = FirstText(problem?.RequestId) ?? Header(headers, "X-Request-Id");
        var retryAfter = ParseRetryAfter(Header(headers, "Retry-After"));
        var code = FirstText(problem?.Code);

        return status switch
        {
            400 => new TradersPostBadRequestException(message, status, code, problem, requestId, retryAfter, headers),
            401 => new TradersPostAuthenticationException(message, status, code, problem, requestId, retryAfter, headers),
            402 or 403 => new TradersPostPermissionException(message, status, code, problem, requestId, retryAfter, headers),
            404 => new TradersPostNotFoundException(message, status, code, problem, requestId, retryAfter, headers),
            409 => new TradersPostConflictException(message, status, code, problem, requestId, retryAfter, headers),
            422 => new TradersPostValidationException(message, status, code, problem, requestId, retryAfter, headers, fieldErrors),
            429 => new TradersPostRateLimitException(message, status, code, problem, requestId, retryAfter, headers),
            >= 500 => new TradersPostServerException(message, status, code, problem, requestId, retryAfter, headers),
            _ => new TradersPostException(message, status, code, problem, requestId, retryAfter, headers),
        };
    }

    internal static TradersPostException UnexpectedOutcome(string expected)
    {
        return new TradersPostException("The API answered neither the " + expected + " nor anything this client reads for the call.", 200, "unexpected_response");
    }

    private static string? Header(Dictionary<string, IReadOnlyList<string>> headers, string name)
    {
        return headers.TryGetValue(name, out var values) && values.Count > 0 ? FirstText(values[0]) : null;
    }

    private static string? FirstText(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>The seconds or the HTTP date of a <c>Retry-After</c> header as a wait, else null.</summary>
    internal static TimeSpan? ParseRetryAfter(string? value)
    {
        if (value == null)
        {
            return null;
        }

        if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var moment))
        {
            var wait = moment - DateTimeOffset.UtcNow;

            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        return null;
    }

    /// <summary>The problem of the body (null when the body is not one: an HTML page of a proxy) and its <c>errors</c> that name a field.</summary>
    private static Problem? ParseProblem(string? body, out IReadOnlyList<FieldError> fieldErrors)
    {
        fieldErrors = Array.Empty<FieldError>();

        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        JObject json;

        try
        {
            json = JObject.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        var errors = new List<FieldError>();

        if (json["errors"] is JArray list)
        {
            foreach (var item in list)
            {
                if (item is JObject entry && entry["field"] != null && entry["message"] != null)
                {
                    errors.Add(new FieldError((string?)entry["field"] ?? string.Empty, (string?)entry["message"] ?? string.Empty));
                }
            }
        }

        fieldErrors = errors;

        // The errors of a problem are one of two shapes, which the generated model reads as a union that may not match: the rest of the problem is kept when it does not.
        json.Remove("errors");

        try
        {
            return json.ToObject<Problem>();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>400: the request is malformed: a cursor that is not one (<c>invalid_cursor</c>), a body that is not JSON, a parameter that cannot be read.</summary>
public class TradersPostBadRequestException : TradersPostException
{
    /// <summary>A request the API could not read.</summary>
    public TradersPostBadRequestException(string message, int status = 400, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>401: the token is missing, wrong, expired or revoked.</summary>
public class TradersPostAuthenticationException : TradersPostException
{
    /// <summary>An authentication failure.</summary>
    public TradersPostAuthenticationException(string message, int status = 401, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>403: the token lacks a scope, or 402: the plan of the account does not include the API.</summary>
public class TradersPostPermissionException : TradersPostException
{
    /// <summary>A refusal for a missing scope or plan.</summary>
    public TradersPostPermissionException(string message, int status = 403, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>404: there is no such resource for this account.</summary>
public class TradersPostNotFoundException : TradersPostException
{
    /// <summary>A resource that does not exist.</summary>
    public TradersPostNotFoundException(string message, int status = 404, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>409: the call conflicts with the state of the resource, or its <c>Idempotency-Key</c> is in use.</summary>
public class TradersPostConflictException : TradersPostException
{
    /// <summary>A conflict.</summary>
    public TradersPostConflictException(string message, int status = 409, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>422: the request is well formed but a value is refused; <see cref="Errors"/> names the fields.</summary>
public class TradersPostValidationException : TradersPostException
{
    /// <summary>A validation failure.</summary>
    public TradersPostValidationException(string message, int status = 422, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, IReadOnlyList<FieldError>? errors = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
        this.Errors = errors ?? Array.Empty<FieldError>();
    }

    /// <summary>The fields that were refused, each with the reason.</summary>
    public IReadOnlyList<FieldError> Errors { get; }
}

/// <summary>429: too many requests; <see cref="TradersPostException.RetryAfter"/> is how long to wait.</summary>
public class TradersPostRateLimitException : TradersPostException
{
    /// <summary>A rate limit.</summary>
    public TradersPostRateLimitException(string message, int status = 429, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>5xx: the API failed. A 502, 503 or 504 is <see cref="TradersPostException.Retryable"/>.</summary>
public class TradersPostServerException : TradersPostException
{
    /// <summary>A failure of the API.</summary>
    public TradersPostServerException(string message, int status = 500, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>There was no answer: the connection failed, was reset or timed out. A write may or may not have reached the API; sending it again with the same <c>Idempotency-Key</c> is safe.</summary>
public class TradersPostConnectionException : TradersPostException
{
    /// <summary>A call that got no answer.</summary>
    public TradersPostConnectionException(string message, Exception? innerException = null)
        : base(message, 0, null, null, null, null, null, innerException)
    {
    }

    /// <inheritdoc/>
    public override bool Retryable => true;
}

/// <summary>There was no answer within the <c>Timeout</c> of the client.</summary>
public class TradersPostTimeoutException : TradersPostConnectionException
{
    /// <summary>A call that took longer than the timeout.</summary>
    public TradersPostTimeoutException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
