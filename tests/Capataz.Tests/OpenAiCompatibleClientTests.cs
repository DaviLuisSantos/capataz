using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Completions;
using Capataz.Core.Workers;
using Microsoft.Extensions.Configuration;

namespace Capataz.Tests;

public sealed class OpenAiCompatibleClientTests
{
    private sealed class StubHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Models { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var model = body.RootElement.GetProperty("model").GetString()!;
            Models.Add(model);
            return respond(model);
        }
    }

    private sealed class FixedTime : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => 0;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static OpenAiCompatibleClient Client(StubHandler handler, int? maxContext = null) => new(
        "cerebras",
        new OpenAiCompatibleOptions
        {
            Enabled = true,
            BaseUrl = "https://example.test/v1/",
            ApiKeyVariable = "TEST_KEY",
            Models = ["m1", "m2"],
            MaxContextTokens = maxContext,
        },
        new FixedTime(), _ => "secret", new HttpClient(handler));

    [Fact]
    public async Task An_answer_comes_with_tokens_and_the_model_that_gave_it()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK,
            """{"model":"m1-v2","choices":[{"message":{"content":"<think>x</think>{\"a\":1}"}}],"usage":{"prompt_tokens":10,"completion_tokens":4}}"""));
        var completion = new OpenAiCompatibleCompletion(Client(handler));

        var result = await completion.CompleteAsync(
            new TextCompletionRequest("hi", """{"type":"object"}""", TimeSpan.FromSeconds(5)), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("""{"a":1}""", result.Json);
        Assert.Equal(10, result.Usage!.InputTokens);
        Assert.Equal("m1-v2", result.Model);
        Assert.Equal(0m, result.CostUsd);
    }

    [Fact]
    public async Task A_rate_limited_model_falls_to_the_next_one()
    {
        var handler = new StubHandler(model => model == "m1"
            ? Json(HttpStatusCode.TooManyRequests, "{}")
            : Json(HttpStatusCode.OK, """{"choices":[{"message":{"content":"ok"}}]}"""));

        var answer = await Client(handler).ChatAsync("hi", "{}", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal("ok", answer.Content);
        Assert.Equal("m2", answer.Model);
        Assert.Equal(["m1", "m2"], handler.Models);
    }

    [Fact]
    public async Task A_prompt_above_the_context_limit_is_not_sent()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, "{}"));

        var answer = await Client(handler, maxContext: 10).ChatAsync(new string('a', 400), "{}", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.NotNull(answer.Error);
        Assert.Empty(handler.Models);
    }

    [Fact]
    public void The_configuration_overrides_only_the_fields_it_names_in_a_preset()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Capataz:OpenAiCompatible:cerebras:Enabled"] = "true",
        }).Build();
        var options = configuration.GetSection("Capataz").Get<CapatazOptions>()!;

        Assert.NotNull(options.CompatibleProvider("CEREBRAS"));
        Assert.Equal("CEREBRAS_API_KEY", options.OpenAiCompatible["cerebras"].ApiKeyVariable);
        Assert.Equal(["gpt-oss-120b"], options.OpenAiCompatible["cerebras"].Models);
        Assert.Null(options.CompatibleProvider("groq"));
    }
}
