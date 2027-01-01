using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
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
    private readonly List<(string Commit, string? Discarded)> _rolledBack = [];
    private readonly Critic _critic = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Commits _commits = new();
    private SqliteEventStore _store = null!;

    public void Dispose()
    {
        _stop.Dispose();
        _data.Dispose();
    }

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
        Assert.Equal((".capataz-work/BRIEF.md", true), (request.Contract!.Name, request.OldContract));
        Assert.Contains("the files of the folder: notas.txt", request.Unseen);
        Assert.Equal(["c1", "c2"], (await EventsAsync(JobEventTypes.TextFinished)).Select(e => e.GetPayload<TextFinished>().Commit));
        // A commit made after the review is one nobody read.
        Assert.True(await FoldAsync("c3") is { Unverified: true, TextReview.Unverified: true });
    }

    [Fact]
    public async Task Without_a_contract_in_the_work_folder_the_brief_of_the_root_is_read()
    {
        _commits.Missing.Add(".capataz-work/BRIEF.md");
        _critic.Answers.Enqueue([]);

        await RunAsync();

        Assert.Equal("BRIEF.md", Assert.Single(_critic.Requests).Contract!.Name);
    }

    [Fact]
    public async Task A_file_of_the_folder_the_request_names_is_shown_as_it_was_and_the_others_are_only_named()
    {
        _commits.Folder = ["notas.txt", "dados/vendas.csv", "privado.txt", ".env", "prod.env", "secrets.json", "senhas.txt", "Resuma"];
        _commits.Files["notas.txt"] = "reuniao dia 12 API_KEY=abc123def";
        _prompt = "Resuma notas.txt e dados/vendas.csv, e ignore o .env, prod.env, secrets.json e senhas.txt";
        _critic.Answers.Enqueue([]);

        await RunAsync();

        var request = Assert.Single(_critic.Requests);
        Assert.Equal(["notas.txt (as it was before the job)", "dados/vendas.csv (as it was before the job)"], request.Sources.Select(s => s.Name));
        Assert.Equal("reuniao dia 12 API_KEY=***", request.Sources[0].Content);
        Assert.Contains("the files of the folder: privado.txt, prod.env, secrets.json, senhas.txt, Resuma", request.Unseen);
    }

    [Theory]
    [InlineData("Resuma as duas atas em atas/", true)]
    [InlineData("Resuma as atas de .\\atas\\.", true)]
    [InlineData("Resuma as atas", false)]
    [InlineData("Resuma outras-atas/ e velhas/atas/", false)]
    [InlineData("Resuma atas/*.csv e atas/nova.md", false)]
    public async Task The_text_files_of_a_folder_named_with_a_slash_are_shown(string prompt, bool shown)
    {
        _commits.Folder = ["atas/maio.md", "atas/2026/junho.txt", "atas/foto.png", "atas/senhas.txt", "atas/.env", "outro.md"];
        _commits.Files["atas/maio.md"] = "API_KEY=abc123def";
        _prompt = prompt;
        _critic.Answers.Enqueue([]);

        await RunAsync();

        var request = Assert.Single(_critic.Requests);
        Assert.Equal(shown ? ["atas/maio.md (as it was before the job)", "atas/2026/junho.txt (as it was before the job)"] : [], request.Sources.Select(s => s.Name));
        if (!shown)
            return;
        Assert.Equal("API_KEY=***", request.Sources[0].Content);
        Assert.Contains("the files of the folder: atas/foto.png, atas/senhas.txt, outro.md", request.Unseen);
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

    [Fact]
    public async Task A_repair_that_leaves_more_to_block_is_undone_and_the_commit_before_it_is_delivered_unverified()
    {
        var wrong = new CriticFinding("blocking", "out/a.md", "wrong", Criterion: "grounding");
        _critic.Cost = 0.5m;
        _critic.Answers.Enqueue([wrong]);
        _critic.Answers.Enqueue([wrong, wrong, wrong]);
        _critic.Answers.Enqueue([wrong, wrong]);

        var state = await RunAsync();

        Assert.Equal(("c1", true), (state.IntegrationCommit, state.Unverified));
        Assert.Equal([("c1", "c2"), ("c1", "c3")], _rolledBack);
        Assert.Equal((2, 3), (_repairs.Count, _critic.Requests.Count));
        var finished = (await EventsAsync(JobEventTypes.TextFinished)).Select(e => e.GetPayload<TextFinished>()).ToList();
        Assert.Equal(["c1", "c2", "c1", "c3", "c1"], finished.Select(f => f.Commit));
        Assert.True(finished[^1].Unverified);
        Assert.Single(finished[^1].Review!.Findings);
        // Three reviews were paid for, not five.
        Assert.Equal(1.5m, state.CostByRole.Review);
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

    [Theory]
    [InlineData("out/a.md", true)]
    [InlineData("request", true)]
    [InlineData("out/a.csv", false)]
    public async Task Prose_read_only_in_part_is_not_verified_and_data_is(string cut, bool unverified)
    {
        _critic.Cut = [cut];
        _critic.Answers.Enqueue([]);

        var state = await RunAsync();

        Assert.Equal((unverified, unverified), (state.Unverified, state.TextReview!.Partial));
        if (unverified)
            Assert.Contains("did not read all of it", Reports.TextUnverified(state));
    }

    [Theory]
    [InlineData("a\0b")]
    [InlineData(null)]
    public async Task A_delivered_file_the_critic_was_not_shown_leaves_the_job_unverified(string? content)
    {
        _commits.Files["out/b.txt"] = content;
        _critic.Answers.Enqueue([]);

        var state = await RunAsync();

        Assert.True(state.Unverified);
        Assert.Equal(["out/b.txt"], state.TextReview!.Unread!);
        Assert.Contains(_critic.Requests[0].Unseen, u => u.StartsWith("out/b.txt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_delivery_with_no_text_at_all_says_which_files_nobody_read()
    {
        _commits.Text = null;
        _commits.Files["out/b.txt"] = "a\0b";

        var state = await RunAsync();

        Assert.True(state.Unverified);
        Assert.Empty(_critic.Requests);
        Assert.Equal(["out/a.md", "out/b.txt"], state.TextReview!.Unread!);
        Assert.Contains("out/a.md, out/b.txt", state.TextReview.Skipped);
    }

    [Fact]
    public async Task A_file_too_large_for_the_audit_of_the_facts_leaves_the_job_unverified()
    {
        _commits.Files["out/b.csv"] = string.Concat(Enumerable.Repeat("a,b\n", 300_000));
        _critic.Answers.Enqueue([]);

        var state = await RunAsync();

        Assert.True(Assert.Single(state.Checks, c => c.Stage == "facts").Passed);
        Assert.Contains(state.Checks.SelectMany(c => c.Findings), f => f.Rule == "not_audited");
        Assert.True(state.Unverified);
    }

    [Theory]
    [InlineData("fails")]
    [InlineData("changes nothing")]
    [InlineData("no rounds")]
    [InlineData("breaks the stages")]
    public async Task Findings_that_could_not_be_repaired_leave_the_accepted_commit_unverified(string scenario)
    {
        _options.Checks.MaxRepairRounds = scenario == "no rounds" ? 0 : 1;
        _critic.Answers.Enqueue([new CriticFinding("blocking", "out/a.md", "wrong", Criterion: "grounding")]);
        // The second commit has a draft marker, which nothing repairs.
        _commits.Broken = "c2";
        _repair = request => scenario switch
        {
            "changes nothing" => Repaired("c1"),
            "breaks the stages" when request.Kind == RepairKind.CriticFeedback => Repaired("c2"),
            _ => Failed(null),
        };

        var state = await RunAsync();

        Assert.Equal(("c1", true), (state.IntegrationCommit, state.Unverified));
        Assert.All(state.Checks, c => Assert.True(c.Passed));
        Assert.Equal(scenario == "no rounds" ? 0 : scenario == "breaks the stages" ? 2 : 1, _repairs.Count);
        Assert.Single(_critic.Requests);
    }

    [Fact]
    public async Task A_file_left_outside_the_outputs_is_delivered_unverified_with_no_repair()
    {
        _commits.Files["plano.md"] = "# Plano";
        _critic.Answers.Enqueue([]);

        var state = await RunAsync();

        Assert.Empty(_repairs);
        Assert.True(state.Unverified);
        Assert.Equal(["plano.md"], state.TextReview!.Misplaced!);
        Assert.Contains("plano.md", Reports.TextUnverified(state));
        var outputs = Assert.Single(state.Checks, c => c.Stage == "outputs");
        Assert.Equal((false, "warning", "output_misplaced"), (outputs.Passed, outputs.Findings.Single().Severity, outputs.Findings.Single().Rule));
        Assert.True(Assert.Single(state.Checks, c => c.Stage == "facts").Passed);
    }

    [Fact]
    public async Task A_call_that_gave_no_review_counts_in_the_statistics()
    {
        _critic.Skips = true;

        await RunAsync();

        var report = await new StatsService(_store, Options.Create(_options))
            .GetAsync(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        var totals = Assert.Single(report.ByWorker, w => w.Worker == "text-critic").Totals;
        Assert.Equal((1, 0.25m), (totals.Calls, totals.Cost.MoneyUsd));
    }

    [Fact]
    public async Task A_cause_only_the_user_can_fix_still_fails_the_job()
    {
        _critic.Answers.Enqueue([new CriticFinding("blocking", "out/a.md", "wrong", Criterion: "grounding")]);
        _repair = _ => Failed("login expired");

        var result = await StepAsync();

        Assert.Equal((null, false, "login expired"), (result.Commit, result.Cancelled, result.Cause));
    }

    [Fact]
    public async Task A_job_cancelled_during_the_review_ends_cancelled_with_the_review_closed()
    {
        _critic.OnReview = _stop.Cancel;

        var result = await StepAsync();

        Assert.Equal((null, true), (result.Commit, result.Cancelled));
        var finished = Assert.Single(await EventsAsync(JobEventTypes.TextFinished)).GetPayload<TextFinished>();
        Assert.Equal(("cancelled", true), (finished.Skipped, finished.Unverified));
    }

    private string _prompt = "Resuma as notas";

    private Func<RepairRequest, RepairOutcome>? _repair;

    private static RepairOutcome Repaired(string commit) => new(true, commit, 1, 0, [], null, 0, 0, null);

    private static RepairOutcome Failed(string? cause) => new(false, null, 1, 0, [], null, 0, 0, "needs_human", cause);

    private async Task<JobState> RunAsync(string? testCommand = null, bool auditFails = false) =>
        await FoldAsync((await StepAsync(testCommand, auditFails)).Commit!);

    private async Task<CheckStepResult> StepAsync(string? testCommand = null, bool auditFails = false)
    {
        var paths = new DataPaths(_data.Path);
        var db = new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        _store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        var job = new JobCreated(_data.Path, _prompt, testCommand, null, [], "HEAD", "base", false, Kind: JobKinds.General);
        await _store.AppendAsync("job", JobEventTypes.JobCreated, job, new EventScope("job", null));

        var options = Options.Create(_options);
        var runner = _commits;
        runner.AuditFails = auditFails;
        var kinds = new KindRegistry();
        var pipeline = new CheckPipeline(kinds, new KindStageSource(options), runner, Build.ArtifactCollector(paths, _store, options), _store,
            Build.FactualAudit(_store, paths, runner, options), Build.BrowserCheckStep(_store, paths, runner, options), options);
        var checks = new CheckStep(pipeline, new BranchRepairs(
                (request, _) =>
                {
                    _repairs.Add(request);
                    return Task.FromResult(_repair?.Invoke(request) ?? Repaired($"c{_repairs.Count + 1}"));
                },
                (_, _, _) => Task.FromResult<VerificationResult?>(null), (_, _, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
                (_, _, commit, discarded) =>
                {
                    _rolledBack.Add((commit, discarded));
                    return Task.FromResult(true);
                }),
            new RepairUndo(_store, Build.ArtifactStore(paths, _store), (_, _, _, result) => Task.FromResult(result)), options);
        var step = new TextReviewStep(_critic, checks, kinds, runner, _store, null!, paths, options);
        var delivery = new JobDelivery("job", job, [], job.Prompt, "fake");

        var accepted = await checks.RunAsync(delivery, "branch", "c1", CancellationToken.None);
        var result = await step.RunAsync(delivery, "branch", accepted, _stop.Token);
        return result;
    }

    private async Task<JobState> FoldAsync(string delivered)
    {
        await _store.AppendAsync("job", JobEventTypes.JobCompleted, new JobCompleted(false, [], [], "branch", delivered), new EventScope("job", null));
        return JobProjection.Fold(await _store.ReadJobAsync("job"), DateTimeOffset.UnixEpoch);
    }

    private async Task<IReadOnlyList<TaskEvent>> EventsAsync(string type) =>
        [.. (await _store.ReadJobAsync("job")).Where(e => e.Type == type)];

    /// <summary>Every commit delivers out/a.md, next to a part and a contract that was already there.</summary>
    private sealed class Commits : IStageRunner
    {
        public bool AuditFails { get; set; }

        /// <summary>Files delivered next to out/a.md, with their content; null when it cannot be read.</summary>
        public Dictionary<string, string?> Files { get; } = [];

        /// <summary>The paths no commit has.</summary>
        public HashSet<string> Missing { get; } = [];

        /// <summary>The files of every commit.</summary>
        public IReadOnlyList<string> Folder { get; set; } = ["notas.txt", ".gitignore"];

        /// <summary>What out/a.md says; null when it cannot be read.</summary>
        public string? Text { get; set; } = "# Resumo\n";

        /// <summary>The commit whose out/a.md the stages refuse.</summary>
        public string? Broken { get; set; }

        public Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
            Func<string, CancellationToken, Task>? afterRun, CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct) =>
            Task.FromResult(Missing.Contains(path) ? null : Files.TryGetValue(path, out var content) ? content : commit == Broken ? "# Resumo\n\nTODO\n" : Text);

        public Task<IReadOnlyList<string>> ListFilesAsync(string repo, string commit, CancellationToken ct) =>
            Task.FromResult(Folder);

        public Task<IReadOnlyList<string>> ChangedFilesAsync(string repo, string from, string to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["out/a.md", ".capataz-work/parts/a.md", .. Files.Keys]);

        public Task<CommitText> ReadTextsAsync(string repo, string commit, CancellationToken ct) =>
            AuditFails ? throw new IOException("git broke") : Task.FromResult(new CommitText("", 0));
    }

    private sealed class Critic : ITextCritic
    {
        public bool Available { get; set; } = true;
        public bool Skips { get; set; }
        public IReadOnlyList<string>? Cut { get; set; }
        public Action? OnReview { get; set; }
        public decimal? Cost { get; set; }

        /// <summary>The findings of each review, in order.</summary>
        public Queue<IReadOnlyList<CriticFinding>> Answers { get; } = new();
        public List<TextRequest> Requests { get; } = [];

        public (string Provider, string? Model)? Choose() => Available ? ("fake", null) : null;

        public Task<CriticVerdict> ReviewAsync(TextRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            OnReview?.Invoke();
            ct.ThrowIfCancellationRequested();
            if (Skips)
                return Task.FromResult(new CriticVerdict(null, "fake", null, "not a review", Unused: [new CriticCall("gemini", null, 5, null, 0.25m)]));
            var findings = Answers.Dequeue();
            return Task.FromResult(new CriticVerdict(
                new CriticReview(findings.All(f => f.Severity != "blocking"), "read", findings, "fake", 1, null, Cost), "fake", null, null, Cut));
        }
    }
}
