using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>
/// Repairs run under the same process slots as the queued tasks, and a subtask never waits for its repair while it holds
/// a slot: with a single slot, a subtask that fails and is repaired still finishes.
/// </summary>
public sealed class RepairSlotsFlowTests : IDisposable
{
    private const string NeedsFixedFile = "git cat-file -e HEAD:fixed.txt";

    private readonly CapatazFactory _factory = new();

    public RepairSlotsFlowTests()
    {
        _factory.Settings["Capataz:MaxConcurrency"] = "1";
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    [Trait("Category", "Slow")]
    public async Task With_one_slot_a_failed_subtask_is_repaired_without_a_deadlock()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var client = _factory.CreateClient();
        _factory.ResetWorkers();
        _factory.Escalation.Reset(_ => "fixed.txt");
        _factory.Lead.Enqueue(new Plan([new Subtask("A", "Subtask A", "Do A", ["A.txt"], [], "A exists", "fake-silent")], "A plan"));

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Build the thing",
            testCommand = "git cat-file -e HEAD:README.md",
            buildCommand = NeedsFixedFile,
            allowedWorkers = new[] { "fake-silent" },
        });
        var job = await client.WaitForJobTerminalAsync(created.Id);

        Assert.Equal(JobStatus.Completed, job.Status);
        var events = await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(created.Id);
        Assert.Contains(events, e => e.Type == JobEventTypes.RepairFinished && e.GetPayload<RepairFinished>().Succeeded);
    }
}
