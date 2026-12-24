#nullable enable

using System;
using System.Text.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using JsonConverter = System.Text.Json.Serialization.JsonConverter;
using JsonConverterFactory = System.Text.Json.Serialization.JsonConverterFactory;

namespace TradersPost.Client;

/// <summary>
/// Makes <c>System.Text.Json</c> (the serializer of ASP.NET Core minimal APIs, controllers and <c>HttpClient.GetFromJsonAsync</c>) read and write the models
/// exactly as the SDK does: every model carries this converter, which hands the value to the same Newtonsoft code the SDK itself uses on the wire. The field names
/// (<c>connection_account_id</c>), the omitted and the explicit nulls, the open enums (a value this version does not know is kept) and the <c>oneOf</c> answers
/// therefore come out the same under both serializers, whatever naming policy, <c>JsonSerializerOptions</c> or source-generated context the application sets.
/// </summary>
public sealed class ModelJsonConverter : JsonConverterFactory
{
    // What the SDK writes: a field a model leaves out stays out, a field set to null on purpose is written (that is how a PATCH clears it).
    private static readonly JsonSerializerSettings WriteSettings = new JsonSerializerSettings
    {
        ConstructorHandling = ConstructorHandling.AllowNonPublicDefaultConstructor,
        ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy { OverrideSpecifiedNames = false } },
    };

    // Not what the SDK reads answers with, which ignores nulls: a null an application reads here has to reach the setter, or a PATCH bound from a
    // request body would leave out the field it was to clear.
    private static readonly JsonSerializerSettings ReadSettings = new JsonSerializerSettings(Transport.Settings) { NullValueHandling = NullValueHandling.Include };

    /// <inheritdoc/>
    public override bool CanConvert(Type typeToConvert) => typeToConvert.Namespace == "TradersPost.Model" && !typeToConvert.IsValueType;

    /// <inheritdoc/>
    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        return (JsonConverter)Activator.CreateInstance(typeof(Converter<>).MakeGenericType(typeToConvert))!;
    }

    private sealed class Converter<T> : System.Text.Json.Serialization.JsonConverter<T>
        where T : class
    {
        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);

            return JsonConvert.DeserializeObject<T>(document.RootElement.GetRawText(), ReadSettings);
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            var json = JsonConvert.SerializeObject(value, WriteSettings);

            if (!writer.Options.Indented)
            {
                writer.WriteRawValue(json, skipInputValidation: true);

                return;
            }

            // Raw text is copied as it is, so to be indented it goes through the writer value by value.
            using var document = JsonDocument.Parse(json);
            document.RootElement.WriteTo(writer);
        }
    }
}

/// <summary>Reads and writes the open enums of the models (the structs around the text the API sent) as that text under <c>System.Text.Json</c>, like <see cref="ExtensibleEnumConverter"/> does under Newtonsoft.</summary>
public sealed class ExtensibleEnumJsonConverter : JsonConverterFactory
{
    /// <inheritdoc/>
    public override bool CanConvert(Type typeToConvert) => typeToConvert.IsValueType && typeToConvert.Namespace == "TradersPost.Model" && typeToConvert.GetConstructor(new[] { typeof(string) }) != null;

    /// <inheritdoc/>
    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        return (JsonConverter)Activator.CreateInstance(typeof(Converter<>).MakeGenericType(typeToConvert))!;
    }

    private sealed class Converter<T> : System.Text.Json.Serialization.JsonConverter<T>
        where T : struct
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var text = reader.TokenType == JsonTokenType.String ? reader.GetString() : System.Text.Encoding.UTF8.GetString(reader.ValueSpan);

            return (T)Activator.CreateInstance(typeof(T), text ?? string.Empty)!;
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.ToString());
        }

        public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => this.Read(ref reader, typeToConvert, options);

        public override void WriteAsPropertyName(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WritePropertyName(value.ToString() ?? string.Empty);
    }
}
