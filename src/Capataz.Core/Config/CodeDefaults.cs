using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Capataz.Core.Config;

/// <summary>The defaults compiled into the code, as the same <c>{"Capataz": {...}}</c> shape the config layers use.</summary>
public static class CodeDefaults
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { DropReadOnly } },
    };

    public static JsonObject Build()
    {
        var node = JsonSerializer.SerializeToNode(new CapatazOptions(), Options) as JsonObject ?? new JsonObject();
        return new JsonObject { [CapatazOptions.Section] = node };
    }

    private static void DropReadOnly(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object)
            return;
        for (var i = info.Properties.Count - 1; i >= 0; i--)
        {
            if (info.Properties[i].Set is null)
                info.Properties.RemoveAt(i);
        }
    }
}
