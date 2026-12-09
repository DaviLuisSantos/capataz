using Capataz.Core.Budget;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class CodexUsageTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 15, 0, 0, TimeSpan.Zero);

    private const string Reply =
        """{"id":2,"result":{"rateLimits":{"primary":{"usedPercent":77,"windowDurationMins":43200,"resetsAt":1798761600},"secondary":null}}}""";

    private const string InitializeReply = """{"id":1,"result":{"userAgent":"codex"}}""";

    [Fact]
    public void Parse_ReadsThePrimaryWindow()
    {
        var (windows, error) = CodexUsageReader.Parse(Reply);

        Assert.Null(error);
        var window = Assert.Single(windows);
        Assert.Equal(
            new ClaudeUsageWindow("primary", null, 77, DateTimeOffset.FromUnixTimeSeconds(1798761600), "30 dias", TimeSpan.FromDays(30)), window);
    }

    [Fact]
    public void Parse_ReadsBothWindowsAndToleratesMissingFields()
    {
        var (windows, error) = CodexUsageReader.Parse(
            """{"id":2,"result":{"rateLimits":{"primary":{"usedPercent":12.5,"windowDurationMins":300,"resetsAt":null},"secondary":{"usedPercent":40,"windowDurationMins":1440}}}}""");

        Assert.Null(error);
        Assert.Equal(["primary", "secondary"], windows.Select(w => w.Kind));
        Assert.Equal([12.5, 40d], windows.Select(w => w.UsedPercent));
        Assert.Equal(["5 horas", "1 dia"], windows.Select(w => w.ResetsText));
        Assert.All(windows, w => Assert.Null(w.ResetsAt));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"id":2,"result":{}}""")]
    [InlineData("""{"id":2,"result":{"rateLimits":{"primary":null,"secondary":null}}}""")]
    [InlineData("""{"id":2,"result":{"rateLimits":{"primary":{"usedPercent":1,"resetsAt":999999999999999}}}}""")]
    public void Parse_ReportsAnUnusableAnswer(string output)
    {
        var (windows, error) = CodexUsageReader.Parse(output);

        Assert.Empty(windows);
        Assert.NotNull(error);
    }

    [Fact]
    public void Parse_ReportsTheServerError()
    {
        var (windows, error) = CodexUsageReader.Parse("""{"id":2,"error":{"code":-32600,"message":"not logged in"}}""");

        Assert.Empty(windows);
        Assert.Contains("not logged in", error);
    }

    [Fact]
    public async Task Converse_SendsTheMessagesInOrderAndSkipsOtherLines()
    {
        var input = new StringWriter();
        var output = new ScriptedReader(
            input,
            (1, "warming up"),
            (1, """{"method":"notice","params":{}}"""),
            (1, """{"id":1,"method":"serverRequest"}"""),
            (1, InitializeReply),
            (3, Reply));

        var line = await CodexUsageReader.ConverseAsync(input, output, TimeSpan.FromSeconds(10), default);

        Assert.Equal(Reply, line);
        Assert.Equal(
            [
                """{"id":1,"method":"initialize","params":{"clientInfo":{"name":"capataz","version":"1.0"}}}""",
                """{"method":"initialized"}""",
                """{"id":2,"method":"account/rateLimits/read"}""",
            ],
            input.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).AsEnumerable());
    }

    [Fact]
    public async Task Converse_FailsWhenInitializeIsRefused()
    {
        var input = new StringWriter();
        var output = new ScriptedReader(input, (1, """{"id":1,"error":{"message":"bad client"}}"""));

        var e = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CodexUsageReader.ConverseAsync(input, output, TimeSpan.FromSeconds(10), default));

        Assert.Contains("bad client", e.Message);
        Assert.DoesNotContain("rateLimits", input.ToString());
    }

    [Fact]
    public async Task Converse_FailsWhenTheServerQuits()
    {
        var input = new StringWriter();
        var output = new ScriptedReader(input, (1, InitializeReply));

        var e = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CodexUsageReader.ConverseAsync(input, output, TimeSpan.FromSeconds(10), default));

        Assert.Contains("encerrou", e.Message);
    }

    [Fact]
    public async Task Converse_TimesOutOnASilentServer()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CodexUsageReader.ConverseAsync(new StringWriter(), new SilentReader(), TimeSpan.FromMilliseconds(50), default));

        Assert.Contains("demorou demais", e.Message);
    }

    [Fact]
    public async Task Converse_PropagatesTheCallerCancellation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CodexUsageReader.ConverseAsync(new StringWriter(), new SilentReader(), TimeSpan.FromMinutes(1), cts.Token));
    }

    [Fact]
    public async Task Reader_CachesAndKeepsLastWindowsOnFailure()
    {
        var time = new ClaudeUsageTests.ManualTime(Now);
        var calls = 0;
        var fail = false;
        var reader = new CodexUsageReader(
            _ =>
            {
                calls++;
                return fail ? Task.FromException<string>(new TaskCanceledException("sem resposta")) : Task.FromResult(Reply);
            },
            time);

        await reader.GetAsync(default);
        await reader.GetAsync(default);
        Assert.Equal(1, calls);

        fail = true;
        time.Now += CodexUsageReader.CacheFor;
        var stale = await reader.GetAsync(default);
        Assert.Equal(2, calls);
        Assert.Equal("sem resposta", stale.Error);
        Assert.Equal(77, Assert.Single(stale.Windows).UsedPercent);
        Assert.Equal(Now, stale.FetchedAt);

        fail = false;
        time.Now += CodexUsageReader.CacheFor;
        var fresh = await reader.GetAsync(default);
        Assert.Equal(3, calls);
        Assert.Null(fresh.Error);
        Assert.Equal(time.Now, fresh.FetchedAt);
    }

    [Fact]
    public async Task Peek_DoesNotWaitForTheRead()
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new CodexUsageReader(_ => answer.Task, new ClaudeUsageTests.ManualTime(Now));

        Assert.Null(reader.Peek());
        answer.SetResult(Reply);
        var status = await ClaudeUsageTests.PeekUntil(reader, s => s is not null);

        Assert.Null(status.Error);
        Assert.Single(status.Windows);
    }

    [Fact]
    public async Task Peek_ReportsAFailedFirstRead()
    {
        var reader = new CodexUsageReader(
            _ => throw new InvalidOperationException("sem codex"), new ClaudeUsageTests.ManualTime(Now));

        var status = await ClaudeUsageTests.PeekUntil(reader, s => s is not null);

        Assert.Equal("sem codex", status.Error);
        Assert.Empty(status.Windows);
    }

    [RealFact]
    public async Task Real_codex_reports_its_limits()
    {
        using var dir = new TempDir("capataz-codex-usage");
        var executable = Environment.GetEnvironmentVariable("CAPATAZ_CODEX") is { Length: > 0 } exe ? exe : "codex";
        var reader = new CodexUsageReader(
            ct => CodexUsageReader.RunCodexAsync(executable, dir.Path, ct), TimeProvider.System);

        var status = await reader.GetAsync(default);

        Assert.True(status.Error is null, status.Error);
        Assert.NotEmpty(status.Windows);
    }

    /// <summary>Hands out each line only after the client has written the given number of messages.</summary>
    private sealed class ScriptedReader(StringWriter input, params (int After, string Line)[] script) : TextReader
    {
        private int _next;

        public override Task<string?> ReadLineAsync()
        {
            if (_next >= script.Length) return Task.FromResult<string?>(null);
            var (after, line) = script[_next++];
            Assert.Equal(after, input.ToString().Count(c => c == '\n'));
            return Task.FromResult<string?>(line);
        }
    }

    private sealed class SilentReader : TextReader
    {
        public override Task<string?> ReadLineAsync() => new TaskCompletionSource<string?>().Task;
    }
}
