#nullable enable

using System.Collections.Generic;
using System.Text.Json;

namespace TradersPost.OAuth;

/// <summary>What the API says about itself as a resource (RFC 9728): which authorization servers issue its tokens.</summary>
public class ProtectedResourceMetadata
{
    /// <summary>The address of the resource.</summary>
    public string Resource { get; init; } = string.Empty;

    /// <summary>The authorization servers whose tokens the resource accepts.</summary>
    public IReadOnlyList<string> AuthorizationServers { get; init; } = new List<string>();

    /// <summary>The scopes of the resource.</summary>
    public IReadOnlyList<Scope> ScopesSupported { get; init; } = new List<Scope>();

    /// <summary>How a token is presented to the resource.</summary>
    public IReadOnlyList<string> BearerMethodsSupported { get; init; } = new List<string>();

    internal static ProtectedResourceMetadata From(JsonElement json) => new ProtectedResourceMetadata
    {
        Resource = OAuthJson.String(json, "resource"),
        AuthorizationServers = OAuthJson.Strings(json, "authorization_servers"),
        ScopesSupported = OAuthJson.Scopes(json, "scopes_supported"),
        BearerMethodsSupported = OAuthJson.Strings(json, "bearer_methods_supported"),
    };
}
