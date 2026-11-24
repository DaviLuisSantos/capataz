using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Workers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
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

    public static async Task<TempGitRepo> CreateAsync()
    {
        var repo = new TempGitRepo();
        await repo.Git.RunCheckedAsync(repo.Path, ["init", "-q", "-b", "main"]);
        await File.WriteAllTextAsync(System.IO.Path.Combine(repo.Path, "README.md"), "# Test repo\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial"]);
        repo.InitialCommit = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        return repo;
    }

    public void Dispose() => _dir.Dispose();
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
    }

    public string DataDirectory { get; }
    public DataPaths Paths => Services.GetRequiredService<DataPaths>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Capataz:DataDirectory", DataDirectory);
        builder.UseSetting("Capataz:MaxConcurrency", "2");
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IWorker>(new FakeWorker());
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "fake-delayed", Delay = TimeSpan.FromSeconds(2) }));
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "fake-slow", Delay = TimeSpan.FromMinutes(5) }));
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "fake-noop", MakeChanges = false }));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            _ownedDir?.Dispose();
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

    public static async Task<TaskDto> WaitForAsync(this HttpClient client, string id, Func<TaskDto, bool> condition, int timeoutSeconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (true)
        {
            var task = await client.GetTaskAsync(id);
            if (condition(task))
                return task;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Task {id} stuck in {task.Status}.");
            await Task.Delay(100);
        }
    }

    public static Task<TaskDto> WaitForTerminalAsync(this HttpClient client, string id) =>
        client.WaitForAsync(id, t => t.Status is "approved" or "rejected" or "failed" or "cancelled");

    /// <summary>Reads the SSE stream until the server closes it.</summary>
    public static async Task<List<SseFrame>> ReadEventsAsync(this HttpClient client, string id, int? lastEventId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/tasks/{id}/events");
        if (lastEventId is { } last)
            request.Headers.Add("Last-Event-ID", last.ToString());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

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

    public static IEnumerable<string> DurableTypes(this IEnumerable<SseFrame> frames) =>
        frames.Where(f => f.Id is not null).Select(f => f.Event);

    public static readonly string[] HappyPath =
    [
        EventTypes.TaskCreated, EventTypes.WorktreeCreated, EventTypes.WorkerStarted, EventTypes.WorkerFinished,
        EventTypes.ChangesCommitted, EventTypes.VerifyStarted, EventTypes.VerifyFinished, EventTypes.TaskCompleted,
    ];
}
