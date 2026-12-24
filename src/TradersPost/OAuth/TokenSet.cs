#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;

namespace TradersPost.OAuth;

/// <summary>
/// What the token endpoint gives: store it, and use <see cref="AccessToken"/> as the <see cref="TradersPostClientOptions.Token"/> of a client. To keep it between runs store the access token, the refresh token,
/// <see cref="ExpiresAt"/> and the scopes yourself and rebuild the set with the constructor.
/// </summary>
public class TokenSet
{
    /// <summary>A set of tokens.</summary>
    /// <param name="accessToken">The access token.</param>
    /// <param name="tokenType">The type of the token, <c>Bearer</c>.</param>
    /// <param name="refreshToken">The refresh token, empty when the grant has none.</param>
    /// <param name="scopes">What the token may do.</param>
    /// <param name="expiresAt">When the access token stops working, null when the server did not say.</param>
    public TokenSet(string accessToken, string tokenType, string refreshToken, IReadOnlyList<Scope> scopes, DateTimeOffset? expiresAt)
    {
        this.AccessToken = accessToken;
        this.TokenType = tokenType;
        this.RefreshToken = refreshToken;
        this.Scopes = scopes;
        this.ExpiresAt = expiresAt;
    }

    /// <summary>The access token. Left out when the set is turned into JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    public string AccessToken { get; }

    /// <summary>The type of the token: <c>Bearer</c>.</summary>
    public string TokenType { get; }

    /// <summary>Renews the access token; it is replaced at each renewal, so store the new one. Empty when the grant has none. Left out when the set is turned into JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    public string RefreshToken { get; }

    /// <summary>What the token may do, which can be less than was asked.</summary>
    public IReadOnlyList<Scope> Scopes { get; }

    /// <summary>When the access token stops working, from the time of the answer (null when the server did not say).</summary>
    public DateTimeOffset? ExpiresAt { get; }

    /// <summary>Says whether the access token is past <see cref="ExpiresAt"/>, or will be within the margin: renew before a call, not after the 401.</summary>
    /// <param name="margin">How early to say yes.</param>
    /// <returns>Whether to renew.</returns>
    public bool Expired(TimeSpan margin = default) => this.ExpiresAt is { } at && margin > at - DateTimeOffset.UtcNow;

    /// <summary>Hides the tokens.</summary>
    /// <returns>The scopes and the expiry.</returns>
    public override string ToString() =>
        "TokenSet { Scopes = [" + Scope.Join(this.Scopes) + "], ExpiresAt = " + (this.ExpiresAt?.ToString("o", CultureInfo.InvariantCulture) ?? "unknown") + " }";
}
