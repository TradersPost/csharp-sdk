#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using TradersPost.Client;

namespace TradersPost;

/// <summary>
/// Sends what the generated API classes build: puts an <c>Idempotency-Key</c> on every write, sends each call <b>once</b> (the SDK never retries: the
/// caller decides, see <see cref="TradersPostException.Retryable"/> for the advice), and turns every answer that is not a success into a
/// <see cref="TradersPostException"/>.
/// </summary>
internal sealed class Transport : ISynchronousClient, IAsynchronousClient
{
    private const string IdempotencyKey = "Idempotency-Key";

    internal static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
    {
        // The settings of the generated client (the models hide their default constructors); a null does not overwrite what a model keeps for a field the API left out.
        ConstructorHandling = ConstructorHandling.AllowNonPublicDefaultConstructor,
        NullValueHandling = NullValueHandling.Ignore,
        ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy { OverrideSpecifiedNames = false } },
    };

    // Only the SDK's own client is known to send a request once: a caller's may repeat it, so how its last attempt failed says nothing of the earlier ones.
    private readonly bool ownsConnections;

    /// <summary>The key of the write each answer that is a choice of shapes came from: the method that reads the choice is past the transport.</summary>
    internal static readonly ConditionalWeakTable<object, string> WriteKeys = new ConditionalWeakTable<object, string>();

    private readonly IAsynchronousClient inner;

    private readonly bool requireKey;

    private readonly Func<CancellationToken, Task<string>>? tokenProvider;

    internal Transport(IAsynchronousClient inner, bool requireIdempotencyKey = false, Func<CancellationToken, Task<string>>? tokenProvider = null, bool ownsConnections = false)
    {
        this.ownsConnections = ownsConnections;
        this.tokenProvider = tokenProvider;
        this.inner = inner;
        this.requireKey = requireIdempotencyKey;
    }

    public Task<ApiResponse<T>> GetAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(false, options, effective => this.inner.GetAsync<string>(path, options, effective, cancellationToken), configuration, cancellationToken, false);

    public Task<ApiResponse<T>> PostAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(true, options, effective => this.inner.PostAsync<string>(path, options, effective, cancellationToken), configuration, cancellationToken, Brokered("POST", path));

    public Task<ApiResponse<T>> PutAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(true, options, effective => this.inner.PutAsync<string>(path, options, effective, cancellationToken), configuration, cancellationToken, Brokered("PUT", path));

    public Task<ApiResponse<T>> DeleteAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(true, options, effective => this.inner.DeleteAsync<string>(path, options, effective, cancellationToken), configuration, cancellationToken, Brokered("DELETE", path));

    public Task<ApiResponse<T>> HeadAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(false, options, effective => this.inner.HeadAsync<string>(path, options, effective, cancellationToken), configuration, cancellationToken, false);

    public Task<ApiResponse<T>> OptionsAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(false, options, effective => this.inner.OptionsAsync<string>(path, options, effective, cancellationToken), configuration, cancellationToken, false);

    public Task<ApiResponse<T>> PatchAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(true, options, effective => this.inner.PatchAsync<string>(path, options, effective, cancellationToken), configuration, cancellationToken, Brokered("PATCH", path));

    // The generated classes call these only from their synchronous methods, which the client does not expose: a request is asynchronous all the way.
    public ApiResponse<T> Get<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    public ApiResponse<T> Post<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    public ApiResponse<T> Put<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    public ApiResponse<T> Delete<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    public ApiResponse<T> Head<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    public ApiResponse<T> Options<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    public ApiResponse<T> Patch<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    private static NotSupportedException Synchronous() => new NotSupportedException("The TradersPost client is asynchronous: use the Async methods.");

    private async Task<ApiResponse<T>> SendAsync<T>(bool write, RequestOptions options, Func<IReadableConfiguration, Task<ApiResponse<string>>> send, IReadableConfiguration? configuration, CancellationToken cancellationToken, bool brokered)
    {
        if (brokered && options.Data != null)
        {
            options.Data = WithoutNulls(options.Data);
        }

        // The per-call options of the facade method that started this call (read before the first await, while its scope is current).
        var call = CallScope.Current;
        var preview = write && options.QueryParameters.ContainsKey("dry_run");
        DropEmptyKey(options);
        configuration = this.Apply(call, write, preview, options, configuration);
        SendableHeaders(options);

        // A preview changes nothing, so it carries no key at all: the API has nothing to make idempotent.
        if (write && !preview && !HasIdempotencyKey(options))
        {
            if (this.requireKey)
            {
                throw new TradersPostInvalidArgumentException("This client requires an idempotencyKey on every write (TradersPostClientOptions.RequireIdempotencyKey): pass one that is the same on every attempt of the same action, such as idempotencyKey: \"signal-4711\".", "idempotencyKey");
            }

            options.HeaderParameters.Add(IdempotencyKey, Guid.NewGuid().ToString());
        }

        // Cancelled before anything was sent: nothing happened, so it is the plain cancellation.
        cancellationToken.ThrowIfCancellationRequested();

        // Asked before anything is sent: a failure is the caller's to see, and no write is left unknown.
        if (this.tokenProvider != null)
        {
            // The wait for the token is part of the call: one deadline for both.
            var limit = configuration.Timeout;
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            if (limit > TimeSpan.Zero)
            {
                deadline.CancelAfter(limit);
            }

            string token;

            try
            {
                token = await ProvidedAsync(this.tokenProvider, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();

                throw new TradersPostTimeoutException("The token provider did not answer in time: nothing was sent.", exception) { Retryable = true, OutcomeUnknown = false, IdempotencyKey = write ? KeyOf(options) : null };
            }

            if (limit > TimeSpan.Zero)
            {
                var left = limit - System.Diagnostics.Stopwatch.GetElapsedTime(started);
                configuration = Configuration.MergeConfigurations(configuration, new Configuration { Timeout = left > TimeSpan.FromMilliseconds(1) ? left : TimeSpan.FromMilliseconds(1), BasePath = configuration.BasePath, UserAgent = configuration.UserAgent });
            }

            options.HeaderParameters.Remove("Authorization");
            options.HeaderParameters.Add("Authorization", "Bearer " + token);
        }

        // A call canceled while its token was fetched is not sent: a provider may answer all the same.
        if (this.tokenProvider != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        try
        {
            var answer = await this.SendCoreAsync<T>(write, preview, options, send, configuration, call, cancellationToken, brokered).ConfigureAwait(false);

            if (answer.Data is TradersPost.Model.AbstractOpenAPISchema outcome && KeyOf(options) is { } sent)
            {
                WriteKeys.AddOrUpdate(outcome, sent);
            }

            return answer;
        }
        catch (TradersPostException exception) when (write)
        {
            // The caller may retry what it cannot know was done: the exception carries the key of the call, so the retry is the same call.
            exception.IdempotencyKey ??= KeyOf(options);

            // A success that cannot be read says the API may have done the write. Only a preview has no key, and it changes nothing.
            if (exception is TradersPostApiException { Code: "invalid_response", Status: < 400 or >= 500 } && exception.IdempotencyKey != null)
            {
                exception.OutcomeUnknown = true;
            }

            throw;
        }
        catch (OperationCanceledException exception) when (write && cancellationToken.IsCancellationRequested && KeyOf(options) is { } key)
        {
            throw new TradersPostCanceledException(key, exception, cancellationToken);
        }
    }

    private static async Task<string> ProvidedAsync(Func<CancellationToken, Task<string>> provider, CancellationToken cancellationToken)
    {
        string? token;

        try
        {
            var asked = provider(cancellationToken);

            // One that is given up on still has its exception looked at.
            _ = asked.ContinueWith(task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            token = await asked.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new TokenProviderException("The token provider failed (" + exception.GetType().Name + "): nothing was sent.", exception);
        }

        token = token?.Trim();

        if (string.IsNullOrEmpty(token))
        {
            throw new TokenProviderException("The token provider gave no token: nothing was sent.");
        }

        if (!Sendable(token))
        {
            throw new TokenProviderException("The token provider gave a value that cannot be sent in a header: nothing was sent.");
        }

        return token;
    }

    /// <summary>Whether a token can be a header value. The HTTP stack may quote one it refuses, so such a token is refused first, without showing it.</summary>
    internal static bool Sendable(string token) => token.All(character => character >= 0x20 && character < 0x7f);

    /// <summary>
    /// The key and the headers of a call may be built from data of others (a signal's text): a line break would add a header, and other characters fail while
    /// the request is written, which reads as an unknown outcome. So they are refused before anything is sent, without showing them. The token has its own check.
    /// </summary>
    private static void SendableHeaders(RequestOptions options)
    {
        foreach (var header in options.HeaderParameters)
        {
            if (!string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase) && !header.Value.All(Sendable))
            {
                var key = string.Equals(header.Key, IdempotencyKey, StringComparison.OrdinalIgnoreCase);

                throw new TradersPostInvalidArgumentException(
                    (key ? "The idempotencyKey" : "The header " + header.Key) + " cannot be sent in a header (printable ASCII only): nothing was sent.",
                    key ? "idempotencyKey" : "Headers");
            }
        }
    }

    /// <summary>An empty key is no key: a write then gets a random one, and nothing is sent for a read or a preview.</summary>
    private static void DropEmptyKey(RequestOptions options)
    {
        if (string.IsNullOrWhiteSpace(KeyOf(options)))
        {
            options.HeaderParameters.Remove(IdempotencyKey);
        }
    }

    private static string? KeyOf(RequestOptions options)
    {
        foreach (var header in options.HeaderParameters)
        {
            if (string.Equals(header.Key, IdempotencyKey, StringComparison.OrdinalIgnoreCase))
            {
                return header.Value.FirstOrDefault();
            }
        }

        return null;
    }

    /// <summary>Puts the per-call options on the request: the headers and the idempotency key go in the request, the timeout in the configuration the call is sent with.</summary>
    private IReadableConfiguration Apply(TradersPostRequestOptions? call, bool write, bool preview, RequestOptions options, IReadableConfiguration? configuration)
    {
        configuration ??= GlobalConfiguration.Instance;

        if (preview && HasIdempotencyKey(options))
        {
            throw new TradersPostInvalidArgumentException("An idempotency key is for a write that changes something: a preview takes none.", "idempotencyKey");
        }

        if (call == null)
        {
            return configuration;
        }

        if (!string.IsNullOrWhiteSpace(call.IdempotencyKey))
        {
            if (!write)
            {
                throw new TradersPostInvalidArgumentException("An idempotency key is for a write: this call is a read.", nameof(call.IdempotencyKey));
            }

            if (preview)
            {
                throw new TradersPostInvalidArgumentException("An idempotency key is for a write that changes something: a preview takes none.", nameof(call.IdempotencyKey));
            }

            if (HasIdempotencyKey(options) && !string.Equals(KeyOf(options), call.IdempotencyKey, StringComparison.Ordinal))
            {
                throw new TradersPostInvalidArgumentException("The idempotencyKey argument and RequestOptions.IdempotencyKey are both set and differ: pass one.", nameof(call.IdempotencyKey));
            }

            if (!HasIdempotencyKey(options))
            {
                options.HeaderParameters.Add(IdempotencyKey, call.IdempotencyKey);
            }
        }

        foreach (var header in call.Headers)
        {
            // An invalid name would be dropped without a word. Content-Length stays the HTTP stack's, whatever is given.
            if (!HeaderName.IsMatch(header.Key))
            {
                throw new TradersPostInvalidArgumentException("A header name must be an HTTP token (letters, digits and -_.): nothing was sent.", nameof(call.Headers));
            }

            if (ReservedHeaders.Contains(header.Key))
            {
                throw new TradersPostInvalidArgumentException("The header " + header.Key + " is set by the SDK and cannot be overridden" + (string.Equals(header.Key, IdempotencyKey, StringComparison.OrdinalIgnoreCase) ? " here: use the idempotencyKey option." : "."), nameof(call.Headers));
            }

            options.HeaderParameters.Remove(header.Key);
            options.HeaderParameters.Add(header.Key, header.Value);
        }

        if (call.Timeout is { } timeout)
        {
            if (timeout <= TimeSpan.Zero && timeout != System.Threading.Timeout.InfiniteTimeSpan)
            {
                throw new TradersPostInvalidArgumentException("Timeout must be positive.", nameof(call.Timeout));
            }

            configuration = Configuration.MergeConfigurations(configuration, new Configuration { Timeout = Durations.Bounded(timeout), BasePath = configuration.BasePath, UserAgent = configuration.UserAgent });
        }

        return configuration;
    }

    private static readonly System.Text.RegularExpressions.Regex HeaderName = new System.Text.RegularExpressions.Regex("^[!#$%&'*+.^_`|~0-9A-Za-z-]+$");

    private static readonly HashSet<string> ReservedHeaders = new HashSet<string>(new[] { "Authorization", "Content-Type", "Accept", "Idempotency-Key", "User-Agent", "Host" }, StringComparer.OrdinalIgnoreCase);

    private async Task<ApiResponse<T>> SendCoreAsync<T>(bool write, bool preview, RequestOptions options, Func<IReadableConfiguration, Task<ApiResponse<string>>> send, IReadableConfiguration configuration, TradersPostRequestOptions? call, CancellationToken cancellationToken, bool brokered)
    {
        ApiResponse<string> response;

        try
        {
            response = await send(configuration).ConfigureAwait(false);
        }
        catch (Exception exception) when (write && !preview && exception.Data.Contains(TradersPost.Client.ApiClient.SentKey)
            && exception is not (HttpRequestException or OperationCanceledException or OutOfMemoryException or System.Threading.ThreadInterruptedException))
        {
            // Not chained: what a client of the caller says is not known to be safe to print.
            throw new TradersPostConnectionException("The HTTP client failed (" + exception.GetType().Name + ") before the answer was read: the write may have been applied.") { Retryable = false, OutcomeUnknown = true };
        }
        catch (System.IO.InvalidDataException exception)
        {
            // A client of the caller that unpacks answers failed on the body. A write is handled above: this is a read or a preview.
            throw new TradersPostConnectionException("The answer of the API could not be unpacked.", exception) { Retryable = false, OutcomeUnknown = false };
        }
        catch (HttpRequestException exception)
        {
            var (retryable, unknown) = Advise(write, brokered, 0, this.ownsConnections && NeverSent(exception), null, null);
            unknown &= !preview;

            throw new TradersPostConnectionException("The TradersPost API could not be reached: " + exception.Message, exception) { Retryable = retryable, OutcomeUnknown = unknown };
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested && MarkedNeverSent(exception))
        {
            var (retryable, unknown) = Advise(write, brokered, 0, true, null, null);

            throw new TradersPostTimeoutException("The TradersPost API was not reached in time: nothing was sent.", exception) { Retryable = retryable, OutcomeUnknown = unknown };
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The timeout of the attempt (it covers the headers and the body). A write that timed out may have been executed.
            var (retryable, unknown) = Advise(write, brokered, 0, false, null, null);
            unknown &= !preview;

            throw new TradersPostTimeoutException("The TradersPost API did not answer in time.", exception) { Retryable = retryable, OutcomeUnknown = unknown };
        }
        catch (ApiException exception)
        {
            // Its message is the parser's, which quotes the answer: neither it nor the parser error goes on.
            throw new TradersPostApiException("The answer of the API could not be read.", (int)exception.ErrorCode, "invalid_response");
        }

        var status = (int)response.StatusCode;

        if (status < 300)
        {
            // A write that was applied is unknown to a caller who never gets its result.
            Notify(call, status, response, write, write && !preview, null, SecretAnswers.Holds(typeof(T)));

            return Read<T>(response);
        }

        var error = TradersPostApiException.FromResponse(status, response.RawContent, response.Headers);
        (error.Retryable, error.OutcomeUnknown) = Advise(write, brokered, status, false, error, response.RawContent);

        // A preview changes nothing. For a write, what the server says about the outcome (in the body, or by keeping the key) counts on any status, and then the
        // call is never advised to be repeated. A key in progress (409) does not say whether the first call was applied, so it
        // counts as said, and so does a 409 with no code to read: every one the API documents has one.
        if (preview)
        {
            error.OutcomeUnknown = false;
        }
        else if (write && (SaysOutcomeUnknown(response.RawContent) || KeyKept(error) || (status == 409 && (string.IsNullOrEmpty(error.Code) || error.Code == "idempotency_in_progress")) || (status >= 500 && StillPacked(response))))
        {
            (error.Retryable, error.OutcomeUnknown) = (false, true);
        }

        Notify(call, status, response, write, error.OutcomeUnknown, error, SecretAnswers.Holds(typeof(T)));

        throw error;
    }

    // A body that arrived packed and is no JSON was never read: it may have said that the outcome is unknown.
    private static bool StillPacked(ApiResponse<string> response)
    {
        if (response.Headers == null || !response.Headers.TryGetValue("Content-Encoding", out var encodings) || encodings.All(encoding => string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(response.RawContent ?? string.Empty);

            return document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object;
        }
        catch (System.Text.Json.JsonException)
        {
            return true;
        }
    }

    /// <summary>
    /// Tells the callback of the call of the final answer, success or failure. What it throws after a write is reported as every failure of a write is,
    /// with the key that was sent and whether the outcome is known; the thrown exception is the inner one. When the API refused the call, its error is
    /// in the <see cref="Exception.Data"/> of what is thrown, under <c>TradersPost.ApiError</c>.
    /// </summary>
    private static void Notify(TradersPostRequestOptions? call, int status, ApiResponse<string> response, bool write, bool unknown, TradersPostApiException? refusal, bool secret)
    {
        try
        {
            call?.OnResponse?.Invoke(new TradersPostResponseInfo(status, Copy(response.Headers)));
        }
        catch (Exception exception) when (write || refusal != null)
        {
            if (!write)
            {
                // A read fails with what the callback threw.
                exception.Data["TradersPost.ApiError"] = refusal;

                throw;
            }

            var requestId = refusal?.RequestId ?? (Copy(response.Headers).TryGetValue("X-Request-Id", out var ids) && ids.Count > 0 ? ids[0] : null);
            var failure = new TradersPostConnectionException("The response callback threw before the call returned: " + (secret ? exception.GetType().Name : exception.Message), secret ? null : exception) { Retryable = false, OutcomeUnknown = unknown, RequestId = requestId };

            if (refusal != null)
            {
                failure.Data["TradersPost.ApiError"] = refusal;
            }

            throw failure;
        }
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> Copy(IDictionary<string, IList<string>>? raw)
    {
        var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        if (raw != null)
        {
            foreach (var header in raw)
            {
                headers[header.Key] = new List<string>(header.Value);
            }
        }

        return headers;
    }

    /// <summary>
    /// The answer, read as the model the call returns. The generated client reads it too, but reports a body it cannot read as an HTTP 500 that the
    /// API never sent: here it is the status the API did answer.
    /// </summary>
    private static ApiResponse<T> Read<T>(ApiResponse<string> response)
    {
        var raw = response.RawContent ?? response.Data ?? string.Empty;
        object? data;

        try
        {
            if (typeof(T) == typeof(string))
            {
                data = raw;
            }
            else if (typeof(TradersPost.Model.AbstractOpenAPISchema).IsAssignableFrom(typeof(T)))
            {
                data = ReadOutcome(typeof(T), raw, response.Headers, (int)response.StatusCode);
            }
            else
            {
                data = JsonConvert.DeserializeObject(raw, typeof(T), Settings);
            }

            // An empty body reads as nothing, which is no answer the call documents.
            if (data == null)
            {
                throw new InvalidOperationException("The body is empty.");
            }
        }
        catch (Exception exception) when (exception is JsonException or System.Reflection.TargetInvocationException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            var status = (int)response.StatusCode;
            var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var header in response.Headers ?? new Multimap<string, string>())
            {
                headers[header.Key] = new List<string>(header.Value);
            }

            // A parser's error quotes the answer, so neither its message nor the error itself goes on.
            var secret = SecretAnswers.Holds(typeof(T));
            var failure = new TradersPostApiException(
                "The answer of the API (HTTP " + status + ") could not be read as " + typeof(T).Name + ". " + (secret ? "The body was left out, as it can hold a secret." : "Body has the answer."),
                status,
                "invalid_response",
                requestId: headers.TryGetValue("X-Request-Id", out var ids) && ids.Count > 0 ? ids[0] : null,
                headers: headers);
            failure.Body = secret ? null : raw;

            throw failure;
        }

        return new ApiResponse<T>(response.StatusCode, response.Headers, (T)data!, raw);
    }

    /// <summary>
    /// The answer of a write that may be a dry run: <c>dry_run</c> says which of the two shapes it is, and a field this SDK does not know is ignored, as in any
    /// other answer. (The generated <c>FromJson</c> tries both shapes and refuses every unknown field, so a field the API adds would fail a write that was done.)
    /// </summary>
    private static object? ReadOutcome(Type outcome, string raw, IDictionary<string, IList<string>>? headers, int status)
    {
        var answer = Newtonsoft.Json.Linq.JObject.Parse(raw);

        if (answer["dry_run"] is not { Type: Newtonsoft.Json.Linq.JTokenType.Boolean } dryRun)
        {
            throw new JsonSerializationException("The answer does not say whether it is a dry run.");
        }

        if (outcome == typeof(TradersPost.Model.StrategiesWebhookRotateOutcome) && !(bool)dryRun)
        {
            SecretAnswers.RequireUrl(answer["result"], Copy(headers), status);
        }

        var suffix = (bool)dryRun ? "Previewed" : "Written";
        var shape = outcome.GetConstructors().SelectMany(constructor => constructor.GetParameters()).Single(parameter => parameter.ParameterType.Name.EndsWith(suffix, StringComparison.Ordinal)).ParameterType;

        return Activator.CreateInstance(outcome, JsonConvert.DeserializeObject(raw, shape, Settings));
    }

    /// <summary>
    /// The advice of an exception, from the one rule: whether sending the call again is safe (<see cref="SafeToRepeat"/>) and whether a write may have been applied with
    /// no definitive answer (a timeout or a lost connection after the request was sent, a stalled body, a 408, a 502, 504, or a 503 that is not a safe one). The two are never both true.
    /// </summary>
    internal static (bool Retryable, bool OutcomeUnknown) Advise(bool write, bool brokered, int status, bool neverSent, TradersPostApiException? error, string? body)
    {
        var retryable = SafeToRepeat(write, brokered, status, neverSent, error, body);

        if (!write || retryable)
        {
            return (retryable, false);
        }

        var unknown = status switch
        {
            0 => !neverSent,
            408 => true,
            >= 500 when brokered => true,
            502 or 503 or 504 => true,
            _ => false,
        };

        return (false, unknown);
    }

    /// <summary>Whether a call reaches the broker, so that a lost answer may hide an order: placing, changing or cancelling an order, cancelling all orders, closing a position or all of them (and their previews).</summary>
    // A member of an order set to null and one left unset are the same order, so a repeat with its idempotency key sends the same bytes.
    // (In a strategy setting null does say something, and those calls are not brokered.)
    private static Newtonsoft.Json.Linq.JToken WithoutNulls(object data)
    {
        var body = Newtonsoft.Json.Linq.JToken.FromObject(data, JsonSerializer.Create(new JsonSerializerSettings
        {
            ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy { OverrideSpecifiedNames = false } },
        }));

        if (body is Newtonsoft.Json.Linq.JContainer container)
        {
            var nulls = new List<Newtonsoft.Json.Linq.JProperty>();

            foreach (var member in container.DescendantsAndSelf())
            {
                if (member is Newtonsoft.Json.Linq.JProperty { Value.Type: Newtonsoft.Json.Linq.JTokenType.Null } property)
                {
                    nulls.Add(property);
                }
            }

            nulls.ForEach(property => property.Remove());
        }

        return body;
    }

    private static bool Brokered(string method, string path)
    {
        return (method == "POST" && path == "/v1/connection-accounts/{id}/orders")
            || (method == "PATCH" && path == "/v1/connection-accounts/{id}/orders/{order_id}")
            || (method == "DELETE" && (path == "/v1/connection-accounts/{id}/orders" || path == "/v1/connection-accounts/{id}/orders/{order_id}"
                || path == "/v1/connection-accounts/{id}/positions" || path == "/v1/connection-accounts/{id}/positions/{symbol}"));
    }

    /// <summary>
    /// The one rule of what may be done again, behind the advice of <see cref="TradersPostException.Retryable"/> (the SDK never repeats a call itself).
    /// A read is sent again after 429, 502, 503, 504 and when nothing answered (a timeout included). A write only after a 429, a 503 that says when to
    /// come back (<c>Retry-After</c>) and does not say that the outcome is unknown or that the key is kept, or a connection that was never made
    /// (<paramref name="neverSent"/>): any other failure may have been executed, and a missed order is better than a duplicate one. A call that reaches the
    /// broker is sent again after nothing but a 429 or a failure before the request was sent. <paramref name="status"/> is 0 when there was no answer.
    /// </summary>
    internal static bool SafeToRepeat(bool write, bool brokered, int status, bool neverSent, TradersPostApiException? error, string? body)
    {
        if (status == 429)
        {
            return true;
        }

        if (status == 0)
        {
            return !write || neverSent;
        }

        if (!write)
        {
            return status is 502 or 503 or 504;
        }

        // A call that reaches the broker (an order, an order change, a position close) is sent again after nothing but a 429, which is the rate limit of the API:
        // an answer that says nothing of the broker (502, 503 even with Retry-After, 504, outcome_unknown) may hide an order that was placed.
        if (brokered)
        {
            return false;
        }

        if (status != 503 || error == null || error.RetryAfter == null || KeyKept(error))
        {
            return false;
        }

        return body == null || !System.Text.RegularExpressions.Regex.IsMatch(body, "\"outcome_unknown\"\\s*:\\s*true");
    }

    /// <summary>Whether the request cannot have reached the API: the connection was never made (refused, unknown host, TLS or proxy failure).</summary>
    private static bool NeverSent(HttpRequestException exception)
    {
        if (exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError)
        {
            return true;
        }

        return exception.InnerException is System.Net.Sockets.SocketException socket
            && socket.SocketErrorCode is System.Net.Sockets.SocketError.ConnectionRefused or System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.TryAgain or System.Net.Sockets.SocketError.NetworkUnreachable or System.Net.Sockets.SocketError.HostUnreachable;
    }

    // The generated client wraps the cancellation of a call's timeout in another, so the mark may be on an inner one.
    private static bool MarkedNeverSent(Exception exception) =>
        exception.Data.Contains(ApiClient.NeverSentKey) || exception.InnerException != null && MarkedNeverSent(exception.InnerException);

    /// <summary>The API keeps a key only when the call may have been applied.</summary>
    private static bool KeyKept(TradersPostApiException error) => error.Headers.TryGetValue("Idempotency-Key-Kept", out var kept) && kept.Count > 0 && string.Equals(kept[0], "true", StringComparison.OrdinalIgnoreCase);

    private static bool SaysOutcomeUnknown(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            return Newtonsoft.Json.Linq.JObject.Parse(body)["outcome_unknown"] is { Type: Newtonsoft.Json.Linq.JTokenType.Boolean } flag && (bool)flag;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasIdempotencyKey(RequestOptions options)
    {
        foreach (var name in options.HeaderParameters.Keys)
        {
            if (string.Equals(name, IdempotencyKey, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
