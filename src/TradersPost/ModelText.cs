#nullable enable

using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace TradersPost;

/// <summary>
/// What <c>ToString()</c> of a model gives: its JSON, with the two secrets the API answers masked wherever they are nested, so that a logged model
/// does not let its reader send signals (the webhook address) or open a stream (the ticket). The properties and <c>ToJson()</c> still give them.
/// </summary>
internal static class ModelText
{
    private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings { ContractResolver = new Masking() };

    internal static string Of(object model) => JsonConvert.SerializeObject(model, Settings);

    private sealed class Masking : DefaultContractResolver
    {
        protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization memberSerialization)
        {
            var property = base.CreateProperty(member, memberSerialization);

            if (member.DeclaringType == typeof(Model.WebhookUrl) && property.PropertyName == "url" || member.DeclaringType == typeof(Model.StreamingEndpoint) && property.PropertyName == "ticket")
            {
                property.ValueProvider = new Masked();
                property.Converter = null;
            }

            return property;
        }
    }

    private sealed class Masked : IValueProvider
    {
        public object? GetValue(object target) => "***";

        public void SetValue(object target, object? value)
        {
        }
    }
}
