using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Processes;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>A worker that writes on a large file of the user's folder through its link: the run fails and names the file.</summary>
[Trait("Category", "Slow")]
public sealed class LinkedOriginalsTests : IDisposable
{
    private const string Reason = "original file changed during the run: big.bin (";

    private readonly TempDir _folder = new("capataz-linked");

    public void Dispose() => _folder.Dispose();

    private sealed class OverwritingWorker : IWorker
    {
        public string Name => "writer";
        public int Runs { get; private set; }

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Runs++;
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "big.bin"), "overwritten", cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "notes.txt"), "done\n", cancellationToken);
            return new WorkerResult(0, null, "Done.", false, false, TimeSpan.Zero);
        }
    }

    private async Task<(IOptions<CapatazOptions> Options, string Commit)> AdoptAsync(DataPaths paths)
    {
        await File.WriteAllTextAsync(Path.Combine(_folder.Path, "notes.txt"), "hello\n");
        await File.WriteAllBytesAsync(Path.Combine(_folder.Path, "big.bin"), new byte[1024 * 1024 + 1]);
        var options = Options.Create(new CapatazOptions
        {
            PlainFolders = new PlainFolderOptions { Enabled = true, MaxTrackedFileMb = 1, MaxCopiedFileMb = 0 },
        });
        var adopted = await Build.FolderAdoption(paths, options).AdoptAsync(_folder.Path, [], CancellationToken.None);
        return (options, adopted.Commit);
    }

    [Fact]
    public async Task A_task_that_changed_an_original_fails()
    {
        await using var harness = await CoreHarness.CreateAsync();
        var (options, commit) = await AdoptAsync(harness.Paths);
        var orchestrator = Build.TaskOrchestrator(
            harness.Store, harness.Hub, new WorkerRegistry([new OverwritingWorker()]), harness.Worktrees, new Verifier(harness.Worktrees),
            harness.Paths, TimeProvider.System, NullLogger<TaskOrchestrator>.Instance, options: options);
        await harness.Store.AppendAsync("t1", EventTypes.TaskCreated,
            new TaskCreated(_folder.Path, "Change things", "writer", null, 120, "HEAD", commit));

        await orchestrator.RunAsync("t1", CancellationToken.None, CancellationToken.None);

        var state = TaskProjection.Fold(await harness.Store.ReadAsync("t1"))!;
        Assert.Equal(CapatazTaskStatus.Failed, state.Status);
        Assert.StartsWith(Reason, state.Reason);
    }

    [Fact]
    public async Task A_repair_that_changed_an_original_ends_the_repair_with_the_cause()
    {
        await using var harness = await CoreHarness.CreateAsync();
        var (options, commit) = await AdoptAsync(harness.Paths);
        await harness.Worktrees.CreateBranchAsync(_folder.Path, "capataz/fix", commit);
        var worker = new OverwritingWorker();
        var engine = Build.RepairEngine(
            new WorkerRegistry([worker]), worker, harness.Worktrees, new Verifier(harness.Worktrees), harness.Store, harness.Paths, options);

        var outcome = await engine.RepairAsync(
            new RepairRequest("job", null, RepairKind.CriticFeedback, _folder.Path, "capataz/fix", "Fix it", "writer", "", [], ["finding"], [], null),
            null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.StartsWith(Reason, outcome.Cause);
        Assert.Equal(1, worker.Runs);
    }

    [Fact]
    public async Task A_setup_command_that_changes_an_original_and_fails_ends_the_repair_with_the_cause()
    {
        await using var harness = await CoreHarness.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(_folder.Path, ".capataz.json"),
            """{"fixCommand":"echo fixed","setupCommand":"echo overwritten> big.bin && exit 1"}""");
        var (options, commit) = await AdoptAsync(harness.Paths);
        await harness.Worktrees.CreateBranchAsync(_folder.Path, "capataz/fix", commit);
        var worker = new OverwritingWorker();
        var engine = Build.RepairEngine(
            new WorkerRegistry([worker]), worker, harness.Worktrees, new Verifier(harness.Worktrees), harness.Store, harness.Paths, options);

        var outcome = await engine.RepairAsync(
            new RepairRequest("job", null, RepairKind.IntegrationTest, _folder.Path, "capataz/fix", "Fix it", "writer", "exit 1", [], ["failed"], [], null),
            null, CancellationToken.None);

        Assert.StartsWith(Reason, outcome.Cause);
        Assert.Equal(0, worker.Runs);
        var finished = Assert.Single(await harness.Store.ReadJobAsync("job"), e => e.Type == JobEventTypes.RepairFinished);
        Assert.Equal(0, finished.GetPayload<RepairFinished>().Rung);
    }
}
