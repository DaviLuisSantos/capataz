using System.Text;
using System.Text.Json.Nodes;
using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Configuration;

namespace Capataz.Tests;

public class BaseConfigTests
{
    private static readonly string Repo = Path.Combine(Path.GetTempPath(), "capataz-repo");
    private static readonly string RepoBase = Path.Combine(Repo, "config", "base.json");

    private static Func<Stream?> Embedded(string json) => () => new MemoryStream(Encoding.UTF8.GetBytes(json));

    private static CapatazOptions Bind(Stream merged, CapatazOptions? options = null)
    {
        var configuration = new ConfigurationBuilder().AddJsonStream(merged).Build();
        var section = configuration.GetSection(CapatazOptions.Section);
        options ??= new CapatazOptions();
        section.Bind(options);
        ConfiguredLists.Apply(options, section);
        return options;
    }

    [Fact]
    public void Override_path_wins_over_build_repo()
    {
        var source = BaseConfig.Locate(@"C:\outro\base.json", Repo, _ => true);

        Assert.Equal("override", source.Origin);
        Assert.Equal(@"C:\outro\base.json", source.FilePath);
        Assert.Null(source.Error);
    }

    [Fact]
    public void Build_repo_base_is_used_when_file_exists()
    {
        var source = BaseConfig.Locate(null, Repo, p => p == RepoBase);

        Assert.Equal("repo", source.Origin);
        Assert.Equal(RepoBase, source.FilePath);
        Assert.Equal(Repo, source.RepoRoot);
    }

    [Fact]
    public void Missing_repo_falls_back_to_embedded()
    {
        var source = BaseConfig.Locate(null, Repo, _ => false);

        Assert.Equal("embedded", source.Origin);
        Assert.Null(source.FilePath);

        var (json, loaded) = BaseConfig.Load(source, Embedded("""{"Capataz":{"Port":1234}}"""));
        Assert.Equal("embedded", loaded.Origin);
        Assert.Null(loaded.Error);
        Assert.Equal(1234, (int)json["Capataz"]!["Port"]!);
    }

    [Fact]
    public void Invalid_repo_json_falls_back_to_embedded_with_error()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "config", "base.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "<<<<<<< HEAD\n{\"Capataz\":{}}\n=======\n");

        var located = BaseConfig.Locate(null, dir.Path, File.Exists);
        Assert.Equal("repo", located.Origin);

        var (json, source) = BaseConfig.Load(located, Embedded("""{"Capataz":{"Port":4321}}"""));

        Assert.Equal("embedded", source.Origin);
        Assert.NotNull(source.Error);
        Assert.Contains("base.json", source.Error);
        Assert.Equal(4321, (int)json["Capataz"]!["Port"]!);
    }

    [Fact]
    public void Machine_list_replaces_code_default_list()
    {
        // A list with defaults: the binder alone would append the configured items to them.
        var withDefaults = new CapatazOptions();
        withDefaults.Router.Multidimensional.ActiveActions = ["Plan", "Review"];
        var machine = JsonNode.Parse("""{"Capataz":{"Router":{"Multidimensional":{"ActiveActions":["Triage"]}}}}""")!.AsObject();

        var options = Bind(new MemoryStream(Encoding.UTF8.GetBytes(machine.ToJsonString())), withDefaults);

        Assert.Equal(["Triage"], options.Router.Multidimensional.ActiveActions);
    }

    [Fact]
    public void Lists_inside_dictionaries_are_replaced_too()
    {
        var options = new CapatazOptions();
        options.Workers["opencode"] = new WorkerEntryOptions { Models = ["a", "b"] };
        options.OpenRouter.Models = ["default-1", "default-2"];
        var json = """{"Capataz":{"Workers":{"opencode":{"Models":["z"]}},"OpenRouter":{"Models":["m"]}}}""";

        Bind(new MemoryStream(Encoding.UTF8.GetBytes(json)), options);

        Assert.Equal(["z"], options.Workers["opencode"].Models!);
        Assert.Equal(["m"], options.OpenRouter.Models);
    }

    [Fact]
    public void Machine_replaces_string_array_options_instead_of_appending()
    {
        using var data = new TempDir();
        File.WriteAllText(Path.Combine(data.Path, "config.json"),
            """{"Capataz":{"Budget":{"MoneyWorkers":["codex"]},"CodexPrice":{"PeakWindowsUtc":["02:00-03:00"]}}}""");
        var located = BaseConfig.Locate(null, null, _ => false);

        var (merged, _) = LayeredConfig.Build(data.Path, new JsonObject(), located, Embedded("""{"Capataz":{}}"""));
        var options = Bind(merged);

        Assert.Equal(["codex"], options.Budget.MoneyWorkers);
        Assert.Equal(new BudgetOptions().SubscriptionWorkers, options.Budget.SubscriptionWorkers);
        Assert.Equal(["02:00-03:00"], options.CodexPrice.PeakWindowsUtc);
    }

    [Fact]
    public void Machine_empty_string_array_clears_the_defaults()
    {
        using var data = new TempDir();
        File.WriteAllText(Path.Combine(data.Path, "config.json"), """{"Capataz":{"Budget":{"MoneyWorkers":[]}}}""");
        var located = BaseConfig.Locate(null, null, _ => false);

        var (merged, _) = LayeredConfig.Build(data.Path, new JsonObject(), located, Embedded("""{"Capataz":{}}"""));
        var options = Bind(merged);

        Assert.Empty(options.Budget.MoneyWorkers);
        Assert.Equal(new BudgetOptions().SubscriptionWorkers, options.Budget.SubscriptionWorkers);
    }

    [Fact]
    public void Lists_inside_object_lists_are_replaced_too()
    {
        using var data = new TempDir();
        File.WriteAllText(Path.Combine(data.Path, "config.json"),
            """{"Capataz":{"Notifiers":[{"Name":"a","Url":"http://x","Events":["job.failed"]},{"Name":"b","Url":"http://y","Events":[]}]}}""");
        var located = BaseConfig.Locate(null, null, _ => false);

        var (merged, _) = LayeredConfig.Build(data.Path, new JsonObject(), located, Embedded("""{"Capataz":{}}"""));
        var options = Bind(merged);

        Assert.Equal(2, options.Notifiers.Count);
        Assert.Equal(["job.failed"], options.Notifiers[0].Events);
        Assert.Empty(options.Notifiers[1].Events);
    }

    [Fact]
    public void Machine_value_overrides_base_value()
    {
        using var data = new TempDir();
        File.WriteAllText(Path.Combine(data.Path, "config.json"), """{"Capataz":{"Gemini":{"RouterModel":"x"}}}""");
        var located = BaseConfig.Locate(null, null, _ => false);
        var embedded = Embedded("""{"Capataz":{"Gemini":{"RouterModel":"gemini-3.8-flash","Model":"gemini-4-carbon"}}}""");

        var (merged, layers) = LayeredConfig.Build(data.Path, new JsonObject(), located, embedded);
        var options = Bind(merged);

        Assert.Equal("x", options.Gemini.RouterModel);
        Assert.Equal("gemini-4-carbon", options.Gemini.Model);
        Assert.Equal("gemini-3.8-flash", (string)layers.Base["Capataz"]!["Gemini"]!["RouterModel"]!);
        Assert.Equal("x", (string)layers.Machine["Capataz"]!["Gemini"]!["RouterModel"]!);
        Assert.Equal("embedded", layers.BaseSource.Origin);
    }

    [Fact]
    public void Machine_empty_list_clears_the_base_list()
    {
        using var data = new TempDir();
        File.WriteAllText(Path.Combine(data.Path, "config.json"), """{"Capataz":{"Router":{"PlanForWorkers":[]}}}""");
        var located = BaseConfig.Locate(null, null, _ => false);
        var embedded = Embedded("""{"Capataz":{"Router":{"PlanForWorkers":["opencode"],"Multidimensional":{"ActiveActions":["Plan"]}}}}""");

        var (merged, _) = LayeredConfig.Build(data.Path, new JsonObject(), located, embedded);
        var options = Bind(merged);

        Assert.Empty(options.Router.PlanForWorkers);
        // A list no layer mentions keeps what the base said; the code default stays where no layer has one.
        Assert.Equal(["Plan"], options.Router.Multidimensional.ActiveActions);
        Assert.Equal(new OpenRouterOptions().Models, options.OpenRouter.Models);
    }

    [Fact]
    public void Machine_null_list_removes_the_base_value_and_keeps_the_code_default()
    {
        using var data = new TempDir();
        File.WriteAllText(Path.Combine(data.Path, "config.json"), """{"Capataz":{"Router":{"PlanForWorkers":null}}}""");
        var located = BaseConfig.Locate(null, null, _ => false);
        var embedded = Embedded("""{"Capataz":{"Router":{"PlanForWorkers":["opencode"]}}}""");

        var (merged, _) = LayeredConfig.Build(data.Path, new JsonObject(), located, embedded);

        Assert.Equal(new RouterOptions().PlanForWorkers, Bind(merged).Router.PlanForWorkers);
    }

    [Fact]
    public void Without_machine_config_the_base_alone_is_merged()
    {
        using var data = new TempDir();
        var located = BaseConfig.Locate(null, null, _ => false);

        var (merged, layers) = LayeredConfig.Build(data.Path, new JsonObject(), located, Embedded("""{"Capataz":{"Port":9999}}"""));

        Assert.Equal(9999, Bind(merged).Port);
        Assert.Empty(layers.Machine);
    }

    [Fact]
    public void Machine_base_config_path_overrides_the_base_file()
    {
        using var data = new TempDir();
        var custom = Path.Combine(data.Path, "minha-base.json");
        File.WriteAllText(custom, """{"Capataz":{"Port":7777}}""");
        File.WriteAllText(Path.Combine(data.Path, "config.json"),
            new JsonObject { ["Capataz"] = new JsonObject { ["BaseConfigPath"] = custom } }.ToJsonString());

        // The environment wins over the machine file, so the test isolates both spellings of the variable.
        var names = new[] { "Capataz__BaseConfigPath", "Capataz:BaseConfigPath" };
        var saved = names.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            foreach (var name in names)
                Environment.SetEnvironmentVariable(name, null);

            var (merged, layers) = LayeredConfig.Build(data.Path, new JsonObject());

            Assert.Equal("override", layers.BaseSource.Origin);
            Assert.Equal(custom, layers.BaseSource.FilePath);
            Assert.Equal(7777, Bind(merged).Port);
        }
        finally
        {
            for (var i = 0; i < names.Length; i++)
                Environment.SetEnvironmentVariable(names[i], saved[i]);
        }
    }

    [Fact]
    public void Embedded_base_binds_to_the_options()
    {
        var resource = typeof(Capataz.Server.ServiceCollectionExtensions).Assembly.GetManifestResourceStream("Capataz.base.json");
        Assert.NotNull(resource);

        var options = Bind(resource);

        Assert.Equal("gemini", options.Lead.Provider);
        Assert.Equal("openrouter", options.Lead.Fallback);
        // A free Gemini key answers 429 to every request with search grounding, so the lead would never plan.
        Assert.False(options.Lead.GeminiGoogleSearch);
        Assert.Equal("opencode", options.Lead.Explorer);
        Assert.Equal(40000, options.Lead.ExplorerMaxContextChars);
        Assert.Equal("gemini", options.Critic.Provider);
        Assert.Equal("openrouter", options.Critic.FallbackProvider);
        Assert.Equal(new[] { "gemini", "openrouter", "ollama" }, options.Router.Providers);
        Assert.Equal(90, options.Router.AvoidAtPercent);
        Assert.Equal(0.5, options.Router.PlanTrialRate);
        Assert.Equal(["opencode"], options.Router.PlanForWorkers);
        Assert.Equal(["agy-gemini", "agy-claude", "claude"], options.Router.ComplexOnly);
        // The list has OpenCode Zen models too, so OpenRouter's allowance alone does not take the worker out.
        Assert.Equal("opencode", WorkerDefaults.Resolve("opencode", options).QuotaSource);
        Assert.Equal("gemini-3.5-flash-lite", options.Gemini.RouterModel);
        Assert.Equal("gemini-4-hydrogen", options.Gemini.Model);
        // Hydrogen's free allowance is 20 calls a day: kept for the plans.
        Assert.Equal("gemini-3.6-flash", options.Gemini.CriticModel);
        Assert.Equal("gemini-3.6-flash", options.Gemini.ResearchModel);
        var quota = new Capataz.Core.Budget.FreeQuotaTracker(Microsoft.Extensions.Options.Options.Create(options));
        Assert.Equal(20, quota.GetSnapshot("gemini", "gemini-4-hydrogen").DailyRequestLimit);
        Assert.Equal(250, quota.GetSnapshot("gemini", "gemini-3.6-flash").DailyRequestLimit);
        Assert.Equal(24576, options.Ollama.NumCtx);
        Assert.Equal("claude-sonnet-5-5-low", options.Antigravity.Profiles["agy-claude"].Model);
        Assert.Equal(40, options.Antigravity.Profiles["agy-gemini"].CostRank);
        Assert.False(options.Workers["codex"].Enabled);
        Assert.False(options.Workers["claude"].Direct);
        // What the base leaves out comes from the code, and the resolved workers are what they were before.
        Assert.True(options.Gemini.Enabled);
        Assert.True(WorkerDefaults.Resolve("gemini", options).Enabled);
        // FreeTierOnly in base.json makes gemini Free with CostRank 5 (FF-T05); otherwise Money/10.
        Assert.Equal(options.Gemini.FreeTierOnly ? 5 : 10, WorkerDefaults.Resolve("gemini", options).CostRank);
        Assert.Equal(5, WorkerDefaults.Resolve("opencode", options).CostRank);
        Assert.Equal(90, WorkerDefaults.Resolve("claude", options).CostRank);
        Assert.Equal(50, WorkerDefaults.Resolve("agy-claude", options).CostRank);
        Assert.Equal(40, WorkerDefaults.Resolve("agy-gemini", options).CostRank);
        Assert.True(options.Antigravity.Profiles["agy-claude"].Enabled);
        Assert.Equal("shadow", options.Router.Multidimensional.Mode);
        Assert.True(options.Router.PreferIdleSubscription);
        Assert.Equal(new[] { "ollama", "openrouter" }, options.Memory.Providers);
        Assert.Equal(150, options.Budget.ClaudeCallsPerWeek);
        Assert.Null(options.Budget.MonthlyMoneyUsd);
        Assert.Equal("dsh", options.Dsh.Executable);
    }
}
