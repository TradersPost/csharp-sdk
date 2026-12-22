#nullable enable

using System;

namespace TradersPost.OAuth;

/// <summary>
/// What the OAuth helpers throw when an endpoint refuses the request (RFC 6749 section 5.2: <see cref="Code"/> is <c>invalid_grant</c>, <c>invalid_client</c>,
/// <c>invalid_scope</c>, <c>invalid_target</c>, <c>temporarily_unavailable</c>...), when the person refused the approval (<c>access_denied</c> on the redirect), or
/// when the redirect is not the answer to this request (<see cref="StateMismatch"/>, <see cref="IssuerMismatch"/>). It is not a <see cref="TradersPostApiException"/>:
/// the API of the resources did not answer. A failure to reach the server is not one either: it is a <see cref="TradersPostConnectionException"/>.
/// </summary>
public class OAuthException : TradersPostException
{
    /// <summary>A redirect whose state is not the one of the authorization request: it belongs to another sign-in, so its code is not used.</summary>
    public const string StateMismatch = "state_mismatch";

    /// <summary>A redirect from another authorization server than the one asked (RFC 9207), or with no issuer.</summary>
    public const string IssuerMismatch = "issuer_mismatch";

    /// <summary>A redirect that carries neither a code nor an error.</summary>
    public const string MissingCode = "missing_code";

    /// <summary>An answer of an OAuth endpoint that is not the JSON the standard describes.</summary>
    public const string BadResponse = "bad_response";

    /// <summary>A refusal of an OAuth step.</summary>
    /// <param name="code">The <c>error</c> of the answer.</param>
    /// <param name="description">The <c>error_description</c>, for a person to read.</param>
    /// <param name="status">The HTTP status of the answer, 0 for an error found on a redirect.</param>
    /// <param name="retryAfter">How long the server asked to wait, null when it did not say.</param>
    /// <param name="challenge">The <c>WWW-Authenticate</c> header of the answer.</param>
    public OAuthException(string code, string? description = null, int status = 0, TimeSpan? retryAfter = null, string? challenge = null)
        : base(Describe(code, description, status))
    {
        this.Code = code;
        this.Description = description ?? string.Empty;
        this.Status = status;
        this.RetryAfter = retryAfter;
        this.Challenge = challenge;

        // A 429 did not spend the code or the refresh token: repeat it after the wait. Any other refusal is final.
        this.Retryable = status == 429;
    }

    /// <summary>The <c>error</c> of the answer, or one of <see cref="StateMismatch"/>, <see cref="IssuerMismatch"/>, <see cref="MissingCode"/>, <see cref="BadResponse"/> that the client itself finds.</summary>
    public string Code { get; }

    /// <summary>The <c>error_description</c>, for a person to read (empty when there is none).</summary>
    public string Description { get; }

    /// <summary>The HTTP status of the answer, 0 for an error found on a redirect.</summary>
    public int Status { get; }

    /// <summary>How long the server asked to wait (the 429 of the token endpoint), null when it did not say.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>The <c>WWW-Authenticate</c> header of the answer, which names the scheme a client must authenticate with; null when there was none.</summary>
    public string? Challenge { get; }

    private static string Describe(string code, string? description, int status)
    {
        var message = "traderspost: oauth " + code;

        if (!string.IsNullOrEmpty(description))
        {
            message += ": " + description;
        }

        if (status != 0)
        {
            message += " (HTTP " + status + ")";
        }

        return message;
    }
}
