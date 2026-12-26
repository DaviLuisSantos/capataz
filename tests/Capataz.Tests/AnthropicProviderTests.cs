using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Completions;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public sealed class AnthropicProviderTests : IDisposable
{
    private const string Schema = """{"type":"object","properties":{"title":{"type":"string","maxLength":40}},"required":["title"]}""";
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"capataz-spend-{Guid.NewGuid():N}.json");

    public void Dispose() => File.Delete(_file);

    private AnthropicSpend Spend(decimal? limit) => new(() => limit, _file, TimeProvider.System);

    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        public string? Key { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            Key = request.Headers.ToString();
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static AnthropicCompletion Api(AnthropicSpend spend, HttpMessageHandler handler, bool enabled = true) =>
        new(new AnthropicOptions { Enabled = enabled }, spend, _ => "test-key", new HttpClient(handler));

    private static readonly TextCompletionRequest Request = new("Name this thread.", Schema, TimeSpan.FromSeconds(30));

    [Fact]
    public async Task A_call_is_counted_at_the_price_of_each_attempt_and_the_total_survives_a_restart()
    {
        // A declined attempt on Opus and its fallback: 1000 in at US$ 4, then 1000 in and 100 out at US$ 5 / 25.
        var handler = new Handler(HttpStatusCode.OK, """
            {"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-4-8","stop_reason":"end_turn","stop_sequence":null,
             "content":[{"type":"text","text":"{\"title\":\"Spend limit\"}","citations":null}],
             "usage":{"input_tokens":1000,"output_tokens":100,"iterations":[
               {"type":"message","model":"claude-opus-5-6","input_tokens":1000,"output_tokens":0,"cache_read_input_tokens":0,"cache_creation_input_tokens":0},
               {"type":"fallback_message","model":"claude-opus-4-8","input_tokens":1000,"output_tokens":100,"cache_read_input_tokens":0,"cache_creation_input_tokens":0}]}}
            """);

        var result = await Api(Spend(10m), handler).CompleteAsync(Request, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal("Spend limit", JsonDocument.Parse(result.Json!).RootElement.GetProperty("title").GetString());
        Assert.Equal(0.0115m, result.CostUsd);
        Assert.Equal(0.0115m, Spend(10m).SpentUsd);
        Assert.Contains("Authorization: Bearer test-key", handler.Key);
        var sent = JsonDocument.Parse(handler.Bodies.Single()).RootElement;
        Assert.Equal("user", sent.GetProperty("messages")[0].GetProperty("role").GetString());
        var schema = sent.GetProperty("output_config").GetProperty("format").GetProperty("schema");
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.False(schema.GetProperty("properties").GetProperty("title").TryGetProperty("maxLength", out _));
    }

    [Fact]
    public async Task No_request_leaves_when_it_does_not_fit_in_the_limit_or_the_provider_is_off()
    {
        var handler = new Handler(HttpStatusCode.OK, "{}");

        var full = await Api(Spend(0.10m), handler).CompleteAsync(Request, default);
        var off = await Api(Spend(null), handler, enabled: false).CompleteAsync(Request, default);

        Assert.Contains("monthly limit", full.Error);
        Assert.Contains("switched off", off.Error);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task A_refused_key_costs_nothing()
    {
        var handler = new Handler(HttpStatusCode.Unauthorized,
            """{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}""");
        var spend = Spend(10m);

        var result = await Api(spend, handler).CompleteAsync(Request, default);

        Assert.Contains("refused the key", result.Error);
        Assert.Equal(0m, spend.SpentUsd);
    }

    private const string Refused = """{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}""";

    [Fact]
    public async Task The_system_prompt_goes_apart_and_is_cached()
    {
        // The answer does not matter here: only what was sent.
        var handler = new Handler(HttpStatusCode.Unauthorized, Refused);
        var api = Api(Spend(10m), handler);

        await api.CompleteAsync(Request with { SystemPrompt = "Stable rules." }, default);
        await api.CompleteAsync(Request, default);

        Assert.Equal(2, handler.Bodies.Count);
        var with = JsonDocument.Parse(handler.Bodies[0]).RootElement;
        var block = Assert.Single(with.GetProperty("system").EnumerateArray());
        Assert.Equal("Stable rules.", block.GetProperty("text").GetString());
        Assert.Equal("ephemeral", block.GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal("Name this thread.", UserText(with));
        Assert.False(JsonDocument.Parse(handler.Bodies[1]).RootElement.TryGetProperty("system", out _));
    }

    [Fact]
    public async Task The_lead_sends_the_stable_prefix_as_the_cached_system_prompt()
    {
        var handler = new Handler(HttpStatusCode.Unauthorized, Refused);
        var request = new LeadRequest("repo", "Edit a.cs", ["codex"], null, null, RepoMap: "src/Map.cs");

        await new AnthropicLead(Api(Spend(10m), handler), new CapatazOptions()).PlanAsync(request, default);

        var sent = JsonDocument.Parse(Assert.Single(handler.Bodies)).RootElement;
        var system = Assert.Single(sent.GetProperty("system").EnumerateArray());
        var blind = request with { NoTools = true };
        Assert.Equal(LeadPrompt.StablePrefix(blind), system.GetProperty("text").GetString());
        Assert.Equal("ephemeral", system.GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal(LeadPrompt.JobPart(blind), UserText(sent));
    }

    private static string? UserText(JsonElement sent) =>
        Assert.Single(sent.GetProperty("messages")[0].GetProperty("content").EnumerateArray()).GetProperty("text").GetString();

    [Fact]
    public void Runs_in_parallel_share_what_is_left()
    {
        var spend = Spend(3m);
        using var first = spend.Reserve(2m, partial: true, out _);
        var second = spend.Reserve(2m, partial: true, out _);
        Assert.Equal((2m, 1m), (first!.HeldUsd, second!.HeldUsd));
        Assert.Null(spend.Reserve(2m, partial: true, out var refusal));
        Assert.Contains("monthly limit", refusal);

        second.Settle(0.25m);
        Assert.Equal(0.25m, spend.SpentUsd);
        Assert.Null(spend.Refusal);
    }

    [Fact]
    public void Only_the_worker_of_the_key_gets_it()
    {
        var environment = new Dictionary<string, string> { ["ANTHROPIC_API_KEY"] = "test-key", ["CLAUDE_CODE_OAUTH_TOKEN"] = "test-token" };

        var subscription = ClaudeEnvironment.Overrides(environment);
        var api = ClaudeEnvironment.Overrides(environment, apiKey: "test-key");

        Assert.Null(subscription["ANTHROPIC_API_KEY"]);
        Assert.Equal("test-key", api["ANTHROPIC_API_KEY"]);
        Assert.Null(api["CLAUDE_CODE_OAUTH_TOKEN"]);
    }

    [Fact]
    public void It_is_off_by_default_and_automatic_only_when_put_in_the_order()
    {
        var options = new CapatazOptions();
        Assert.False(WorkerDefaults.IsEnabled("anthropic", options));

        options.Anthropic.Enabled = true;
        Assert.True(WorkerDefaults.IsEnabled("anthropic", options));
        Assert.False(WorkerDefaults.IsAutomatic("anthropic", options));

        options.Router.Order = new() { ["high"] = ["anthropic"] };
        Assert.True(WorkerDefaults.IsAutomatic("anthropic", options));
    }

    [Fact]
    public void A_run_cut_off_is_charged_by_its_messages()
    {
        var meter = new AnthropicWorker.RunMeter("claude-opus-5-6");
        const string line = """{"type":"assistant","message":{"id":"m1","model":"claude-opus-5-6","content":[],"usage":{"input_tokens":1000000,"output_tokens":100000}}}""";
        meter.Read(line);
        meter.Read(line);
        meter.Read("""{"type":"result"}""");
        Assert.Equal(6m, meter.CostUsd);
    }
}
