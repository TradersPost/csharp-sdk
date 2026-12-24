#nullable enable

using System.Collections.Generic;
using System.Text.Json;

namespace TradersPost.OAuth;

/// <summary>The app the server made. <see cref="ClientSecret"/> is in the answer once: keep it.</summary>
public class RegisteredClient
{
    /// <summary>The id of the app.</summary>
    public string ClientId { get; init; } = string.Empty;

    /// <summary>The secret of a confidential app, empty for a public one. Left out when the registration is turned into JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    public string ClientSecret { get; init; } = string.Empty;

    /// <summary>When the id was issued, in seconds since 1970 (0 when the server did not say).</summary>
    public long ClientIdIssuedAt { get; init; }

    /// <summary>When the secret expires, in seconds since 1970; 0 means never.</summary>
    public long ClientSecretExpiresAt { get; init; }

    /// <summary>The name shown on the approval screen.</summary>
    public string ClientName { get; init; } = string.Empty;

    /// <summary>The redirect addresses the app registered.</summary>
    public IReadOnlyList<string> RedirectUris { get; init; } = new List<string>();

    /// <summary>The grant types of the app.</summary>
    public IReadOnlyList<string> GrantTypes { get; init; } = new List<string>();

    /// <summary>The response types of the app.</summary>
    public IReadOnlyList<string> ResponseTypes { get; init; } = new List<string>();

    /// <summary>How the app proves itself at the token endpoint.</summary>
    public string TokenEndpointAuthMethod { get; init; } = string.Empty;

    /// <summary>Hides the secret.</summary>
    /// <returns>The id and the name.</returns>
    public override string ToString() => "RegisteredClient { ClientId = " + this.ClientId + ", ClientName = " + this.ClientName + " }";

    internal static RegisteredClient From(JsonElement json) => new RegisteredClient
    {
        ClientId = OAuthJson.String(json, "client_id"),
        ClientSecret = OAuthJson.String(json, "client_secret"),
        ClientIdIssuedAt = OAuthJson.Long(json, "client_id_issued_at"),
        ClientSecretExpiresAt = OAuthJson.Long(json, "client_secret_expires_at"),
        ClientName = OAuthJson.String(json, "client_name"),
        RedirectUris = OAuthJson.Strings(json, "redirect_uris"),
        GrantTypes = OAuthJson.Strings(json, "grant_types"),
        ResponseTypes = OAuthJson.Strings(json, "response_types"),
        TokenEndpointAuthMethod = OAuthJson.String(json, "token_endpoint_auth_method"),
    };
}
