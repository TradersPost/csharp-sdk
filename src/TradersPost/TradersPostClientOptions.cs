#nullable enable

using System;
using System.Net.Http;

namespace TradersPost;

/// <summary>How a <see cref="TradersPostClient"/> is set up. Every member has a default but the token, which may also come from the environment.</summary>
public class TradersPostClientOptions
{
    /// <summary>The name of the environment variable the token is read from when <see cref="Token"/> is not set.</summary>
    public const string TokenEnvironmentVariable = "TRADERSPOST_TOKEN";

    /// <summary>The name of the environment variable the address is read from when <see cref="BaseUrl"/> is not set, to point a program at a test or staging API without changing it.</summary>
    public const string BaseUrlEnvironmentVariable = "TRADERSPOST_BASE_URL";

    /// <summary>A personal API token or an OAuth access token. When it is not set the client reads the <c>TRADERSPOST_TOKEN</c> environment variable, and it refuses to be created without one.</summary>
    public string? Token { get; set; }

    /// <summary>
    /// The address of the API. When it is not set the client reads the <c>TRADERSPOST_BASE_URL</c> environment variable, and uses
    /// <c>https://api.traderspost.io</c> (the production API) when that is not set either.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>How long one attempt of a call may take before it is given up, 30 seconds by default. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> turns it off.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How many times a call is sent again after a 429, 502, 503 or 504 answer or a connection failure, 2 by default; 0 sends every call once.</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>
    /// The HttpClient to send the requests with, to share its connections, handler (proxy, certificates), logging or a test double.
    /// The client does not dispose it and does not change it. Its own <see cref="HttpClient.Timeout"/> applies too. When it is not set the client makes one.
    /// </summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>
    /// False by default: a write without an <c>idempotencyKey</c> gets a random one, which protects the retries <b>of the client</b> but not a retry
    /// <b>you</b> write (after a timeout, a restart or a queue redelivery): that call carries a new random key and places a second order.
    /// True makes every write that is not a preview refuse to be sent without a key you chose (an <see cref="ArgumentException"/>), so a program that retries
    /// orders cannot forget it: derive the key from what you are doing (a signal id, an order id of your own), the same on every attempt.
    /// </summary>
    public bool RequireIdempotencyKey { get; set; }

    /// <summary>Text added to the <c>User-Agent</c> header after <c>traderspost-dotnet/&lt;version&gt;</c>, to name your application.</summary>
    public string? UserAgentSuffix { get; set; }
}
