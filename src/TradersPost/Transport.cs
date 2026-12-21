#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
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

    private readonly IAsynchronousClient inner;

    private readonly bool requireKey;

    internal Transport(IAsynchronousClient inner, bool requireIdempotencyKey = false)
    {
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
        // The per-call options of the facade method that started this call (read before the first await, while its scope is current).
        var call = CallScope.Current;
        var preview = write && options.QueryParameters.ContainsKey("dry_run");
        configuration = this.Apply(call, write, preview, options, configuration);

        // A preview changes nothing, so it carries no key at all: the API has nothing to make idempotent.
        if (write && !preview && !HasIdempotencyKey(options))
        {
            if (this.requireKey)
            {
                throw new TradersPostInvalidArgumentException("This client requires an idempotencyKey on every write (TradersPostClientOptions.RequireIdempotencyKey): pass one that is the same on every attempt of the same action, such as idempotencyKey: \"signal-4711\".", "idempotencyKey");
            }

            options.HeaderParameters.Add(IdempotencyKey, Guid.NewGuid().ToString());
        }

        try
        {
            return await this.SendCoreAsync<T>(write, options, send, configuration, call, cancellationToken, brokered).ConfigureAwait(false);
        }
        catch (TradersPostException exception) when (write && exception.IdempotencyKey == null)
        {
            // The caller may retry what it cannot know was done: the exception carries the key of the call, so the retry is the same call.
            exception.IdempotencyKey = KeyOf(options);

            throw;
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

        if (call.IdempotencyKey != null)
        {
            if (!write)
            {
                throw new TradersPostInvalidArgumentException("An idempotency key is for a write: this call is a read.", nameof(call.IdempotencyKey));
            }

            if (preview)
            {
                throw new TradersPostInvalidArgumentException("An idempotency key is for a write that changes something: a preview takes none.", nameof(call.IdempotencyKey));
            }

            if (string.IsNullOrWhiteSpace(call.IdempotencyKey))
            {
                throw new TradersPostInvalidArgumentException("The idempotency key is empty.", nameof(call.IdempotencyKey));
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

            configuration = Configuration.MergeConfigurations(configuration, new Configuration { Timeout = timeout, BasePath = configuration.BasePath, UserAgent = configuration.UserAgent });
        }

        return configuration;
    }

    private static readonly HashSet<string> ReservedHeaders = new HashSet<string>(new[] { "Authorization", "Content-Type", "Accept", "Idempotency-Key", "User-Agent" }, StringComparer.OrdinalIgnoreCase);

    private async Task<ApiResponse<T>> SendCoreAsync<T>(bool write, RequestOptions options, Func<IReadableConfiguration, Task<ApiResponse<string>>> send, IReadableConfiguration configuration, TradersPostRequestOptions? call, CancellationToken cancellationToken, bool brokered)
    {
        ApiResponse<string> response;

        try
        {
            response = await send(configuration).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            var (retryable, unknown) = Advise(write, brokered, 0, NeverSent(exception), null, null);

            throw new TradersPostConnectionException("The TradersPost API could not be reached: " + exception.Message, exception) { Retryable = retryable, OutcomeUnknown = unknown };
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The timeout of the attempt (it covers the headers and the body). A write that timed out may have been executed.
            var (retryable, unknown) = Advise(write, brokered, 0, false, null, null);

            throw new TradersPostTimeoutException("The TradersPost API did not answer in time.", exception) { Retryable = retryable, OutcomeUnknown = unknown };
        }
        catch (ApiException exception)
        {
            throw new TradersPostApiException("The answer of the API could not be read: " + exception.Message, (int)exception.ErrorCode, "invalid_response", innerException: exception);
        }

        var status = (int)response.StatusCode;

        // The callback of the call sees the final answer, success or failure.
        call?.OnResponse?.Invoke(new TradersPostResponseInfo(status, Copy(response.Headers)));

        if (status < 400)
        {
            return Read<T>(response);
        }

        var error = TradersPostApiException.FromResponse(status, response.RawContent, response.Headers);
        (error.Retryable, error.OutcomeUnknown) = Advise(write, brokered, status, false, error, response.RawContent);

        throw error;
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
                data = typeof(T).GetMethod("FromJson")!.Invoke(null, new object[] { raw });
            }
            else
            {
                data = JsonConvert.DeserializeObject(raw, typeof(T), Settings);
            }
        }
        catch (Exception exception) when (exception is JsonException or System.Reflection.TargetInvocationException or InvalidOperationException or ArgumentException)
        {
            var status = (int)response.StatusCode;
            var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var header in response.Headers ?? new Multimap<string, string>())
            {
                headers[header.Key] = new List<string>(header.Value);
            }

            throw new TradersPostApiException(
                "The answer of the API (HTTP " + status + ") could not be read as " + typeof(T).Name + ": " + (exception.InnerException ?? exception).Message,
                status,
                "invalid_response",
                requestId: headers.TryGetValue("X-Request-Id", out var ids) && ids.Count > 0 ? ids[0] : null,
                headers: headers,
                innerException: exception);
        }

        return new ApiResponse<T>(response.StatusCode, response.Headers, (T)data!, raw);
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

        if (status != 503 || error == null || error.RetryAfter == null || error.Headers.TryGetValue("Idempotency-Key-Kept", out var kept) && kept.Count > 0 && string.Equals(kept[0], "true", StringComparison.OrdinalIgnoreCase))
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
