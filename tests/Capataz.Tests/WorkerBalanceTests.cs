using System.Net;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class WorkerBalanceTests
{
    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public int Calls;
        public string? Authorization;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private sealed class FixedBalance(BalanceState state) : IWorkerBalance
    {
        public int Calls;

        public Task<BalanceState> CheckAsync(string worker, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(worker == "dsh" ? state : BalanceState.Unknown);
        }
    }

    private sealed class Fake(string name) : IWorker
    {
        public string Name => name;

        public Task<WorkerResult> RunAsync(string workingDirectory, string prompt, TimeSpan timeLimit,
            Func<OutputLine, ValueTask> onProgress, CancellationToken cancellationToken, WorkerSettings? settings = null) =>
            throw new NotSupportedException();
    }

    private static DeepSeekBalance Balance(Handler handler, DshOptions? options = null, string? key = "sk-test") =>
        Build.DeepSeekBalance(options ?? new DshOptions(), new HttpClient(handler), environment: _ => key);

    [Theory]
    [InlineData("""{"is_available":true,"balance_infos":[{"currency":"USD","total_balance":"3.50"}]}""", BalanceState.Available)]
    [InlineData("""{"is_available":true,"balance_infos":[{"currency":"CNY","total_balance":"0.00"}]}""", BalanceState.Empty)]
    [InlineData("""{"is_available":false,"balance_infos":[{"currency":"CNY","total_balance":"9.00"}]}""", BalanceState.Empty)]
    [InlineData("""{"is_available":true,"balance_infos":[{"currency":"CNY","total_balance":"0"},{"currency":"USD","total_balance":"1"}]}""", BalanceState.Available)]
    [InlineData("""{"is_available":true}""", BalanceState.Available)]
    [InlineData("""{"other":1}""", BalanceState.Unknown)]
    [InlineData("not json", BalanceState.Unknown)]
    public void Parse_reads_availability_and_totals(string body, BalanceState expected) =>
        Assert.Equal(expected, DeepSeekBalance.Parse(body));

    [Fact]
    public void A_balance_at_the_minimum_counts_as_empty() =>
        Assert.Equal(BalanceState.Empty,
            DeepSeekBalance.Parse("""{"is_available":true,"balance_infos":[{"total_balance":"0.50"}]}""", minBalance: 0.5m));

    [Fact]
    public async Task Reads_once_with_the_key_and_keeps_the_reading()
    {
        var handler = new Handler(HttpStatusCode.OK, """{"is_available":true,"balance_infos":[{"total_balance":"0"}]}""");
        var balance = Balance(handler);

        Assert.Equal(BalanceState.Empty, await balance.CheckAsync("dsh", CancellationToken.None));
        Assert.Equal(BalanceState.Empty, await balance.CheckAsync("dsh", CancellationToken.None));

        Assert.Equal(1, handler.Calls);
        Assert.Equal("Bearer sk-test", handler.Authorization);
    }

    [Fact]
    public async Task Payment_required_is_an_empty_account_and_other_errors_say_nothing()
    {
        Assert.Equal(BalanceState.Empty, await Balance(new Handler(HttpStatusCode.PaymentRequired, "")).CheckAsync("dsh", CancellationToken.None));
        Assert.Equal(BalanceState.Unknown, await Balance(new Handler(HttpStatusCode.Unauthorized, "")).CheckAsync("dsh", CancellationToken.None));
        Assert.Equal(BalanceState.Unknown, await Balance(new Handler(HttpStatusCode.InternalServerError, "")).CheckAsync("dsh", CancellationToken.None));
    }

    [Fact]
    public async Task Without_key_other_worker_or_when_off_nothing_is_read()
    {
        var handler = new Handler(HttpStatusCode.PaymentRequired, "");

        Assert.Equal(BalanceState.Unknown, await Balance(handler, key: null).CheckAsync("dsh", CancellationToken.None));
        Assert.Equal(BalanceState.Unknown, await Balance(handler).CheckAsync("codex", CancellationToken.None));
        Assert.Equal(BalanceState.Unknown,
            await Balance(handler, new DshOptions { CheckBalance = false }).CheckAsync("dsh", CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    private const string TwoCurrencies =
        """{"is_available":true,"balance_infos":[{"currency":"CNY","total_balance":"12.30"},{"currency":"USD","total_balance":"3.50"}]}""";

    [Fact]
    public void ParseAmounts_reads_one_amount_per_currency() =>
        Assert.Equal([new UsageAmount("Saldo", 12.30m, "CNY"), new UsageAmount("Saldo", 3.50m, "USD")],
            DeepSeekBalance.ParseAmounts(TwoCurrencies));

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"is_available":true}""")]
    [InlineData("""{"balance_infos":[{"currency":"USD","total_balance":"abc"}]}""")]
    public void ParseAmounts_of_an_invalid_body_is_empty(string body) =>
        Assert.Empty(DeepSeekBalance.ParseAmounts(body));

    [Fact]
    public async Task Check_and_amounts_share_one_call()
    {
        var handler = new Handler(HttpStatusCode.OK, TwoCurrencies);
        var balance = Balance(handler);

        Assert.Equal(BalanceState.Available, await balance.CheckAsync("dsh", CancellationToken.None));
        var amounts = await balance.AmountsAsync(CancellationToken.None);

        Assert.Equal(["CNY", "USD"], amounts!.Select(a => a.Currency));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Amounts_are_null_without_key_when_off_or_on_failure()
    {
        var handler = new Handler(HttpStatusCode.OK, TwoCurrencies);

        Assert.Null(await Balance(handler, key: null).AmountsAsync(CancellationToken.None));
        Assert.Null(await Balance(handler, new DshOptions { CheckBalance = false }).AmountsAsync(CancellationToken.None));
        Assert.Equal(0, handler.Calls);
        Assert.Null(await Balance(new Handler(HttpStatusCode.InternalServerError, TwoCurrencies)).AmountsAsync(CancellationToken.None));
        Assert.Null(await Balance(new Handler(HttpStatusCode.OK, "not json")).AmountsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task The_catalog_never_offers_a_worker_whose_account_is_empty()
    {
        var catalog = Build.WorkerCatalog(new WorkerRegistry([new Fake("dsh"), new Fake("codex")]),
            Options.Create(new CapatazOptions()), balance: new FixedBalance(BalanceState.Empty));

        var (eligible, excluded) = await catalog.EligibleAsync(["dsh", "codex"], false, CancellationToken.None);
        Assert.Equal(["codex"], eligible.Select(e => e.Name));
        Assert.Contains(excluded, x => x.Name == "dsh" && x.Reason == WorkerExclusions.NoBalance);

        // Not even when it is the only one: an empty account would only fail the run.
        var alone = await catalog.EligibleAsync(["dsh"], false, CancellationToken.None);
        Assert.Empty(alone.Eligible);
        Assert.True(WorkerExclusions.CannotRun(WorkerExclusions.NoBalance));
    }

    [Fact]
    public async Task The_catalog_keeps_a_worker_whose_balance_is_unknown()
    {
        var catalog = Build.WorkerCatalog(new WorkerRegistry([new Fake("dsh")]),
            Options.Create(new CapatazOptions()), balance: new FixedBalance(BalanceState.Unknown));

        var (eligible, _) = await catalog.EligibleAsync(["dsh"], false, CancellationToken.None);

        Assert.Equal(["dsh"], eligible.Select(e => e.Name));
    }

    [Fact]
    public async Task Dsh_refuses_at_once_when_the_account_is_empty()
    {
        using var dir = new TempDir("capataz-dsh-balance");
        // Any executable on PATH: the run must stop before starting it.
        var exe = OperatingSystem.IsWindows() ? "cmd" : "sh";
        var worker = Build.DshWorker(new DshOptions { Executable = exe }, balance: new FixedBalance(BalanceState.Empty));

        var result = await worker.RunAsync(dir.Path, "change a file", TimeSpan.FromSeconds(30), _ => ValueTask.CompletedTask,
            CancellationToken.None);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(DshWorker.EmptyBalance, result.FinalMessage);
        Assert.True(WorkerFailures.SaysOutOfCredit(result.ErrorTail));
        Assert.Equal(FailureClass.QuotaExhausted, FailureClassifier.Classify(result.ErrorTail).Class);
    }
}
