using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class HookTests
{
    private sealed class FakeCommands(Func<string, int> exitCode) : ICommandRunner
    {
        public List<(string FileName, TimeSpan Timeout)> Calls { get; } = [];
        public IReadOnlyDictionary<string, string?> Environment { get; private set; } = new Dictionary<string, string?>();

        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout,
            IReadOnlyDictionary<string, string?> environment, CancellationToken ct)
        {
            Environment = environment;
            return RunAsync(fileName, arguments, workingDirectory, timeout, ct);
        }

        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout,
            CancellationToken ct)
        {
            Calls.Add((fileName, timeout));
            return Task.FromResult(new CommandResult(exitCode(fileName), false, false, TimeSpan.Zero, "out\n", ""));
        }
    }

    private static HookRunner Runner(ICommandRunner commands, bool enabled = true) =>
        new(commands, Options.Create(new CapatazOptions { Hooks = new HookOptions { Enabled = enabled, DefaultTimeoutSeconds = 30 } }));

    [Fact]
    public async Task Hooks_run_in_order_with_their_timeouts_and_stop_at_the_first_failure()
    {
        var commands = new FakeCommands(name => name == "second" ? 2 : 0);

        var finished = await Runner(commands).RunAsync(
            HookRunner.PostMerge, [new("first", TimeoutSeconds: 5), new("second", ["-x"]), new("third")], ".", CancellationToken.None);

        Assert.Equal([("first", TimeSpan.FromSeconds(5)), ("second", TimeSpan.FromSeconds(30))], commands.Calls);
        Assert.Equal([0, 2], finished.Select(f => f.ExitCode));
        Assert.Equal("second -x", finished[1].Command);
        Assert.Equal(["out"], finished[1].OutputTail);
    }

    [Fact]
    public async Task Turned_off_runs_nothing()
    {
        var commands = new FakeCommands(_ => 0);

        var finished = await Runner(commands, enabled: false).RunAsync(
            HookRunner.PostMerge, [new("first")], ".", CancellationToken.None);

        Assert.Empty(finished);
        Assert.Empty(commands.Calls);
    }

    private static async Task<(TaskEventHub Hub, SqliteEventStore Store)> StoreAsync(TempDir dir)
    {
        File.WriteAllText(Path.Combine(dir.Path, RepoConfig.FileName), """{"hooks":{"postMerge":[{"command":"deploy"}]}}""");
        var db = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={Path.Combine(dir.Path, "events.db")};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        var hub = new TaskEventHub();
        return (hub, new SqliteEventStore(factory, hub, TimeProvider.System));
    }

    private static HookEventService Service(TempDir dir, TaskEventHub hub, IEventStore store, ICommandRunner commands) =>
        new(hub, store, Runner(commands), new DataPaths(Path.Combine(dir.Path, "data")), TimeProvider.System,
            NullLogger<HookEventService>.Instance);

    [Fact]
    public async Task A_merge_the_server_did_not_get_to_handle_runs_its_hook_once_at_the_next_start()
    {
        using var dir = new TempDir();
        var (hub, store) = await StoreAsync(dir);
        var scope = new EventScope("job", null);
        await store.AppendAsync("job", JobEventTypes.JobCreated,
            new JobCreated(dir.Path, "prompt", null, null, ["fake"], "main", "abc", false), scope);
        await store.AppendAsync("job", JobEventTypes.JobMerged, new JobMerged("old", "ui"), scope);
        var commands = new FakeCommands(_ => 0);
        await Service(dir, hub, store, commands).DrainAsync(CancellationToken.None);
        Assert.Empty(commands.Calls);

        await store.AppendAsync("job", JobEventTypes.JobMerged, new JobMerged("def", "ui"), scope);
        await Service(dir, hub, store, commands).DrainAsync(CancellationToken.None);
        await Service(dir, hub, store, commands).DrainAsync(CancellationToken.None);

        Assert.Single(commands.Calls);
        Assert.Equal((HookRunner.PostMerge, "job", "def"),
            (commands.Environment["CAPATAZ_HOOK"], commands.Environment["CAPATAZ_JOB_ID"], commands.Environment["CAPATAZ_COMMIT"]));
    }

    [Fact]
    public async Task A_failed_post_merge_hook_is_recorded_and_leaves_the_job_as_it_was()
    {
        using var dir = new TempDir();
        var (hub, store) = await StoreAsync(dir);
        var scope = new EventScope("job", null);
        await store.AppendAsync("job", JobEventTypes.JobCreated,
            new JobCreated(dir.Path, "prompt", null, null, ["fake"], "main", "abc", false), scope);
        await store.AppendAsync("job", JobEventTypes.JobCompleted, new JobCompleted(false, [], []), scope);
        var merged = await store.AppendAsync("job", JobEventTypes.JobMerged, new JobMerged("def", "ui"), scope);
        var before = JobProjection.Fold(await store.ReadJobAsync("job"), DateTimeOffset.UtcNow);
        var service = Service(dir, hub, store, new FakeCommands(_ => 1));

        await service.DispatchAsync(merged, CancellationToken.None);

        var events = await store.ReadJobAsync("job");
        var finished = Assert.Single(events, e => e.Type == JobEventTypes.HookFinished).GetPayload<HookFinished>();
        Assert.Equal((HookRunner.PostMerge, 1), (finished.Hook, finished.ExitCode));
        Assert.Equal(before.Status, JobProjection.Fold(events, DateTimeOffset.UtcNow).Status);
    }
}
