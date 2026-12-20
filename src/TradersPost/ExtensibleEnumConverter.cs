#nullable enable

using System;
using System.Collections.Concurrent;
using System.Globalization;
using Newtonsoft.Json;

namespace TradersPost.Client;

/// <summary>
/// Reads and writes the open enums of the models (a struct around the text the API sent): a value that this version does not know is
/// kept as it is, so a value the API adds later never fails a call.
/// </summary>
internal sealed class ExtensibleEnumConverter : JsonConverter
{
    private static readonly ConcurrentDictionary<Type, Func<string, object>> Factories = new ConcurrentDictionary<Type, Func<string, object>>();

    public override bool CanConvert(Type objectType)
    {
        var type = Nullable.GetUnderlyingType(objectType) ?? objectType;

        return type.IsValueType && type.GetConstructor(new[] { typeof(string) }) != null;
    }

    public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
    {
        if (reader.TokenType == JsonToken.Null)
        {
            return null;
        }

        var type = Nullable.GetUnderlyingType(objectType) ?? objectType;
        var text = Convert.ToString(reader.Value, CultureInfo.InvariantCulture) ?? string.Empty;
        var make = Factories.GetOrAdd(type, static key => text => Activator.CreateInstance(key, text)!);

        return make(text);
    }

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
    {
        if (value == null)
        {
            writer.WriteNull();

            return;
        }

        writer.WriteValue(value.ToString());
    }
}
