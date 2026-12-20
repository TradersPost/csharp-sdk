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
/// Sends what the generated API classes build: puts an <c>Idempotency-Key</c> on every write (one key for all the attempts of a call),
/// sends the call again when that is safe (reads after 429, 502, 503, 504 or no answer; writes only after a 429, a 503 with Retry-After, or a
/// connection that was never made; see ShouldRetry) (waiting what <c>Retry-After</c> says, else
/// an exponential backoff with jitter), and turns every answer that is not a success into a <see cref="TradersPostException"/>.
/// </summary>
internal sealed class Transport : ISynchronousClient, IAsynchronousClient
{
    private const string IdempotencyKey = "Idempotency-Key";

    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);

    internal static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
    {
        // The settings of the generated client (the models hide their default constructors); a null does not overwrite what a model keeps for a field the API left out.
        ConstructorHandling = ConstructorHandling.AllowNonPublicDefaultConstructor,
        NullValueHandling = NullValueHandling.Ignore,
        ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy { OverrideSpecifiedNames = false } },
    };

    private readonly IAsynchronousClient inner;
    private readonly int maxRetries;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Random random = new Random();

    private readonly bool requireKey;

    internal Transport(IAsynchronousClient inner, int maxRetries, Func<TimeSpan, CancellationToken, Task>? delay = null, bool requireIdempotencyKey = false)
    {
        this.inner = inner;
        this.maxRetries = maxRetries;
        this.delay = delay ?? Task.Delay;
        this.requireKey = requireIdempotencyKey;
    }

    public Task<ApiResponse<T>> GetAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(false, options, () => this.inner.GetAsync<string>(path, options, configuration, cancellationToken), cancellationToken, false);

    public Task<ApiResponse<T>> PostAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(true, options, () => this.inner.PostAsync<string>(path, options, configuration, cancellationToken), cancellationToken, Brokered("POST", path));

    public Task<ApiResponse<T>> PutAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(true, options, () => this.inner.PutAsync<string>(path, options, configuration, cancellationToken), cancellationToken, Brokered("PUT", path));

    public Task<ApiResponse<T>> DeleteAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(true, options, () => this.inner.DeleteAsync<string>(path, options, configuration, cancellationToken), cancellationToken, Brokered("DELETE", path));

    public Task<ApiResponse<T>> HeadAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(false, options, () => this.inner.HeadAsync<string>(path, options, configuration, cancellationToken), cancellationToken, false);

    public Task<ApiResponse<T>> OptionsAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(false, options, () => this.inner.OptionsAsync<string>(path, options, configuration, cancellationToken), cancellationToken, false);

    public Task<ApiResponse<T>> PatchAsync<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!, CancellationToken cancellationToken = default) =>
        this.SendAsync<T>(true, options, () => this.inner.PatchAsync<string>(path, options, configuration, cancellationToken), cancellationToken, Brokered("PATCH", path));

    // The generated classes call these only from their synchronous methods, which the client does not expose: a request is asynchronous all the way.
    public ApiResponse<T> Get<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    public ApiResponse<T> Post<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    public ApiResponse<T> Put<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    public ApiResponse<T> Delete<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    public ApiResponse<T> Head<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    public ApiResponse<T> Options<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    public ApiResponse<T> Patch<T>(string path, RequestOptions options, IReadableConfiguration configuration = null!) => throw Synchronous();

    private static NotSupportedException Synchronous() => new NotSupportedException("The TradersPost client is asynchronous: use the Async methods.");

    private async Task<ApiResponse<T>> SendAsync<T>(bool write, RequestOptions options, Func<Task<ApiResponse<string>>> send, CancellationToken cancellationToken, bool brokered)
    {
        if (write && !HasIdempotencyKey(options))
        {
            if (this.requireKey && !options.QueryParameters.ContainsKey("dry_run"))
            {
                throw new ArgumentException("This client requires an idempotencyKey on every write (TradersPostClientOptions.RequireIdempotencyKey): pass one that is the same on every attempt of the same action, such as idempotencyKey: \"signal-4711\".", "idempotencyKey");
            }

            options.HeaderParameters.Add(IdempotencyKey, Guid.NewGuid().ToString());
        }

        try
        {
            return await this.SendCoreAsync<T>(write, options, send, cancellationToken, brokered).ConfigureAwait(false);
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

    private async Task<ApiResponse<T>> SendCoreAsync<T>(bool write, RequestOptions options, Func<Task<ApiResponse<string>>> send, CancellationToken cancellationToken, bool brokered)
    {
        for (var attempt = 0; ; attempt++)
        {
            ApiResponse<string> response;

            try
            {
                response = await send().ConfigureAwait(false);
            }
            catch (HttpRequestException exception)
            {
                if (attempt < this.maxRetries && (!write || NeverSent(exception)))
                {
                    await this.delay(this.Backoff(attempt), cancellationToken).ConfigureAwait(false);

                    continue;
                }

                throw new TradersPostConnectionException("The TradersPost API could not be reached: " + exception.Message, exception);
            }
            catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                // A write that timed out waiting for the answer may have been executed: it is not sent again.
                if (attempt < this.maxRetries && !write)
                {
                    await this.delay(this.Backoff(attempt), cancellationToken).ConfigureAwait(false);

                    continue;
                }

                throw new TradersPostTimeoutException("The TradersPost API did not answer in time.", exception);
            }
            catch (ApiException exception)
            {
                throw new TradersPostException("The answer of the API could not be read: " + exception.Message, (int)exception.ErrorCode, "invalid_response", innerException: exception);
            }

            var status = (int)response.StatusCode;

            if (status < 400)
            {
                return Read<T>(response);
            }

            var error = TradersPostException.FromResponse(status, response.RawContent, response.Headers);

            if (attempt >= this.maxRetries || !ShouldRetry(write, brokered, status, error, response.RawContent))
            {
                throw error;
            }

            await this.delay(error.RetryAfter is { } wait ? (wait > MaxRetryAfter ? MaxRetryAfter : wait) : this.Backoff(attempt), cancellationToken).ConfigureAwait(false);
        }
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

            throw new TradersPostException(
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
    /// A read is sent again after 429, 502, 503 and 504. A write only after a 429, or a 503 that says when to come back (<c>Retry-After</c>) and
    /// does not say that the outcome is unknown or that the key is kept: any other failure may have been executed, and a missed order is
    /// better than a duplicate one.
    /// </summary>
    /// <summary>Whether a call reaches the broker, so that a lost answer may hide an order: placing an order, changing one, closing a position or all of them (and their previews).</summary>
    private static bool Brokered(string method, string path)
    {
        return (method == "POST" && path == "/v1/connection-accounts/{id}/orders")
            || (method == "PATCH" && path == "/v1/connection-accounts/{id}/orders/{order_id}")
            || (method == "DELETE" && (path == "/v1/connection-accounts/{id}/positions" || path == "/v1/connection-accounts/{id}/positions/{symbol}"));
    }

    private static bool ShouldRetry(bool write, bool brokered, int status, TradersPostException error, string? body)
    {
        if (status == 429)
        {
            return true;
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

        if (status != 503 || error.RetryAfter == null || error.Headers.TryGetValue("Idempotency-Key-Kept", out var kept) && kept.Count > 0 && string.Equals(kept[0], "true", StringComparison.OrdinalIgnoreCase))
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

    /// <summary>0.5 s, 1 s, 2 s... up to 8 s, each cut by up to half at random so clients that failed together do not retry together.</summary>
    private TimeSpan Backoff(int attempt)
    {
        var seconds = Math.Min(0.5 * Math.Pow(2, attempt), 8.0);
        double jitter;

        lock (this.random)
        {
            jitter = 0.5 + (this.random.NextDouble() * 0.5);
        }

        return TimeSpan.FromSeconds(seconds * jitter);
    }
}
