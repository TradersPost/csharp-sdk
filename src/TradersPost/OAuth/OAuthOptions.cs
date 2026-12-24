#nullable enable

using System;
using System.Net.Http;

namespace TradersPost.OAuth;

/// <summary>The app and the server the OAuth helpers talk for.</summary>
public class OAuthOptions
{
    /// <summary>The API address (<see cref="TradersPostClient.DefaultBaseUrl"/> when null; an empty or blank string is refused with a <see cref="TradersPostConfigurationException"/>). The token and registration endpoints are found under it unless named below.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The app: a registered id, or the https address of its client metadata document.</summary>
    public string? ClientId { get; set; }

    /// <summary>The secret of a confidential app, null for a public one. Keep it out of source control. <see cref="ToString"/> hides it, and JSON of the options writes null for it.</summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(SecretSystemTextJsonConverter))]
    [Newtonsoft.Json.JsonConverter(typeof(SecretNewtonsoftConverter))]
    public string? ClientSecret { get; set; }

    /// <summary>How the secret is sent. The default is <see cref="ClientAuthMethod.ClientSecretPost"/> when there is a secret, else <see cref="ClientAuthMethod.None"/>.</summary>
    public ClientAuthMethod? ClientAuth { get; set; }

    /// <summary>
    /// Sends the requests. Leave it out and the helpers make their own, which follows no redirect. With your own, a redirect that its handler follows cannot be stopped
    /// here, so turn <c>AllowAutoRedirect</c> off on your handler: a token request carries a secret and must never be repeated at another address. A redirect that is
    /// seen is answered as <see cref="OAuthException.BadResponse"/>.
    /// </summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>The time a request may take (30 seconds by default, positive, at most 3600 seconds: a larger value is lowered to it); the call then throws a <see cref="TradersPostTimeoutException"/>.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>A PEM file of certificate authorities to trust besides the system's (the helpers' own handler only: not with an <see cref="HttpClient"/>).</summary>
    public string? CaCertificateFile { get; set; }

    /// <summary>Overrides the sign-in page derived from the base URL (null leaves it derived; an empty or blank string is refused); <see cref="WithMetadata"/> sets it from what the server said about itself.</summary>
    public string? AuthorizationEndpoint { get; set; }

    /// <summary>Overrides the token endpoint derived from the base URL (null leaves it derived; an empty or blank string is refused).</summary>
    public string? TokenEndpoint { get; set; }

    /// <summary>Overrides the registration endpoint derived from the base URL (null leaves it derived; an empty or blank string is refused).</summary>
    public string? RegistrationEndpoint { get; set; }

    /// <summary>
    /// A copy of the options with the endpoints the server announced (see <see cref="OAuthClient.DiscoverAsync"/>). It refuses, with a <see cref="TradersPostConfigurationException"/>,
    /// an issuer or an endpoint that is not <c>https</c> (<c>http</c> only for <c>localhost</c>, <c>127.0.0.1</c> and <c>[::1]</c>). A field the server left blank keeps the value set here.
    /// </summary>
    /// <param name="metadata">What the server said about itself.</param>
    /// <returns>The new options; these are not changed.</returns>
    public OAuthOptions WithMetadata(OAuthMetadata metadata)
    {
        if (metadata == null)
        {
            throw new TradersPostInvalidArgumentException("The metadata is required.", nameof(metadata));
        }

        OAuthClient.RequireSecureIfSet(metadata.Issuer, "The issuer");
        OAuthClient.RequireSecureIfSet(metadata.AuthorizationEndpoint, "The authorization endpoint");
        OAuthClient.RequireSecureIfSet(metadata.TokenEndpoint, "The token endpoint");
        OAuthClient.RequireSecureIfSet(metadata.RegistrationEndpoint, "The registration endpoint");

        var copy = (OAuthOptions)this.MemberwiseClone();
        copy.AuthorizationEndpoint = string.IsNullOrEmpty(metadata.AuthorizationEndpoint) ? this.AuthorizationEndpoint : metadata.AuthorizationEndpoint;
        copy.TokenEndpoint = string.IsNullOrEmpty(metadata.TokenEndpoint) ? this.TokenEndpoint : metadata.TokenEndpoint;
        copy.RegistrationEndpoint = string.IsNullOrEmpty(metadata.RegistrationEndpoint) ? this.RegistrationEndpoint : metadata.RegistrationEndpoint;

        return copy;
    }

    /// <summary>Hides the secret.</summary>
    /// <returns>The app and the server.</returns>
    public override string ToString() => "OAuthOptions { BaseUrl = " + (this.BaseUrl == null ? null : OAuthClient.Redact(this.BaseUrl)) + ", ClientId = " + this.ClientId + " }";
}
