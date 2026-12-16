using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Capataz.Core;
using Capataz.Core.Budget;

namespace Capataz.Tests;

public sealed class UsageMeterTests : IDisposable
{
    private const string Key = "sk-segredo-123";
    private const string Url = "https://usage.example.test/v1/quota";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "capataz-meters-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTime _time = new();

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
                Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private UsageMeters Meters(HttpMessageHandler? handler = null, UsageOptions? options = null, string? key = Key) =>
        new(options ?? new UsageOptions(), _directory, _time, handler, name => name == "METER_KEY" ? key : null);

    private static UsageMeterOptions Http() => new() { Url = Url, UsedPercentPath = "percent" };

    private static (IReadOnlyList<UsageWindow> Windows, UsageAmount? Balance, string? Error) Parse(
        string body, string? percent = null, string? used = null, string? limitPath = null, decimal? limit = null,
        string? remaining = null, string? resetsAt = null) =>
        UsageMeters.ParseHttp(body, new UsageMeterOptions
        {
            UsedPercentPath = percent,
            UsedPath = used,
            LimitPath = limitPath,
            Limit = limit,
            RemainingPath = remaining,
            ResetsAtPath = resetsAt,
            Currency = "USD",
        });

    [Fact]
    public void ParseHttp_PercentComesFirst()
    {
        var (windows, balance, error) = Parse("""{"p":42,"u":10,"l":100}""", percent: "p", used: "u", limitPath: "l");

        Assert.Null(error);
        Assert.Null(balance);
        var window = Assert.Single(windows);
        Assert.Equal(42, window.UsedPercent);
        Assert.Equal("Uso", window.Label);
    }

    [Fact]
    public void ParseHttp_UsedAndLimitComeBeforeRemaining()
    {
        var (windows, _, _) = Parse("""{"u":25,"l":50,"r":1}""", used: "u", limitPath: "l", remaining: "r");

        Assert.Equal(50, Assert.Single(windows).UsedPercent);
    }

    [Fact]
    public void ParseHttp_RemainingAndLimit()
    {
        var (windows, _, _) = Parse("""{"r":75}""", remaining: "r", limit: 100);

        Assert.Equal(25, Assert.Single(windows).UsedPercent);
    }

    [Fact]
    public void ParseHttp_UsedAndRemainingAddUpToTheLimit()
    {
        var (windows, balance, _) = Parse("""{"u":30,"r":90}""", used: "u", remaining: "r");

        Assert.Null(balance);
        Assert.Equal(25, Assert.Single(windows).UsedPercent);
    }

    [Fact]
    public void ParseHttp_LimitFromThePathWinsOverTheFixedOne()
    {
        var (windows, _, _) = Parse("""{"u":25,"l":50}""", used: "u", limitPath: "l", limit: 1000);

        Assert.Equal(50, Assert.Single(windows).UsedPercent);
    }

    [Theory]
    [InlineData("""{"p":140}""", 100)]
    [InlineData("""{"p":-3}""", 0)]
    public void ParseHttp_WindowIsClamped(string body, double expected)
    {
        Assert.Equal(expected, Assert.Single(Parse(body, percent: "p").Windows).UsedPercent);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void ParseHttp_InvalidLimitTurnsRemainingIntoBalance(int limit)
    {
        var (windows, balance, error) = Parse("""{"r":3.5}""", remaining: "r", limit: limit);

        Assert.Null(error);
        Assert.Empty(windows);
        Assert.Equal(new UsageAmount("Saldo", 3.5m, "USD"), balance);
    }

    [Fact]
    public void ParseHttp_ZeroLimitTurnsUsedIntoSpending()
    {
        var (windows, balance, _) = Parse("""{"u":12.25,"l":0}""", used: "u", limitPath: "l");

        Assert.Empty(windows);
        Assert.Equal(new UsageAmount("Gasto", 12.25m, "USD"), balance);
    }

    [Fact]
    public void ParseHttp_NumericSegmentIndexesAList()
    {
        var (_, balance, error) = Parse(
            """{"balance_infos":[{"total_balance":"7.10"},{"total_balance":"99"}]}""",
            remaining: "balance_infos.0.total_balance");

        Assert.Null(error);
        Assert.Equal(7.10m, balance?.Amount);
    }

    [Fact]
    public void ParseHttp_NumericTextIsInvariant()
    {
        var (windows, _, _) = Parse("""{"p":"12.5"}""", percent: "p");

        Assert.Equal(12.5, Assert.Single(windows).UsedPercent);
    }

    [Theory]
    [InlineData("\"2026-12-20T00:00:00Z\"")]
    [InlineData("1797724800")]
    [InlineData("\"1797724800\"")]
    [InlineData("1797724800000")]
    public void ParseHttp_ReadsTheResetDate(string value)
    {
        var (windows, _, _) = Parse($$"""{"p":1,"at":{{value}}}""", percent: "p", resetsAt: "at");

        Assert.Equal(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), Assert.Single(windows).ResetsAt);
    }

    [Fact]
    public void ParseHttp_UsesTheConfiguredWindowLabel()
    {
        var (windows, _, _) = UsageMeters.ParseHttp("""{"p":1}""",
            new UsageMeterOptions { UsedPercentPath = "p", WindowLabel = "Semana" });

        Assert.Equal("Semana", Assert.Single(windows).Label);
    }

    [Theory]
    [InlineData("nada disso")]
    [InlineData("")]
    public void ParseHttp_InvalidJsonIsAnErrorWithoutTheBody(string body)
    {
        var (windows, balance, error) = Parse(body, percent: "p");

        Assert.Empty(windows);
        Assert.Null(balance);
        Assert.Equal("A resposta não é um JSON válido.", error);
    }

    [Theory]
    [InlineData("""{"outro":1}""", "p")]
    [InlineData("""{"p":"abc"}""", "p")]
    [InlineData("""{"lista":[1]}""", "lista.5")]
    [InlineData("""{"p":1}""", "p.dentro")]
    public void ParseHttp_MissingFieldIsAnError(string body, string path)
    {
        var (windows, balance, error) = Parse(body, percent: path);

        Assert.Empty(windows);
        Assert.Null(balance);
        Assert.Equal("Nenhum dos campos configurados foi encontrado na resposta.", error);
    }

    [Fact]
    public async Task ReadAsync_BuildsTheEntry()
    {
        var meter = Http();
        meter.Color = "#12ab9f";
        var entry = await Meters(new StubHandler(_ => Json("""{"percent":42}""")))
            .ReadAsync("Meu Serviço", meter, CancellationToken.None);

        Assert.Equal("meter-meu-servico", entry.Id);
        Assert.Equal("Meu Serviço", entry.Name);
        Assert.Equal("Meu Serv", entry.Short);
        Assert.Equal("#12ab9f", entry.Color);
        Assert.Equal("custom", entry.Kind);
        Assert.Equal("letter", entry.Mark);
        Assert.True(entry.Active);
        Assert.False(entry.Checking);
        Assert.Empty(entry.Workers);
        Assert.Null(entry.Error);
        Assert.Equal(_time.GetUtcNow(), entry.FetchedAt);
        Assert.Equal(42, Assert.Single(entry.Windows).UsedPercent);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("vermelho")]
    [InlineData("#12345g")]
    public async Task ReadAsync_InvalidColorBecomesGrey(string? color)
    {
        var meter = Http();
        meter.Color = color;
        var entry = await Meters(new StubHandler(_ => Json("""{"percent":1}""")))
            .ReadAsync("x", meter, CancellationToken.None);

        Assert.Equal("#8a8f98", entry.Color);
    }

    [Theory]
    [InlineData("http://usage.example.test/quota")]
    [InlineData("ftp://usage.example.test/quota")]
    public async Task ReadAsync_RefusesExternalPlainHttp(string url)
    {
        var handler = new StubHandler(_ => Json("""{"percent":1}"""));
        var meter = Http();
        meter.Url = url;

        var entry = await Meters(handler).ReadAsync("x", meter, CancellationToken.None);

        Assert.Empty(handler.Requests);
        Assert.NotNull(entry.Error);
        Assert.DoesNotContain("example.test", entry.Error);
        Assert.Null(entry.FetchedAt);
    }

    [Theory]
    [InlineData("http://127.0.0.1:9/quota")]
    [InlineData("http://localhost:9/quota")]
    [InlineData("http://[::1]:9/quota")]
    public async Task ReadAsync_AllowsPlainHttpOnLoopback(string url)
    {
        var handler = new StubHandler(_ => Json("""{"percent":1}"""));
        var meter = Http();
        meter.Url = url;

        var entry = await Meters(handler).ReadAsync("x", meter, CancellationToken.None);

        Assert.Null(entry.Error);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ReadAsync_DoesNotFollowRedirects()
    {
        // A loopback server, so that the real default handler is the one under test.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var requests = 0;
        using var stop = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    Interlocked.Increment(ref requests);
                    var stream = client.GetStream();
                    var received = new StringBuilder();
                    var buffer = new byte[4096];
                    int read;
                    while (!received.ToString().Contains("\r\n\r\n") && (read = await stream.ReadAsync(buffer, stop.Token)) > 0)
                        received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    var response = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{port}/outro\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(response, stop.Token);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException)
            {
            }
        });

        var meter = Http();
        meter.Url = $"http://127.0.0.1:{port}/quota";
        var entry = await Meters().ReadAsync("x", meter, CancellationToken.None);

        stop.Cancel();
        listener.Stop();
        await server;

        Assert.Equal("O servidor respondeu HTTP 302.", entry.Error);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task ReadAsync_SendsTheKeyWithTheConfiguredHeaderAndPrefix()
    {
        var handler = new StubHandler(_ => Json("""{"percent":1}"""));
        var meter = Http();
        meter.ApiKeyVariable = "METER_KEY";
        meter.KeyHeader = "X-Api-Key";
        meter.KeyPrefix = "Token ";

        await Meters(handler).ReadAsync("x", meter, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("Token " + Key, Assert.Single(request.Headers.GetValues("X-Api-Key")));
    }

    public static TheoryData<string> Failures => new() { "status", "body", "json", "exception", "header" };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task ReadAsync_NoErrorCarriesTheKeyTheUrlOrTheBody(string failure)
    {
        var body = $"corpo com {Key} e {Url}";
        var handler = new StubHandler(_ => failure switch
        {
            "status" => Json(body, HttpStatusCode.Unauthorized),
            "json" => Json(body),
            "exception" => throw new HttpRequestException($"falhou em {Url} com {Key}"),
            _ => Json($$"""{"outro":"{{Key}}"}"""),
        });
        var meter = Http();
        meter.ApiKeyVariable = "METER_KEY";
        if (failure == "header")
            meter.KeyHeader = "cabeçalho inválido:";

        var entry = await Meters(handler).ReadAsync("x", meter, CancellationToken.None);

        Assert.NotNull(entry.Error);
        Assert.DoesNotContain(Key, entry.Error);
        Assert.DoesNotContain("example.test", entry.Error);
        Assert.DoesNotContain("corpo com", entry.Error);
    }

    [Fact]
    public async Task ReadAsync_NonSuccessStatusNamesTheCode()
    {
        var entry = await Meters(new StubHandler(_ => Json("{}", HttpStatusCode.ServiceUnavailable)))
            .ReadAsync("x", Http(), CancellationToken.None);

        Assert.Equal("O servidor respondeu HTTP 503.", entry.Error);
    }

    [Fact]
    public async Task ReadAsync_BodyOverOneMegabyteIsAnError()
    {
        var body = "{\"percent\":1,\"x\":\"" + new string('a', 1024 * 1024) + "\"}";
        var entry = await Meters(new StubHandler(_ => Json(body))).ReadAsync("x", Http(), CancellationToken.None);

        Assert.Equal("A resposta passa de 1 MB.", entry.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ReadAsync_MissingVariableDoesNotCallTheHandler(string? key)
    {
        var handler = new StubHandler(_ => Json("""{"percent":1}"""));
        var meter = Http();
        meter.ApiKeyVariable = "METER_KEY";

        var entry = await Meters(handler, key: key).ReadAsync("x", meter, CancellationToken.None);

        Assert.Empty(handler.Requests);
        Assert.Contains("METER_KEY", entry.Error);
    }

    [Fact]
    public void Peek_ListsOnlyEnabledMeters()
    {
        var options = new UsageOptions();
        var off = Http();
        off.Enabled = false;
        options.Meters["desligado"] = off;

        Assert.Empty(Meters(new StubHandler(_ => Json("{}")), options).Peek());
    }

    [Fact]
    public async Task Peek_IsCheckingBeforeTheFirstReading()
    {
        using var release = new ManualResetEventSlim();
        var handler = new StubHandler(_ =>
        {
            release.Wait(TimeSpan.FromSeconds(10));
            return Json("""{"percent":7}""");
        });
        var options = new UsageOptions();
        options.Meters["api"] = Http();
        var meters = Meters(handler, options);

        var first = Assert.Single(meters.Peek());
        Assert.True(first.Checking);
        Assert.Empty(first.Windows);

        release.Set();
        var read = await Until(meters, e => !e.Checking);
        Assert.Equal(7, Assert.Single(read.Windows).UsedPercent);
    }

    [Fact]
    public async Task Peek_FailureAfterSuccessKeepsTheLastReading()
    {
        var fail = false;
        var handler = new StubHandler(_ =>
            fail ? Json("{}", HttpStatusCode.InternalServerError) : Json("""{"percent":33}"""));
        var options = new UsageOptions();
        options.Meters["api"] = Http();
        var meters = Meters(handler, options);

        var good = await Until(meters, e => !e.Checking);
        Assert.Null(good.Error);

        fail = true;
        _time.Advance(TimeSpan.FromSeconds(300));

        var stale = await Until(meters, e => e.Error is not null);
        Assert.Equal("O servidor respondeu HTTP 500.", stale.Error);
        Assert.Equal(33, Assert.Single(stale.Windows).UsedPercent);
        Assert.Equal(good.FetchedAt, stale.FetchedAt);
    }

    private static async Task<UsageEntry> Until(UsageMeters meters, Func<UsageEntry, bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var entry = Assert.Single(meters.Peek());
            if (done(entry))
                return entry;
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "O medidor não chegou ao estado esperado.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public void ParseCommand_ReadsWindowsAndBalance()
    {
        var (windows, balance, error) = UsageMeters.ParseCommand(
            """{"windows":[{"label":"Semana","usedPercent":42,"resetsAt":"2026-12-20T00:00:00Z"}],"balance":{"amount":3.5,"currency":"USD"},"error":null}""");

        Assert.Null(error);
        Assert.Equal(new UsageWindow("Semana", 42, new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero)), Assert.Single(windows));
        Assert.Equal(new UsageAmount("Saldo", 3.5m, "USD"), balance);
    }

    [Fact]
    public void ParseCommand_KeepsAReportedError()
    {
        Assert.Equal("sem sessão", UsageMeters.ParseCommand("""{"error":"sem sessão"}""").Error);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("não é json")]
    [InlineData("""{"windows":[{"label":"Semana"}]}""")]
    public void ParseCommand_InvalidOutputIsAnError(string output)
    {
        var (windows, balance, error) = UsageMeters.ParseCommand(output);

        Assert.Empty(windows);
        Assert.Null(balance);
        Assert.NotNull(error);
    }

    // Prints a file, or exits with a code: the two things the platform shell can do without quoting trouble.
    private UsageMeterOptions Command(string? output, int exitCode = 0)
    {
        Directory.CreateDirectory(_directory);
        if (output is not null)
            File.WriteAllText(Path.Combine(_directory, "out.json"), output);
        var windows = OperatingSystem.IsWindows();
        return new UsageMeterOptions
        {
            Source = "command",
            Executable = windows ? Environment.GetEnvironmentVariable("ComSpec") ?? "cmd" : "/bin/sh",
            Arguments = (windows, output) switch
            {
                (true, not null) => ["/d", "/c", "type", "out.json"],
                (true, null) => ["/d", "/c", "exit", exitCode.ToString()],
                (false, not null) => ["-c", "cat out.json"],
                (false, null) => ["-c", $"echo {Key} >&2; exit {exitCode}"],
            },
        };
    }

    [Fact]
    public async Task ReadAsync_CommandWithValidOutput()
    {
        var meter = Command("""{"windows":[{"label":"Semana","usedPercent":42}]}""");

        var entry = await Meters().ReadAsync("cli", meter, CancellationToken.None);

        Assert.Null(entry.Error);
        Assert.Equal(42, Assert.Single(entry.Windows).UsedPercent);
    }

    [Fact]
    public async Task ReadAsync_CommandWithInvalidOutput()
    {
        var entry = await Meters().ReadAsync("cli", Command("isso nao e json"), CancellationToken.None);

        Assert.Equal("O comando não respondeu em JSON.", entry.Error);
    }

    [Fact]
    public async Task ReadAsync_CommandWithNonZeroExit()
    {
        var entry = await Meters().ReadAsync("cli", Command(null, exitCode: 3), CancellationToken.None);

        Assert.Equal("O comando terminou com o código 3.", entry.Error);
        Assert.Null(entry.FetchedAt);
    }
}
