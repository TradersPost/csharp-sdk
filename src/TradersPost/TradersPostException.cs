#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TradersPost.Client;
using TradersPost.Model;

namespace TradersPost;

/// <summary>
/// What every call of the client throws when it does not succeed, and the root of every error the SDK raises for a call. There are two branches:
/// <see cref="TradersPostApiException"/> (the API answered: a subclass tells the kind, 400, 401, 402, 403, 404, 409, 422, 429, 5xx) and the calls that got
/// no answer (<see cref="TradersPostConnectionException"/>, <see cref="TradersPostTimeoutException"/>, with the cause in <see cref="Exception.InnerException"/>).
/// Outside these are the mistakes of the caller, which are refused before anything is sent: <see cref="TradersPostConfigurationException"/> (a client or a stream that cannot be
/// made as configured) and <see cref="TradersPostInvalidArgumentException"/> (an argument or per-call option the SDK refuses). Catch this type to handle all of them, or a subclass to handle one.
/// <b>The SDK itself never retries a call: you decide</b>, with <see cref="Retryable"/> and <see cref="OutcomeUnknown"/> as advice.
/// </summary>
public class TradersPostException : Exception
{
    /// <summary>An error of a call.</summary>
    public TradersPostException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// <b>Advice only: the SDK never retries a call, you decide.</b> Whether sending the same call again is safe, by the rule below: a read that was refused with a
    /// 429, 502, 503 or 504 or got no answer (a timeout included); a write only where nothing was applied: a 429, a 503 with <c>Retry-After</c> that does not
    /// say <c>outcome_unknown</c> or <c>Idempotency-Key-Kept: true</c>, or a connection the SDK's own client never made (with an <c>HttpClient</c> of yours a failed write is of unknown outcome); never an order or a position
    /// change after a 503. It is <b>false</b> for every write whose outcome is unknown (a bare 502, 503 or 504, a timeout, a reset, a stalled body) and
    /// for every answer that repeating cannot change (a 4xx other than 429). Wait <see cref="TradersPostApiException.RetryAfter"/> when it is set.
    /// <para>
    /// Repeating a write by calling the method again is a new call with a new <c>Idempotency-Key</c>, unless you pass your own: only the same key makes a repeat
    /// safe after an unknown outcome (see <see cref="IdempotencyKey"/>), or read the state first.
    /// </para>
    /// </summary>
    public bool Retryable { get; internal set; }

    /// <summary>
    /// True only for a write (POST, PUT, PATCH, DELETE) that may have been applied and for which there is no definitive answer: a timeout or a lost connection after the
    /// request was sent, a stalled body, a 408, a bare 502, 503 or 504 (a 503 without <c>Retry-After</c>, or with <c>outcome_unknown</c> or <c>Idempotency-Key-Kept: true</c>), any 5xx of
    /// an order or position write, and on any status when the answer to a write says <c>outcome_unknown: true</c>. A success answer that cannot be read, and a 5xx whose compressed body cannot be read, are unknown too. Never true for another 4xx, except the 409 below. Never true for a read, a preview (dry run) or a failure before the request was sent. A write answered 409 <c>idempotency_in_progress</c> (its key is in progress or kept), or 409 with no code that can be read, is unknown too: that answer does not say whether the first call was applied. <b>When it is true the call may have been
    /// applied: read the state, or repeat it with the same idempotency key; never repeat it with a new key.</b> <see cref="Retryable"/> and <see cref="OutcomeUnknown"/> are never both true.
    /// </summary>
    public bool OutcomeUnknown { get; internal set; }

    /// <summary>
    /// The <c>Idempotency-Key</c> the failed write was sent with: the one you passed, or the random one the client made. When a write fails with no answer
    /// (a timeout, a broken connection, a bare 502 or 504) it may have been executed: read the state, or send it again with
    /// <b>this</b> key (<c>idempotencyKey: error.IdempotencyKey</c>) and the API answers the first call instead of doing it twice. A call repeated with a new key
    /// is a new call: an order placed twice. Null for a read.
    /// </summary>
    public string? IdempotencyKey { get; internal set; }
}

/// <summary>
/// A write was cancelled through its <c>CancellationToken</c> after it may have been sent. It is an <see cref="OperationCanceledException"/>, as every cancellation
/// is, and not a <see cref="TradersPostException"/>: it also says which <c>Idempotency-Key</c> the call was sent with, because the write may have been applied.
/// Read the state, or repeat the call with <see cref="IdempotencyKey"/>; never repeat it with a new key. A read, a preview and a call cancelled before it was sent
/// throw a plain <see cref="OperationCanceledException"/>.
/// </summary>
public class TradersPostCanceledException : OperationCanceledException
{
    /// <summary>A write that was cancelled with no answer.</summary>
    public TradersPostCanceledException(string idempotencyKey, Exception? innerException = null, System.Threading.CancellationToken cancellationToken = default)
        : base("The call was cancelled before the API answered: it may have been applied.", innerException, cancellationToken)
    {
        this.IdempotencyKey = idempotencyKey;
    }

    /// <summary>The <c>Idempotency-Key</c> the write was sent with.</summary>
    public string IdempotencyKey { get; }

    /// <summary>Always true: there is no definitive answer, so the write may have been applied.</summary>
    public bool OutcomeUnknown => true;

    /// <summary>Always false: a cancelled call is not repeated on the SDK's advice.</summary>
    public bool Retryable => false;
}

/// <summary>
/// The API answered the call with a problem. <see cref="Status"/>, <see cref="Code"/>, <see cref="Problem"/>, the raw <see cref="Body"/>, <see cref="Headers"/>,
/// <see cref="RequestId"/> and <see cref="RetryAfter"/> are what it said; a subclass names the kind. Any status without a subclass (405, 410, 413...) is this type itself.
/// The message is the <c>detail</c> of the problem, never the body or the headers.
/// </summary>
public class TradersPostApiException : TradersPostException
{
    /// <summary>An exception for a call the API answered; the members are what it answered.</summary>
    public TradersPostApiException(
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

    /// <summary>The HTTP status of the answer.</summary>
    public int Status { get; }

    /// <summary>The stable name of the problem (<c>not_found</c>, <c>validation_failed</c>, <c>rate_limited</c>...): branch on it, not on the message.</summary>
    public string? Code { get; }

    /// <summary>The <c>application/problem+json</c> body the API answered, when it answered one.</summary>
    public Problem? Problem { get; }

    /// <summary>The id of the request (the <c>request_id</c> of the problem, else the <c>X-Request-Id</c> header): give it to TradersPost support.</summary>
    public string? RequestId { get; }

    /// <summary>How long the API asked to wait before the call is tried again: the <c>Retry-After</c> header as delta-seconds or an HTTP date, null when absent.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>
    /// The body of the answer as text, not parsed, for what <see cref="Problem"/> does not hold. A compressed body that was not unpacked is not readable text. Null for a successful (2xx) answer of an operation
    /// whose answer holds a secret (a webhook address, a stream ticket, an OAuth token), whatever went wrong with it.
    /// </summary>
    public string? Body { get; internal set; }

    /// <summary>The headers of the answer, by name (case-insensitive).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Headers { get; }

    internal static TradersPostApiException FromResponse(int status, string? body, IDictionary<string, IList<string>>? rawHeaders)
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

        var exception = Create(status, message, code, problem, requestId, retryAfter, headers, fieldErrors);
        exception.Body = body;

        return exception;
    }

    private static TradersPostApiException Create(int status, string message, string? code, Problem? problem, string? requestId, TimeSpan? retryAfter, Dictionary<string, IReadOnlyList<string>> headers, IReadOnlyList<FieldError> fieldErrors)
    {
        return status switch
        {
            400 => new TradersPostBadRequestException(message, status, code, problem, requestId, retryAfter, headers),
            401 => new TradersPostAuthenticationException(message, status, code, problem, requestId, retryAfter, headers),
            402 => new TradersPostPaymentRequiredException(message, status, code, problem, requestId, retryAfter, headers),
            403 => new TradersPostPermissionException(message, status, code, problem, requestId, retryAfter, headers),
            404 => new TradersPostNotFoundException(message, status, code, problem, requestId, retryAfter, headers),
            409 => new TradersPostConflictException(message, status, code, problem, requestId, retryAfter, headers),
            422 => new TradersPostValidationException(message, status, code, problem, requestId, retryAfter, headers, fieldErrors),
            429 => new TradersPostRateLimitException(message, status, code, problem, requestId, retryAfter, headers),
            >= 500 => new TradersPostServerException(message, status, code, problem, requestId, retryAfter, headers),
            _ => new TradersPostApiException(message, status, code, problem, requestId, retryAfter, headers),
        };
    }

    internal static TradersPostApiException UnexpectedOutcome(string expected, object? answer = null)
    {
        var exception = new TradersPostApiException("The API answered neither the " + expected + " nor anything this client reads for the call.", 200, "unexpected_response");

        // The answer of a write: the API may have done it, and only its key makes a repeat safe.
        if (answer != null && Transport.WriteKeys.TryGetValue(answer, out var key))
        {
            exception.IdempotencyKey = key;
            exception.OutcomeUnknown = true;
        }

        return exception;
    }

    internal static TradersPostApiException SecretNotReplayed(int status, IReadOnlyDictionary<string, IReadOnlyList<string>> headers, bool applied)
    {
        var requestId = headers.TryGetValue("X-Request-Id", out var ids) && ids.Count > 0 ? FirstText(ids[0]) : null;

        // Answered with a success, so the outcome is not unknown and a repeat changes nothing. The key is added where the call was sent from.
        return new TradersPostApiException(
            (applied
                ? "The webhook address was already rotated: the answer to a repeated idempotency key leaves out the new URL. "
                : "The answer to the rotation had no webhook URL. ")
            + "Read it with Strategies.GetWebhookAsync. Do not rotate again with a new key: that replaces the URL again.",
            status,
            "secret_not_replayed",
            requestId: requestId,
            headers: headers);
    }

    private static string? Header(Dictionary<string, IReadOnlyList<string>> headers, string name)
    {
        return headers.TryGetValue(name, out var values) && values.Count > 0 ? FirstText(values[0]) : null;
    }

    private static string? FirstText(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    // The longest wait taken from a header (ten years): a hostile number cannot overflow a TimeSpan.
    private const double MaxRetryAfterSeconds = 315360000;

    /// <summary>The seconds or the HTTP date of a <c>Retry-After</c> header as a wait (at most ten years), else null.</summary>
    internal static TimeSpan? ParseRetryAfter(string? value)
    {
        if (value == null)
        {
            return null;
        }

        if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
        {
            return TimeSpan.FromSeconds(Math.Min(seconds, MaxRetryAfterSeconds));
        }

        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var moment))
        {
            var wait = moment - DateTimeOffset.UtcNow;

            return wait > TimeSpan.Zero ? TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds, MaxRetryAfterSeconds)) : TimeSpan.Zero;
        }

        return null;
    }

    // An answer of another shape (a proxy's) must not raise an error of its own: a write would lose its key.
    private static string? Text(JToken? token) => token is JValue value ? (string?)value : null;

    /// <summary>The problem of the body (null when the body is not one: an HTML page of a proxy), with its <c>errors</c>, and those of them that name a field.</summary>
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

        // A code that is no text is none: the model would read a number as one, and a 409 without a code is of unknown outcome.
        if (json["code"] is not { Type: JTokenType.String })
        {
            json.Remove("code");
        }

        var errors = new List<FieldError>();
        var entries = new List<ProblemError>();

        if (json["errors"] is JArray list)
        {
            foreach (var item in list)
            {
                if (item is not JObject entry)
                {
                    continue;
                }

                if (entry["field"] != null && entry["message"] != null)
                {
                    var field = new FieldError(Text(entry["field"]) ?? string.Empty, Text(entry["message"]) ?? string.Empty);
                    errors.Add(field);
                    entries.Add(new ProblemError(field));
                }
                else if (entry["code"] != null)
                {
                    entries.Add(new ProblemError(new SignalError(Text(entry["code"]) ?? string.Empty, Text(entry["title"]), Text(entry["description"]))));
                }
            }
        }

        fieldErrors = errors;

        // The errors of a problem are one of two shapes (a field of the request, or a mistake of a signal payload). The generated model reads them as a union
        // that refuses any field it does not know, so they are read above and the rest of the problem by the model.
        var hasErrors = json.Remove("errors");

        try
        {
            var problem = json.ToObject<Problem>();

            if (problem != null && hasErrors)
            {
                problem.Errors = entries;
            }

            return problem;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or FormatException or OverflowException or InvalidCastException)
        {
            return null;
        }
    }
}

/// <summary>400: the request is malformed: a cursor that is not one (<c>invalid_cursor</c>), a body that is not JSON, a parameter that cannot be read.</summary>
public class TradersPostBadRequestException : TradersPostApiException
{
    /// <summary>A request the API could not read.</summary>
    public TradersPostBadRequestException(string message, int status = 400, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>401: the token is missing, wrong, expired or revoked.</summary>
public class TradersPostAuthenticationException : TradersPostApiException
{
    /// <summary>An authentication failure.</summary>
    public TradersPostAuthenticationException(string message, int status = 401, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>402: the plan of the account does not include the API or the feature (<c>api_plan_required</c>, a plan limit).</summary>
public class TradersPostPaymentRequiredException : TradersPostApiException
{
    /// <summary>A refusal for the plan.</summary>
    public TradersPostPaymentRequiredException(string message, int status = 402, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>403: the token lacks a scope (<see cref="RequiredScopes"/> names them) or the account may not do it.</summary>
public class TradersPostPermissionException : TradersPostApiException
{
    /// <summary>A refusal for a missing scope or plan.</summary>
    public TradersPostPermissionException(string message, int status = 403, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }

    /// <summary>The scopes the call needed (<c>required_scopes</c> of the problem, on a 403 for a missing scope); empty when the answer names none.</summary>
    public IReadOnlyList<string> RequiredScopes => this.Problem?.RequiredScopes?.Select(scope => scope.Value).ToList() ?? new List<string>();
}

/// <summary>404: there is no such resource for this account.</summary>
public class TradersPostNotFoundException : TradersPostApiException
{
    /// <summary>A resource that does not exist.</summary>
    public TradersPostNotFoundException(string message, int status = 404, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>409: the call conflicts with the state of the resource, or its <c>Idempotency-Key</c> is in use. A write answered with <c>idempotency_in_progress</c>, or with no code that can be read, is of unknown outcome (<see cref="TradersPostException.OutcomeUnknown"/>).</summary>
public class TradersPostConflictException : TradersPostApiException
{
    /// <summary>A conflict.</summary>
    public TradersPostConflictException(string message, int status = 409, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>422: the request is well formed but a value is refused; <see cref="Errors"/> names the fields.</summary>
public class TradersPostValidationException : TradersPostApiException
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

/// <summary>429: too many requests; <see cref="TradersPostApiException.RetryAfter"/> is how long to wait.</summary>
public class TradersPostRateLimitException : TradersPostApiException
{
    /// <summary>A rate limit.</summary>
    public TradersPostRateLimitException(string message, int status = 429, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>5xx: the API failed. <see cref="TradersPostException.Retryable"/> depends on the call: a read after a 502, 503 or 504, a write only after a 503 that says when to come back, and an order or position write never: any 5xx leaves its outcome unknown.</summary>
public class TradersPostServerException : TradersPostApiException
{
    /// <summary>A failure of the API.</summary>
    public TradersPostServerException(string message, int status = 500, string? code = null, Problem? problem = null, string? requestId = null, TimeSpan? retryAfter = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers = null, Exception? innerException = null)
        : base(message, status, code, problem, requestId, retryAfter, headers, innerException)
    {
    }
}

/// <summary>There was no answer: the connection failed, was reset or timed out. A write may or may not have reached the API (<see cref="TradersPostException.Retryable"/> is false for it, except a connection the SDK's own client never made); sending it again with the same <c>Idempotency-Key</c> (<see cref="TradersPostException.IdempotencyKey"/>) is safe, with a new one it is a new call. Two cases did get an answer: one that could not be unpacked or whose character set is unknown, and a <see cref="TradersPostRequestOptions.OnResponse"/> callback that throws on a write ends in one, with that as the <see cref="Exception.InnerException"/>.</summary>
public class TradersPostConnectionException : TradersPostException
{
    /// <summary>A call that got no answer.</summary>
    public TradersPostConnectionException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    /// <summary>The id of the request of the answer a throwing <see cref="TradersPostRequestOptions.OnResponse"/> callback was told of; null when there was no answer or it named none.</summary>
    public string? RequestId { get; internal set; }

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


/// <summary>
/// The client or the stream was configured in a way that cannot work: there is no token, the timeout is not positive, a certificate authority file is combined with an
/// <c>HttpClient</c> of your own, a gateway address is not one, a back-off is shorter than a second. Nothing was sent. It is not an answer of the API, so
/// <see cref="TradersPostException.Retryable"/> and <see cref="TradersPostException.OutcomeUnknown"/> are false: fix the configuration.
/// </summary>
public class TradersPostConfigurationException : TradersPostException
{
    /// <summary>A configuration that cannot work.</summary>
    public TradersPostConfigurationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>A token provider that failed or gave no token; a stream tries again after it, unlike a setting that is wrong for good.</summary>
internal sealed class TokenProviderException : TradersPostConfigurationException
{
    internal TokenProviderException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// An argument or a per-call option the SDK refuses before it sends anything: a missing required argument, an id that is not a UUID, an idempotency key on a read or on a
/// preview, a header the SDK owns, a timeout that is not positive. Nothing was sent. <see cref="TradersPostException.Retryable"/> and
/// <see cref="TradersPostException.OutcomeUnknown"/> are false: fix the call.
/// </summary>
public class TradersPostInvalidArgumentException : TradersPostException
{
    /// <summary>An argument the SDK refuses.</summary>
    public TradersPostInvalidArgumentException(string message, string? parameterName = null, Exception? innerException = null)
        : base(message, innerException)
    {
        this.ParameterName = parameterName;
    }

    /// <summary>The name of the argument or option that was refused, when one is to blame.</summary>
    public string? ParameterName { get; }
}
