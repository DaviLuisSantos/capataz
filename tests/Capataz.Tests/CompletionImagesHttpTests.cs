using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Completions;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class CompletionImagesHttpTests : IDisposable
{
    private static readonly byte[] Bytes = [1, 2, 3, 250];

    private readonly string _image = Path.Combine(Path.GetTempPath(), $"capataz-image-{Guid.NewGuid():N}.png");

    public CompletionImagesHttpTests() => File.WriteAllBytes(_image, Bytes);

    public void Dispose() => File.Delete(_image);

    private sealed class CapturingHandler(string answer) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(answer, Encoding.UTF8, "application/json"),
            };
        }
    }

    private static CapturingHandler Gemini() => new("""{"candidates":[{"content":{"parts":[{"text":"{}"}]}}]}""");

    private static CapturingHandler Chat() => new("""{"choices":[{"message":{"content":"{}"}}]}""");

    private static GeminiCompletion GeminiProvider(CapturingHandler handler) => new(Build.GeminiClient(
        Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true, FirstTokenTimeoutSeconds = 0 } }),
        new HttpClient(handler), environment: _ => "key"));

    private static OpenAiCompatibleCompletion Compatible(CapturingHandler handler, params string[] visionModels) => new(
        new OpenAiCompatibleClient(
            "cerebras",
            new OpenAiCompatibleOptions
            {
                Enabled = true,
                BaseUrl = "https://example.test/v1",
                ApiKeyVariable = "TEST_KEY",
                Models = ["text-model"],
                VisionModels = [.. visionModels],
            },
            TimeProvider.System, _ => "secret", new HttpClient(handler),
            Build.FreeQuotaTracker(Options.Create(new CapatazOptions()), time: TimeProvider.System)));

    private TextCompletionRequest WithImage(string? model = null) => new(
        "hi", "", TimeSpan.FromSeconds(30), Model: model, Images: [new CompletionImage(_image, "image/png")]);

    [Fact]
    public async Task Gemini_sends_each_image_as_inline_data()
    {
        var handler = Gemini();

        var result = await GeminiProvider(handler).CompleteAsync(WithImage(), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var parts = body.RootElement.GetProperty("contents")[0].GetProperty("parts");
        Assert.Equal(2, parts.GetArrayLength());
        Assert.Equal("hi", parts[0].GetProperty("text").GetString());
        var inline = parts[1].GetProperty("inlineData");
        Assert.Equal("image/png", inline.GetProperty("mimeType").GetString());
        Assert.Equal(Convert.ToBase64String(Bytes), inline.GetProperty("data").GetString());
    }

    [Fact]
    public async Task An_openai_compatible_model_gets_the_image_as_a_data_uri()
    {
        var handler = Chat();

        var result = await Compatible(handler, "vision-model").CompleteAsync(WithImage("text-model"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal("vision-model", body.RootElement.GetProperty("model").GetString());
        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        Assert.Equal("hi", content[0].GetProperty("text").GetString());
        Assert.Equal("image_url", content[1].GetProperty("type").GetString());
        Assert.Equal(
            "data:image/png;base64," + Convert.ToBase64String(Bytes),
            content[1].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Fact]
    public async Task A_provider_without_vision_models_is_skipped_not_called()
    {
        var handler = Chat();
        var completion = Compatible(handler);

        var result = await completion.CompleteAsync(WithImage(), CancellationToken.None);

        Assert.False(completion.AcceptsImages);
        Assert.True(result.NotRun);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task A_request_without_images_builds_the_same_body_as_before()
    {
        var gemini = Gemini();
        var chat = Chat();
        var request = new TextCompletionRequest("hi", "", TimeSpan.FromSeconds(30));

        await GeminiProvider(gemini).CompleteAsync(request, CancellationToken.None);
        await Compatible(chat, "vision-model").CompleteAsync(request, CancellationToken.None);

        Assert.Equal("""{"contents":[{"role":"user","parts":[{"text":"hi"}]}]}""", Assert.Single(gemini.Bodies));
        Assert.Equal("""{"model":"text-model","messages":[{"role":"user","content":"hi"}]}""", Assert.Single(chat.Bodies));
    }
}
