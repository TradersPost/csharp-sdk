#nullable enable

using System;
using System.Globalization;

namespace TradersPost;

/// <summary>Writes and reads the decimal amounts of the API, which are strings on the wire (a decimal never loses a digit on its way, a double does).</summary>
internal static class Decimals
{
    /// <summary>The exact plain decimal string of a value: the digits it has, never scientific notation, and zero without a sign.</summary>
    internal static string? Format(decimal? value)
    {
        if (value == null)
        {
            return null;
        }

        return value.Value == 0m ? "0" : value.Value.ToString(CultureInfo.InvariantCulture);
    }

    internal static decimal Parse(string value)
    {
        return decimal.Parse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
    }
}
