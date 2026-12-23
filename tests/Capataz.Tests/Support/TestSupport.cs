using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests.Support;

public sealed class TempDir : IDisposable
{
    public TempDir(string prefix = "capataz-test")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 13)]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose() => Delete(Path);

    public static void Delete(string path)
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (!Directory.Exists(path))
                    return;
                foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(path, true);
                return;
            }
            catch (Exception)
            {
                Thread.Sleep(200);
            }
        }
    }
}

/// <summary>A throwaway git repository with one commit.</summary>
public sealed class TempGitRepo : IDisposable
{
    private readonly TempDir _dir = new("capataz-repo");
    public GitClient Git { get; } = new();
    public string Path => _dir.Path;
    public string InitialCommit { get; private set; } = "";

    /// <summary>
    /// One repository made with git, copied by every <see cref="CreateAsync"/>: making one takes five git processes, and
    /// hundreds of tests need one.
    /// </summary>
    private static readonly Lazy<Task<TempGitRepo>> Template = new(() =>
    {
        // Process exit, not a test, ends its life.
        var template = BuildAsync();
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (template.IsCompletedSuccessfully)
                template.Result.Dispose();
        };
        return template;
    });

    public static async Task<TempGitRepo> CreateAsync()
    {
        var template = await Template.Value;
        var repo = new TempGitRepo { InitialCommit = template.InitialCommit };
        Copy(new DirectoryInfo(template.Path), repo.Path);
        // The index records inode and change time, which a copy cannot keep outside Windows.
        if (!OperatingSystem.IsWindows())
            await repo.Git.RunCheckedAsync(repo.Path, ["update-index", "-q", "--refresh"]);
        return repo;
    }

    private static void Copy(DirectoryInfo from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in from.EnumerateFiles())
        {
            var target = System.IO.Path.Combine(to, file.Name);
            file.CopyTo(target);
            // The index compares the creation time on Windows: without it git would take the copy for a changed file.
            if (OperatingSystem.IsWindows() && !file.IsReadOnly)
                File.SetCreationTimeUtc(target, file.CreationTimeUtc);
        }
        foreach (var dir in from.EnumerateDirectories())
            Copy(dir, System.IO.Path.Combine(to, dir.Name));
    }

    private static async Task<TempGitRepo> BuildAsync()
    {
        var repo = new TempGitRepo();
        // Same as `init -b main`, which git before 2.28 does not know.
        await repo.Git.RunCheckedAsync(repo.Path, ["init", "-q"]);
        await repo.Git.RunCheckedAsync(repo.Path, ["symbolic-ref", "HEAD", "refs/heads/main"]);
        await File.WriteAllTextAsync(System.IO.Path.Combine(repo.Path, "README.md"), "# Test repo\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial"]);
        repo.InitialCommit = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        foreach (var sample in Directory.EnumerateFiles(System.IO.Path.Combine(repo.Path, ".git", "hooks"), "*.sample"))
            File.Delete(sample);
        return repo;
    }

    public void Dispose() => _dir.Dispose();
}

/// <summary>A repository whose main branch tracks a local bare repository holding one commit more than it.</summary>
public sealed class BehindRepo : IDisposable
{
    private readonly TempDir _dir = new("capataz-remote");

    public TempGitRepo Local { get; private set; } = null!;

    /// <summary>The commit on origin/main that the checkout lacks.</summary>
    public string RemoteCommit { get; private set; } = "";

    public static async Task<BehindRepo> CreateAsync()
    {
        var repo = new BehindRepo { Local = await TempGitRepo.CreateAsync() };
        var git = repo.Local.Git;
        var path = repo.Local.Path;
        var bare = System.IO.Path.Combine(repo._dir.Path, "origin.git");
        await git.RunCheckedAsync(repo._dir.Path, ["init", "-q", "--bare", "-b", "main", bare]);
        await git.RunCheckedAsync(path, ["remote", "add", "origin", bare]);
        await git.RunCheckedAsync(path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "remote only"]);
        repo.RemoteCommit = (await git.RunCheckedAsync(path, ["rev-parse", "HEAD"])).Trim();
        await git.RunCheckedAsync(path, ["push", "-q", "-u", "origin", "main"]);
        await git.RunCheckedAsync(path, ["reset", "-q", "--hard", "HEAD~1"]);
        return repo;
    }

    public void Dispose()
    {
        Local.Dispose();
        _dir.Dispose();
    }
}

/// <summary>
/// Worker whose behaviour depends on how many times it was called: it writes the file returned by
/// <see cref="FileForCall"/> for the n-th call (1-based), or nothing when that is null. Costs 0.05 USD per call.
/// </summary>
public sealed class ScriptedWorker(string name, Func<int, string?> fileForCall) : IWorker
{
    private int _calls;

    public string Name => name;
    public Func<int, string?> FileForCall { get; set; } = fileForCall;
    public int Calls => Volatile.Read(ref _calls);

    public void Reset(Func<int, string?>? fileForCall = null)
    {
        Interlocked.Exchange(ref _calls, 0);
        FileForCall = fileForCall ?? (_ => null);
    }

    public async Task<WorkerResult> RunAsync(
        string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress, CancellationToken cancellationToken, WorkerSettings? settings = null)
    {
        var call = Interlocked.Increment(ref _calls);
        var file = FileForCall(call);
        if (file is not null)
            await File.WriteAllTextAsync(System.IO.Path.Combine(workingDirectory, file), $"call {call}\n", cancellationToken);
        return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), file is null ? "Nothing to do." : $"Wrote {file}.", false, false,
            TimeSpan.Zero, 0.05m);
    }
}

/// <summary>Hosts the real server in memory with fake workers and a private data directory.</summary>
public sealed class CapatazFactory : WebApplicationFactory<Program>
{
    private readonly TempDir? _ownedDir;

    public CapatazFactory(string? dataDirectory = null)
    {
        if (dataDirectory is null)
        {
            _ownedDir = new TempDir("capataz-data");
            dataDirectory = _ownedDir.Path;
        }
        DataDirectory = dataDirectory;
        TestDb.Seed(new DataPaths(dataDirectory).DatabasePath);
    }

    public string DataDirectory { get; }

    /// <summary>Sets budget limits on the server's options (no limits by default); assign before the first request.</summary>
    public Action<BudgetOptions>? ConfigureBudget { get; set; }

    /// <summary>Extra configuration keys (e.g. "Capataz:Workers:..."); set before the first request.</summary>
    public Dictionary<string, string> Settings { get; } = [];

    /// <summary>The planner the server uses in tests; queue plans or errors on it, and call Reset between tests.</summary>
    public FakeLead Lead { get; } = new();
    public DataPaths Paths => Services.GetRequiredService<DataPaths>();

    /// <summary>
    /// Subtask worker "fake-fix": writes a.txt on its first call (the subtask) and fixed.txt on later calls (the repair).
    /// </summary>
    public ScriptedWorker FixWorker { get; } = new("fake-fix", n => n == 1 ? "a.txt" : "fixed.txt");

    /// <summary>Subtask worker "fake-stubborn": writes a different file each call and never produces fixed.txt.</summary>
    public ScriptedWorker StubbornWorker { get; } = new("fake-stubborn", n => n == 1 ? "a.txt" : $"try{n}.txt");

    /// <summary>
    /// Stands in for the Claude escalation worker (never the real one). By default it changes nothing;
    /// set <see cref="ScriptedWorker.FileForCall"/> or call Reset to script it.
    /// </summary>
    public ScriptedWorker Escalation { get; } = new("claude", _ => null);

    /// <summary>Restores the scripted workers; call at the start of each test.</summary>
    public void ResetWorkers()
    {
        FixWorker.Reset(n => n == 1 ? "a.txt" : "fixed.txt");
        StubbornWorker.Reset(n => n == 1 ? "a.txt" : $"try{n}.txt");
        Escalation.Reset();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Capataz:DataDirectory", DataDirectory);
        builder.UseSetting("Capataz:MaxConcurrency", "2");
        // Exactly 2, whatever RAM the machine has free: tests that queue a third task depend on it.
        builder.UseSetting("Capataz:AutoConcurrency", "false");
        // Tests that plan with the fake lead must not be turned into no-plan jobs by the classifier (SkipPlanTests turns it
        // on where it needs it), and a budget refusal must never reach the real Codex as a reserve lead.
        builder.UseSetting("Capataz:Lead:AutoSkipPlan", "false");
        builder.UseSetting("Capataz:Lead:Fallback", "");
        // The repro check would change the flow of the tests that fix a "bug"; ReproDetectionTests turns it on.
        builder.UseSetting("Capataz:Repro:Mode", "off");
        // The real DeepSeek account must not decide whether dsh is offered in a test.
        builder.UseSetting("Capataz:Dsh:CheckBalance", "false");
        // Whether the machine has the Copilot CLI installed must not change the registered workers of a test.
        builder.UseSetting("Capataz:Copilot:Enabled", "false");
        // Nor the OpenCode CLI, and no test may reach OpenRouter.
        builder.UseSetting("Capataz:OpenCode:Enabled", "false");
        builder.UseSetting("Capataz:OpenRouter:Enabled", "false");
        builder.UseSetting("Capataz:Critic:Enabled", "false");
        builder.UseSetting("Capataz:TextCritic:Enabled", "false");
        foreach (var (key, value) in Settings)
            builder.UseSetting(key, value);
        builder.ConfigureServices(services =>
        {
            // The router would call the real Claude CLI; RoutingFlowTests turns it on with a fake.
            services.Configure<CapatazOptions>(o => o.Router.Enabled = false);
            services.Configure<CapatazOptions>(o => ConfigureBudget?.Invoke(o.Budget));
            // A DSH peak window (01:00-04:00 and 06:00-10:00 UTC on weekdays) makes the advisor prefer a subscription
            // worker: the tests must not depend on the hour they run at.
            services.Configure<CapatazOptions>(o => o.Dsh.Price.PeakWindowsUtc = []);
            // The usage readers would run the real CLIs, also at startup: these answer nothing readable.
            services.AddSingleton(Build.ClaudeUsageReader(_ => Task.FromResult(""), TimeProvider.System));
            services.AddSingleton(new CodexUsageReader(_ => Task.FromResult(""), TimeProvider.System));
            // The default limit of a few seconds drops the warning on a loaded machine.
            services.AddSingleton(new RemoteChecker(TimeProvider.System, limit: TestTimeouts.Flow));
            // No test may depend on the network: every MCP host counts as reachable.
            services.AddSingleton(new McpReachability(TimeProvider.System, (_, _, _) => Task.FromResult(true)));
            services.AddSingleton<ILead>(Lead);
            services.AddSingleton<IWorker>(FixWorker);
            services.AddSingleton<IWorker>(StubbornWorker);
            // Replaces the ClaudeWorker the server registers for repair escalation.
            services.AddKeyedSingleton<IWorker>(Capataz.Server.ServiceCollectionExtensions.EscalationWorkerKey, Escalation);
            services.AddSingleton<IWorker>(new FakeWorker());
            // Replaces the real "claude" worker of the registry.
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "claude", FileName = "claude.txt" }));
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "fake-delayed", Delay = TimeSpan.FromSeconds(2) }));
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "fake-slow", Delay = TimeSpan.FromMinutes(5) }));
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "fake-noop", MakeChanges = false }));
            // Writes CI configuration (a root Jenkinsfile): the protected-files guard flags it unless the request asks for CI.
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "fake-ci", FileName = "Jenkinsfile" }));
            // Changes nothing and gives no answer, which is a failure ("fake-noop" answers, so it succeeds).
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "fake-silent", MakeChanges = false, FinalMessage = "" }));
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions
            {
                Name = "fake-partial", FileName = "partial.txt", FinalMessage = "Did half.\nSTATUS: partial - the other half",
            }));
            // Distinct file names, so parallel subtasks of a job merge cleanly.
            foreach (var name in new[] { "a", "b", "c" })
                services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = $"fake-{name}", FileName = $"{name}.txt" }));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing || _ownedDir is null)
            return;
        // A pooled connection keeps the database open, and the folder could not be deleted: two seconds of retries a test.
        SqliteConnection.ClearAllPools();
        _ownedDir.Dispose();
    }
}

public sealed record TaskDto(
    string Id,
    string Status,
    string Summary,
    string? Reason,
    string RepoPath,
    string Branch,
    string BaseCommit,
    WorkerFinished? WorkerResult,
    ChangesCommitted? Changes,
    VerifyFinished? Verification);

public sealed record SseFrame(string? Id, string Event, JsonElement Data);

/// <summary>
/// Wall-clock ceiling for waits on end-to-end flows. They drive real git repositories and child processes, so their
/// runtime follows the load of the machine; the ceiling only makes a stuck flow fail instead of hanging the run.
/// </summary>
public static class TestTimeouts
{
    public const int FlowSeconds = 5 * 60;
    public static readonly TimeSpan Flow = TimeSpan.FromSeconds(FlowSeconds);
}

public static class ApiExtensions
{
    public static async Task<TaskDto> CreateTaskAsync(this HttpClient client, string repo, string worker, string testCommand, int timeoutSeconds = 60, string prompt = "Do the thing")
    {
        var response = await client.PostAsJsonAsync("/tasks", new { repoPath = repo, prompt, worker, testCommand, timeoutSeconds });
        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TaskDto>(CapatazJson.Options))!;
    }

    public static async Task<TaskDto> GetTaskAsync(this HttpClient client, string id) =>
        (await client.GetFromJsonAsync<TaskDto>($"/tasks/{id}", CapatazJson.Options))!;

    public static async Task<TaskDto> WaitForAsync(this HttpClient client, string id, Func<TaskDto, bool> condition, int timeoutSeconds = TestTimeouts.FlowSeconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (true)
        {
            var task = await client.GetTaskAsync(id);
            if (condition(task))
                return task;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Task {id} stuck in {task.Status}.");
            await Task.Delay(20);
        }
    }

    public static Task<TaskDto> WaitForTerminalAsync(this HttpClient client, string id) =>
        client.WaitForAsync(id, t => t.Status is "approved" or "rejected" or "failed" or "cancelled");

    /// <summary>Reads the SSE stream until the server closes it.</summary>
    public static Task<List<SseFrame>> ReadEventsAsync(this HttpClient client, string id, int? lastEventId = null) =>
        client.ReadSseAsync($"/tasks/{id}/events", lastEventId);

    private static async Task<List<SseFrame>> ReadSseAsync(this HttpClient client, string url, long? lastEventId, Action? onConnected = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (lastEventId is { } last)
            request.Headers.Add("Last-Event-ID", last.ToString());
        using var cts = new CancellationTokenSource(TestTimeouts.Flow);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        onConnected?.Invoke();

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        var frames = new List<SseFrame>();
        string? frameId = null, frameEvent = null, data = null;
        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.Length == 0)
            {
                if (frameEvent is not null && data is not null)
                    frames.Add(new SseFrame(frameId, frameEvent, JsonDocument.Parse(data).RootElement.Clone()));
                frameId = frameEvent = data = null;
            }
            else if (line.StartsWith("id: ")) frameId = line[4..];
            else if (line.StartsWith("event: ")) frameEvent = line[7..];
            else if (line.StartsWith("data: ")) data = line[6..];
        }
        return frames;
    }

    public static async Task<JobState> CreateJobAsync(this HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync("/jobs", body);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JobState>(CapatazJson.Options))!;
    }

    public static async Task<string> GetJobDiffAsync(this HttpClient client, string id) =>
        await client.GetStringAsync($"/jobs/{id}/diff");

    public static async Task<JobState> GetJobAsync(this HttpClient client, string id) =>
        (await client.GetFromJsonAsync<JobState>($"/jobs/{id}", CapatazJson.Options))!;

    public static async Task<JobState> WaitForJobAsync(this HttpClient client, string id, Func<JobState, bool> condition, int timeoutSeconds = TestTimeouts.FlowSeconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (true)
        {
            var job = await client.GetJobAsync(id);
            if (condition(job))
                return job;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Job {id} stuck in {job.Status}.");
            await Task.Delay(20);
        }
    }

    public static Task<JobState> WaitForJobTerminalAsync(this HttpClient client, string id) =>
        client.WaitForJobAsync(id, j => j.IsTerminal);

    /// <summary>Reads the job's SSE stream until the server closes it.</summary>
    public static Task<List<SseFrame>> ReadJobEventsAsync(this HttpClient client, string id, long? lastEventId = null, Action? onConnected = null) =>
        client.ReadSseAsync($"/jobs/{id}/events", lastEventId, onConnected);

    public static IEnumerable<string> DurableTypes(this IEnumerable<SseFrame> frames) =>
        // The route shadow comparison is a diagnostic record, not a step of the job.
        frames.Where(f => f.Id is not null && f.Event != Capataz.Core.Routing.EventStoreRouteShadowSink.EventType).Select(f => f.Event);

    public static readonly string[] HappyPath =
    [
        EventTypes.TaskCreated, EventTypes.WorktreeCreated, EventTypes.WorkerStarted, EventTypes.WorkerFinished,
        EventTypes.ChangesCommitted, EventTypes.VerifyStarted, EventTypes.VerifyFinished, EventTypes.TaskCompleted,
    ];
}
