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

/// <summary>The fast gate inside the task orchestrator: a narrowed command that ran no test never approves a task.</summary>
public class FastGateTests
{
    private sealed class AddFileWorker : IWorker
    {
        public string Name => "editor";

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "Foo.cs"), "public class Foo { }\n", cancellationToken);
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Done.", false, false, TimeSpan.Zero, 0.01m);
        }
    }

    private static async Task<(TaskState State, List<string> Commands)> RunAsync(string testCommand)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        var worker = new AddFileWorker();
        var registry = new WorkerRegistry([worker]);
        var tasks = new TaskService(harness.Store, new TaskQueue(), registry, harness.Worktrees, harness.Guard);
        var orchestrator = new TaskOrchestrator(
            harness.Store, harness.Hub, registry, harness.Worktrees, new Verifier(harness.Worktrees), harness.Paths,
            TimeProvider.System, NullLogger<TaskOrchestrator>.Instance, options: Options.Create(new CapatazOptions()));

        var created = await tasks.CreateAsync(new CreateTaskRequest(repo.Path, "Add Foo", worker.Name, testCommand, 120, null));
        await orchestrator.RunAsync(created.Id, CancellationToken.None, CancellationToken.None);

        var events = await harness.Store.ReadAsync(created.Id);
        return ((await tasks.GetAsync(created.Id))!,
            [.. events.Where(e => e.Type == EventTypes.VerifyStarted).Select(e => e.GetPayload<VerifyStarted>().Command)]);
    }

    // "echo" stands for the runner: the line has "dotnet test", so it is narrowed, and it exits 0 whatever the filter.
    [Fact]
    public async Task A_filter_that_runs_no_test_is_followed_by_the_complete_command()
    {
        const string command = "echo dotnet test";

        var (state, commands) = await RunAsync(command);

        Assert.Equal([$"{command} --filter \"FullyQualifiedName~Foo\"", command], commands);
        Assert.Equal(CapatazTaskStatus.Approved, state.Status);
    }

    [Fact]
    public async Task The_complete_command_decides_when_the_filter_ran_no_test()
    {
        // The text searched for is only in the narrowed line, so the complete one fails.
        var command = OperatingSystem.IsWindows()
            ? "echo dotnet test | findstr filter"
            : "echo dotnet test | grep filter";

        var (state, commands) = await RunAsync(command);

        Assert.Equal(2, commands.Count);
        Assert.Equal(CapatazTaskStatus.Rejected, state.Status);
        Assert.False(state.Verification!.Passed);
    }

    [Fact]
    public async Task A_filter_that_ran_tests_is_enough()
    {
        var (state, commands) = await RunAsync("echo Total tests: 3 && echo dotnet test");

        Assert.Single(commands);
        Assert.Equal(CapatazTaskStatus.Approved, state.Status);
    }
}
