#nullable enable

using System.Collections.Generic;
using System.Text.Json;

namespace TradersPost.OAuth;

/// <summary>What the authorization server says about itself (RFC 8414).</summary>
public class OAuthMetadata
{
    /// <summary>The issuer: what the <c>iss</c> of a redirect must be (<see cref="OAuthClient.ParseCallback"/>).</summary>
    public string Issuer { get; init; } = string.Empty;

    /// <summary>The sign-in page.</summary>
    public string AuthorizationEndpoint { get; init; } = string.Empty;

    /// <summary>Where a code or a refresh token is exchanged.</summary>
    public string TokenEndpoint { get; init; } = string.Empty;

    /// <summary>Where an app registers itself (empty when the server has none).</summary>
    public string RegistrationEndpoint { get; init; } = string.Empty;

    /// <summary>The scopes the server knows.</summary>
    public IReadOnlyList<Scope> ScopesSupported { get; init; } = new List<Scope>();

    /// <summary>The response types the server supports.</summary>
    public IReadOnlyList<string> ResponseTypesSupported { get; init; } = new List<string>();

    /// <summary>The grant types the server supports.</summary>
    public IReadOnlyList<string> GrantTypesSupported { get; init; } = new List<string>();

    /// <summary>The PKCE methods the server supports.</summary>
    public IReadOnlyList<string> CodeChallengeMethodsSupported { get; init; } = new List<string>();

    /// <summary>How an app may prove itself at the token endpoint.</summary>
    public IReadOnlyList<string> TokenEndpointAuthMethodsSupported { get; init; } = new List<string>();

    /// <summary>Whether a redirect carries the <c>iss</c> parameter (RFC 9207).</summary>
    public bool AuthorizationResponseIssParameterSupported { get; init; }

    /// <summary>Whether an https address can be a client id, with the client metadata document served there (<see cref="ClientMetadataDocument"/>).</summary>
    public bool ClientIdMetadataDocumentSupported { get; init; }

    internal static OAuthMetadata From(JsonElement json) => new OAuthMetadata
    {
        Issuer = OAuthJson.String(json, "issuer"),
        AuthorizationEndpoint = OAuthJson.String(json, "authorization_endpoint"),
        TokenEndpoint = OAuthJson.String(json, "token_endpoint"),
        RegistrationEndpoint = OAuthJson.String(json, "registration_endpoint"),
        ScopesSupported = OAuthJson.Scopes(json, "scopes_supported"),
        ResponseTypesSupported = OAuthJson.Strings(json, "response_types_supported"),
        GrantTypesSupported = OAuthJson.Strings(json, "grant_types_supported"),
        CodeChallengeMethodsSupported = OAuthJson.Strings(json, "code_challenge_methods_supported"),
        TokenEndpointAuthMethodsSupported = OAuthJson.Strings(json, "token_endpoint_auth_methods_supported"),
        AuthorizationResponseIssParameterSupported = OAuthJson.Boolean(json, "authorization_response_iss_parameter_supported"),
        ClientIdMetadataDocumentSupported = OAuthJson.Boolean(json, "client_id_metadata_document_supported"),
    };
}
