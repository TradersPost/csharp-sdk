#nullable enable

using System;

namespace TradersPost;

/// <summary>Reads the ids the methods take as text (an id is a string everywhere in the SDK, as it is in the models and on the wire).</summary>
internal static class Ids
{
    internal static Guid Required(string? value, string name)
    {
        if (value == null)
        {
            throw new TradersPostInvalidArgumentException("The argument " + name + " is required.", name);
        }

        return Guid.TryParse(value, out var id) ? id : throw new TradersPostInvalidArgumentException("\"" + value + "\" is not an id: an id looks like 5b1f0c3e-6d2a-4e8b-9a47-0c1d2e3f4a5b.", name);
    }

    internal static Guid? Optional(string? value, string name)
    {
        return value == null ? null : Required(value, name);
    }
}
