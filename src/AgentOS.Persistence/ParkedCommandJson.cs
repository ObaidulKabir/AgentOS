using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AgentOS.Abstractions;

namespace AgentOS.Persistence;

/// <summary>Private storage format. Only domain payloads from Abstractions can be deserialized.</summary>
internal static class ParkedCommandJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                info =>
                {
                    if (info.Type != typeof(CommandPayload))
                        return;

                    var polymorphism = new JsonPolymorphismOptions { TypeDiscriminatorPropertyName = "payloadKind" };
                    foreach (var type in typeof(CommandPayload).Assembly.GetTypes()
                        .Where(type => type.IsSealed && typeof(CommandPayload).IsAssignableFrom(type)))
                    {
                        polymorphism.DerivedTypes.Add(new JsonDerivedType(type, type.Name));
                    }

                    info.PolymorphismOptions = polymorphism;
                },
            },
        },
    };

    public static string Write(CommandEnvelope command) => JsonSerializer.Serialize(command, Options);

    public static CommandEnvelope Read(string json) => JsonSerializer.Deserialize<CommandEnvelope>(json, Options)
        ?? throw new JsonException("The stored parked command is missing.");
}
