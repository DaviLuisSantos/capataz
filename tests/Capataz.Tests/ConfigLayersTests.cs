using System.Text.Json.Nodes;
using Capataz.Core.Config;

namespace Capataz.Tests;

public class ConfigLayersTests
{
    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Objects_merge_by_key()
    {
        var merged = ConfigLayers.Merge(Obj("""{"A":{"X":1,"Y":2}}"""), Obj("""{"a":{"y":3}}"""));

        Assert.Single(merged);
        var a = merged["a"]!.AsObject();
        Assert.Equal(1, (int)a["X"]!);
        Assert.Equal(3, (int)a["y"]!);
        Assert.Equal(2, a.Count);
    }

    [Fact]
    public void Arrays_replace_instead_of_merging_by_index()
    {
        var merged = ConfigLayers.Merge(Obj("""{"L":["a","b","c"]}"""), Obj("""{"L":["x"]}"""));

        var l = merged["L"]!.AsArray();
        Assert.Single(l);
        Assert.Equal("x", (string)l[0]!);
    }

    [Fact]
    public void Explicit_null_removes_the_lower_value()
    {
        var merged = ConfigLayers.Merge(Obj("""{"E":"v","K":1}"""), Obj("""{"E":null}"""));

        Assert.False(merged.ContainsKey("E"));
        Assert.Equal(1, (int)merged["K"]!);
    }

    [Fact]
    public void Scalars_replace_and_inputs_are_not_mutated()
    {
        var lower = Obj("""{"S":1,"N":{"P":1}}""");
        var upper = Obj("""{"S":2,"N":{"Q":2}}""");

        var merged = ConfigLayers.Merge(lower, upper);

        Assert.Equal(2, (int)merged["S"]!);
        Assert.Equal(1, (int)merged["N"]!["P"]!);
        Assert.Equal(2, (int)merged["N"]!["Q"]!);
        Assert.Equal("""{"S":1,"N":{"P":1}}""", lower.ToJsonString());
        Assert.Equal("""{"S":2,"N":{"Q":2}}""", upper.ToJsonString());
    }

    [Fact]
    public void Null_upper_returns_a_copy_of_lower()
    {
        var lower = Obj("""{"A":1}""");

        var merged = ConfigLayers.Merge(lower, null);

        Assert.NotSame(lower, merged);
        Assert.Equal(lower.ToJsonString(), merged.ToJsonString());
        merged["A"] = 9;
        Assert.Equal(1, (int)lower["A"]!);
    }
}
