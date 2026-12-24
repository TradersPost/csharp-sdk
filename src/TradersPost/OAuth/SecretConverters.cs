#nullable enable

using System;
using System.Text.Json;

namespace TradersPost.OAuth;

/// <summary>A secret that is read from JSON (a settings file) and written as null, for System.Text.Json.</summary>
internal sealed class SecretSystemTextJsonConverter : System.Text.Json.Serialization.JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) => writer.WriteNullValue();
}

/// <summary>A secret that is read from JSON and written as null, for Newtonsoft.Json.</summary>
internal sealed class SecretNewtonsoftConverter : Newtonsoft.Json.JsonConverter
{
    public override bool CanConvert(Type objectType) => objectType == typeof(string);

    public override object? ReadJson(Newtonsoft.Json.JsonReader reader, Type objectType, object? existingValue, Newtonsoft.Json.JsonSerializer serializer) => reader.Value?.ToString();

    public override void WriteJson(Newtonsoft.Json.JsonWriter writer, object? value, Newtonsoft.Json.JsonSerializer serializer) => writer.WriteNull();
}
