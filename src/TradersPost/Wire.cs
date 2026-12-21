#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TradersPost;

/// <summary>Writes the values of a call as the API reads them.</summary>
internal static class Wire
{
    /// <summary>A comma separated list (<c>symbols=AAPL,MSFT</c>); null for no list. An empty list is sent as an empty value, which the API refuses.</summary>
    internal static string? List(IEnumerable<string>? values)
    {
        return values == null ? null : string.Join(",", values.Select(value => value.Trim()));
    }

    /// <summary>An RFC 3339 time (<c>2026-01-31T09:30:00-05:00</c>).</summary>
    internal static string? Time(DateTimeOffset? value)
    {
        return value?.ToString("yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture);
    }
}
