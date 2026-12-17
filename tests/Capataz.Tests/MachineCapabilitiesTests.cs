using System.Text.Json.Nodes;
using Capataz.Core.Config;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class MachineCapabilitiesTests
{
    private const string BaseJson = """
        {"Capataz":{
          "Router":{"Providers":["gemini","openrouter","ollama"]},
          "Memory":{"Providers":["ollama","openrouter"]},
          "Ollama":{"Enabled":true},
          "OpenCode":{"Enabled":true},
          "OpenRouter":{"Enabled":true},
          "Workers":{"opencode":{"CostRank":5}}
        }}
        """;

    private static JsonObject Parse(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static MachineCapabilities Caps(
        bool ollama = true, bool opencode = true, bool key = true, string? agy = "C:\\agy.exe", string? dsh = "C:\\dsh.exe",
        bool claude = true, bool codex = true, bool gemini = true) =>
        new(ollama, opencode, key, agy, dsh, new Dictionary<string, string>(), claude, codex, gemini);

    /// <summary>A machine that has only the named provider (and nothing else of the kinds a role can use).</summary>
    private static MachineCapabilities Only(string provider) =>
        new(provider == "ollama", true, provider == "openrouter", null, null, new Dictionary<string, string>(),
            provider == "claude", provider == "codex", provider == "gemini");

    private static string? Chosen(JsonObject detected, string role, string key = "Provider") =>
        detected["Capataz"]?[role]?[key]?.GetValue<string>();

    private static string[] Strings(JsonNode? node) =>
        ((JsonArray)node!).Select(n => n!.GetValue<string>()).ToArray();

    [Fact]
    public void Ollama_down_disables_it_and_drops_it_from_provider_lists()
    {
        var detected = DetectedLayer.Build(Parse(BaseJson), new JsonObject(), Caps(ollama: false));

        var capataz = (JsonObject)detected["Capataz"]!;
        Assert.False(capataz["Ollama"]!["Enabled"]!.GetValue<bool>());
        Assert.Equal(new[] { "gemini", "openrouter" }, Strings(capataz["Router"]!["Providers"]));
        Assert.Equal(new[] { "openrouter" }, Strings(capataz["Memory"]!["Providers"]));
    }

    [Fact]
    public void Machine_layer_wins_over_detection()
    {
        var machine = Parse("""{"Capataz":{"Ollama":{"Enabled":true}}}""");

        var detected = DetectedLayer.Build(Parse(BaseJson), machine, Caps(ollama: false));

        var capataz = (JsonObject)detected["Capataz"]!;
        Assert.Null(capataz["Ollama"]);
    }

    [Fact]
    public void Machine_provider_list_is_left_alone()
    {
        var machine = Parse("""{"Capataz":{"Router":{"Providers":["ollama"]}}}""");

        var detected = DetectedLayer.Build(Parse(BaseJson), machine, Caps(ollama: false));

        var capataz = (JsonObject)detected["Capataz"]!;
        Assert.Null(capataz["Router"]);
        Assert.Equal(new[] { "openrouter" }, Strings(capataz["Memory"]!["Providers"]));
    }

    [Fact]
    public void Detection_never_enables()
    {
        var @base = Parse("""{"Capataz":{"OpenCode":{"Enabled":false}}}""");

        var detected = DetectedLayer.Build(@base, new JsonObject(), Caps(opencode: true));

        var capataz = (JsonObject)detected["Capataz"]!;
        Assert.Null(capataz["OpenCode"]);
    }

    [Fact]
    public void Missing_opencode_disables_it_and_its_worker()
    {
        var detected = DetectedLayer.Build(Parse(BaseJson), new JsonObject(), Caps(opencode: false));

        var capataz = (JsonObject)detected["Capataz"]!;
        Assert.False(capataz["OpenCode"]!["Enabled"]!.GetValue<bool>());
        Assert.False(capataz["Workers"]!["opencode"]!["Enabled"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Opencode_explorer_is_turned_off_when_opencode_or_its_key_is_missing(bool opencode, bool key)
    {
        var @base = Parse("""{"Capataz":{"Lead":{"Explorer":"opencode"}}}""");

        var detected = DetectedLayer.Build(@base, new JsonObject(), Caps(opencode: opencode, key: key));
        var merged = ConfigLayers.Merge(@base, detected);

        Assert.Null(((JsonObject)merged["Capataz"]!["Lead"]!)["Explorer"]);
    }

    [Fact]
    public void Opencode_explorer_is_kept_when_present_or_set_by_the_machine()
    {
        var @base = Parse("""{"Capataz":{"Lead":{"Explorer":"opencode"}}}""");

        var ok = DetectedLayer.Build(@base, new JsonObject(), Caps());
        Assert.Null(ok["Capataz"]!["Lead"]);

        var machine = Parse("""{"Capataz":{"Lead":{"Explorer":"opencode"}}}""");
        var forced = DetectedLayer.Build(@base, machine, Caps(opencode: false, key: false));
        Assert.Null(forced["Capataz"]?["Lead"]);
    }

    [Fact]
    public void Missing_openrouter_key_drops_it()
    {
        var detected = DetectedLayer.Build(Parse(BaseJson), new JsonObject(), Caps(key: false));

        var capataz = (JsonObject)detected["Capataz"]!;
        Assert.False(capataz["OpenRouter"]!["Enabled"]!.GetValue<bool>());
        Assert.Equal(new[] { "gemini", "ollama" }, Strings(capataz["Router"]!["Providers"]));
        Assert.Equal(new[] { "ollama" }, Strings(capataz["Memory"]!["Providers"]));
    }

    [Fact]
    public void Everything_present_detects_nothing_to_switch_off()
    {
        var detected = DetectedLayer.Build(Parse(BaseJson), new JsonObject(), Caps());

        var capataz = (JsonObject)detected["Capataz"]!;
        Assert.Null(capataz["Ollama"]);
        Assert.Null(capataz["OpenRouter"]);
        Assert.Null(capataz["Router"]);
        Assert.Equal("C:\\agy.exe", capataz["Antigravity"]!["Executable"]!.GetValue<string>());
        Assert.Equal("C:\\dsh.exe", capataz["Dsh"]!["Executable"]!.GetValue<string>());
    }

    [Fact]
    public void Missing_agy_turns_off_each_profile()
    {
        var @base = Parse("""{"Capataz":{"Antigravity":{"Profiles":{"agy-gemini":{},"agy-claude":{}}}}}""");

        var detected = DetectedLayer.Build(@base, new JsonObject(), Caps(agy: null));

        var profiles = (JsonObject)detected["Capataz"]!["Antigravity"]!["Profiles"]!;
        Assert.False(profiles["agy-gemini"]!["Enabled"]!.GetValue<bool>());
        Assert.False(profiles["agy-claude"]!["Enabled"]!.GetValue<bool>());
    }

    // The code defaults (lead claude, critic codex, router claude) stand in for an empty base; null = nothing overridden.
    [Theory]
    [InlineData("claude", null, "claude", null)]
    [InlineData("codex", "codex", null, "codex")]
    [InlineData("gemini", "gemini", "gemini", "gemini")]
    [InlineData("openrouter", "openrouter", "openrouter", "openrouter")]
    [InlineData("ollama", null, "ollama", "ollama")]
    public void A_machine_with_one_provider_gives_each_role_that_provider(string only, string? lead, string? critic, string? router)
    {
        var detected = DetectedLayer.Build(new JsonObject(), new JsonObject(), Only(only));

        Assert.Equal(lead, Chosen(detected, "Lead"));
        Assert.Equal(critic, Chosen(detected, "Critic"));
        Assert.Equal(router, Chosen(detected, "Router"));
    }

    [Fact]
    public void A_machine_without_claude_keeps_the_roles_it_can_serve()
    {
        var detected = DetectedLayer.Build(new JsonObject(), new JsonObject(), Caps(claude: false, codex: true, gemini: true));

        Assert.Equal("codex", Chosen(detected, "Lead"));
        Assert.Null(Chosen(detected, "Critic"));
        Assert.Equal("codex", Chosen(detected, "Router"));
    }

    [Fact]
    public void Role_provider_is_kept_when_the_machine_sets_it_or_it_is_available()
    {
        var machine = Parse("""{"Capataz":{"Lead":{"Provider":"codex"},"Critic":{"Provider":"claude"}}}""");

        var detected = DetectedLayer.Build(new JsonObject(), machine, Only("gemini"));

        Assert.Null(Chosen(detected, "Lead"));
        Assert.Null(Chosen(detected, "Critic"));
        Assert.Equal("gemini", Chosen(detected, "Router"));

        var available = DetectedLayer.Build(Parse("""{"Capataz":{"Lead":{"Provider":"gemini"}}}"""), new JsonObject(), Caps());
        Assert.Null(Chosen(available, "Lead"));
    }

    [Fact]
    public void Router_with_its_own_provider_list_is_not_given_a_single_provider()
    {
        var detected = DetectedLayer.Build(Parse(BaseJson), new JsonObject(), Only("gemini"));

        Assert.Null(Chosen(detected, "Router"));
    }

    [Fact]
    public void Probe_finds_claude_codex_and_gemini_key()
    {
        var caps = CapabilityProbe.Probe(new JsonObject(),
            name => name == "GEMINI_API_KEY" ? "k" : null,
            exe => exe == "claude" ? "C:\\claude.exe" : null,
            (_, _) => false);

        Assert.True(caps.ClaudeFound);
        Assert.False(caps.CodexFound);
        Assert.True(caps.GeminiKey);
        Assert.True(caps.Notes.ContainsKey("Codex"));
    }

    [Fact]
    public void Slow_ollama_counts_as_down_within_timeout()
    {
        TimeSpan? received = null;
        string? requested = null;
        bool Slow(string url, TimeSpan timeout)
        {
            requested = url;
            received = timeout;
            return false; // the answer would come after the timeout it was given
        }

        var caps = CapabilityProbe.Probe(new JsonObject(), _ => "x", _ => "C:\\exe", Slow);

        Assert.False(caps.OllamaUp);
        Assert.True(received <= TimeSpan.FromSeconds(1.5));
        Assert.EndsWith("/api/tags", requested);
        Assert.True(caps.Notes.ContainsKey("Ollama"));
    }

    [Fact]
    public void Probe_reads_key_variable_and_executables_from_config()
    {
        var config = Parse("""{"Capataz":{"OpenRouter":{"ApiKeyVariable":"MY_KEY"},"OpenCode":{"Executable":"oc"}}}""");
        var asked = new List<string>();

        var caps = CapabilityProbe.Probe(config,
            name => name == "MY_KEY" ? "secret" : null,
            exe => { asked.Add(exe); return exe == "oc" ? "C:\\oc.exe" : null; },
            (_, _) => true);

        Assert.True(caps.OpenRouterKey);
        Assert.True(caps.OpenCodeFound);
        Assert.True(caps.OllamaUp);
        Assert.Null(caps.DshPath);
        Assert.Contains("oc", asked);
    }

    [Fact]
    public void Layered_build_applies_detection_under_the_machine_layer()
    {
        using var data = new TempDir();
        File.WriteAllText(Path.Combine(data.Path, LayeredConfig.MachineFileName),
            """{"Capataz":{"OpenRouter":{"Enabled":true}}}""");
        var located = new BaseConfigSource(null, null, "embedded", null);
        Stream? Embedded() => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(BaseJson));

        var (merged, layers) = LayeredConfig.Build(data.Path, new JsonObject(), located, Embedded);
        Assert.NotNull(merged);
        Assert.Empty(layers.Detected);

        var capsFrom = DetectedLayer.Build(layers.Base, layers.Machine, Caps(ollama: false, key: false));
        var combined = ConfigLayers.Merge(ConfigLayers.Merge(layers.Base, capsFrom), layers.Machine);
        var capataz = (JsonObject)combined["Capataz"]!;
        Assert.False(capataz["Ollama"]!["Enabled"]!.GetValue<bool>());
        Assert.True(capataz["OpenRouter"]!["Enabled"]!.GetValue<bool>());
    }
}
