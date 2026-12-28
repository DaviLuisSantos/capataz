using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Media;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The narration of a contract branch, with a real git repo and fake narration programs.</summary>
[Trait("Category", "Slow")]
public sealed class ContractPreparerTests : IAsyncLifetime
{
    private const string Branch = "contract";

    private readonly TempDir _data = new("capataz-contract-preparer");
    private readonly FakeNarrator _narrator = new();
    private TempGitRepo _repo = null!;
    private WorktreeManager _worktrees = null!;
    private IEventStore _store = null!;
    private ContractPreparer _preparer = null!;

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        var paths = new DataPaths(_data.Path);
        var db = new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        _store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        _worktrees = new WorktreeManager(_repo.Git, Build.Reaper());
        _preparer = new ContractPreparer(_worktrees, _narrator, new VerifierStageRunner(new Verifier(_worktrees), _worktrees, paths),
            _store, paths, Options.Create(new CapatazOptions()));
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _repo.Dispose();
        _data.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Without_a_script_no_command_runs()
    {
        await CreateContractAsync(script: null);

        var preparation = await PrepareAsync("job-1");

        Assert.Equal(new ContractPreparation(null, null), preparation);
        Assert.Empty(_narrator.Commands);
    }

    [Fact]
    public async Task The_bound_timeline_is_committed_on_the_contract_branch()
    {
        await CreateContractAsync();

        var preparation = await PrepareAsync("job-1");

        Assert.Null(preparation.Failure);
        Assert.Equal(await _worktrees.ResolveCommitAsync(_repo.Path, Branch), preparation.Commit);
        Assert.Equal(4, _narrator.Commands.Count);
        var timeline = TimelineFile.Parse(await _repo.Git.RunCheckedAsync(_repo.Path, ["show", $"{Branch}:timeline.json"]));
        Assert.Equal([1.5, 0.5], timeline.Scenes.Select(s => s.Duration));
        await _repo.Git.RunCheckedAsync(_repo.Path, ["cat-file", "-e", $"{Branch}:narration/words.json"]);
        var prepared = Assert.Single(await _store.ReadJobAsync("job-1"), e => e.Type == JobEventTypes.ContractPrepared)
            .GetPayload<ContractPrepared>();
        Assert.Equal(new ContractPrepared(2, 2, preparation.Commit!), prepared);
    }

    [Fact]
    public async Task A_failed_command_is_a_failure_with_no_commit()
    {
        await CreateContractAsync();
        var tip = await _worktrees.ResolveCommitAsync(_repo.Path, Branch);
        _narrator.FailOn = "tts";

        var preparation = await PrepareAsync("job-1");

        Assert.Null(preparation.Commit);
        Assert.StartsWith("narration: npx hyperframes tts failed with exit code 1", preparation.Failure);
        Assert.Equal(2, _narrator.Commands.Count);
        Assert.Equal(tip, await _worktrees.ResolveCommitAsync(_repo.Path, Branch));
        Assert.DoesNotContain(await _store.ReadJobAsync("job-1"), e => e.Type == JobEventTypes.ContractPrepared);
    }

    [Fact]
    public async Task A_voice_that_fails_for_what_the_machine_lacks_says_what_to_install()
    {
        await CreateContractAsync();
        (_narrator.FailOn, _narrator.Python) = ("tts", 3);

        var preparation = await PrepareAsync("job-1");

        Assert.Contains("Run: pip install kokoro-onnx soundfile", preparation.Failure);
        Assert.Equal(JobRunner.VoiceMissing, preparation.FailureKind);
    }

    [Fact]
    public async Task A_timeline_already_bound_is_not_bound_again()
    {
        await CreateContractAsync();
        Assert.NotNull((await PrepareAsync("job-1")).Commit);
        var ran = _narrator.Commands.Count;

        var again = await PrepareAsync("job-1");

        Assert.Equal(new ContractPreparation(null, null), again);
        Assert.Equal(ran, _narrator.Commands.Count);
    }

    [Fact]
    public async Task The_voice_is_committed_even_where_wav_files_are_ignored()
    {
        await CreateContractAsync(ignore: "*.wav\n");

        Assert.Null((await PrepareAsync("job-1")).Failure);

        await _repo.Git.RunCheckedAsync(_repo.Path, ["cat-file", "-e", $"{Branch}:narration/voice.wav"]);
    }

    [Fact]
    public async Task A_voice_far_from_the_requested_duration_is_recorded()
    {
        await CreateContractAsync(duration: 10);

        Assert.Null((await PrepareAsync("job-1")).Failure);

        var prepared = Assert.Single(await _store.ReadJobAsync("job-1"), e => e.Type == JobEventTypes.ContractPrepared)
            .GetPayload<ContractPrepared>();
        Assert.Equal((2.0, 10.0), (prepared.DurationSeconds, prepared.RequestedSeconds));
    }

    private Task<ContractPreparation> PrepareAsync(string jobId)
    {
        var job = new JobCreated(_repo.Path, "Make a video", null, null, ["fake"], "HEAD", _repo.InitialCommit, false, Kind: "motion");
        return _preparer.RunAsync(jobId, job, Branch, CancellationToken.None);
    }

    private async Task CreateContractAsync(string? script = "# Video\n[s1] Hello world.\n[s2] Bye now.\n",
        string? ignore = null, int? duration = null)
    {
        var path = Path.Combine(_data.Path, "contract");
        await _worktrees.CreateBranchWorktreeAsync(_repo.Path, path, Branch, _repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(path, "package.json"), """{"dependencies":{"hyperframes":"1"}}""");
        await File.WriteAllTextAsync(Path.Combine(path, "timeline.json"),
            """{"fps":30,"width":1920,"height":1080,"scenes":[{"id":"a","anchors":["s1"]},{"id":"b","anchors":["s2"]}]}"""
                .Replace("\"fps\"", duration is null ? "\"fps\"" : $"\"requestedDuration\":{duration},\"fps\""));
        if (ignore is not null)
            await File.WriteAllTextAsync(Path.Combine(path, ".gitignore"), ignore);
        if (script is not null)
        {
            Directory.CreateDirectory(Path.Combine(path, "narration"));
            await File.WriteAllTextAsync(Path.Combine(path, "narration", "script.md"), script);
        }

        await _worktrees.CommitAllAsync(path, "write the contract");
        await _worktrees.RemoveWorktreeAsync(_repo.Path, path);
    }

    /// <summary>Records the commands and writes the measured words, as the last of them would.</summary>
    private sealed class FakeNarrator : ICommandRunner
    {
        private const string Words = """
            [{"word":"Hello","start":0.1,"end":0.5},{"word":"world","start":0.5,"end":1},
             {"word":"Bye","start":1.5,"end":1.8},{"word":"now","start":1.8,"end":2}]
            """;

        public List<IReadOnlyList<string>> Commands { get; } = [];
        public string? FailOn { get; set; }
        public int Python { get; set; }

        public async Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken ct)
        {
            if (arguments is ["-c", ..])
                return new CommandResult(Python, false, false, TimeSpan.Zero, "", "");
            Commands.Add(arguments);
            var failed = FailOn is not null && arguments.Contains(FailOn);
            if (!failed)
            {
                await File.WriteAllTextAsync(Path.Combine(workingDirectory, "narration", "words.json"), Words, ct);
                await File.WriteAllTextAsync(Path.Combine(workingDirectory, "narration", "voice.wav"), "voice", ct);
            }
            return new CommandResult(failed ? 1 : 0, false, false, TimeSpan.Zero, "", failed ? "no voice\n" : "");
        }
    }
}
