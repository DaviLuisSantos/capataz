using Capataz.Tests.Support;
using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class OpenRouterClientTests
{
    private const string First = "vendor/first:free";
    private const string Second = "vendor/second:free";

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private static OpenRouterClient Client(
        Func<string, HttpResponseMessage> respond,
        List<string>? models = null,
        TimeProvider? time = null,
        int maxPerMinute = 20,
        string? apiKey = "test-key",
        List<string>? configured = null, bool stopRepeatedText = false)
    {
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            using var body = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
            var model = body.RootElement.GetProperty("model").GetString()!;
            models?.Add(model);
            return respond(model);
        });

        var options = new CapatazOptions
        {
            OpenRouter = new OpenRouterOptions
            {
                Enabled = true,
                Models = configured ?? [First, Second],
                MaxRequestsPerMinute = maxPerMinute,
            },
        };

        options.StuckDetection.StopRepeatedText = stopRepeatedText;
        return Build.OpenRouterClient(Options.Create(options), new HttpClient(handler), time, _ => apiKey);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object payload) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage DailyLimit() => Json(HttpStatusCode.TooManyRequests, new
    {
        error = new { message = "Rate limit exceeded: free-models-per-day. Add 10 credits to unlock 1000 free model requests per day", code = 429 },
    });

    [Fact]
    public async Task The_daily_free_limit_on_every_free_model_is_an_exhausted_quota()
    {
        var sent = new List<string>();
        var client = Client(_ => DailyLimit(), sent);

        var response = await client.ChatAsync("hi", null, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Contains(Second, sent);
        Assert.True(response.Exhausted);
        Assert.Contains("free-models-per-day", response.Error);
        Assert.Equal(FailureClass.QuotaExhausted, FailureClassifier.Classify(response.Error).Class);
    }

    [Fact]
    public async Task A_model_that_refuses_the_schema_is_asked_again_with_it_in_the_prompt()
    {
        var bodies = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            bodies.Add(body);
            return body.Contains("response_format")
                ? Json(HttpStatusCode.BadRequest, new { error = new { message = "response_format is not supported by this model", code = 400 } })
                : Answer("{}");
        });
        var options = new CapatazOptions { OpenRouter = new OpenRouterOptions { Enabled = true, Models = [First, Second] } };
        var client = Build.OpenRouterClient(Options.Create(options), new HttpClient(handler), null, _ => "test-key");
        const string schema = """{"type":"object","title":"PlanShape"}""";

        var response = await client.ChatAsync("hi", schema, TimeSpan.FromSeconds(30), CancellationToken.None);
        await client.ChatAsync("again", schema, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal("{}", response.Content);
        // json_schema, json_object and the prompt alone; the second call already knows.
        Assert.Equal(4, bodies.Count);
        Assert.All(bodies, b => Assert.Contains(First, b));
        Assert.Contains("PlanShape", bodies[2]);
    }

    /// <summary>Measured on 15/12/2026: with the daily allowance at 0, some free models and the free router still answered.</summary>
    [Fact]
    public async Task After_the_daily_free_limit_of_one_model_another_free_model_still_answers()
    {
        var sent = new List<string>();
        var client = Client(m => m == First ? DailyLimit() : Answer("free answer"), sent);

        var response = await client.ChatAsync("hi", null, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(new[] { First, Second }, sent);
        Assert.Equal("free answer", response.Content);
    }

    [Fact]
    public async Task After_the_daily_free_limit_a_paid_model_of_the_list_is_still_tried()
    {
        const string paid = "vendor/paid";
        var sent = new List<string>();
        var client = Client(m => m == paid ? Answer("paid answer") : DailyLimit(), sent,
            configured: [First, Second, "openrouter/free", paid]);

        var response = await client.ChatAsync("hi", null, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(new[] { First, Second, "openrouter/free", paid }, sent);
        Assert.Null(response.Error);
        Assert.Equal("paid answer", response.Content);
    }

    [Fact]
    public async Task The_daily_free_limit_in_an_error_body_of_status_200_is_read_too()
    {
        var sent = new List<string>();
        var client = Client(_ => Json(HttpStatusCode.OK, new
        {
            error = new { message = "Rate limit exceeded: free-models-per-day", code = 429 },
        }), sent);

        var response = await client.ChatAsync("hi", null, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Contains(Second, sent);
        Assert.True(response.Exhausted);
        Assert.Equal(FailureClass.QuotaExhausted, FailureClassifier.Classify(response.Error).Class);
    }

    [Fact]
    public async Task A_rate_limit_of_one_model_still_tries_the_next_free_model()
    {
        var sent = new List<string>();
        var client = Client(m => m == First
            ? Json(HttpStatusCode.TooManyRequests, new { error = new { message = "vendor/first:free is temporarily rate-limited upstream", code = 429 } })
            : Answer("second answer"), sent);

        var response = await client.ChatAsync("hi", null, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(new[] { First, Second }, sent);
        Assert.Equal("second answer", response.Content);
    }

    private static HttpResponseMessage Answer(string content) => Json(HttpStatusCode.OK, new
    {
        choices = new[] { new { message = new { role = "assistant", content } } },
        usage = new { prompt_tokens = 11, completion_tokens = 7 },
    });

    private static HttpResponseMessage Error(HttpStatusCode status, string message) =>
        Json(status, new { error = new { code = (int)status, message } });

    private static Task<OpenRouterResponse> Chat(OpenRouterClient client, string? model = null) =>
        client.ChatAsync("hello", null, TimeSpan.FromSeconds(30), CancellationToken.None, model);

    [Fact]
    public async Task Success_sends_key_headers_and_schema_and_strips_think_block()
    {
        string? url = null, authorization = null, referer = null, title = null, sent = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            url = req.RequestUri?.ToString();
            authorization = req.Headers.Authorization?.ToString();
            referer = string.Join(",", req.Headers.GetValues("HTTP-Referer"));
            title = string.Join(",", req.Headers.GetValues("X-Title"));
            sent = await req.Content!.ReadAsStringAsync(ct);
            return Answer("<think>hidden</think>\n{\"ok\":true}");
        });
        var options = new CapatazOptions { OpenRouter = new OpenRouterOptions { Enabled = true, Models = [First] } };
        var client = Build.OpenRouterClient(Options.Create(options), new HttpClient(handler), null, _ => "test-key");

        var response = await client.ChatAsync(
            "hello", "{\"type\":\"object\"}", TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.True(client.IsEnabled);
        Assert.Equal(First, client.Model);
        Assert.Null(response.Error);
        Assert.False(response.Exhausted);
        Assert.Equal("{\"ok\":true}", response.Content);
        Assert.Equal(First, response.Model);
        Assert.Equal(11, response.Tokens!.InputTokens);
        Assert.Equal(7, response.Tokens.OutputTokens);
        Assert.Equal("https://openrouter.ai/api/v1/chat/completions", url);
        Assert.Equal("Bearer test-key", authorization);
        Assert.Equal("Capataz", referer);
        Assert.Equal("Capataz", title);

        using var body = JsonDocument.Parse(sent!);
        var format = body.RootElement.GetProperty("response_format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        var schema = format.GetProperty("json_schema");
        Assert.Equal("out", schema.GetProperty("name").GetString());
        Assert.True(schema.GetProperty("strict").GetBoolean());
        Assert.Equal("object", schema.GetProperty("schema").GetProperty("type").GetString());
    }

    /// <summary>Sends one keep-alive comment and then nothing, until the request is cancelled.</summary>
    private sealed class KeepAliveStream(TaskCompletionSource silent) : MemoryStream(": OPENROUTER PROCESSING\n\n"u8.ToArray())
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (await base.ReadAsync(buffer, cancellationToken) is var read and > 0)
                return read;
            silent.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private static HttpResponseMessage Sse(Stream stream) => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(stream) { Headers = { ContentType = new("text/event-stream") } },
    };

    [Fact]
    public async Task A_model_that_sends_no_token_gives_way_to_the_next()
    {
        var silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new ManualTimers();
        var sent = new List<string>();
        var client = Client(
            m => Sse(m == First
                ? new KeepAliveStream(silent)
                : new MemoryStream(Encoding.UTF8.GetBytes("""
                    : OPENROUTER PROCESSING

                    data: {"model":"vendor/second:free","choices":[{"delta":{"role":"assistant","content":"{\"ok\":"}}]}

                    data: {"model":"vendor/second:free","choices":[{"delta":{"content":"true}"},"finish_reason":"stop"}]}

                    data: {"choices":[{"delta":{"content":""},"finish_reason":"stop"}],"usage":{"prompt_tokens":11,"completion_tokens":7}}

                    data: [DONE]

                    """))),
            sent, time);

        var chat = Chat(client);
        await silent.Task.WaitAsync(TimeSpan.FromSeconds(20));
        time.Advance(TimeSpan.FromSeconds(15));
        var response = await chat.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(new[] { First, Second }, sent);
        Assert.Null(response.Error);
        Assert.Equal("{\"ok\":true}", response.Content);
        Assert.Equal(Second, response.Model);
        Assert.Equal(new TokenUsage(11, 0, 0, 7, 0), response.Tokens);
    }

    [Fact]
    public async Task The_text_of_only_one_model_is_passed_on_as_it_streams()
    {
        // The first model breaks off in the middle of its answer: the text of the second must not continue it.
        var client = Client(m => Sse(new MemoryStream(Encoding.UTF8.GetBytes(m == First
            ? "data: {\"choices\":[{\"delta\":{\"reasoning\":\"hmm\"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"half\"}}]}\n\n"
            : "data: {\"choices\":[{\"delta\":{\"content\":\"whole\"},\"finish_reason\":\"stop\"}]}\n\n"))));
        var pieces = new List<string>();

        var response = await client.ChatAsync("hello", null, TimeSpan.FromSeconds(30), CancellationToken.None, onDelta: piece =>
        {
            pieces.Add(piece);
            return ValueTask.CompletedTask;
        });

        Assert.Equal("whole", response.Content);
        Assert.Equal(["half"], pieces);
    }

    [Fact]
    public async Task A_repeating_stream_stops_without_sending_another_model_the_question()
    {
        var models = new List<string>();
        var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = new string('a', 128) } } } });
        var stream = string.Concat(Enumerable.Repeat($"data: {chunk}\n\n", 20));
        var client = Client(_ => Sse(new MemoryStream(Encoding.UTF8.GetBytes(stream))), models, stopRepeatedText: true);
        var response = await Chat(client);
        Assert.Contains("stuck_loop", response.Error);
        Assert.Single(models);
    }

    [Fact]
    public async Task Rate_limited_model_fails_over_to_the_next_one()
    {
        var models = new List<string>();
        var client = Client(
            m => m == First ? Error(HttpStatusCode.TooManyRequests, "slow down") : Answer("done"), models);

        var response = await Chat(client);

        Assert.Equal("done", response.Content);
        Assert.Equal(Second, response.Model);
        Assert.Null(response.Error);
        Assert.Equal(new[] { First, Second }, models);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "model not found")]
    [InlineData(HttpStatusCode.BadGateway, "upstream down")]
    [InlineData(HttpStatusCode.BadRequest, "No endpoints found for this model")]
    // An upstream outage passed on as a 400 (Nvidia, 2026-12-21: "DEGRADED function cannot be invoked").
    [InlineData(HttpStatusCode.BadRequest, "Provider returned error")]
    public async Task Unavailable_model_fails_over_to_the_next_one(HttpStatusCode status, string message)
    {
        var client = Client(m => m == First ? Error(status, message) : Answer("done"));

        var response = await Chat(client);

        Assert.Equal("done", response.Content);
        Assert.Equal(Second, response.Model);
    }

    [Fact]
    public async Task Empty_content_fails_over_to_the_next_one()
    {
        var client = Client(m => m == First ? Answer("<think>only thoughts</think>") : Answer("done"));

        var response = await Chat(client);

        Assert.Equal("done", response.Content);
        Assert.Equal(Second, response.Model);
    }

    [Fact]
    public async Task Requested_model_is_tried_first_and_then_the_rest_of_the_list()
    {
        var models = new List<string>();
        var client = Client(_ => Error(HttpStatusCode.TooManyRequests, "slow down"), models);

        await Chat(client, Second);

        Assert.Equal(new[] { Second, First }, models);
    }

    [Fact]
    public async Task All_models_rate_limited_reports_exhausted()
    {
        var models = new List<string>();
        var client = Client(_ => Error(HttpStatusCode.TooManyRequests, "slow down"), models);

        var response = await Chat(client);

        Assert.True(response.Exhausted);
        Assert.Null(response.Content);
        Assert.Contains("429", response.Error);
        Assert.Equal(new[] { First, Second }, models);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.PaymentRequired)]
    public async Task Other_client_errors_stop_at_once(HttpStatusCode status)
    {
        var models = new List<string>();
        var client = Client(_ => Error(status, "refused"), models);

        var response = await Chat(client);

        Assert.False(response.Exhausted);
        Assert.Contains(((int)status).ToString(), response.Error);
        Assert.Equal(new[] { First }, models);
    }

    [Fact]
    public async Task Missing_key_disables_the_client_and_sends_nothing()
    {
        var models = new List<string>();
        var client = Client(_ => Answer("done"), models, apiKey: null);

        var response = await Chat(client);

        Assert.False(client.IsEnabled);
        Assert.Contains("OPENROUTER_API_KEY", response.Error);
        Assert.False(response.Exhausted);
        Assert.Empty(models);
    }

    [Fact]
    public async Task Limiter_skips_requests_without_waiting_until_the_window_slides()
    {
        var models = new List<string>();
        var time = new ManualTimeProvider();
        var client = Client(_ => Answer("done"), models, time, maxPerMinute: 2);

        Assert.Null((await Chat(client)).Error);
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Null((await Chat(client)).Error);

        var limited = await Chat(client);
        Assert.True(limited.Exhausted);
        Assert.NotNull(limited.Error);
        Assert.Equal(2, models.Count);

        // Only the first request has left the window.
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Null((await Chat(client)).Error);
        Assert.True((await Chat(client)).Exhausted);
        Assert.Equal(3, models.Count);
    }

    [Fact]
    public void RetryAfterRespectsDeltaAndDate()
    {
        using var response = new HttpResponseMessage();
        var now = DateTimeOffset.UnixEpoch;
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(94));
        Assert.Equal(94, OpenRouterClient.RetrySeconds(response, now));
    }

    [Fact]
    public void RetryAfterRespectsDeltaAndDate_WithOffset()
    {
        using var response = new HttpResponseMessage();
        var now = DateTimeOffset.UnixEpoch;
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(125));
        Assert.Equal(125, OpenRouterClient.RetrySeconds(response, now));
    }
}
