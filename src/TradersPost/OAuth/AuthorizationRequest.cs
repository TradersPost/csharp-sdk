#nullable enable

namespace TradersPost.OAuth;

/// <summary>
/// The sign-in page to send the person to, and what to keep until they come back. Keep <see cref="CodeVerifier"/> and <see cref="State"/> where the redirect can find
/// them (a session on the server, never the browser's address).
/// </summary>
public class AuthorizationRequest
{
    /// <summary>An authorization request.</summary>
    /// <param name="url">The page to send the person to.</param>
    /// <param name="state">The state of the request.</param>
    /// <param name="codeVerifier">The secret half of the PKCE pair.</param>
    public AuthorizationRequest(string url, string state, string codeVerifier)
    {
        this.Url = url;
        this.State = state;
        this.CodeVerifier = codeVerifier;
    }

    /// <summary>The page to send the person to.</summary>
    public string Url { get; }

    /// <summary>To be compared with the <c>state</c> of the redirect (<see cref="OAuthClient.ParseCallback"/> does).</summary>
    public string State { get; }

    /// <summary>The secret half of the PKCE pair; <see cref="OAuthClient.ExchangeAsync"/> sends it. It is left out of JSON of this object: keep it on its own.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    public string CodeVerifier { get; }

    /// <summary>Hides the verifier.</summary>
    /// <returns>The address of the page.</returns>
    public override string ToString() => "AuthorizationRequest { Url = " + this.Url + " }";
}
