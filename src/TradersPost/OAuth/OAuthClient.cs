#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TradersPost.OAuth;

/// <summary>
/// The sign-in of an app that acts for other people (OAuth 2.1, authorization code with PKCE): it builds the authorization request, reads the redirect, trades the code for
/// tokens and renews them. It needs no token and no <see cref="TradersPostClient"/>: pass the access token it returns as the <see cref="TradersPostClientOptions.Token"/> of a client.
/// It is safe for concurrent use. It sends no bearer token and follows no redirect: a token request carries a secret and is never repeated at another address.
/// A refusal of an endpoint is an <see cref="OAuthException"/>; a failure to reach the server is a <see cref="TradersPostConnectionException"/> (a <see cref="TradersPostTimeoutException"/> when it took too long).
/// </summary>
public sealed class OAuthClient : IDisposable
{
    /// <summary>The sign-in page of the production API.</summary>
    public const string DefaultAuthorizationUrl = "https://app.traderspost.io/oauth/authorize";

    // An answer of an OAuth endpoint is small: a larger one is not one of theirs.
    private const int BodyLimit = 1 << 20;

    // The longest wait or lifetime taken from an answer (ten years): a hostile number cannot overflow a date.
    private const double MaxSeconds = 315360000;

    // The longest time one request may take (one hour): a larger timeout is lowered to it.
    private const double MaxTimeoutSeconds = 3600;

    private static readonly Regex VerifierPattern = new Regex(@"^[A-Za-z0-9\-._~]{43,128}\z", RegexOptions.CultureInvariant);

    // An absolute address has a scheme (a private-use one such as com.example.app: too); a path alone is not one, though a Unix machine reads "/cb" as a file address.
    private static readonly Regex AbsoluteAddress = new Regex(@"^[A-Za-z][A-Za-z0-9+.\-]*:\S", RegexOptions.CultureInvariant);

    private static readonly Regex ResourceMetadataParameter = new Regex("resource_metadata=\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly string baseUrl;

    private readonly string clientId;

    private readonly string? clientSecret;

    private readonly ClientAuthMethod clientAuth;

    private readonly string? authorizationEndpoint;

    private readonly string? tokenEndpoint;

    private readonly string? registrationEndpoint;

    private readonly TimeSpan timeout;

    private readonly HttpClient httpClient;

    private readonly bool ownsHttpClient;

    /// <summary>
    /// Makes the helpers for an app. They fail with a <see cref="TradersPostConfigurationException"/> for a base URL or an endpoint that is not an <c>https</c> address
    /// (<c>http</c> is allowed for <c>localhost</c>, <c>127.0.0.1</c> and <c>[::1]</c> only), an address with user information or a control, whitespace or backslash character, a timeout that is not positive,
    /// or a secret method without a secret. A timeout above 3600 seconds is lowered to 3600 seconds.
    /// </summary>
    /// <param name="options">The app and the server.</param>
    public OAuthClient(OAuthOptions options)
    {
        if (options == null)
        {
            throw new TradersPostInvalidArgumentException("The options are required.", nameof(options));
        }

        RequireNotBlank(options.BaseUrl, "The base URL of the OAuth helpers");
        RequireNotBlank(options.AuthorizationEndpoint, "The authorization endpoint");
        RequireNotBlank(options.TokenEndpoint, "The token endpoint");
        RequireNotBlank(options.RegistrationEndpoint, "The registration endpoint");

        this.baseUrl = (options.BaseUrl == null ? TradersPostClient.DefaultBaseUrl : options.BaseUrl.Trim()).TrimEnd('/');

        RequireSecure(this.baseUrl, "The base URL of the OAuth helpers");

        if (this.baseUrl.Contains('?') || this.baseUrl.Contains('#'))
        {
            throw new TradersPostConfigurationException("The base URL of the OAuth helpers takes no query and no fragment: the paths of the endpoints are added to it.");
        }

        this.clientId = options.ClientId ?? string.Empty;
        this.clientSecret = string.IsNullOrEmpty(options.ClientSecret) ? null : options.ClientSecret;
        this.clientAuth = options.ClientAuth ?? (this.clientSecret != null ? ClientAuthMethod.ClientSecretPost : ClientAuthMethod.None);

        switch (this.clientAuth)
        {
            case ClientAuthMethod.None:
                break;
            case ClientAuthMethod.ClientSecretPost:
            case ClientAuthMethod.ClientSecretBasic:
                if (this.clientSecret == null)
                {
                    throw new TradersPostConfigurationException("The client authentication method " + this.clientAuth.Wire() + " needs a client secret.");
                }

                break;
            default:
                throw new TradersPostConfigurationException("Unknown client authentication method " + (int)this.clientAuth + ".");
        }

        if (options.Timeout <= TimeSpan.Zero)
        {
            throw new TradersPostConfigurationException("Timeout must be positive (an infinite timeout is not accepted; at most " + MaxTimeoutSeconds.ToString(CultureInfo.InvariantCulture) + " seconds are used).");
        }

        this.timeout = options.Timeout.TotalSeconds > MaxTimeoutSeconds ? TimeSpan.FromSeconds(MaxTimeoutSeconds) : options.Timeout;
        this.authorizationEndpoint = options.AuthorizationEndpoint;
        this.tokenEndpoint = options.TokenEndpoint;
        this.registrationEndpoint = options.RegistrationEndpoint;

        RequireSecureIfSet(this.authorizationEndpoint, "The authorization endpoint");
        RequireSecureIfSet(this.tokenEndpoint, "The token endpoint");
        RequireSecureIfSet(this.registrationEndpoint, "The registration endpoint");

        if (options.HttpClient != null)
        {
            if (!string.IsNullOrWhiteSpace(options.CaCertificateFile))
            {
                throw new TradersPostConfigurationException("CaCertificateFile cannot be combined with HttpClient: set TradersPostTls.TrustCertificateAuthority on the handler of your own HttpClient.");
            }

            this.httpClient = options.HttpClient;
        }
        else
        {
            // Our own handler: no redirect is followed, and the timeout is the one of the options (set per request, not by the HttpClient).
            var handler = new SocketsHttpHandler { AllowAutoRedirect = false };

            if (!string.IsNullOrWhiteSpace(options.CaCertificateFile))
            {
                handler.SslOptions.RemoteCertificateValidationCallback = TradersPostTls.TrustCertificateAuthority(options.CaCertificateFile!);
            }

            this.httpClient = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            this.ownsHttpClient = true;
        }
    }

    /// <summary>A random PKCE code verifier (RFC 7636): 43 characters of the unreserved set, from 32 random bytes.</summary>
    /// <returns>The verifier.</returns>
    public static string NewCodeVerifier() => RandomToken(32);

    /// <summary>The S256 challenge of a verifier: the Base64 URL encoding, without padding, of its SHA-256.</summary>
    /// <param name="verifier">The code verifier.</param>
    /// <returns>The code challenge.</returns>
    public static string CodeChallenge(string verifier)
    {
        if (verifier == null)
        {
            throw new TradersPostInvalidArgumentException("The verifier is required.", nameof(verifier));
        }

        return Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));
    }

    /// <summary>
    /// The <c>resource_metadata</c> of the <c>WWW-Authenticate</c> header of a 401 or 403 (RFC 9728), where a client that knows only the API finds its authorization
    /// server. The header of a failed call is in <see cref="TradersPostApiException.Headers"/> when the server sent it.
    /// </summary>
    /// <param name="wwwAuthenticate">The header.</param>
    /// <returns>The address, null when the header does not carry one.</returns>
    public static string? ResourceMetadataUrl(string? wwwAuthenticate)
    {
        if (string.IsNullOrEmpty(wwwAuthenticate))
        {
            return null;
        }

        var match = ResourceMetadataParameter.Match(wwwAuthenticate);

        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// Reads the address the person came back to and returns the authorization code. It refuses, with an <see cref="OAuthException"/> and before anything else, a redirect whose
    /// state is not the one of the request (<see cref="OAuthException.StateMismatch"/>) or whose <c>iss</c> is not the issuer of the authorization server
    /// (<see cref="OAuthException.IssuerMismatch"/>, RFC 9207); then it throws the server's own refusal (<c>access_denied</c> when the person said no) or, when there is none, returns the code.
    /// The code works once.
    /// </summary>
    /// <param name="callbackUrl">The address the person came back to, a custom scheme such as <c>com.example.app:/oauth2redirect?...</c> included.</param>
    /// <param name="state">The <see cref="AuthorizationRequest.State"/> of the request.</param>
    /// <param name="issuer">The <see cref="OAuthMetadata.Issuer"/> of <see cref="DiscoverAsync"/>.</param>
    /// <returns>The authorization code.</returns>
    public static string ParseCallback(string callbackUrl, string state, string issuer)
    {
        if (string.IsNullOrEmpty(state) || string.IsNullOrEmpty(issuer))
        {
            throw new TradersPostInvalidArgumentException("ParseCallback needs the state of the request and the issuer of the server.", string.IsNullOrEmpty(state) ? nameof(state) : nameof(issuer));
        }

        if (string.IsNullOrWhiteSpace(callbackUrl) || !AbsoluteAddress.IsMatch(callbackUrl)
            || (callbackUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !Uri.TryCreate(callbackUrl, UriKind.Absolute, out _)))
        {
            throw new TradersPostInvalidArgumentException("The redirect is not an address.", nameof(callbackUrl));
        }

        var query = ReadQuery(callbackUrl);

        // A parameter given twice is ambiguous (which one did the server mean?), so it is refused rather than read as its first value.
        if (Count(query, "state") > 1 || !SameSecret(Get(query, "state"), state))
        {
            throw new OAuthException(OAuthException.StateMismatch, "the redirect does not belong to the sign-in that was started, so it was ignored");
        }

        if (Count(query, "iss") > 1 || !SameSecret(Get(query, "iss"), issuer))
        {
            throw new OAuthException(OAuthException.IssuerMismatch, "the redirect came from another authorization server than " + issuer);
        }

        var error = Get(query, "error");

        if (error.Length > 0)
        {
            throw new OAuthException(error, Get(query, "error_description"));
        }

        if (Count(query, "code") > 1)
        {
            throw new OAuthException(OAuthException.MissingCode, "the redirect carries more than one code");
        }

        var code = Get(query, "code");

        if (code.Length == 0)
        {
            throw new OAuthException(OAuthException.MissingCode, "the redirect carries no code");
        }

        return code;
    }

    /// <summary>
    /// Reads the authorization server's description from the API host (<c>/.well-known/oauth-authorization-server</c>). The description must name the address it was read from
    /// as its <c>issuer</c> (RFC 8414), compared exactly with the base URL as the helpers use it (a trailing slash of the base URL is dropped, none is added to the issuer), or it is an <see cref="OAuthException"/> with the code <see cref="OAuthException.BadResponse"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What the server says about itself.</returns>
    public async Task<OAuthMetadata> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var metadata = OAuthMetadata.From(await this.GetJsonAsync(this.baseUrl + "/.well-known/oauth-authorization-server", cancellationToken).ConfigureAwait(false));

        if (!string.Equals(metadata.Issuer, this.baseUrl, StringComparison.Ordinal))
        {
            throw new OAuthException(OAuthException.BadResponse, "the issuer of the metadata (" + (metadata.Issuer.Length == 0 ? "none" : Redact(metadata.Issuer)) + ") is not exactly the address it was read from (" + Redact(this.baseUrl) + ", without a trailing slash)");
        }

        return metadata;
    }

    /// <summary>Reads the API's description as a resource (<c>/.well-known/oauth-protected-resource</c>).</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What the API says about itself.</returns>
    public Task<ProtectedResourceMetadata> ProtectedResourceAsync(CancellationToken cancellationToken = default) =>
        this.ProtectedResourceAtAsync(this.baseUrl + "/.well-known/oauth-protected-resource", cancellationToken);

    /// <summary>Reads it from the address a 401 named (see <see cref="ResourceMetadataUrl"/>).</summary>
    /// <param name="metadataUrl">The address.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What the API says about itself.</returns>
    public async Task<ProtectedResourceMetadata> ProtectedResourceAtAsync(string metadataUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(metadataUrl))
        {
            throw new TradersPostInvalidArgumentException("The address of the metadata is required.", nameof(metadataUrl));
        }

        if (!IsSecure(metadataUrl))
        {
            throw new TradersPostInvalidArgumentException("The address of the metadata must be https (http only for localhost, 127.0.0.1 and [::1]), with no user information and no control, whitespace or backslash character.", nameof(metadataUrl));
        }

        return ProtectedResourceMetadata.From(await this.GetJsonAsync(metadataUrl, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Makes an app (<c>POST /oauth/register</c>), with no login and no review.</summary>
    /// <param name="name">Shown on the approval screen, up to 100 characters (optional).</param>
    /// <param name="redirectUris">1 to 20 addresses: https, http on a loopback host, or a private-use scheme.</param>
    /// <param name="clientAuth"><see cref="ClientAuthMethod.None"/> for a public app (the default) or <see cref="ClientAuthMethod.ClientSecretPost"/> for a confidential one.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The app, with its secret once if it is confidential.</returns>
    public async Task<RegisteredClient> RegisterAsync(string? name, IReadOnlyList<string> redirectUris, ClientAuthMethod clientAuth = ClientAuthMethod.None, CancellationToken cancellationToken = default)
    {
        if (redirectUris == null || redirectUris.Count == 0)
        {
            throw new TradersPostInvalidArgumentException("An app needs at least one redirect URI.", nameof(redirectUris));
        }

        if (clientAuth != ClientAuthMethod.None && clientAuth != ClientAuthMethod.ClientSecretPost)
        {
            throw new TradersPostInvalidArgumentException("An app registers with the client authentication method none or client_secret_post.", nameof(clientAuth));
        }

        using var stream = new MemoryStream();

        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("redirect_uris");

            foreach (var redirect in redirectUris)
            {
                writer.WriteStringValue(redirect);
            }

            writer.WriteEndArray();
            writer.WriteString("token_endpoint_auth_method", clientAuth.Wire());

            if (!string.IsNullOrEmpty(name))
            {
                writer.WriteString("client_name", name);
            }

            writer.WriteEndObject();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, this.registrationEndpoint ?? this.baseUrl + "/oauth/register");
        request.Content = new ByteArrayContent(stream.ToArray());
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        var registered = RegisteredClient.From(await this.SendAsync(request, cancellationToken).ConfigureAwait(false));

        if (registered.ClientId.Length == 0)
        {
            throw new OAuthException(OAuthException.BadResponse, "the registration answer has no client_id");
        }

        return registered;
    }

    /// <summary>
    /// Builds the authorization request with S256 PKCE and a state. It sends nothing. The authorization endpoint is the production page unless the options name another
    /// (<see cref="OAuthOptions.WithMetadata"/>).
    /// </summary>
    /// <param name="redirectUri">Where the person comes back to: one the app registered, exactly.</param>
    /// <param name="scopes">The permissions to ask for. Empty or null asks for the read scopes only (<c>read:account</c>, <c>read:trading</c>); <see cref="Scope.Defaults"/> is a common choice.</param>
    /// <param name="state">Ties the answer to this request. Null makes a random one (the better choice).</param>
    /// <param name="resource">RFC 8707: the API address. The server accepts the production API address with or without a trailing slash, so leave it out unless a server asks.</param>
    /// <returns>The page to send the person to, and the state and the verifier to keep.</returns>
    public AuthorizationRequest NewAuthorizationRequest(string redirectUri, IEnumerable<Scope>? scopes = null, string? state = null, string? resource = null)
    {
        if (this.clientId.Length == 0)
        {
            throw new TradersPostInvalidArgumentException("An authorization request needs the ClientId of the app.", nameof(OAuthOptions.ClientId));
        }

        if (string.IsNullOrEmpty(redirectUri))
        {
            throw new TradersPostInvalidArgumentException("An authorization request needs a redirect URI.", nameof(redirectUri));
        }

        var endpoint = this.authorizationEndpoint;

        if (endpoint == null)
        {
            if (this.baseUrl != TradersPostClient.DefaultBaseUrl)
            {
                throw new TradersPostInvalidArgumentException("Another server than " + TradersPostClient.DefaultBaseUrl + " says where its sign-in page is: use DiscoverAsync and OAuthOptions.WithMetadata.", nameof(OAuthOptions.AuthorizationEndpoint));
            }

            endpoint = DefaultAuthorizationUrl;
        }

        var verifier = NewCodeVerifier();
        var chosenState = string.IsNullOrEmpty(state) ? RandomToken(24) : state!;
        var query = new List<KeyValuePair<string, string>>
        {
            new KeyValuePair<string, string>("response_type", "code"),
            new KeyValuePair<string, string>("client_id", this.clientId),
            new KeyValuePair<string, string>("redirect_uri", redirectUri),
            new KeyValuePair<string, string>("state", chosenState),
            new KeyValuePair<string, string>("code_challenge", CodeChallenge(verifier)),
            new KeyValuePair<string, string>("code_challenge_method", "S256"),
        };

        var joined = scopes == null ? string.Empty : Scope.Join(scopes);

        if (joined.Length > 0)
        {
            query.Add(new KeyValuePair<string, string>("scope", joined));
        }

        if (!string.IsNullOrEmpty(resource))
        {
            query.Add(new KeyValuePair<string, string>("resource", resource!));
        }

        var encoded = new StringBuilder();

        foreach (var pair in query)
        {
            encoded.Append(encoded.Length == 0 ? string.Empty : "&").Append(Uri.EscapeDataString(pair.Key)).Append('=').Append(Uri.EscapeDataString(pair.Value));
        }

        return new AuthorizationRequest(endpoint + (endpoint.Contains('?') ? "&" : "?") + encoded, chosenState, verifier);
    }

    /// <summary>Trades the code for tokens. A code works once: using it again is an <c>invalid_grant</c> that also revokes what it issued.</summary>
    /// <remarks>After a cancellation, a timeout, a connection error or an answer that cannot be used (a 5xx of a proxy, no JSON, too large) the code counts as spent: do not send it again; the person signs in again.</remarks>
    /// <param name="code">The code of <see cref="ParseCallback"/>.</param>
    /// <param name="redirectUri">The one of the authorization request, exactly.</param>
    /// <param name="codeVerifier">The <see cref="AuthorizationRequest.CodeVerifier"/> of the request.</param>
    /// <param name="resource">Optional (RFC 8707), as in the request.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The tokens.</returns>
    public Task<TokenSet> ExchangeAsync(string code, string redirectUri, string codeVerifier, string? resource = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(code))
        {
            throw new TradersPostInvalidArgumentException("An exchange needs the code.", nameof(code));
        }

        if (string.IsNullOrEmpty(redirectUri))
        {
            throw new TradersPostInvalidArgumentException("An exchange needs the redirect URI.", nameof(redirectUri));
        }

        if (codeVerifier == null || !VerifierPattern.IsMatch(codeVerifier))
        {
            throw new TradersPostInvalidArgumentException("The code verifier must be 43 to 128 characters of A-Z a-z 0-9 - . _ ~", nameof(codeVerifier));
        }

        var form = new List<KeyValuePair<string, string>>
        {
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("code", code),
            new KeyValuePair<string, string>("redirect_uri", redirectUri),
            new KeyValuePair<string, string>("code_verifier", codeVerifier),
        };

        if (!string.IsNullOrEmpty(resource))
        {
            form.Add(new KeyValuePair<string, string>("resource", resource!));
        }

        return this.TokenAsync(form, string.Empty, cancellationToken);
    }

    /// <summary>Renews the access token. The refresh token rotates: store the one in the result. A server that answers none keeps the old one valid, so the result carries it.</summary>
    /// <remarks>After a cancellation, a timeout, a connection error or an answer that cannot be used (a 5xx of a proxy, no JSON, too large) the refresh token counts as spent: do not send it again; the person signs in again.</remarks>
    /// <param name="refreshToken">The refresh token of the grant.</param>
    /// <param name="scopes">Asks for fewer scopes than the grant has; the new access token carries only those. A scope the grant never had is an <c>invalid_scope</c>.</param>
    /// <param name="resource">Optional (RFC 8707).</param>
    /// <param name="cancellationToken">Stops the call before anything is sent. Once sent, it does not: the server may already have spent the old refresh token, so the answer is read (within the timeout) and returned. To stop waiting sooner, keep the task and await <c>task.WaitAsync(cancellationToken)</c>.</param>
    /// <returns>The renewed tokens.</returns>
    public Task<TokenSet> RefreshAsync(string refreshToken, IEnumerable<Scope>? scopes = null, string? resource = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(refreshToken))
        {
            throw new TradersPostInvalidArgumentException("A refresh needs the refresh token.", nameof(refreshToken));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<TokenSet>(cancellationToken);
        }

        var form = new List<KeyValuePair<string, string>>
        {
            new KeyValuePair<string, string>("grant_type", "refresh_token"),
            new KeyValuePair<string, string>("refresh_token", refreshToken),
        };

        var joined = scopes == null ? string.Empty : Scope.Join(scopes);

        if (joined.Length > 0)
        {
            form.Add(new KeyValuePair<string, string>("scope", joined));
        }

        if (!string.IsNullOrEmpty(resource))
        {
            form.Add(new KeyValuePair<string, string>("resource", resource!));
        }

        // The refresh token rotates: an answer that is not read loses the new one.
        return this.TokenAsync(form, refreshToken, CancellationToken.None);
    }

    /// <summary>Releases the <see cref="HttpClient"/> the helpers made (one of your own is left alone).</summary>
    public void Dispose()
    {
        if (this.ownsHttpClient)
        {
            this.httpClient.Dispose();
        }
    }

    private static string RandomToken(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    private static string Base64Url(byte[] raw) => Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool SameSecret(string given, string expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));

    private static int Count(List<KeyValuePair<string, string>> query, string name)
    {
        var count = 0;

        foreach (var pair in query)
        {
            if (pair.Key == name)
            {
                count++;
            }
        }

        return count;
    }

    private static string Get(List<KeyValuePair<string, string>> query, string name)
    {
        foreach (var pair in query)
        {
            if (pair.Key == name)
            {
                return pair.Value;
            }
        }

        return string.Empty;
    }

    // The query of any address, a private-use scheme included (which Uri keeps in no structured form): form-encoded, so a plus is a space; the escapes are UTF-8.
    private static List<KeyValuePair<string, string>> ReadQuery(string address)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        var fragment = address.IndexOf('#');
        var end = fragment < 0 ? address.Length : fragment;
        var start = address.IndexOf('?');

        if (start < 0 || start >= end)
        {
            return pairs;
        }

        foreach (var part in address.Substring(start + 1, end - start - 1).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            var name = equals < 0 ? part : part.Substring(0, equals);
            var value = equals < 0 ? string.Empty : part.Substring(equals + 1);
            pairs.Add(new KeyValuePair<string, string>(Decode(name), Decode(value)));
        }

        return pairs;
    }

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    // The application/x-www-form-urlencoded encoding RFC 6749 asks for the Basic credentials: a space is +, only A-Z a-z 0-9 - . _ ~ stay, every other UTF-8 byte is %XX.
    private static string FormEscape(string value)
    {
        var encoded = new StringBuilder();

        foreach (var octet in Encoding.UTF8.GetBytes(value))
        {
            var character = (char)octet;

            if (octet < 0x80 && (char.IsAsciiLetterOrDigit(character) || character == '-' || character == '.' || character == '_' || character == '~'))
            {
                encoded.Append(character);
            }
            else if (octet == ' ')
            {
                encoded.Append('+');
            }
            else
            {
                encoded.Append('%').Append(octet.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return encoded.ToString();
    }

    private static bool IsSecure(string address)
    {
        if (HasForbiddenCharacter(address) || !Uri.TryCreate(address, UriKind.Absolute, out var parsed) || parsed.Host.Length == 0 || parsed.UserInfo.Length > 0)
        {
            return false;
        }

        if (parsed.Scheme == Uri.UriSchemeHttps)
        {
            return true;
        }

        var host = parsed.Host.ToLowerInvariant();

        return parsed.Scheme == Uri.UriSchemeHttp && (host == "localhost" || host == "127.0.0.1" || host == "[::1]");
    }

    // A control or whitespace character or a backslash: some parsers read such an address another way than the one that sends the request.
    internal static bool HasForbiddenCharacter(string address)
    {
        foreach (var character in address)
        {
            if (character <= ' ' || character == '\x7f' || character == '\\')
            {
                return true;
            }
        }

        return false;
    }

    // The address without its user information, for any text that is shown.
    internal static string Redact(string address) => Regex.Replace(address, @"(?<=//)[^/?#]*@", string.Empty);

    private static void RequireNotBlank(string? address, string what)
    {
        if (address != null && string.IsNullOrWhiteSpace(address))
        {
            throw new TradersPostConfigurationException(what + " is empty: leave it null to use the default.");
        }
    }

    internal static void RequireSecureIfSet(string? address, string what)
    {
        if (!string.IsNullOrEmpty(address))
        {
            RequireSecure(address, what);
        }
    }

    internal static void RequireSecure(string address, string what)
    {
        if (!IsSecure(address))
        {
            throw new TradersPostConfigurationException(what + " must be an https address (http only for localhost, 127.0.0.1 and [::1]), with no user information and no control, whitespace or backslash character.");
        }
    }

    private async Task<TokenSet> TokenAsync(List<KeyValuePair<string, string>> form, string previousRefresh, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, this.tokenEndpoint ?? this.baseUrl + "/oauth/token");

        switch (this.clientAuth)
        {
            case ClientAuthMethod.ClientSecretBasic:
                // The id is in the Basic header, and Basic and a secret in the body are never both.
                request.Headers.TryAddWithoutValidation("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(FormEscape(this.clientId) + ":" + FormEscape(this.clientSecret!))));
                break;
            case ClientAuthMethod.ClientSecretPost:
                form.Add(new KeyValuePair<string, string>("client_id", this.clientId));
                form.Add(new KeyValuePair<string, string>("client_secret", this.clientSecret!));
                break;
            default:
                form.Add(new KeyValuePair<string, string>("client_id", this.clientId));
                break;
        }

        request.Content = new FormUrlEncodedContent(form);

        var answer = await this.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var accessToken = OAuthJson.String(answer, "access_token");

        if (accessToken.Length == 0)
        {
            throw new OAuthException(OAuthException.BadResponse, "the token answer has no access_token", 200);
        }

        // Only a bearer token is handled; an answer that does not say is taken for one.
        var tokenType = OAuthJson.String(answer, "token_type");

        if (tokenType.Length > 0 && !string.Equals(tokenType, "bearer", StringComparison.OrdinalIgnoreCase))
        {
            throw new OAuthException(OAuthException.BadResponse, "the token answer is for a " + tokenType + " token, and only bearer tokens are handled", 200);
        }

        var refresh = OAuthJson.String(answer, "refresh_token");
        var expiresIn = OAuthJson.Seconds(answer, "expires_in");

        return new TokenSet(
            accessToken,
            tokenType.Length == 0 ? "Bearer" : tokenType,
            refresh.Length == 0 ? previousRefresh : refresh,
            Scope.Split(OAuthJson.String(answer, "scope")),
            ExpiryOf(expiresIn));
    }

    // A lifetime of zero or less is a token that is already expired; only an absent or unreadable one (NaN) means no expiry.
    private static DateTimeOffset? ExpiryOf(double expiresIn)
    {
        if (double.IsNaN(expiresIn))
        {
            return null;
        }

        return expiresIn <= 0 ? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow.AddSeconds(Math.Min(expiresIn, MaxSeconds));
    }

    private async Task<JsonElement> GetJsonAsync(string target, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out _))
        {
            throw new TradersPostInvalidArgumentException("The address of the request is not an address.", nameof(target));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, target);

        return await this.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    // Sends the request without a bearer token and reads an answer of 2xx as a JSON object and any other as an OAuthException.
    private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Host and port only: an address never gets to print its user information.
        var host = request.RequestUri!.Authority;

        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "traderspost-dotnet/" + TradersPostClient.Version);

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        attempt.CancelAfter(this.timeout);

        int status;
        string? retryAfter;
        string? challenge;
        byte[] body;
        bool tooLarge;

        try
        {
            using var response = await this.httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token).ConfigureAwait(false);

            status = (int)response.StatusCode;
            retryAfter = FirstHeader(response, "Retry-After");
            challenge = FirstHeader(response, "WWW-Authenticate");
            (body, tooLarge) = await ReadBodyAsync(response, attempt.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TradersPostTimeoutException("The OAuth request to " + host + " did not finish in time.", exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or InvalidOperationException)
        {
            throw new TradersPostConnectionException("The OAuth request to " + host + " failed: " + exception.Message, exception);
        }

        if (tooLarge)
        {
            throw new OAuthException(OAuthException.BadResponse, "the answer of " + host + " is larger than " + BodyLimit.ToString(CultureInfo.InvariantCulture) + " bytes", status, TradersPostApiException.ParseRetryAfter(retryAfter), challenge);
        }

        JsonDocument? document = null;

        try
        {
            try
            {
                document = body.Length == 0 ? null : JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                document = null;
            }

            var root = document?.RootElement;

            if (status < 200 || status >= 300)
            {
                var code = root is { ValueKind: JsonValueKind.Object } error ? OAuthJson.String(error, "error") : string.Empty;

                if (code.Length > 0)
                {
                    throw new OAuthException(code, OAuthJson.String(root!.Value, "error_description"), status, TradersPostApiException.ParseRetryAfter(retryAfter), challenge);
                }

                throw new OAuthException(OAuthException.BadResponse, host + " answered " + status.ToString(CultureInfo.InvariantCulture) + " with no OAuth error", status, TradersPostApiException.ParseRetryAfter(retryAfter), challenge);
            }

            if (root is { ValueKind: JsonValueKind.Object } success)
            {
                // The element belongs to the document, which is disposed here: hand out a copy.
                return success.Clone();
            }

            throw new OAuthException(OAuthException.BadResponse, "the answer of " + host + " is not a JSON object", status);
        }
        finally
        {
            document?.Dispose();
        }
    }

    private static string? FirstHeader(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out var values))
        {
            foreach (var value in values)
            {
                return value;
            }
        }

        return null;
    }

    // An object that was cut anywhere does not parse.
    private static bool IsWhole(MemoryStream body)
    {
        try
        {
            using var document = JsonDocument.Parse(body.ToArray());

            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Reads at most the limit; a longer answer is reported, not truncated into something that could parse.
    private static async Task<(byte[] Body, bool TooLarge)> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var collected = new MemoryStream();
        var buffer = new byte[8192];

        while (true)
        {
            int read;

            try
            {
                read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (response.IsSuccessStatusCode && (exception is HttpRequestException or IOException or OperationCanceledException) && IsWhole(collected))
            {
                // The answer was whole before the connection broke: the server has spent the old token, so the new ones are not thrown away.
                return (collected.ToArray(), false);
            }

            if (read == 0)
            {
                return (collected.ToArray(), false);
            }

            if (collected.Length + read > BodyLimit)
            {
                return (Array.Empty<byte>(), true);
            }

            collected.Write(buffer, 0, read);
        }
    }
}
