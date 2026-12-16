using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Orchestration;
using Capataz.Core.Processes;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>
/// A task that only changed documentation skips a plain dotnet build or test. The repository has no project, so a dotnet
/// command that really runs fails and rejects the task.
/// </summary>
public class DocsOnlyGateTests
{
    private sealed class EditWorker(Action<string> edit) : IWorker
    {
        public string Name => "editor";

        public Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            edit(workingDirectory);
            return Task.FromResult(new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Done.", false, false, TimeSpan.Zero, 0.01m));
        }
    }

    private const string Code = "public class Foo\n{\n    public int A;\n    public int B;\n    public int C;\n}\n";

    private static void AddNotes(string dir) => File.WriteAllText(Path.Combine(dir, "NOTES.md"), "notes\n");

    private static async Task<(TaskState State, VerifyFinished Verify)> RunAsync(string command, Action<string> edit)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "Foo.cs"), Code);
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "."], CancellationToken.None);
        await repo.Git.RunCheckedAsync(repo.Path, ["commit", "-m", "Add Foo"], CancellationToken.None);
        await using var harness = await CoreHarness.CreateAsync();
        var worker = new EditWorker(edit);
        var registry = new WorkerRegistry([worker]);
        var tasks = new TaskService(harness.Store, new TaskQueue(), registry, harness.Worktrees, harness.Guard);
        var orchestrator = new TaskOrchestrator(
            harness.Store, harness.Hub, registry, harness.Worktrees, new Verifier(harness.Worktrees), harness.Paths,
            TimeProvider.System, NullLogger<TaskOrchestrator>.Instance, options: Options.Create(new CapatazOptions()));

        var created = await tasks.CreateAsync(new CreateTaskRequest(repo.Path, "Write it", worker.Name, command, 120, null));
        await orchestrator.RunAsync(created.Id, CancellationToken.None, CancellationToken.None);

        var events = await harness.Store.ReadAsync(created.Id);
        return ((await tasks.GetAsync(created.Id))!,
            events.Last(e => e.Type == EventTypes.VerifyFinished).GetPayload<VerifyFinished>());
    }

    [Theory]
    [InlineData("dotnet build Capataz.sln")]
    [InlineData("dotnet test")]
    public async Task Docs_only_change_skips_the_dotnet_command(string command)
    {
        var (state, verify) = await RunAsync(command, AddNotes);

        Assert.Equal(CapatazTaskStatus.Approved, state.Status);
        Assert.Contains("docs-only", string.Join('\n', verify.OutputTail));
    }

    // Anything else in the command may be a check of the documentation itself.
    [Theory]
    [InlineData("exit 3")]
    [InlineData("dotnet build || exit 3")]
    [InlineData("exit 3 && dotnet build")]
    public async Task Docs_only_change_still_runs_other_commands(string command)
    {
        var (state, _) = await RunAsync(command, AddNotes);

        Assert.Equal(CapatazTaskStatus.Rejected, state.Status);
    }

    [Fact]
    public async Task Change_with_code_runs_the_command()
    {
        var (state, _) = await RunAsync("dotnet build", dir =>
        {
            AddNotes(dir);
            File.WriteAllText(Path.Combine(dir, "Bar.cs"), "class Bar { }\n");
        });

        Assert.Equal(CapatazTaskStatus.Rejected, state.Status);
    }

    [Fact]
    public async Task Code_renamed_to_a_document_runs_the_command()
    {
        var (state, _) = await RunAsync("dotnet build", dir => File.Move(Path.Combine(dir, "Foo.cs"), Path.Combine(dir, "Foo.md")));

        Assert.Equal(CapatazTaskStatus.Rejected, state.Status);
    }
}
