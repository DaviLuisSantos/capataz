using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class ScoutTests
{
    private const string GoodAnswer =
        "{\"files\":[\"src/A.cs\",\"src\\\\B.cs\",\"src/A.cs\"],\"repro\":\"dotnet test --filter A\",\"notes\":\"A calls B.\"}";

    private sealed class ScoutWorker(string name, string? answer, int exitCode = 0, string? writes = null) : IWorker
    {
        public string Name => name;
        public int Calls;
        public string? Prompt;
        public WorkerSettings? Settings;

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Calls++;
            Prompt = prompt;
            Settings = settings;
            if (writes is not null)
                await File.WriteAllTextAsync(Path.Combine(workingDirectory, writes), "changed", cancellationToken);
            return new WorkerResult(exitCode, null, answer, false, false, TimeSpan.FromMilliseconds(5), 0.05m);
        }
    }

    private sealed class RecordingStore : IEventStore
    {
        public List<(string Stream, string Type, object Payload, EventScope? Scope)> Appended { get; } = [];

        public Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default) =>
            AppendAsync(taskId, type, payload, null!, ct);

        public Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default)
        {
            lock (Appended)
                Appended.Add((streamId, type, payload!, scope));
            return Task.FromResult(new TaskEvent(0, streamId, 0, type, DateTimeOffset.UnixEpoch, default));
        }

        public Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(
            IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ScoutFinished Finished() =>
            Assert.IsType<ScoutFinished>(Assert.Single(Appended, a => a.Type == JobEventTypes.ScoutFinished).Payload);
    }

    private static Scout NewScout(RecordingStore store, CapatazOptions options, params IWorker[] workers)
    {
        var opts = Options.Create(options);
        return Build.Scout(store, new WorkerRegistry(workers), Build.WorkerCatalog(new WorkerRegistry(workers), opts), opts,
            TimeProvider.System, NullLogger<Scout>.Instance);
    }

    private static CapatazOptions WithWorker(string worker) =>
        new() { Scout = new ScoutOptions { Enabled = true, Worker = worker } };

    private static JobCreated JobAt(TempGitRepo repo, params string[] allowed) =>
        new(repo.Path, "Fix the bug", null, null, allowed, "main", repo.InitialCommit, false);

    private static Subtask SubtaskOf(string worker) =>
        new("s1", "Fix A", "Make A correct", ["src/A.cs"], [], "A passes", worker);

    [Fact]
    public async Task A_parsed_handoff_is_returned_and_rendered()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var worker = new ScoutWorker("fake-scout", GoodAnswer);
        var store = new RecordingStore();

        var handoff = await NewScout(store, WithWorker("fake-scout"), worker)
            .ScoutAsync("job-1", JobAt(repo, "fake-scout"), SubtaskOf("fake-scout"), "map", CancellationToken.None);

        Assert.NotNull(handoff);
        Assert.Equal(new[] { "src/A.cs", "src/B.cs" }, handoff.Files.ToArray());
        Assert.Equal("dotnet test --filter A", handoff.Repro);
        Assert.Equal("A calls B.", handoff.Notes);

        var text = ScoutHandoffFormat.Render(handoff, 4000);
        Assert.StartsWith("## Scout handoff", text);
        Assert.Contains("- src/A.cs", text);
        Assert.Contains("dotnet test --filter A", text);
        Assert.Contains("A calls B.", text);

        Assert.True(WorkerPrompts.IsReadOnly(worker.Prompt!));
        Assert.Contains("Fix the bug", worker.Prompt);
        Assert.Contains("Fix A", worker.Prompt);

        var finished = store.Finished();
        Assert.Equal(("s1", "fake-scout", true, 2, 0.05m), (finished.SubtaskId, finished.Worker, finished.Ok, finished.Files, finished.CostUsd));
        Assert.Null(finished.Reason);
        Assert.Equal([JobEventTypes.ScoutStarted, JobEventTypes.ScoutFinished], store.Appended.Select(a => a.Type));
        Assert.All(store.Appended, a => Assert.Equal(("job-1", new EventScope("job-1", "s1")), (a.Stream, a.Scope)));
        Assert.Equal(new ScoutStarted("s1", "fake-scout"), store.Appended[0].Payload);
    }

    [Fact]
    public void Render_cuts_the_section_at_the_limit()
    {
        var handoff = new ScoutHandoff([.. Enumerable.Range(0, 100).Select(i => $"src/File{i}.cs")], null, new string('x', 500));

        var text = ScoutHandoffFormat.Render(handoff, 200);

        Assert.Equal(200, text.Length);
        Assert.EndsWith("[truncated]", text);
        Assert.StartsWith("## Scout handoff", text);
    }

    [Fact]
    public void Render_keeps_a_short_section_whole()
    {
        var text = ScoutHandoffFormat.Render(new ScoutHandoff(["a.cs"], null, ""), 4000);

        Assert.DoesNotContain("[truncated]", text);
        Assert.DoesNotContain("Reproduction", text);
        Assert.DoesNotContain("Notes", text);
    }

    [Theory]
    [InlineData("Here is what I found:\n{\"files\":[\"a.cs\"],\"repro\":null,\"notes\":\"n\"}\nHope it helps.")]
    [InlineData("```json\n{\"files\":[\"a.cs\"],\"repro\":null,\"notes\":\"n\"}\n```")]
    public void Parse_tolerates_text_around_the_json(string output)
    {
        var handoff = ScoutHandoffFormat.Parse(output);

        Assert.NotNull(handoff);
        Assert.Equal(new[] { "a.cs" }, handoff.Files.ToArray());
        Assert.Null(handoff.Repro);
        Assert.Equal("n", handoff.Notes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no json here")]
    [InlineData("{\"files\": [")]
    [InlineData("[1,2]")]
    public void Parse_gives_null_without_a_json_object(string output) =>
        Assert.Null(ScoutHandoffFormat.Parse(output));

    [Fact]
    public async Task A_failed_worker_records_the_failure_and_gives_null()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var store = new RecordingStore();

        var handoff = await NewScout(store, WithWorker("fake-scout"), new ScoutWorker("fake-scout", "boom", exitCode: 1))
            .ScoutAsync("job-1", JobAt(repo, "fake-scout"), SubtaskOf("fake-scout"), null, CancellationToken.None);

        Assert.Null(handoff);
        var finished = store.Finished();
        Assert.False(finished.Ok);
        Assert.Equal("fake-scout", finished.Worker);
        Assert.Equal(0.05m, finished.CostUsd);
        Assert.Contains("code 1", finished.Reason);
    }

    [Fact]
    public async Task An_answer_without_json_records_the_failure_and_gives_null()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var store = new RecordingStore();

        var handoff = await NewScout(store, WithWorker("fake-scout"), new ScoutWorker("fake-scout", "I looked around."))
            .ScoutAsync("job-1", JobAt(repo, "fake-scout"), SubtaskOf("fake-scout"), null, CancellationToken.None);

        Assert.Null(handoff);
        var finished = store.Finished();
        Assert.False(finished.Ok);
        Assert.Equal(Scout.InvalidOutputReason, finished.Reason);
    }

    [Fact]
    public async Task A_changed_repository_discards_the_handoff()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var store = new RecordingStore();
        var worker = new ScoutWorker("fake-scout", GoodAnswer, writes: "oops.txt");

        var handoff = await NewScout(store, WithWorker("fake-scout"), worker)
            .ScoutAsync("job-1", JobAt(repo, "fake-scout"), SubtaskOf("fake-scout"), null, CancellationToken.None);

        Assert.Null(handoff);
        var finished = store.Finished();
        Assert.False(finished.Ok);
        Assert.Equal(Scout.RepoChangedReason, finished.Reason);
        // The folder is never reverted.
        Assert.True(File.Exists(Path.Combine(repo.Path, "oops.txt")));
    }

    [Fact]
    public async Task Without_a_configured_worker_the_cheapest_one_that_answers_in_place_runs()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var store = new RecordingStore();
        var cheap = new ScoutWorker("fake-cheap", GoodAnswer);
        var dear = new ScoutWorker("fake-dear", GoodAnswer);
        var noRead = new ScoutWorker("fake-writer", GoodAnswer);
        var options = new CapatazOptions
        {
            Scout = new ScoutOptions { Enabled = true },
            Workers =
            {
                ["fake-cheap"] = new WorkerEntryOptions { AnswersInPlace = true, CostRank = 5 },
                ["fake-dear"] = new WorkerEntryOptions { AnswersInPlace = true, CostRank = 50 },
                ["fake-writer"] = new WorkerEntryOptions { AnswersInPlace = false, CostRank = 1 },
            },
        };

        var handoff = await NewScout(store, options, dear, noRead, cheap)
            .ScoutAsync("job-1", JobAt(repo, "fake-dear", "fake-writer", "fake-cheap"), SubtaskOf("fake-dear"), null,
                CancellationToken.None);

        Assert.NotNull(handoff);
        Assert.Equal((1, 0, 0), (cheap.Calls, dear.Calls, noRead.Calls));
        Assert.Equal("fake-cheap", store.Finished().Worker);
    }

    [Fact]
    public async Task Without_an_available_worker_it_records_the_failure_and_gives_null()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var store = new RecordingStore();

        var handoff = await NewScout(store, new CapatazOptions { Scout = new ScoutOptions { Enabled = true } })
            .ScoutAsync("job-1", JobAt(repo, "fake-none"), SubtaskOf("fake-none"), null, CancellationToken.None);

        Assert.Null(handoff);
        var finished = store.Finished();
        Assert.False(finished.Ok);
        Assert.Equal(Scout.NoWorkerReason, finished.Reason);
    }

    private const string ExplorerAnswer =
        "{\"files\":[\"src/A.cs\"],\"entryPoints\":[\"A.Run\"],\"testCommands\":[\"dotnet test\"],\"risks\":[],\"notes\":\"\"}";

    [Fact]
    public async Task The_explorer_runs_the_named_worker_read_only_in_the_given_folder_and_records_its_run()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var explorer = new ScoutWorker("fake-explorer", ExplorerAnswer);
        var cheaper = new ScoutWorker("fake-scout", ExplorerAnswer);
        var store = new RecordingStore();

        var handoff = await NewScout(store, new CapatazOptions(), cheaper, explorer)
            .ExploreAsync("job-1", JobAt(repo, "fake-scout"), repo.Path, "fake-explorer", "map", CancellationToken.None);

        Assert.NotNull(handoff);
        Assert.Equal(["src/A.cs"], handoff.Files);
        Assert.Equal(["dotnet test"], handoff.TestCommands);
        Assert.Equal((1, 0), (explorer.Calls, cheaper.Calls));
        Assert.True(WorkerPrompts.IsReadOnly(explorer.Prompt!));
        var finished = store.Finished();
        Assert.Equal((Scout.ExplorerSubtaskId, "fake-explorer", true, 1, 0.05m),
            (finished.SubtaskId, finished.Worker, finished.Ok, finished.Files, finished.CostUsd));
        Assert.All(store.Appended, a => Assert.Equal(new EventScope("job-1", null), a.Scope));
    }

    [Fact]
    public async Task An_explorer_with_a_focus_records_its_start_before_its_end()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var store = new RecordingStore();

        await NewScout(store, new CapatazOptions(), new ScoutWorker("fake-explorer", ExplorerAnswer))
            .ExploreAsync("job-1", JobAt(repo), repo.Path, "fake-explorer", null, CancellationToken.None,
                new ExplorerFocus("explorer-2", "who uses it", "usage"));

        Assert.Equal([JobEventTypes.ScoutStarted, JobEventTypes.ScoutFinished], store.Appended.Select(a => a.Type));
        Assert.Equal(new ScoutStarted("explorer-2", "fake-explorer", "who uses it", "usage"), store.Appended[0].Payload);
        var finished = store.Finished();
        Assert.Equal(("explorer-2", "fake-explorer"), (finished.SubtaskId, finished.Worker));
        Assert.All(store.Appended, a => Assert.Equal(new EventScope("job-1", null), a.Scope));
    }

    [Fact]
    public async Task The_explorer_never_falls_back_to_another_worker()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var cheaper = new ScoutWorker("fake-scout", ExplorerAnswer);
        var store = new RecordingStore();

        var handoff = await NewScout(store, new CapatazOptions(), cheaper)
            .ExploreAsync("job-1", JobAt(repo, "fake-scout"), repo.Path, "missing", null, CancellationToken.None);

        Assert.Null(handoff);
        Assert.Equal(0, cheaper.Calls);
        Assert.Equal(Scout.NoWorkerReason, store.Finished().Reason);
    }

    [Fact]
    public async Task An_explorer_that_changes_the_folder_gives_no_handoff()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var store = new RecordingStore();

        var handoff = await NewScout(store, new CapatazOptions(), new ScoutWorker("fake-explorer", ExplorerAnswer, writes: "oops.txt"))
            .ExploreAsync("job-1", JobAt(repo), repo.Path, "fake-explorer", null, CancellationToken.None);

        Assert.Null(handoff);
        Assert.Equal(Scout.RepoChangedReason, store.Finished().Reason);
    }
}
