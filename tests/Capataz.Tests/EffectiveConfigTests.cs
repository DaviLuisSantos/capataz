using System.Text.Json.Nodes;
using Capataz.Core.Config;
using Microsoft.Extensions.Configuration;

namespace Capataz.Tests;

public class EffectiveConfigTests
{
    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    private static LayerSnapshot Layers(string b = "{}", string d = "{}", string m = "{}") =>
        new(Obj(b), Obj(d), Obj(m), default!);

    private static IConfiguration Cfg(params (string K, string V)[] pairs) =>
        new ConfigurationBuilder().AddInMemoryCollection(pairs.ToDictionary(p => p.K, p => (string?)p.V)).Build();

    private static EffectiveEntry Get(IReadOnlyList<EffectiveEntry> list, string path) =>
        list.Single(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<EffectiveEntry> Run(JsonObject code, LayerSnapshot layers, IConfiguration? env = null,
        IConfiguration? cli = null, Func<string, bool>? secret = null) =>
        EffectiveConfig.Build(code, layers, env ?? Cfg(), cli ?? Cfg(), secret ?? (_ => false));

    [Fact]
    public void Each_layer_wins_over_the_ones_below()
    {
        var code = Obj("""{"Capataz":{"A":"code"}}""");
        Assert.Equal("code", Get(Run(code, Layers()), "Capataz:A").Origin);
        Assert.Equal("base", Get(Run(code, Layers(b: """{"Capataz":{"A":"b"}}""")), "Capataz:A").Origin);
        Assert.Equal("detected", Get(Run(code, Layers("""{"Capataz":{"A":"b"}}""", """{"Capataz":{"A":"d"}}""")), "Capataz:A").Origin);
        var machine = Layers("""{"Capataz":{"A":"b"}}""", """{"Capataz":{"A":"d"}}""", """{"Capataz":{"A":"m"}}""");
        Assert.Equal("machine", Get(Run(code, machine), "Capataz:A").Origin);
        var env = Run(code, machine, env: Cfg(("Capataz:A", "e")));
        Assert.Equal(("e", "env"), (Get(env, "Capataz:A").Value, Get(env, "Capataz:A").Origin));
        var cli = Run(code, machine, Cfg(("Capataz:A", "e")), Cfg(("Capataz:A", "c")));
        Assert.Equal(("c", "cli"), (Get(cli, "Capataz:A").Value, Get(cli, "Capataz:A").Origin));
    }

    [Fact]
    public void Key_only_in_code_is_code_and_comparison_ignores_case()
    {
        var list = Run(Obj("""{"Capataz":{"Only":1,"Lead":{"Provider":"x"}}}"""), Layers(b: """{"capataz":{"lead":{"provider":"y"}}}"""));
        Assert.Equal("code", Get(list, "Capataz:Only").Origin);
        Assert.Equal("1", Get(list, "Capataz:Only").Value);
        Assert.Single(list, e => e.Path.Equals("Capataz:Lead:Provider", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("base", Get(list, "Capataz:Lead:Provider").Origin);
    }

    [Fact]
    public void Secret_is_masked()
    {
        var list = Run(Obj("""{"Capataz":{"Token":"abc","Name":"n"}}"""), Layers(), secret: p => p.EndsWith("Token"));
        Assert.Equal("***", Get(list, "Capataz:Token").Value);
        Assert.Equal("n", Get(list, "Capataz:Name").Value);
    }

    [Fact]
    public void Array_is_a_single_leaf()
    {
        var list = Run(Obj("""{"Capataz":{"L":["a","b"]}}"""), Layers(), env: Cfg(("Capataz:E:0", "x"), ("Capataz:E:1", "y")));
        Assert.Equal("""["a","b"]""", Get(list, "Capataz:L").Value);
        Assert.Equal("""["x","y"]""", Get(list, "Capataz:E").Value);
        Assert.DoesNotContain(list, e => e.Path.EndsWith(":0"));
    }

    [Fact]
    public void Result_is_sorted_by_path()
    {
        var list = Run(Obj("""{"Capataz":{"B":1,"A":2}}"""), Layers());
        Assert.Equal(list.Select(e => e.Path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase), list.Select(e => e.Path));
    }

    [Fact]
    public void CodeDefaults_has_the_options_tree()
    {
        var capataz = Assert.IsType<JsonObject>(CodeDefaults.Build()["Capataz"]);
        var lead = Assert.IsType<JsonObject>(capataz["Lead"]);
        Assert.IsAssignableFrom<JsonValue>(lead["Provider"]);
    }
}
