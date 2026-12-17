using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Capataz.Tests;

/// <summary>The /config API through the real HTTP pipeline: layers per field, validated patches, backups, loopback only.</summary>
public class ConfigEndpointsTests
{
    private const string BaseJson = """
        {
          "Capataz": {
            "Gemini": { "RouterModel": "gemini-3.8-flash", "Model": "gemini-4-carbon" },
            "Ollama": { "BaseUrl": "http://127.0.0.1:9" },
            "Router": { "Providers": [ "gemini", "openrouter", "ollama" ] }
          }
        }
        """;

    /// <summary>The TestServer has no remote address; requests carrying X-Test-Local pretend to come from loopback.</summary>
    private sealed class LocalStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nxt) =>
            {
                if (context.Request.Headers.ContainsKey("X-Test-Local"))
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
                await nxt();
            });
            next(app);
        };
    }

    /// <summary>A server with its own data directory, its own base file (through Capataz:BaseConfigPath) and machine file.</summary>
    private sealed class Host : IDisposable
    {
        private readonly TempDir _files = new("capataz-cfg");
        private readonly CapatazFactory _root = new();
        private readonly WebApplicationFactory<Program> _factory;

        public Host(bool withBase = true, string? machineExtra = null, Action<IServiceCollection>? configureServices = null)
        {
            BasePath = Path.Combine(_files.Path, "base.json");
            var machine = new JsonObject();
            var section = new JsonObject();
            if (withBase)
            {
                File.WriteAllText(BasePath, BaseJson);
                section["BaseConfigPath"] = BasePath;
            }
            if (machineExtra is not null && JsonNode.Parse(machineExtra) is JsonObject extra)
                foreach (var (key, value) in extra)
                    section[key] = value?.DeepClone();
            machine["Capataz"] = section;
            File.WriteAllText(MachinePath, machine.ToJsonString());

            _factory = _root.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStartupFilter, LocalStartupFilter>();
                configureServices?.Invoke(services);
            }));
            Client = _factory.CreateClient();
        }

        public string BasePath { get; }
        public string MachinePath => Path.Combine(_root.DataDirectory, "config.json");
        public HttpClient Client { get; }

        public HttpRequestMessage Local(HttpMethod method, string url, object? body = null)
        {
            var request = new HttpRequestMessage(method, url);
            request.Headers.Add("X-Test-Local", "1");
            if (body is not null)
                request.Content = JsonContent.Create(body);
            return request;
        }

        public async Task<JsonElement> ViewAsync()
        {
            var response = await Client.GetAsync("/config");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>(CapatazJson.Options);
        }

        public static JsonElement Field(JsonElement view, string path) =>
            view.GetProperty("fields").EnumerateArray().First(f => f.GetProperty("path").GetString() == path);

        public void Dispose()
        {
            Client.Dispose();
            _factory.Dispose();
            _root.Dispose();
            _files.Dispose();
        }
    }

    private static object Patch(Dictionary<string, object?> set, params string[] remove) => new { set, remove };

    [Fact]
    public async Task Get_config_reports_origin_per_layer()
    {
        using var host = new Host();

        var view = await host.ViewAsync();
        var routerModel = Host.Field(view, "Gemini.RouterModel");
        Assert.Equal("base", routerModel.GetProperty("origin").GetString());
        Assert.Equal("gemini-3.8-flash", routerModel.GetProperty("effective").GetString());
        Assert.Equal("override", view.GetProperty("baseOrigin").GetString());
        Assert.False(view.GetProperty("pendingRestart").GetBoolean());

        var put = await host.Client.SendAsync(host.Local(HttpMethod.Put, "/config/machine",
            Patch(new Dictionary<string, object?> { ["Gemini.RouterModel"] = "x" })));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        view = await host.ViewAsync();
        routerModel = Host.Field(view, "Gemini.RouterModel");
        Assert.Equal("machine", routerModel.GetProperty("origin").GetString());
        Assert.Equal("x", routerModel.GetProperty("machine").GetString());
        Assert.Equal("gemini-3.8-flash", routerModel.GetProperty("base").GetString());
        Assert.True(view.GetProperty("pendingRestart").GetBoolean());
    }

    private static IConfiguration Memory(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public async Task Get_effective_reports_origin_per_layer_and_hides_secrets()
    {
        var sources = new StartupSources(
            Memory(("Capataz:Gemini:Model", "from-env"), ("Capataz:Ollama:BaseUrl", "http://env"), ("PATH", "/bin"),
                ("Capataz:Webhooks:Token", "env-secret")),
            Memory(("Capataz:Ollama:BaseUrl", "http://cli")));
        using var host = new Host(configureServices: s => s.AddSingleton(sources));

        var response = await host.Client.GetAsync("/config/effective");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(CapatazJson.Options);
        var entries = body.GetProperty("entries").EnumerateArray().ToList();
        JsonElement Entry(string path) => entries.First(e => string.Equals(e.GetProperty("path").GetString(), path, StringComparison.OrdinalIgnoreCase));

        Assert.Equal("cli", Entry("Capataz:Ollama:BaseUrl").GetProperty("origin").GetString());
        Assert.Equal("http://cli", Entry("Capataz:Ollama:BaseUrl").GetProperty("value").GetString());
        Assert.Equal("env", Entry("Capataz:Gemini:Model").GetProperty("origin").GetString());
        Assert.Equal("base", Entry("Capataz:Gemini:RouterModel").GetProperty("origin").GetString());
        Assert.Equal("code", Entry("Capataz:Lead:Provider").GetProperty("origin").GetString());
        Assert.Equal("***", Entry("Capataz:Webhooks:Token").GetProperty("value").GetString());
        Assert.DoesNotContain(entries, e => e.GetProperty("path").GetString() == "PATH");
        Assert.DoesNotContain("env-secret", await response.Content.ReadAsStringAsync());
        Assert.Equal("override", body.GetProperty("baseSource").GetProperty("origin").GetString());
    }

    [Fact]
    public async Task Put_machine_writes_patch_and_backup()
    {
        using var host = new Host();

        var response = await host.Client.SendAsync(host.Local(HttpMethod.Put, "/config/machine",
            Patch(new Dictionary<string, object?> { ["Lead.ExplorerTrialRate"] = 0.25, ["Router.Providers"] = new[] { "gemini", "ollama" } })));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var written = JsonNode.Parse(await File.ReadAllTextAsync(host.MachinePath))!["Capataz"]!;
        Assert.Equal(0.25, written["Lead"]!["ExplorerTrialRate"]!.GetValue<double>());
        Assert.Equal(new[] { "gemini", "ollama" }, written["Router"]!["Providers"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(host.BasePath, written["BaseConfigPath"]!.GetValue<string>());
        Assert.NotEmpty(Directory.GetFiles(Path.GetDirectoryName(host.MachinePath)!, "config.json.bak-*"));
    }

    [Fact]
    public async Task Invalid_patch_is_rejected_and_file_unchanged()
    {
        using var host = new Host();
        var before = await File.ReadAllBytesAsync(host.MachinePath);

        var response = await host.Client.SendAsync(host.Local(HttpMethod.Put, "/config/machine",
            Patch(new Dictionary<string, object?> { ["Lead.ExplorerTrialRate"] = "abc" })));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Lead.ExplorerTrialRate", await response.Content.ReadAsStringAsync());
        Assert.Equal(before, await File.ReadAllBytesAsync(host.MachinePath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(host.MachinePath)!, "config.json.bak-*"));
    }

    [Fact]
    public async Task Unknown_provider_is_rejected()
    {
        using var host = new Host();
        var before = await File.ReadAllBytesAsync(host.MachinePath);

        var response = await host.Client.SendAsync(host.Local(HttpMethod.Put, "/config/machine",
            Patch(new Dictionary<string, object?> { ["Router.Providers"] = new[] { "gemini", "foo" } })));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("foo", await response.Content.ReadAsStringAsync());
        Assert.Equal(before, await File.ReadAllBytesAsync(host.MachinePath));
    }

    [Fact]
    public async Task Remote_write_is_forbidden()
    {
        using var host = new Host();
        var before = await File.ReadAllBytesAsync(host.MachinePath);

        var request = new HttpRequestMessage(HttpMethod.Put, "/config/machine")
        {
            Content = JsonContent.Create(Patch(new Dictionary<string, object?> { ["Gemini.RouterModel"] = "x" })),
        };
        var response = await host.Client.SendAsync(request);
        var prune = await host.Client.PostAsync("/config/machine/prune", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, prune.StatusCode);
        Assert.Equal(before, await File.ReadAllBytesAsync(host.MachinePath));
    }

    [Fact]
    public async Task Remote_base_edit_and_apply_are_forbidden()
    {
        using var host = new Host();
        var before = await File.ReadAllBytesAsync(host.BasePath);

        var put = await host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Put, "/config/base")
        {
            Content = JsonContent.Create(Patch(new Dictionary<string, object?> { ["Gemini.RouterModel"] = "x" })),
        });
        var apply = await host.Client.PostAsync("/config/apply", null);

        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, apply.StatusCode);
        Assert.Equal(before, await File.ReadAllBytesAsync(host.BasePath));
    }

    [Theory]
    [InlineData("/config/apply")]
    [InlineData("/config/machine/prune")]
    public async Task Cross_site_post_without_body_is_forbidden(string url)
    {
        using var host = new Host(machineExtra: """
            { "Gemini": { "RouterModel": "gemini-3.8-flash" } }
            """);
        var before = await File.ReadAllBytesAsync(host.MachinePath);

        var request = host.Local(HttpMethod.Post, url);
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(before, await File.ReadAllBytesAsync(host.MachinePath));
    }

    [Theory]
    [InlineData("/config/apply")]
    [InlineData("/config/machine/prune")]
    public async Task Post_from_a_foreign_origin_without_sec_fetch_site_is_forbidden(string url)
    {
        using var host = new Host(machineExtra: """
            { "Gemini": { "RouterModel": "gemini-3.8-flash" } }
            """);
        var before = await File.ReadAllBytesAsync(host.MachinePath);

        var request = host.Local(HttpMethod.Post, url);
        request.Headers.Add("Origin", "http://evil.example.com");
        var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(before, await File.ReadAllBytesAsync(host.MachinePath));
    }

    [Fact]
    public async Task Apply_with_failed_launch_answers_500_and_keeps_the_restart_pending()
    {
        using var host = new Host(configureServices: services => services.AddSingleton(sp => new ServerRestart(
            () => 0, sp.GetRequiredService<IHostApplicationLifetime>(), (_, _) => false, TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(10))));
        var put = await host.Client.SendAsync(host.Local(HttpMethod.Put, "/config/machine",
            Patch(new Dictionary<string, object?> { ["Gemini.RouterModel"] = "x" })));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var response = await host.Client.SendAsync(host.Local(HttpMethod.Post, "/config/apply"));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(CapatazJson.Options);
        Assert.Equal("launch_failed", body.GetProperty("status").GetString());
        Assert.True((await host.ViewAsync()).GetProperty("pendingRestart").GetBoolean());
    }

    private static async Task<bool> HealthPendingAsync(Host host) =>
        (await host.Client.GetFromJsonAsync<JsonElement>("/health")).GetProperty("configPendingRestart").GetBoolean();

    [Fact]
    public async Task Hand_edit_of_the_machine_file_is_pending_until_it_is_undone()
    {
        using var host = new Host();
        var original = await File.ReadAllTextAsync(host.MachinePath);
        Assert.False(await HealthPendingAsync(host));

        var edited = JsonNode.Parse(original)!;
        edited["Capataz"]!["VerifyEachWave"] = false;
        await File.WriteAllTextAsync(host.MachinePath, edited.ToJsonString());

        Assert.True(await HealthPendingAsync(host));
        Assert.True((await host.ViewAsync()).GetProperty("pendingRestart").GetBoolean());

        // Same content with a new timestamp and other whitespace is not an edit.
        await File.WriteAllTextAsync(host.MachinePath, original + "\n\n");
        Assert.False(await HealthPendingAsync(host));
    }

    [Fact]
    public async Task Hand_edit_of_the_base_file_is_pending()
    {
        using var host = new Host();

        await File.WriteAllTextAsync(host.BasePath, BaseJson.Replace("gemini-4-carbon", "outro"));

        Assert.True(await HealthPendingAsync(host));
    }

    [Theory]
    [InlineData("{ \"Capataz\": ")]
    [InlineData("{ \"Capataz\": { \"Port\": 1, \"Port\": 2 } }")]
    [InlineData("{ \"Capataz\": { \"MaxConcurrentVerifications\": \"muitas\" } }")]
    public async Task Apply_refuses_a_machine_file_the_replacement_could_not_start_with(string broken)
    {
        var launched = false;
        using var host = new Host(configureServices: services => services.AddSingleton(sp => new ServerRestart(
            () => 0, sp.GetRequiredService<IHostApplicationLifetime>(), (_, _) => { launched = true; return false; },
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))));
        await File.WriteAllTextAsync(host.MachinePath, broken);

        var response = await host.Client.SendAsync(host.Local(HttpMethod.Post, "/config/apply"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("config.json", await response.Content.ReadAsStringAsync());
        Assert.False(launched);
        Assert.True(await HealthPendingAsync(host));
    }

    [Theory]
    [InlineData("same-origin")]
    [InlineData("none")]
    public async Task Same_origin_post_without_body_is_accepted(string site)
    {
        using var host = new Host();

        var request = host.Local(HttpMethod.Post, "/config/machine/prune");
        request.Headers.Add("Sec-Fetch-Site", site);
        var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Put_base_without_repo_is_conflict()
    {
        using var host = new Host(withBase: false);

        var response = await host.Client.SendAsync(host.Local(HttpMethod.Put, "/config/base",
            Patch(new Dictionary<string, object?> { ["Gemini.RouterModel"] = "x" })));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.False(File.Exists(host.BasePath));
    }

    [Fact]
    public async Task Prune_removes_values_equal_to_base()
    {
        using var host = new Host(machineExtra: """
            { "Gemini": { "RouterModel": "gemini-3.8-flash", "Model": "outro" } }
            """);

        var response = await host.Client.SendAsync(host.Local(HttpMethod.Post, "/config/machine/prune"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(CapatazJson.Options);
        var removed = body.GetProperty("removed").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(new[] { "Gemini.RouterModel" }, removed);

        var written = JsonNode.Parse(await File.ReadAllTextAsync(host.MachinePath))!["Capataz"]!;
        Assert.Null(written["Gemini"]!["RouterModel"]);
        Assert.Equal("outro", written["Gemini"]!["Model"]!.GetValue<string>());
        Assert.Equal(host.BasePath, written["BaseConfigPath"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("ContextRouting.CharsPerToken", false)]
    [InlineData("Remote.Token", true)]
    [InlineData("Telemetry.Otlp.Headers", true)]
    public void Secret_paths_ignore_per_token_ratios(string path, bool secret) =>
        Assert.Equal(secret, ConfigSchema.IsSecretPath(path));

    [Fact]
    public async Task Api_key_values_are_never_returned()
    {
        const string variable = "GEMINI_API_KEY";
        var previous = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "segredo");
        try
        {
            using var host = new Host();

            var config = await host.Client.GetAsync("/config");
            var capabilities = await host.Client.GetAsync("/config/capabilities");
            var text = await config.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, config.StatusCode);
            Assert.DoesNotContain("segredo", text);
            Assert.DoesNotContain("segredo", await capabilities.Content.ReadAsStringAsync());

            var key = Host.Field(JsonDocument.Parse(text).RootElement, "Gemini.ApiKeyVariable");
            Assert.Equal(variable, key.GetProperty("effective").GetString());
            Assert.Contains("definida", key.GetProperty("description").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Fact]
    public async Task Get_config_includes_choices_nullability_secrets_and_paths()
    {
        using var host = new Host();
        var view = await host.ViewAsync();

        Assert.False(string.IsNullOrWhiteSpace(view.GetProperty("dataDirectory").GetString()));
        Assert.Equal(host.MachinePath, view.GetProperty("machinePath").GetString());

        static string[] ChoicesOf(JsonElement field) =>
            field.GetProperty("choices").EnumerateArray().Select(c => c.GetString()!).ToArray();

        Assert.Equal(["auto", "multi", "claude-only"], ChoicesOf(Host.Field(view, "Profile")));
        Assert.Equal(["claude", "codex", "dsh", "gemini", "openrouter"], ChoicesOf(Host.Field(view, "Lead.Provider")));
        Assert.Equal(["off", "shadow", "hybrid", "on", "bandit"], ChoicesOf(Host.Field(view, "Router.Advisor")));
        Assert.Equal(["auto", "off"], ChoicesOf(Host.Field(view, "Repro.Mode")));
        Assert.Equal(["grpc", "http"], ChoicesOf(Host.Field(view, "Telemetry.Otlp.Protocol")));

        var monthly = Host.Field(view, "Budget.MonthlyMoneyUsd");
        Assert.True(monthly.GetProperty("nullable").GetBoolean());
        Assert.False(monthly.GetProperty("secret").GetBoolean());

        var notifiers = Host.Field(view, "Notifiers");
        Assert.True(notifiers.GetProperty("secret").GetBoolean());

        var rules = Host.Field(view, "DependencySync.Rules");
        Assert.False(rules.GetProperty("secret").GetBoolean());
        Assert.True(rules.GetProperty("nullable").GetBoolean());
    }

    [Fact]
    public async Task Put_machine_supports_mcp_servers_profiles_rules_and_nullable_clear()
    {
        using var host = new Host(machineExtra: """
            { "Budget": { "MonthlyMoneyUsd": 25 } }
            """);

        var createPatch = Patch(new Dictionary<string, object?>
        {
            ["McpServers.my-mcp"] = new
            {
                type = "stdio",
                command = "npx",
                args = new[] { "-y", "my-mcp" },
                env = new Dictionary<string, string> { ["MCP_SECRET"] = "top-secret-token" },
            },
            ["Antigravity.Profiles.custom-agy"] = new
            {
                enabled = true,
                model = "gemini-4-hydrogen-medium",
                quotaScope = "gemini",
                costRank = 42,
            },
            ["DependencySync.Rules"] = new[]
            {
                new { manifest = "package.json", lockfile = "package-lock.json", command = "npm install --package-lock-only" },
            },
            ["Budget.MonthlyMoneyUsd"] = null,
        });

        var put = await host.Client.SendAsync(host.Local(HttpMethod.Put, "/config/machine", createPatch));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var bodyText = await put.Content.ReadAsStringAsync();
        Assert.DoesNotContain("top-secret-token", bodyText);

        var view = JsonDocument.Parse(bodyText).RootElement;
        Assert.Equal("stdio", Host.Field(view, "McpServers.my-mcp.Type").GetProperty("machine").GetString());
        Assert.True(Host.Field(view, "McpServers.my-mcp.Env").GetProperty("secret").GetBoolean());
        Assert.Equal("gemini-4-hydrogen-medium", Host.Field(view, "Antigravity.Profiles.custom-agy.Model").GetProperty("machine").GetString());
        Assert.Single(Host.Field(view, "DependencySync.Rules").GetProperty("machine").EnumerateArray());
        var monthly = Host.Field(view, "Budget.MonthlyMoneyUsd");
        Assert.False(monthly.TryGetProperty("machine", out _));
        Assert.Equal(25, monthly.GetProperty("effective").GetDecimal());
        Assert.True(view.GetProperty("pendingRestart").GetBoolean());
        var machineWritten = JsonNode.Parse(await File.ReadAllTextAsync(host.MachinePath))!["Capataz"]!;
        Assert.True((machineWritten["Budget"] as JsonObject)!.ContainsKey("MonthlyMoneyUsd"));
        Assert.Null(machineWritten["Budget"]!["MonthlyMoneyUsd"]);

        var removePatch = Patch(new Dictionary<string, object?>(), "McpServers.my-mcp", "Antigravity.Profiles.custom-agy");
        var removed = await host.Client.SendAsync(host.Local(HttpMethod.Put, "/config/machine", removePatch));
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);

        var after = await host.ViewAsync();
        Assert.DoesNotContain(after.GetProperty("fields").EnumerateArray(),
            f => f.GetProperty("path").GetString()!.StartsWith("McpServers.my-mcp", StringComparison.OrdinalIgnoreCase));
    }
}
