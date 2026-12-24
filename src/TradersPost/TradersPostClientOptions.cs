#nullable enable

using System;
using System.Net.Http;

namespace TradersPost;

/// <summary>How a <see cref="TradersPostClient"/> is set up. Every member has a default but the token, which may also come from the environment.</summary>
public class TradersPostClientOptions
{
    /// <summary>The name of the environment variable the token is read from when <see cref="Token"/> is not set.</summary>
    public const string TokenEnvironmentVariable = "TRADERSPOST_TOKEN";

    /// <summary>The name of the environment variable <see cref="TradersPostClient.FromEnvironment"/> reads the API address from.</summary>
    public const string BaseUrlEnvironmentVariable = "TRADERSPOST_BASE_URL";

    /// <summary>The name of the environment variable <see cref="TradersPostClient.FromEnvironment"/> reads the stream gateway address from.</summary>
    public const string GatewayUrlEnvironmentVariable = "TRADERSPOST_GATEWAY_URL";

    /// <summary>A personal API token or an OAuth access token. When it is not set the client reads the <c>TRADERSPOST_TOKEN</c> environment variable, and it refuses to be created without one.</summary>
    public string? Token { get; set; }

    /// <summary>
    /// A function that answers the current access token, instead of <see cref="Token"/>: set one of the two. It is called before every request and before every
    /// streaming session is opened (the first connection, a renewal, a reconnect), so it must be safe to call concurrently. The SDK keeps nothing and refreshes
    /// nothing: that is the provider's job. With a provider, <c>TRADERSPOST_TOKEN</c> is not read. When it throws or answers no token, the call throws a
    /// <see cref="TradersPostConfigurationException"/> whose inner exception is what it threw, and nothing is sent; a stream that has connected before tries again with its back-off, one that has not ends with the error.
    /// </summary>
    public Func<System.Threading.CancellationToken, System.Threading.Tasks.Task<string>>? TokenProvider { get; set; }

    /// <summary>
    /// The address of the API, <c>https://api.traderspost.io</c> (the production API) when it is not set. It is an explicit option only: the client never reads it from the
    /// environment, so a stray variable cannot send your token to another server.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// The address of the stream gateway for the streams opened with this client, when a <see cref="Streaming.StreamOptions.GatewayUri"/> is not set on the stream: a
    /// scheme, host and port (<c>wss://stream.dev.example.test</c>). Production needs none (the session names the address). An explicit option only, like
    /// <see cref="BaseUrl"/>: the plain constructors never read it from the environment.
    /// </summary>
    public string? GatewayUrl { get; set; }

    /// <summary>
    /// The path of a PEM file with the certificate of a certificate authority of your own (a development or staging stack with its own CA), trusted <b>in addition to</b>
    /// nothing else's rules: a certificate signed by it is accepted, a wrong host name, an expired certificate or another authority is still refused. It covers both
    /// transports: the REST calls of the <see cref="HttpClient"/> this client makes, and the stream sockets this client opens. It cannot be combined with
    /// <see cref="HttpClient"/> (set the callback on your own handler instead, see <see cref="TradersPostTls.TrustCertificateAuthority"/>): that is a <see cref="TradersPostConfigurationException"/>.
    /// </summary>
    public string? CaCertificateFile { get; set; }

    /// <summary>How long one attempt of a call may take before it is given up, 30 seconds by default. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> turns it off; more than about 24 days is lowered to that.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The HttpClient to send the requests with, to share its connections, handler (proxy, certificates), logging or a test double.
    /// The client does not dispose it and does not change it. Its own <see cref="HttpClient.Timeout"/> applies too.
    /// It must not repeat requests by itself (no retry handler, such as Polly): the SDK never retries, and a repeated write is not what the SDK reports.
    /// A write it fails is of unknown outcome, also a refused connection. When it is not set the client makes one.
    /// The API never redirects, and a followed redirect would send an order and its <c>Idempotency-Key</c> again, possibly to another host: turn
    /// <c>AllowAutoRedirect</c> off on the handler of your own client, as the SDK does on its own.
    /// </summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>
    /// False by default: a write without an <c>idempotencyKey</c> gets a random one, which protects nothing if <b>you</b> repeat the call
    /// (after a timeout, a restart or a queue redelivery; the SDK never repeats a call itself): that call carries a new random key and places a second order.
    /// True makes every write that is not a preview refuse to be sent without a key you chose (a <see cref="TradersPostInvalidArgumentException"/>), so a program that retries
    /// orders cannot forget it: derive the key from what you are doing (a signal id, an order id of your own), the same on every attempt.
    /// </summary>
    public bool RequireIdempotencyKey { get; set; }

    /// <summary>Text added to the <c>User-Agent</c> header after <c>traderspost-dotnet/&lt;version&gt;</c>, to name your application.</summary>
    public string? UserAgentSuffix { get; set; }

    internal TradersPostClientOptions Clone() => (TradersPostClientOptions)this.MemberwiseClone();
}
