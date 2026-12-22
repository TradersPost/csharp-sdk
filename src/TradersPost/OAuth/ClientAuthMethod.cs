#nullable enable

namespace TradersPost.OAuth;

/// <summary>How a confidential app proves itself at the token endpoint.</summary>
public enum ClientAuthMethod
{
    /// <summary>A public app: it sends only its client id and relies on PKCE.</summary>
    None,

    /// <summary>Sends <c>client_id</c> and <c>client_secret</c> in the body of the token request (<c>client_secret_post</c>).</summary>
    ClientSecretPost,

    /// <summary>Sends them as HTTP Basic: the form-encoded id and secret, joined by a colon, in Base64 (<c>client_secret_basic</c>).</summary>
    ClientSecretBasic,
}

internal static class ClientAuthMethods
{
    internal static string Wire(this ClientAuthMethod method) => method switch
    {
        ClientAuthMethod.ClientSecretPost => "client_secret_post",
        ClientAuthMethod.ClientSecretBasic => "client_secret_basic",
        _ => "none",
    };
}
