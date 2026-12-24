using System.Text.Json;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class WorkerQuestionTests
{
    /// <summary>A job with one subtask, kept in memory: every call completes at once, so a question waits as soon as it is asked.</summary>
    private sealed class MemoryStore : IEventStore
    {
        private readonly List<TaskEvent> _events = [];

        /// <param name="channel">Null for a job without origin.</param>
        public MemoryStore(string? channel, bool deferrable = false, PairedRun? paired = null)
        {
            if (deferrable)
                Add(JobEventTypes.JobAccepted, new JobAccepted(new CreateJobRequest(
                    "C:/repo", "do", null, null, null, null, null, Deferrable: true)), null);
            Add(JobEventTypes.JobCreated, new JobCreated("C:/repo", "do", null, null, ["w"], "main", "abc", false,
                Paired: paired, Origin: channel is null ? null : new JobOrigin(channel)), null);
            var subtask = new Subtask("s1", "title", "description", [], [], "", "w");
            Add(JobEventTypes.PlanCreated, new PlanCreated(0, new Plan([subtask]), [], []), null);
        }

        public IEnumerable<T> Of<T>(string type) => _events.Where(e => e.Type == type).Select(e => e.GetPayload<T>());

        private TaskEvent Add<T>(string type, T payload, EventScope? scope)
        {
            var e = new TaskEvent(_events.Count + 1, "job", _events.Count + 1, type, DateTimeOffset.UnixEpoch,
                JsonSerializer.SerializeToElement(payload, CapatazJson.Options), scope?.JobId, scope?.SubtaskId);
            _events.Add(e);
            return e;
        }

        public Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaskEvent>>([.. _events]);

        public Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default) =>
            Task.FromResult(Add(type, payload, scope));

        public Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>A clock that only moves when told, with the one timer a wait creates.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, _now + dueTime);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            _now += by;
            foreach (var timer in _timers.ToArray())
                timer.FireAt(_now);
        }

        private sealed class ManualTimer(TimerCallback callback, object? state, DateTimeOffset due) : ITimer
        {
            private bool _done;

            public void FireAt(DateTimeOffset now)
            {
                if (_done || now < due)
                    return;
                _done = true;
                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() => _done = true;
            public ValueTask DisposeAsync()
            {
                _done = true;
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>Stands in for a worker CLI with <c>capataz mcp</c>: asks its caller and writes down what it heard.</summary>
    private sealed class CallerAskingWorker : IWorker
    {
        public string Name => "fake-asking";
        public TaskCompletionSource<McpServer> Mcp { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            var mcp = await Mcp.Task.WaitAsync(cancellationToken);
            var heard = await CallAsync(mcp, "capataz_ask_caller", new { question = "Which port?" }, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "port.txt"), heard, cancellationToken);
            return new WorkerResult(0, null, heard, false, false, TimeSpan.Zero);
        }
    }

    private static async Task<string> CallAsync(McpServer server, string tool, object arguments, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } });
        using var doc = JsonDocument.Parse((await server.HandleLineAsync(line, ct))!);
        var result = doc.RootElement.GetProperty("result");
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.False(result.GetProperty("isError").GetBoolean(), text);
        return text;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_question_of_a_worker_reaches_the_caller_through_mcp_and_the_answer_reaches_the_worker()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var worker = new CallerAskingWorker();
        using var root = new CapatazFactory();
        using var factory = root.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IWorker>(worker)));
        using var http = factory.CreateClient();
        using var client = new CapatazClient(new Uri("http://localhost/"), factory.Server.CreateHandler());
        var caller = new McpServer(client, new StringReader(""), new StringWriter(), environment: _ => null);
        using var limit = new CancellationTokenSource(TestTimeouts.Flow);
        async Task<JsonElement> AskAsync(string tool, object arguments) =>
            JsonDocument.Parse(await CallAsync(caller, tool, arguments, limit.Token)).RootElement.Clone();

        var created = await AskAsync("capataz_create_job", new
        {
            repoPath = repo.Path, prompt = "Write down the port", question = false, skipPlan = true,
            allowedWorkers = new[] { worker.Name },
        });
        var jobId = created.GetProperty("id").GetString()!;
        var subtaskId = (await http.WaitForJobAsync(jobId, j => j.Subtasks.Count > 0 || j.IsTerminal)).Subtasks[0].Id;
        var variables = new Dictionary<string, string> { ["CAPATAZ_JOB_ID"] = jobId, ["CAPATAZ_SUBTASK_ID"] = subtaskId };
        worker.Mcp.SetResult(new McpServer(client, new StringReader(""), new StringWriter(), _ => Task.FromResult(true),
            environment: name => variables.GetValueOrDefault(name)));

        var asked = await AskAsync("capataz_wait_job", new { jobId });
        var questionId = asked.GetProperty("pendingQuestions")[0].GetProperty("questionId").GetString();
        await AskAsync("capataz_reply_question", new { jobId, questionId, answer = "443" });
        var done = await AskAsync("capataz_wait_job", new { jobId });

        Assert.Equal("completed", done.GetProperty("status").GetString());
        Assert.Contains("+443", await client.GetJobDiffAsync(jobId, limit.Token));
    }

    private static WorkerQuestionBroker Broker(IEventStore store, TimeProvider time) =>
        new(store, Options.Create(new CapatazOptions()), time);

    [Fact]
    public async Task A_question_waits_for_the_first_reply_of_its_job()
    {
        var store = new MemoryStore(JobOrigin.Mcp);
        var broker = Broker(store, new ManualTime());

        var waiting = broker.AskAsync("job", "s1", "Which port?", ["80", "443"], CancellationToken.None);
        var asked = Assert.Single(store.Of<WorkerQuestionAsked>(JobEventTypes.WorkerQuestionAsked));
        Assert.True(broker.IsWaiting("job", "s1"));

        Assert.False(broker.Reply("another-job", asked.QuestionId, "80"));
        Assert.True(broker.Reply("job", asked.QuestionId, "443"));
        Assert.False(broker.Reply("job", asked.QuestionId, "80"));

        var result = await waiting;
        Assert.Equal((WorkerQuestionStatus.Ok, "443"), (result.Status, result.Answer));
        Assert.False(broker.IsWaiting("job", "s1"));
        var answered = Assert.Single(store.Of<WorkerQuestionAnswered>(JobEventTypes.WorkerQuestionAnswered));
        Assert.Equal(("443", false), (answered.Answer, answered.TimedOut));
    }

    [Fact]
    public async Task A_question_nobody_answers_ends_when_its_time_runs_out()
    {
        var store = new MemoryStore(JobOrigin.Mcp);
        var time = new ManualTime();
        var broker = Broker(store, time);

        var waiting = broker.AskAsync("job", "s1", "Which port?", null, CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(new CapatazOptions().WorkerQuestions.TimeoutSeconds));
        var result = await waiting;

        Assert.Equal(WorkerQuestionStatus.TimedOut, result.Status);
        Assert.NotNull(result.Detail);
        Assert.True(Assert.Single(store.Of<WorkerQuestionAnswered>(JobEventTypes.WorkerQuestionAnswered)).TimedOut);
    }

    [Theory]
    [InlineData("ui")]
    [InlineData("cli")]
    [InlineData(null)]
    public async Task A_job_of_any_origin_gets_the_question_and_the_answer_reaches_the_worker(string? channel)
    {
        var store = new MemoryStore(channel);
        var broker = Broker(store, new ManualTime());

        var waiting = broker.AskAsync("job", "s1", "Which port?", null, CancellationToken.None);
        var asked = Assert.Single(store.Of<WorkerQuestionAsked>(JobEventTypes.WorkerQuestionAsked));
        Assert.True(broker.Reply("job", asked.QuestionId, "443"));

        var result = await waiting;
        Assert.Equal((WorkerQuestionStatus.Ok, "443"), (result.Status, result.Answer));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_job_nobody_follows_has_nobody_to_ask(bool deferrable)
    {
        var store = new MemoryStore(JobOrigin.Mcp, deferrable, deferrable ? null : new PairedRun("set", "task", "arm"));

        var result = await Broker(store, new ManualTime()).AskAsync("job", "s1", "Which port?", null, CancellationToken.None);

        Assert.Equal(WorkerQuestionStatus.NoCaller, result.Status);
        Assert.Empty(store.Of<WorkerQuestionAsked>(JobEventTypes.WorkerQuestionAsked));
    }
}
