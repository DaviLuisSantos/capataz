using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class ContractsWave0Tests
{
    private const string J = "jobw0";
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static long _id;

    private static TaskEvent E(string type, object payload, int sec) =>
        new(++_id, J, (int)_id, type, T0.AddSeconds(sec),
            JsonSerializer.SerializeToElement(payload, CapatazJson.Options), J, null);

    private static TaskEvent Accepted() =>
        E(JobEventTypes.JobAccepted, new JobAccepted(new CreateJobRequest("C:/repo", "do it", "dotnet test", null, ["dsh"], null, null)), 0);

    private static TaskEvent Created(int sec = 1) =>
        E(JobEventTypes.JobCreated, new JobCreated("C:/repo", "do it", "dotnet test", null, ["dsh"], "HEAD", "abc", false), sec);

    private static TaskEvent Completed(int sec) => E(JobEventTypes.JobCompleted, new JobCompleted(false, [], []), sec);

    [Fact]
    public void Accepted_alone_is_preparing_with_request_data()
    {
        var s = JobProjection.Fold([Accepted()], T0.AddSeconds(5));

        Assert.Equal(JobStatus.Preparing, s.Status);
        Assert.Equal("do it", s.Prompt);
        Assert.Equal("C:/repo", s.RepoPath);
        Assert.False(s.IsTerminal);
    }

    [Fact]
    public void Created_after_accepted_leaves_preparing()
    {
        var s = JobProjection.Fold([Accepted(), Created()], T0.AddSeconds(5));

        Assert.Equal(JobStatus.Planning, s.Status);
        Assert.Equal("abc", s.BaseCommit);
        Assert.Equal(T0, s.CreatedAt);
    }

    [Fact]
    public void Accepted_then_failed_is_failed()
    {
        var s = JobProjection.Fold([Accepted(), E(JobEventTypes.JobFailed, new JobFailed("repo missing", []), 2)], T0.AddSeconds(5));

        Assert.Equal(JobStatus.Failed, s.Status);
        Assert.True(s.IsTerminal);
    }

    [Fact]
    public void Merged_and_discarded_events_set_flags()
    {
        var s = JobProjection.Fold([Created(0), Completed(1),
            E(JobEventTypes.JobMerged, new JobMerged("c1", "ui"), 2),
            E(JobEventTypes.JobDiscarded, new JobDiscarded(["b1"]), 3)], T0.AddSeconds(9));

        Assert.True(s.Merged);
        Assert.True(s.Discarded);
        Assert.Equal(JobStatus.Completed, s.Status);
    }

    [Fact]
    public void Sync_started_then_synced_toggles_syncing()
    {
        var started = E(JobEventTypes.JobSyncStarted, new JobSyncStarted(), 2);
        var s1 = JobProjection.Fold([Created(0), Completed(1), started], T0.AddSeconds(9));
        Assert.True(s1.Syncing);
        Assert.Null(s1.LastSync);

        var synced = new JobSynced("HEAD", "b2", "i2", false, true);
        var s2 = JobProjection.Fold([Created(0), Completed(1), started,
            E(JobEventTypes.JobSynced, synced, 3)], T0.AddSeconds(9));
        Assert.False(s2.Syncing);
        Assert.Equal("b2", s2.LastSync?.BaseCommit);
        Assert.Equal("b2", s2.BaseCommit);
    }

    [Fact]
    public void Critic_skipped_is_exposed()
    {
        var review = new CriticReview(true, "", [], "codex", 0);
        var s = JobProjection.Fold([Created(0), E(JobEventTypes.CriticFinished, new CriticFinished(review, "timeout"), 1)], T0.AddSeconds(9));

        Assert.Equal("timeout", s.ReviewSkipped);
        Assert.True(s.ReviewResult?.Approved);
    }

    [Fact]
    public void Old_payloads_without_new_fields_replay()
    {
        var old = new Dictionary<string, string>
        {
            [JobEventTypes.CriticFinished] = """{"review":{"approved":false,"summary":"s","findings":[],"provider":"codex","durationMs":5}}""",
            [JobEventTypes.JobVerifyFinished] = """{"passed":true,"exitCode":0,"timedOut":false,"outputTail":[]}""",
            [JobEventTypes.PlanApproved] = "{}",
        };
        var finished = JsonSerializer.Deserialize<CriticFinished>(old[JobEventTypes.CriticFinished], CapatazJson.Options)!;
        Assert.Null(finished.Skipped);
        Assert.Null(finished.Review.Tokens);
        Assert.Null(finished.Review.CostUsd);
        Assert.False(JsonSerializer.Deserialize<JobVerifyFinished>(old[JobEventTypes.JobVerifyFinished], CapatazJson.Options)!.Reused);
        Assert.Null(JsonSerializer.Deserialize<PlanApproved>(old[JobEventTypes.PlanApproved], CapatazJson.Options)!.Workers);

        var s = JobProjection.Fold([Created(0), Completed(1)], T0.AddSeconds(9));
        Assert.False(s.Merged);
        Assert.False(s.Discarded);
        Assert.False(s.Syncing);
        Assert.Null(s.ReviewSkipped);
    }

    [Fact]
    public async Task ProcessSlots_limits_and_zero_means_unlimited()
    {
        var slots = new ProcessSlots(1);
        var first = await slots.AcquireAsync(CancellationToken.None);
        var second = slots.AcquireAsync(CancellationToken.None);
        Assert.False(second.IsCompleted);
        first.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();

        var open = new ProcessSlots(0);
        using var a = await open.AcquireAsync(CancellationToken.None);
        using var b = await open.AcquireAsync(CancellationToken.None);
    }

    [Fact]
    public void RateLimitTelemetry_keeps_latest_per_source()
    {
        var t = new RateLimitTelemetry();
        Assert.Null(t.Latest("claude"));
        t.Report(new RateLimitSnapshot("claude", 0.26, 0.06, null, null, T0));
        t.Report(new RateLimitSnapshot("claude", 0.30, 0.07, null, null, T0.AddMinutes(1)));

        Assert.Equal(0.30, t.Latest("claude")!.FiveHourUtilization);
        Assert.Null(t.Latest("codex"));
    }

    [Fact]
    public void New_option_defaults_keep_current_behavior()
    {
        var o = new CapatazOptions();

        Assert.True(o.Lead.ExcludeDynamicSections);
        Assert.True(o.Lead.RepoMapSymbols);
        Assert.True(o.WarmPool); // T21 turns the warm pool on by default.
        Assert.Empty(o.Antigravity.Profiles);
        Assert.Equal("agy", o.Antigravity.Executable);
        Assert.Equal("claude-sonnet-5-5-low", o.Lead.Antigravity.Model);
        Assert.True(o.ClaudeWorker.StablePrefix);
        Assert.False(new AcpWorkerOptions().Pooled);
    }

    [Theory]
    [InlineData("agy-gemini-edit.ndjson")]
    [InlineData("agy-plan-question.ndjson")]
    [InlineData("agy-sonnet-edit.ndjson")]
    [InlineData("claude-stream.ndjson")]
    [InlineData("codex-appserver.jsonl")]
    [InlineData("codex-exec.jsonl")]
    [InlineData("dsh-quota-error.ndjson")]
    public void Cli_fixtures_are_copied(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", name);
        Assert.True(File.Exists(path));
        Assert.True(new FileInfo(path).Length > 0);
    }
}
