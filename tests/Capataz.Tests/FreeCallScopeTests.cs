using System.Net;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Contracts;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Core.Events;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class FreeCallScopeTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "free-" + Guid.NewGuid().ToString("N"));
    private readonly string job = Guid.NewGuid().ToString("N");
    private readonly MutableTime time = new(new DateTimeOffset(2026, 12, 22, 15, 0, 0, TimeSpan.Zero));
    private int pauses;
    private int sends;
    private FreeCallScope Begin() => new(root, job, new FreeCallOptions { Enabled = true }, time,
        _ => Interlocked.Increment(ref pauses)) { PendingTest = "test pending" };

    private sealed class Fake(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(answer());
    }

    /// <summary>A caller with this one model: it has no other to try when the model is refused or limited.</summary>
    private async Task Call(string provider, string model, IFreeQuotaTracker? tracker = null,
        HttpStatusCode status = HttpStatusCode.OK)
    {
        var limits = new FreeLimits();
        using var http = new HttpClient(new Fake(() =>
        {
            Interlocked.Increment(ref sends);
            var response = new HttpResponseMessage(status) { Content = new StringContent("{}") };
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(300));
            return response;
        }));
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/");
        try
        {
            using var response = await FreeCallScope.SendAsync(http, request, HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None, provider, model, tracker);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                limits.AddRateLimit(provider, model, time.GetUtcNow().AddSeconds(300));
        }
        catch (FreeCallContext.Refused refused) when (refused.Limit is not null)
        {
            limits.Add(refused.Limit);
        }
        if (limits.Settle() is { } reason)
            throw new OperationCanceledException(reason);
    }

    [Fact]
    public async Task Pf_motion_pilot_and_compiler_share_the_session_ceiling_after_restart()
    {
        var settings = new CapatazOptions();
        settings.Gemini.FreeTierOnly = true;
        var model = settings.Gemini.Model;
        settings.Gemini.FreeModels = [model];
        settings.Gemini.FreeLimits[model] = new() { RequestsPerDay = 20 };
        settings.OpenCode.Models = ["openrouter/example:free"];
        settings.OpenCode.Enabled = true;
        var tracker = Build.FreeQuotaTracker(Options.Create(settings), null, time);
        using (var session = Begin())
        using (FreeCallScope.EnterTask(job, "direcao-piloto"))
        {
            for (var i = 0; i < 4; i++)
                await Call("gemini", model, tracker);
        }
        // The daily counter now has ample room. The original session ceiling remains authoritative.
        settings.Gemini.FreeLimits[model] = new() { RequestsPerDay = 250 };
        tracker = Build.FreeQuotaTracker(Options.Create(settings), null, time);
        for (var i = 0; i < 4; i++)
            tracker.RecordAttempt("gemini", model, 0, false, false);
        using var resumed = Begin();
        using var task = FreeCallScope.EnterTask(job, "direcao-compilador");
        var scope = FreeCallScope.Current!;
        var balance = scope.RouteBalance(settings, "gemini", model, tracker)!;
        Assert.False(balance.Allowed);
        Assert.StartsWith("Gemini · sessão 4/4 · dia 4/250", balance.Detail);
        Assert.Equal(FreeQuotaTracker.NextReset("gemini", time.GetUtcNow()), balance.RetryAt);
        var policy = new ModelPolicy(null!, Options.Create(settings), null!, new Catalog(settings),
            null!, null!, null!, null!, tracker);
        var request = new PolicyRequest(CallRole.Subtask, job, scope.TaskId, 1, 0,
            "gemini", model, null, ["gemini", "opencode", "dsh"], false, RouteReasons.Plan);
        var choice = await policy.ChooseAsync(request, CancellationToken.None);
        Assert.True(choice.Proceed);
        Assert.Equal("opencode", choice.Route.Worker);
        Assert.Equal(RouteReasons.QuotaSwap, choice.Route.Reason);
        settings.Repair.Rung1Worker = "gemini";
        settings.Repair.Rung1Attempts = 1;
        var repair = await policy.ChooseAsync(request with { Role = CallRole.Repair, Rung = 1,
            PlannedReason = RouteReasons.Repair }, CancellationToken.None);
        Assert.Equal("opencode", repair.Route.Worker);
        Assert.Equal(RouteReasons.QuotaSwap, repair.Route.Reason);
        Assert.Equal(4, sends);
        Assert.False(resumed.Paused);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            policy.ChooseAsync(request with { AllowedWorkers = ["gemini", "dsh"] }, CancellationToken.None));
        Assert.Equal(4, sends);
        Assert.Equal(balance.Detail, resumed.PauseReason);
        Assert.Equal("direcao-compilador", resumed.Previous!.Step);
    }

    [Fact]
    public async Task The_ceiling_renews_with_the_quota_day_and_not_with_a_restart()
    {
        var settings = new CapatazOptions();
        settings.Gemini.FreeLimits["gemini-a"] = new() { RequestsPerDay = 20 };
        var tracker = Build.FreeQuotaTracker(Options.Create(settings), null, time);
        using (var first = Begin())
        using (first.Enter())
            for (var i = 0; i < 4; i++)
                await Call("gemini", "gemini-a", tracker);
        // A database from before the day was kept: the calls count on the date they were sent.
        DropColumn("day");

        using var resumed = Begin();
        using var context = resumed.Enter();
        var spent = FreeCallScope.Current!.Inspect("gemini", "gemini-a", tracker.GetSnapshot("gemini", "gemini-a"));
        Assert.False(spent.Allowed);
        Assert.Equal(new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero), spent.RetryAt);

        time.Now = spent.RetryAt!.Value.AddSeconds(-1);
        Assert.False(FreeCallScope.Current!.Inspect("gemini", "gemini-a", tracker.GetSnapshot("gemini", "gemini-a")).Allowed);
        time.Now = spent.RetryAt.Value;
        await Call("gemini", "gemini-a", tracker);
        Assert.Equal(5, sends);
        Assert.Equal(0, pauses);
    }

    private void DropColumn(string name)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Directory.GetFiles(root, "reservations.db", SearchOption.AllDirectories).Single()};Pooling=False");
        db.Open();
        using var old = db.CreateCommand();
        old.CommandText = $"ALTER TABLE calls DROP COLUMN {name}";
        old.ExecuteNonQuery();
    }

    [Fact]
    public async Task The_balance_of_a_worker_covers_every_free_model_it_rotates_to()
    {
        using var session = Begin();
        using var context = session.Enter();
        for (var i = 0; i < 3; i++)
            await Call("openrouter", "a:free");
        var scope = FreeCallScope.Current!;
        var settings = new CapatazOptions();
        settings.OpenCode.Models = ["openrouter/a:free", "openrouter/paid-model"];
        Assert.False(scope.RouteBalance(settings, "opencode", null)!.Allowed);
        settings.OpenCode.Models = ["openrouter/a:free", "opencode/good-free"];
        Assert.NotEqual(false, scope.RouteBalance(settings, "opencode", null)?.Allowed);
        // The person fixed the model: the others do not count.
        Assert.False(scope.RouteBalance(settings, "opencode", "openrouter/a:free")!.Allowed);

        settings.OpenRouter.Enabled = true;
        settings.FreeHttp.Models = ["openrouter/a:free"];
        Assert.False(scope.RouteBalance(settings, "free-http", null, environment: _ => "key")!.Allowed);
    }

    [Theory]
    [InlineData("openrouter", false)]
    [InlineData("claude", true)]
    public async Task A_free_lead_out_of_calls_gives_the_plan_only_to_another_free_lead(string other, bool pausesJob)
    {
        using var session = Begin();
        using var context = session.Enter();
        var settings = Options.Create(new CapatazOptions());
        settings.Value.Gemini.FreeTierOnly = true;
        settings.Value.OpenRouter.Models = ["a:free"];
        var (gemini, reserve) = (new NamedLead("gemini"), new NamedLead(other));
        var selector = new LeadSelector(gemini, reserve, null, null, Build.ModelPolicy(options: settings), null, null, settings);
        var created = new JobCreated("repo", "do it", null, null, ["opencode"], "main", "abc", false);
        FreeCallScope.Current!.LeadOut(new FreeLimit("Gemini 4/4", time.GetUtcNow().AddHours(3)));
        var result = new LeadResult(null, "HTTP 429", new LeadUsage(null, 0m, 0, null, false), ModelOnly: true);

        var record = () => selector.RecordAsync(job, created, gemini, result, [], CancellationToken.None);

        if (pausesJob)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(record);
        else
            Assert.True(await record());
        Assert.Equal(pausesJob ? 1 : 0, pauses);
    }

    private sealed class NamedLead(string name) : ILead
    {
        public string Name => name;
        public Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Catalog(CapatazOptions settings) : IWorkerCatalog
    {
        public IReadOnlyList<WorkerEntry> All => new[] { "gemini", "opencode", "dsh" }.Select(Get).ToList();
        public WorkerEntry Get(string name) => WorkerDefaults.Resolve(name, settings);
        public Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude,
            CancellationToken ct, int? promptTokens = null) =>
            Task.FromResult(new Eligibility([.. candidates.Select(Get)], []));
    }

    [Fact]
    public async Task A_sibling_winning_the_last_slot_refuses_only_the_losing_first_send()
    {
        var settings = new CapatazOptions();
        settings.OpenRouter.DailyFreeLimit = 5;
        var tracker = Build.FreeQuotaTracker(Options.Create(settings), null, time);
        using var session = Begin();
        using var loser = FreeCallScope.EnterTask(job, "loser");
        var scope = FreeCallScope.Current!;
        using var watch = scope.WatchRoutes();
        Assert.True(scope.Inspect("openrouter", "a:free", tracker.GetSnapshot("openrouter")).Allowed);
        using (FreeCallScope.EnterTask(job, "winner"))
            await Call("openrouter", "b:free", tracker);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call("openrouter", "a:free", tracker));
        Assert.Equal(1, sends);
        Assert.Equal(FreeQuotaTracker.NextReset("openrouter", time.GetUtcNow()), watch!.Refusal!.RetryAt);
        Assert.False(session.Paused);
        Assert.False(session.Token.IsCancellationRequested);
        Assert.Equal(0, pauses);
    }

    [Fact]
    public async Task Preview_shares_unknown_task_allowance_without_consuming_it()
    {
        using var session = Begin();
        using var context = FreeCallScope.EnterTask(job, "part");
        var scope = FreeCallScope.Current!;
        for (var i = 0; i < 3; i++)
        {
            Assert.True(scope.Inspect("openrouter", "a:free", null).Allowed);
            Assert.True(scope.Inspect("gemini", "x", null).Allowed);
            await Call("openrouter", "a:free");
        }
        Assert.False(scope.Inspect("gemini", "y", null).Allowed);
        using var sibling = FreeCallScope.EnterTask(job, "sibling");
        Assert.True(FreeCallScope.Current!.Inspect("gemini", "y", null).Allowed);
        Assert.Equal(3, sends);
        Assert.False(session.Paused);
    }

    [Fact]
    public async Task Unknown_balance_survives_a_restart_and_a_change_of_router_model()
    {
        using (var first = Begin())
        using (FreeCallScope.EnterTask(job, "part"))
        {
            for (int i = 0; i < 3; i++) await Call("openrouter", "a:free");
        }
        using var next = Begin();
        using var context = FreeCallScope.EnterTask(job, "part");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call("openrouter", "b:free"));
        Assert.Equal(3, sends);
        Assert.Equal(1, pauses);
        Assert.Equal("part", next.Previous!.Step);
        Assert.Equal("test pending", next.Previous.PendingTest);
    }

    [Fact]
    public async Task Simultaneous_tasks_share_the_last_spendable_slot()
    {
        var settings = new CapatazOptions();
        settings.OpenRouter.DailyFreeLimit = 5;
        var tracker = Build.FreeQuotaTracker(Options.Create(settings), null, time);
        using var session = Begin();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 8).Select(async i =>
        {
            using var context = FreeCallScope.EnterTask(job, "part-" + i);
            await ready.Task;
            try { await Call("openrouter", i + ":free", tracker); }
            catch (OperationCanceledException) when (session.Paused) { }
        }).ToArray();
        ready.SetResult();
        await Task.WhenAll(tasks);
        Assert.Equal(1, sends);
        Assert.Equal(1, pauses);
    }

    [Theory]
    [InlineData("openrouter")]
    [InlineData("gemini")]
    public async Task First_429_blocks_all_followups(string provider)
    {
        using var session = Begin();
        using var context = session.Enter();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(provider, "a", null, HttpStatusCode.TooManyRequests));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(provider, "b"));
        Assert.Equal(1, sends);
        Assert.Equal(time.GetUtcNow().AddSeconds(300), session.Previous!.ResumeAt);
        Assert.Equal(1, pauses);
    }

    [Fact]
    public async Task Different_gemini_models_have_independent_known_balances()
    {
        var settings = new CapatazOptions();
        foreach (var model in new[] { "gemini-a", "gemini-b" })
            settings.Gemini.FreeLimits[model] = new() { RequestsPerDay = 5 };
        var tracker = Build.FreeQuotaTracker(Options.Create(settings), null, time);
        using var session = Begin();
        using var context = session.Enter();
        await Call("gemini", "gemini-a", tracker);
        await Call("gemini", "gemini-b", tracker);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call("gemini", "gemini-a", tracker));
        Assert.Equal(2, sends);
    }

    [Fact]
    public async Task Rotating_unknown_models_and_providers_does_not_refill_a_task()
    {
        using var session = Begin();
        using var context = session.Enter();
        await Call("gemini", "one");
        await Call("openrouter", "two:free");
        await Call("gemini", "three");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call("gemini", "four"));
        Assert.Equal(3, sends);
    }

    [Fact]
    public async Task A_locally_blocked_send_returns_its_provider_slot()
    {
        var settings = new CapatazOptions();
        settings.OpenRouter.DailyFreeLimit = 4;
        var quota = Build.FreeQuotaTracker(Options.Create(settings), null, time);
        using var session = Begin();
        using var context = session.Enter();
        Assert.True(quota.TryStart("openrouter", "a:free").Allowed);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call("openrouter", "a:free", quota));
        Assert.Equal(0, sends);
        Assert.Equal(0, quota.GetSnapshot("openrouter").RequestsLastMinute);
    }

    [Fact]
    public async Task Gateway_lane_recovers_the_context_outside_the_original_flow()
    {
        using var session = Begin();
        using var gateway = Build.OpenRouterGateway(
            Build.FreeQuotaTracker(Options.Create(new CapatazOptions()), null, time), time);
        Capataz.Core.Workers.OpenRouterGateway.Lane lane;
        using (FreeCallScope.EnterTask(job, "child"))
            lane = new(gateway, "test", _ => ValueTask.CompletedTask);
        Assert.Null(FreeCallScope.Current);
        using (lane)
        using (lane.Scope!.Enter())
        {
            Assert.Equal("child", FreeCallScope.Current!.TaskId);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Call("openrouter", "a:free", null, HttpStatusCode.TooManyRequests));
        }
        Assert.Equal("child", session.Previous!.Step);
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task A_paid_model_does_not_use_free_slots()
    {
        using var session = Begin();
        using var context = session.Enter();
        using var http = new HttpClient(new Fake(() => new HttpResponseMessage(HttpStatusCode.OK)));
        for (int i = 0; i < 5; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/");
            using var response = await FreeCallScope.SendAsync(http, request, HttpCompletionOption.ResponseHeadersRead,
                CancellationToken.None, "openrouter", "paid", null, false);
        }
        Assert.False(session.Paused);
        using var env = await UsageEnv.CreateAsync(time.GetUtcNow());
        var report = await Capataz.Core.Stats.FreeCallTelemetry.ReadAsync(root, env.Store, time.GetUtcNow(),
            time.GetUtcNow().AddMinutes(1), default);
        Assert.Empty(Assert.Single(report.Jobs).Tasks);
        Assert.Equal(0, report.Current.Requests);
    }

    [Fact]
    public async Task Abandoned_sends_count_after_restart_even_without_a_response()
    {
        using (var session = Begin())
        using (session.Enter())
        {
            using var http = new HttpClient(new Fake(() => throw new HttpRequestException("connection lost")));
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/");
            await Assert.ThrowsAsync<HttpRequestException>(() => FreeCallScope.SendAsync(http, request,
                HttpCompletionOption.ResponseHeadersRead, CancellationToken.None, "openrouter", "a:free", null));
        }
        using var resumed = Begin();
        using var context = resumed.Enter();
        await Call("openrouter", "a:free");
        await Call("openrouter", "b:free");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call("openrouter", "c:free"));
        Assert.Equal(2, sends);
    }

    [Fact]
    public async Task Checkpoint_restores_new_files_without_staging_or_resending_the_diff()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var file = Path.Combine(repo.Path, "new-work.txt");
        await File.WriteAllTextAsync(file, "partial work\n");
        using (var original = Begin())
        using (FreeCallScope.EnterTask(job, "step", repo.Path))
        {
            FreeCallScope.Current!.Stop("paused");
            Assert.Contains("new-work.txt", original.Previous!.Diff);
            var index = await repo.Git.RunAsync(repo.Path, ["diff", "--cached", "--name-only"]);
            Assert.Empty(index.StdOut);
        }
        File.Delete(file);
        using var resumed = Begin();
        using var context = FreeCallScope.EnterTask(job, "step", repo.Path);
        await FreeCallScope.Current!.RestoreChangesAsync(repo.Path, default);
        await FreeCallScope.Current!.RestoreChangesAsync(repo.Path, default);
        Assert.Equal("partial work", (await File.ReadAllTextAsync(file)).Trim());
    }

    [Fact]
    public async Task Telemetry_links_real_sends_to_outcomes_and_does_not_bill_local_refusals()
    {
        var start = time.GetUtcNow();
        using var env = await UsageEnv.CreateAsync(start.AddDays(-1));
        using (var baseline = new FreeCallScope(root, "baseline",
            new FreeCallOptions { CollectTelemetry = true, UnknownLimit = 1 }, new MutableTime(start.AddHours(-1)), _ => { }))
        using (baseline.Enter())
        {
            await Call("gemini", "a");
            await Call("gemini", "a");
            await Call("gemini", "a", null, HttpStatusCode.TooManyRequests);
            Assert.False(baseline.Paused);
        }
        await env.JobCompletedAsync("baseline", false, start.AddMinutes(-5));
        using (var current = Begin())
        using (FreeCallScope.EnterTask(job, "code"))
        {
            await Call("openrouter", "a:free");
            await Call("gemini", "a");
            await Call("gemini", "b");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call("openrouter", "b:free"));
        }
        await env.JobCompletedAsync(job, false, start.AddMinutes(10));
        var report = await Capataz.Core.Stats.FreeCallTelemetry.ReadAsync(root, env.Store, start, start.AddDays(1), default);
        Assert.Equal(1, report.Current.Approved);
        Assert.Equal(1, report.Current.Refused);
        Assert.Equal(1, report.Current.Pauses);
        Assert.Equal(3, report.Current.Requests);
        Assert.Equal(2, report.Current.ByProvider["gemini"].Requests);
        Assert.Equal(1, report.Previous.ByProvider["gemini"].RateLimited);
        Assert.Equal(0d, report.SavingsPercent);
        Assert.All(Assert.Single(report.Jobs).Tasks, t => Assert.Equal("code", t.TaskId));
    }

    [Fact]
    public async Task Calls_are_counted_by_what_they_were_made_for()
    {
        var start = time.GetUtcNow();
        using var env = await UsageEnv.CreateAsync(start);
        Task<Capataz.Core.Stats.FreeCallReport> ReportAsync() =>
            Capataz.Core.Stats.FreeCallTelemetry.ReadAsync(root, env.Store, start, start.AddDays(1), default);
        using (var first = Begin())
        using (first.Enter())
            await Call("gemini", "a");
        // A database from before the role was kept, which the report reads without changing it.
        DropColumn("role");
        Assert.Equal(["unknown"], (await ReportAsync()).Current.ByRole.Keys);

        using var session = Begin();
        using (session.Enter())
        {
            using (FreeCallScope.EnterRole(FreeCallRoles.Plan))
                await Call("gemini", "a");
            var settings = Options.Create(new CapatazOptions
            {
                Gemini = new() { Enabled = true, FreeTierOnly = true }, Critic = new() { Provider = "gemini" },
            });
            using var http = new HttpClient(new Fake(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"candidates":[{"content":{"parts":[{"text":"{\"approved\":true,\"summary\":\"ok\",\"findings\":[]}"}]}}]}"""),
            }));
            var critic = Build.DiffCritic(settings, gemini: Build.GeminiClient(settings, http, null, _ => "key", null));
            Assert.NotNull(await critic.ReviewAsync(
                new CriticRequest(root, "Fix", "diff --git a/a.cs b/a.cs\n+x\n", "codex"), CancellationToken.None));
        }
        using (FreeCallScope.EnterTask(job, "code"))
        {
            await Call("openrouter", "b:free");
            using (FreeCallScope.EnterRole(FreeCallRoles.Repair))
                await Call("openrouter", "b:free", null, HttpStatusCode.InternalServerError);
        }

        var report = await ReportAsync();

        Assert.Equal(
            new Dictionary<string, int> { ["unknown"] = 1, ["plan"] = 1, ["review"] = 1, ["worker"] = 1, ["repair"] = 1 },
            report.Current.ByRole.ToDictionary(r => r.Key, r => r.Value.Requests));
        Assert.Equal(["repair", "worker"], report.Jobs.Single().Tasks.Where(t => t.TaskId == "code").Select(t => t.Role));
    }

    [Fact]
    public async Task A_partial_external_route_prevents_an_unearned_savings_number()
    {
        using var env = await UsageEnv.CreateAsync(time.GetUtcNow());
        using var current = Begin();
        using var context = current.Enter();
        await Call("openrouter", "a:free");
        current.MarkPartial();
        var data = await Capataz.Core.Stats.FreeCallTelemetry.ReadAsync(root, env.Store, time.GetUtcNow(), time.GetUtcNow().AddHours(1), default);
        Assert.Equal(1, data.Current.PartialJobs);
        Assert.Equal(1, data.Current.Pending);
        Assert.Null(data.SavingsPercent);
        Assert.Null(data.Current.RequestsPerApprovedJob);
    }

    [Fact]
    public async Task Startup_marks_the_first_window_without_fabricating_a_job_or_resetting_the_date()
    {
        using var env = await UsageEnv.CreateAsync(time.GetUtcNow());
        var now = time.GetUtcNow();
        Capataz.Core.Stats.FreeCallTelemetry.Start(root, now);
        Capataz.Core.Stats.FreeCallTelemetry.Start(root, now.AddHours(1));
        var result = await Capataz.Core.Stats.FreeCallTelemetry.ReadAsync(root, env.Store, now.AddDays(-1), now.AddDays(1), default);
        Assert.Equal(now, result.TrackingSince);
        Assert.Empty(result.Jobs);
        Assert.Null(result.SavingsPercent);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
