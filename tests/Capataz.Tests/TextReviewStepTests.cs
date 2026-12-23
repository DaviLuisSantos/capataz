using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The checks and the review of a <c>general</c> job up to its verdict, with a fake commit, repair and critic.</summary>
public sealed class TextReviewStepTests : IDisposable
{
    private readonly TempDir _data = new("capataz-text-step");
    private readonly CapatazOptions _options = new();
    private readonly List<RepairRequest> _repairs = [];
    private readonly Critic _critic = new();
    private SqliteEventStore _store = null!;

    public void Dispose() => _data.Dispose();

    [Fact]
    public async Task What_the_critic_blocks_is_repaired_and_the_approved_commit_is_verified_without_a_test_command()
    {
        _critic.Answers.Enqueue([new CriticFinding("blocking", "out/a.md", "the table is missing", Criterion: "completeness")]);
        _critic.Answers.Enqueue([new CriticFinding("warning", "out/a.md", "long title", Criterion: "tone")]);

        var state = await RunAsync();

        Assert.False(state.Unverified);
        Assert.Equal("c2", state.IntegrationCommit);
        var repair = Assert.Single(_repairs);
        Assert.Equal((RepairKind.CriticFeedback, "[completeness] out/a.md: the table is missing"), (repair.Kind, Assert.Single(repair.FailureOutputTail)));
        var request = _critic.Requests[0];
        Assert.Equal(["out/a.md"], request.Files.Select(f => f.Name));
        Assert.StartsWith("BRIEF.md (from an earlier job", request.Contract!.Name);
        Assert.Contains("the files of the folder: notas.txt", request.Unseen);
        Assert.Equal(["c1", "c2"], (await EventsAsync(JobEventTypes.TextFinished)).Select(e => e.GetPayload<TextFinished>().Commit));
        // A commit made after the review is one nobody read.
        Assert.True(await FoldAsync("c3") is { Unverified: true, TextReview.Unverified: true });
    }

    [Fact]
    public async Task A_critic_that_never_approves_gets_two_repairs_and_leaves_the_job_unverified()
    {
        for (var i = 0; i < 4; i++)
            _critic.Answers.Enqueue([new CriticFinding("blocking", "out/a.md", "wrong", Criterion: "grounding")]);

        var state = await RunAsync();

        Assert.True(state.Unverified);
        Assert.Equal((2, 3), (_repairs.Count, _critic.Requests.Count));
    }

    [Theory]
    [InlineData("no critic")]
    [InlineData("skipped")]
    [InlineData("facts not checked")]
    [InlineData("facts turned off")]
    public async Task An_approval_counts_only_with_the_checks_and_a_review_that_did_not_happen_never_does(string scenario)
    {
        _critic.Available = scenario != "no critic";
        _critic.Skips = scenario == "skipped";
        _options.Checks.FactualAudit.Enabled = scenario != "facts turned off";
        _critic.Answers.Enqueue([]);

        // A test command says nothing of the text.
        var state = await RunAsync("npm test", auditFails: scenario == "facts not checked");

        Assert.Equal(scenario != "facts turned off", state.Unverified);
        Assert.Empty(_repairs);
        Assert.Equal(scenario is "no critic" or "skipped", state.TextReview!.Skipped is not null);
    }

    private async Task<JobState> RunAsync(string? testCommand = null, bool auditFails = false)
    {
        var paths = new DataPaths(_data.Path);
        var db = new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        _store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        var job = new JobCreated(_data.Path, "Resuma as notas", testCommand, null, [], "HEAD", "base", false, Kind: JobKinds.General);
        await _store.AppendAsync("job", JobEventTypes.JobCreated, job, new EventScope("job", null));

        var options = Options.Create(_options);
        var runner = new Commits { AuditFails = auditFails };
        var kinds = new KindRegistry();
        var pipeline = new CheckPipeline(kinds, new KindStageSource(options), runner, Build.ArtifactCollector(paths, _store, options), _store,
            Build.FactualAudit(_store, paths, runner, options), options);
        var checks = new CheckStep(pipeline, new BranchRepairs(
                (request, _) =>
                {
                    _repairs.Add(request);
                    return Task.FromResult(new RepairOutcome(true, $"c{_repairs.Count + 1}", 1, 0, [], null, 0, 0, null));
                },
                (_, _, _) => Task.FromResult<VerificationResult?>(null), (_, _, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
                (_, _, _, _) => Task.FromResult(true)),
            new RepairUndo(_store, Build.ArtifactStore(paths, _store), (_, _, _, result) => Task.FromResult(result)), options);
        var step = new TextReviewStep(_critic, checks, kinds, runner, _store, null!, paths, options);
        var delivery = new JobDelivery("job", job, [], job.Prompt, "fake");

        var accepted = await checks.RunAsync(delivery, "branch", "c1", CancellationToken.None);
        var result = await step.RunAsync(delivery, "branch", accepted, CancellationToken.None);
        return await FoldAsync(result.Commit!);
    }

    private async Task<JobState> FoldAsync(string delivered)
    {
        await _store.AppendAsync("job", JobEventTypes.JobCompleted, new JobCompleted(false, [], [], "branch", delivered), new EventScope("job", null));
        return JobProjection.Fold(await _store.ReadJobAsync("job"), DateTimeOffset.UnixEpoch);
    }

    private async Task<IReadOnlyList<TaskEvent>> EventsAsync(string type) =>
        [.. (await _store.ReadJobAsync("job")).Where(e => e.Type == type)];

    /// <summary>Every commit delivers out/a.md, next to a part and a BRIEF.md that was already there.</summary>
    private sealed class Commits : IStageRunner
    {
        public bool AuditFails { get; init; }

        public Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
            Func<string, CancellationToken, Task>? afterRun, CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct) => Task.FromResult<string?>("# Resumo\n");

        public Task<IReadOnlyList<string>> ListFilesAsync(string repo, string commit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["notas.txt", ".gitignore"]);

        public Task<IReadOnlyList<string>> ChangedFilesAsync(string repo, string from, string to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["out/a.md", "parts/a.md"]);

        public Task<CommitText> ReadTextsAsync(string repo, string commit, CancellationToken ct) =>
            AuditFails ? throw new IOException("git broke") : Task.FromResult(new CommitText("", 0));
    }

    private sealed class Critic : ITextCritic
    {
        public bool Available { get; set; } = true;
        public bool Skips { get; set; }

        /// <summary>The findings of each review, in order.</summary>
        public Queue<IReadOnlyList<CriticFinding>> Answers { get; } = new();
        public List<TextRequest> Requests { get; } = [];

        public (string Provider, string? Model)? Choose() => Available ? ("fake", null) : null;

        public Task<CriticVerdict> ReviewAsync(TextRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (Skips)
                return Task.FromResult(new CriticVerdict(null, "fake", null, "out of quota"));
            var findings = Answers.Dequeue();
            return Task.FromResult(new CriticVerdict(
                new CriticReview(findings.All(f => f.Severity != "blocking"), "read", findings, "fake", 1), "fake", null, null));
        }
    }
}
