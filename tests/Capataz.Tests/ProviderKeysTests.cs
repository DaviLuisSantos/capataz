using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Config;

namespace Capataz.Tests;

public sealed class ProviderKeysTests
{
    [Fact]
    public void OpenRouter_key_also_goes_to_the_variable_opencode_reads()
    {
        var options = new CapatazOptions();
        options.OpenRouter.ApiKeyVariable = "MY_OR_KEY";

        Assert.Equal(["MY_OR_KEY", "OPENROUTER_API_KEY"], ProviderKeys.Variables("openrouter", options));
        Assert.Equal(["GEMINI_API_KEY"], ProviderKeys.Variables("gemini", new CapatazOptions()));
        Assert.Empty(ProviderKeys.Variables("claude", options));
        Assert.Equal(["GROQ_API_KEY"], ProviderKeys.Variables("groq", options));
        Assert.Equal(["CEREBRAS_API_KEY"], ProviderKeys.Variables("Cerebras", options));
    }

    [Fact]
    public void Save_writes_every_variable_and_tells_whether_it_persists()
    {
        var process = new Dictionary<string, string?>();
        var user = new Dictionary<string, string?>();

        Assert.True(ProviderKeys.Save(["A", "B"], "sk-or-123456", (n, v) => process[n] = v, (n, v) => user[n] = v));
        Assert.Equal("sk-or-123456", process["B"]);
        Assert.Equal("sk-or-123456", user["A"]);
        Assert.False(ProviderKeys.Save(["A"], "sk-or-123456", (n, v) => process[n] = v, null));
        Assert.False(ProviderKeys.IsPlausible("sk-or 123456"));
    }

    [Fact]
    public async Task OpenRouter_code_is_exchanged_once_with_the_verifier_of_the_flow()
    {
        var handler = new ExchangeHandler();
        var time = new ClaudeUsageTests.ManualTime(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        var auth = new OpenRouterAuth(new HttpClient(handler), time);

        var url = auth.Start("http://localhost:7777/config/openrouter/callback", "opencode");
        Assert.StartsWith(OpenRouterAuth.AuthorizeUrl + "?callback_url=http%3A%2F%2Flocalhost%3A7777", url);
        Assert.Contains("code_challenge_method=S256", url);

        var (key, error, tag) = await auth.ExchangeAsync("the-code", CancellationToken.None);
        Assert.Null(error);
        Assert.Equal("sk-or-v1-abcdef", key);
        Assert.Equal("opencode", tag);
        Assert.Equal("the-code", handler.Body!.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrEmpty(handler.Body.RootElement.GetProperty("code_verifier").GetString()));

        // The flow is spent, and a new one expires after ten minutes.
        Assert.Null((await auth.ExchangeAsync("the-code", CancellationToken.None)).Key);
        auth.Start("http://localhost:7777/config/openrouter/callback");
        time.Now += TimeSpan.FromMinutes(11);
        Assert.Null((await auth.ExchangeAsync("the-code", CancellationToken.None)).Key);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class ExchangeHandler : HttpMessageHandler
    {
        public int Calls;
        public JsonDocument? Body;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"key":"sk-or-v1-abcdef","user_id":"u"}""", Encoding.UTF8, "application/json"),
            };
        }
    }
}
