using System.Reflection;
using System.Text.Json.Nodes;
using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Workers;
using Microsoft.Extensions.Configuration;

namespace Capataz.Tests;

/// <summary>Guards config/base.json: it holds only project policy, never a key the code does not know or a value the code already has.</summary>
public class BaseConfigPolicyTests
{
    private static string BasePath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Capataz.sln")))
            dir = dir.Parent;
        Assert.True(dir is not null, "Capataz.sln not found above the test directory.");
        return Path.Combine(dir!.FullName, "config", "base.json");
    }

    private static void Leaves(JsonNode? node, string path, List<(string Path, JsonNode Value)> into)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj)
                    Leaves(child, path.Length == 0 ? key : path + ":" + key, into);
                break;
            case null:
                break;
            default:
                into.Add((path, node));
                break;
        }
    }

    private static JsonNode? Find(JsonNode? node, string[] parts)
    {
        foreach (var part in parts)
        {
            if (node is not JsonObject obj)
                return null;
            var hit = obj.FirstOrDefault(p => string.Equals(p.Key, part, StringComparison.OrdinalIgnoreCase));
            if (hit.Key is null)
                return null;
            node = hit.Value;
        }
        return node;
    }

    [Fact]
    public void Base_has_no_key_unknown_to_the_options()
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(BasePath(), optional: false).Build();
        var ex = Record.Exception(() => configuration.GetSection(CapatazOptions.Section)
            .Bind(new CapatazOptions(), o => o.ErrorOnUnknownConfiguration = true));
        Assert.True(ex is null, "base.json has a key that CapatazOptions does not have: " + ex?.Message);
    }

    [Fact]
    public void Base_holds_no_value_equal_to_the_code_default()
    {
        var baseJson = JsonNode.Parse(File.ReadAllText(BasePath()), documentOptions: new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip })!;
        var code = CodeDefaults.Build();
        var leaves = new List<(string Path, JsonNode Value)>();
        Leaves(baseJson, "", leaves);
        Assert.NotEmpty(leaves);

        var redundant = new List<string>();
        foreach (var (path, value) in leaves)
        {
            var parts = path.Split(':');
            if (parts.Length == 4 && string.Equals(parts[1], "Workers", StringComparison.OrdinalIgnoreCase))
            {
                var entry = WorkerDefaults.Resolve(parts[2], new CapatazOptions());
                var prop = typeof(WorkerEntry).GetProperty(parts[3], BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop is not null && value is JsonValue v && Equal(prop.GetValue(entry), v))
                    redundant.Add(path);
                continue;
            }

            var current = Find(code, parts);
            if (current is not null && JsonNode.DeepEquals(current, value))
                redundant.Add(path);
        }

        Assert.True(redundant.Count == 0,
            "base.json repeats the code default (remove it from base.json): " + string.Join(", ", redundant));
    }

    private static bool Equal(object? actual, JsonValue value) => actual switch
    {
        null => false,
        bool b => value.TryGetValue<bool>(out var x) && x == b,
        int i => value.TryGetValue<int>(out var x) && x == i,
        string s => value.TryGetValue<string>(out var x) && string.Equals(x, s, StringComparison.OrdinalIgnoreCase),
        _ => string.Equals(actual.ToString(), value.ToString(), StringComparison.OrdinalIgnoreCase),
    };
}
