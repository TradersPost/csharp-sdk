#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace TradersPost.OAuth;

/// <summary>
/// The JSON an app hosts at its own https address to use that address as its client id, with no registration (<see cref="OAuthMetadata.ClientIdMetadataDocumentSupported"/>).
/// The server fetches it when someone first approves the app. It is always a public app.
/// </summary>
public class ClientMetadataDocument
{
    private const int MaxLength = 100;

    private const int MaxRedirectLength = 2048;

    // The schemes a browser runs or loads itself: they never reach an app (the server refuses them as redirect addresses).
    private static readonly string[] BrowserSchemes = { "javascript", "vbscript", "data", "blob", "file", "filesystem", "about", "ftp", "ws", "wss" };

    /// <summary>The address the document is served from: https, a path, no query, fragment, user information or dot segment, at most 100 characters (the server refuses any other).</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>Shown on the approval screen, at most 100 characters.</summary>
    public string ClientName { get; set; } = string.Empty;

    /// <summary>1 to 20 redirect addresses: https, http on a loopback host (<c>localhost</c>, <c>127.0.0.1</c>, <c>[::1]</c>), or a private-use scheme such as <c>com.example.app:/oauth2redirect</c>.</summary>
    public IReadOnlyList<string> RedirectUris { get; set; } = new List<string>();

    /// <summary>The home page of the app (optional).</summary>
    public string? ClientUri { get; set; }

    /// <summary>The logo of the app (optional).</summary>
    public string? LogoUri { get; set; }

    /// <summary>Validates the document and writes it with the fixed fields a public app has.</summary>
    /// <returns>The JSON to serve at <see cref="ClientId"/>.</returns>
    public string ToJson()
    {
        AssertDocumentAddress(this.ClientId);

        if (string.IsNullOrWhiteSpace(this.ClientName) || Encoding.UTF8.GetByteCount(this.ClientName) > MaxLength)
        {
            throw new TradersPostInvalidArgumentException("A client metadata document needs a client_name of at most 100 characters.", nameof(this.ClientName));
        }

        if (this.RedirectUris == null || this.RedirectUris.Count < 1 || this.RedirectUris.Count > 20)
        {
            throw new TradersPostInvalidArgumentException("A client metadata document needs 1 to 20 redirect_uris.", nameof(this.RedirectUris));
        }

        foreach (var redirect in this.RedirectUris)
        {
            var problem = RedirectProblem(redirect);

            if (problem != null)
            {
                throw new TradersPostInvalidArgumentException(problem, nameof(this.RedirectUris));
            }
        }

        using var stream = new MemoryStream();

        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("client_id", this.ClientId);
            writer.WriteString("client_name", this.ClientName);
            writer.WriteStartArray("redirect_uris");

            foreach (var redirect in this.RedirectUris)
            {
                writer.WriteStringValue(redirect);
            }

            writer.WriteEndArray();

            if (!string.IsNullOrEmpty(this.ClientUri))
            {
                writer.WriteString("client_uri", this.ClientUri);
            }

            if (!string.IsNullOrEmpty(this.LogoUri))
            {
                writer.WriteString("logo_uri", this.LogoUri);
            }

            writer.WriteStartArray("grant_types");
            writer.WriteStringValue("authorization_code");
            writer.WriteStringValue("refresh_token");
            writer.WriteEndArray();
            writer.WriteStartArray("response_types");
            writer.WriteStringValue("code");
            writer.WriteEndArray();
            writer.WriteString("token_endpoint_auth_method", ClientAuthMethod.None.Wire());
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // The same rules as the server (ClientMetadata::assertDocumentUri), read from the text as written: System.Uri would fold a dot segment away before it could be seen.
    private static void AssertDocumentAddress(string clientId)
    {
        const string Message = "The client id of a client metadata document is the https address it is served from: a host and a path, no query, fragment, user information or dot segment, at most 100 characters.";

        if (string.IsNullOrEmpty(clientId) || Encoding.UTF8.GetByteCount(clientId) > MaxLength || OAuthClient.HasForbiddenCharacter(clientId) || clientId.IndexOfAny(new[] { '?', '#' }) >= 0)
        {
            throw new TradersPostInvalidArgumentException(Message, nameof(ClientId));
        }

        if (!clientId.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new TradersPostInvalidArgumentException(Message, nameof(ClientId));
        }

        var rest = clientId.Substring("https://".Length);
        var slash = rest.IndexOf('/');
        var authority = slash < 0 ? rest : rest.Substring(0, slash);
        var path = slash < 0 ? string.Empty : rest.Substring(slash);

        if (authority.Length == 0 || authority.Contains('@') || path.Length == 0 || !Uri.TryCreate(clientId, UriKind.Absolute, out var parsed) || parsed.Host.Length == 0)
        {
            throw new TradersPostInvalidArgumentException(Message, nameof(ClientId));
        }

        foreach (var segment in path.Split('/'))
        {
            var decoded = Uri.UnescapeDataString(segment);

            if (decoded == "." || decoded == "..")
            {
                throw new TradersPostInvalidArgumentException(Message, nameof(ClientId));
            }
        }
    }

    // The redirect policy of the server (RedirectUriPolicy): https, http on a loopback host, or a private-use scheme (a reverse domain name) with a path.
    private static string? RedirectProblem(string? redirect)
    {
        const string Unusable = "Each redirect URI must be https, http on a loopback host, or a private-use scheme such as com.example.app:/oauth2redirect, with no user information and no fragment.";

        if (string.IsNullOrEmpty(redirect) || redirect.Length > MaxRedirectLength || OAuthClient.HasForbiddenCharacter(redirect))
        {
            return Unusable;
        }

        var colon = redirect.IndexOf(':');

        if (colon < 1 || !System.Text.RegularExpressions.Regex.IsMatch(redirect.Substring(0, colon), "^[A-Za-z][A-Za-z0-9+.\\-]*$"))
        {
            return Unusable;
        }

        var scheme = redirect.Substring(0, colon).ToLowerInvariant();
        var rest = redirect.Substring(colon + 1);

        if (redirect.IndexOf('#') >= 0)
        {
            return Unusable;
        }

        var question = rest.IndexOf('?');
        var hierarchical = question < 0 ? rest : rest.Substring(0, question);
        var host = string.Empty;
        var path = hierarchical;

        if (hierarchical.StartsWith("//", StringComparison.Ordinal))
        {
            var slash = hierarchical.IndexOf('/', 2);
            var authority = slash < 0 ? hierarchical.Substring(2) : hierarchical.Substring(2, slash - 2);
            path = slash < 0 ? string.Empty : hierarchical.Substring(slash);

            if (authority.Contains('@'))
            {
                return Unusable;
            }

            host = HostOf(authority);
        }

        if (host.Length == 0)
        {
            // No host: only a private-use scheme (a reverse domain name) with a path.
            return scheme == "http" || scheme == "https" || Array.IndexOf(BrowserSchemes, scheme) >= 0 || !scheme.Contains('.') || path.Length == 0 ? Unusable : null;
        }

        if (scheme == "http")
        {
            return host == "localhost" || host == "127.0.0.1" || host == "::1" ? null : "A redirect URI may use http only for loopback hosts (localhost, 127.0.0.1, [::1]).";
        }

        return Array.IndexOf(BrowserSchemes, scheme) >= 0 ? Unusable : null;
    }

    private static string HostOf(string authority)
    {
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');

            return (close < 0 ? authority.Substring(1) : authority.Substring(1, close - 1)).ToLowerInvariant();
        }

        var colon = authority.LastIndexOf(':');

        return (colon < 0 ? authority : authority.Substring(0, colon)).ToLowerInvariant();
    }
}
