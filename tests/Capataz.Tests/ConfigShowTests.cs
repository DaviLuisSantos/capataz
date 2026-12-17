using Capataz.Cli;
using Xunit;

namespace Capataz.Tests;

public class ConfigShowTests
{
    private const string Json = """
        {"entries":[
          {"path":"Capataz:Lead:Provider","value":"claude","origin":"base"},
          {"path":"Capataz:Router:Order","value":"{}","origin":"code"},
          {"path":"Capataz:Router:PlanTrialRate","value":"0.5","origin":"machine"},
          {"path":"Capataz:Routerx:Other","value":"1","origin":"env"}],
         "baseSource":{"origin":"file","filePath":null,"error":null}}
        """;

    [Fact]
    public void Lists_key_value_without_origin()
    {
        var w = new StringWriter();
        ConfigShow.Write(w, Json, null, false);
        Assert.Contains("Capataz:Lead:Provider = claude", w.ToString());
        Assert.DoesNotContain("[", w.ToString());
    }

    [Fact]
    public void Origin_in_portuguese_and_prefix_filter()
    {
        var w = new StringWriter();
        ConfigShow.Write(w, Json, "Router", true);
        var text = w.ToString();
        Assert.Contains("Capataz:Router:Order = {}   [código]", text);
        Assert.Contains("PlanTrialRate = 0.5   [máquina]", text);
        Assert.DoesNotContain("Lead", text);
        Assert.DoesNotContain("Routerx", text);
    }

    [Fact]
    public void Parses_config_show_flags()
    {
        var a = CliArgs.Parse(["config", "show", "Router", "--show-origin", "--json"]);
        Assert.Null(a.Error);
        Assert.True(a.Has("show-origin"));
        Assert.True(a.Has("json"));
        Assert.Equal(["show", "Router"], a.Positionals);
    }
}
