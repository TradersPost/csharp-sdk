#nullable enable

using System.Collections.Generic;
using System.Text.Json;

namespace TradersPost.OAuth;

/// <summary>Reads the fields of an OAuth answer leniently: a field that is missing or of another type is the empty value.</summary>
internal static class OAuthJson
{
    internal static string String(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    internal static bool Boolean(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    internal static long Long(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;

    /// <summary>A number of seconds that came as an integer, a float or a numeric string; NaN when it is absent, null or of any other type.</summary>
    internal static double Seconds(JsonElement json, string name)
    {
        if (!json.TryGetProperty(name, out var value))
        {
            return double.NaN;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return double.NaN;
    }

    internal static IReadOnlyList<string> Strings(JsonElement json, string name)
    {
        var items = new List<string>();

        if (json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    items.Add(item.GetString() ?? string.Empty);
                }
            }
        }

        return items;
    }

    internal static IReadOnlyList<Scope> Scopes(JsonElement json, string name)
    {
        var scopes = new List<Scope>();

        foreach (var item in Strings(json, name))
        {
            scopes.Add(new Scope(item));
        }

        return scopes;
    }
}
