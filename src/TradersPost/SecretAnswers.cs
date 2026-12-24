#nullable enable

using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using TradersPost.Model;

namespace TradersPost;

/// <summary>
/// The operations whose successful answer holds a secret, a webhook address or a stream ticket: no error keeps the body of such an answer.
/// (The token answers of OAuth are never kept either.)
/// </summary>
internal static class SecretAnswers
{
    /// <summary>Whether the operation that is answered with this type holds a secret.</summary>
    internal static bool Holds(System.Type answer) => answer == typeof(WebhookUrl) || answer == typeof(StrategiesWebhookRotateOutcome) || answer == typeof(StreamingSession);

    /// <summary>
    /// A rotation that was not a dry run has to answer the new address. That of a repeated key leaves it out, as the API keeps no secret, and any
    /// answer without one is the same error: never a success.
    /// </summary>
    internal static void RequireUrl(JToken? result, IReadOnlyDictionary<string, IReadOnlyList<string>> headers, int status)
    {
        // Anything that is no object is left to be refused as an answer that cannot be read.
        if (result != null && result.Type is not (JTokenType.Object or JTokenType.Null))
        {
            return;
        }

        var written = result as JObject;

        if (written?["url"] is { Type: JTokenType.String } url && !string.IsNullOrEmpty((string?)url))
        {
            return;
        }

        var applied = written?["applied"] is { Type: JTokenType.Boolean } flag && (bool)flag
            || headers.TryGetValue("Idempotent-Replayed", out var replayed) && replayed.Count > 0 && string.Equals(replayed[0], "true", System.StringComparison.OrdinalIgnoreCase);

        throw TradersPostApiException.SecretNotReplayed(status, headers, applied);
    }
}
