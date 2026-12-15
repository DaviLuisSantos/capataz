using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>GET /jobs/{id}/activity: the tool calls of a job, from its activity file or rebuilt from the raw logs.</summary>
public class JobActivityEndpointTests
{
    private static async Task<string> SeedJobAsync(CapatazFactory factory, string jobId)
    {
        var store = factory.Services.GetRequiredService<IEventStore>();
        await store.AppendAsync(jobId, JobEventTypes.JobCreated, new JobFailed("x", []), new EventScope(jobId, null));
        Directory.CreateDirectory(factory.Paths.LogsDirectory);
        return jobId;
    }

    private static async Task<JsonElement> GetOkAsync(HttpClient client, string id)
    {
        var response = await client.GetAsync($"/jobs/{id}/activity");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>The server builds these by hand: an optional recorder left out would silently record nothing.</summary>
    [Theory]
    [InlineData(typeof(Capataz.Core.Orchestration.TaskOrchestrator))]
    [InlineData(typeof(IRepairEngine))]
    [InlineData(typeof(DirectAnswerer))]
    [InlineData(typeof(JobRunner))]
    public void The_server_gives_the_recorder_to_every_publisher(Type service)
    {
        using var factory = new CapatazFactory();
        var publisher = factory.Services.GetRequiredService(service);
        var field = publisher.GetType()
            .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single(f => f.FieldType == typeof(ToolCallRecorder));

        Assert.Same(factory.Services.GetRequiredService<ToolCallRecorder>(), field.GetValue(publisher));
    }

    [Fact]
    public async Task An_unknown_job_is_404()
    {
        using var factory = new CapatazFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/jobs/nope/activity")).StatusCode);
    }

    [Fact]
    public async Task An_id_with_dots_never_reaches_a_file_path()
    {
        using var factory = new CapatazFactory();
        using var client = factory.CreateClient();
        // A file that a traversal would hit if the id went into a path.
        Directory.CreateDirectory(factory.Paths.LogsDirectory);
        await File.WriteAllTextAsync(Path.Combine(factory.DataDirectory, "x.activity.jsonl"), "{}\n");

        foreach (var id in new[] { "..", "..%2f..%2fx", "%2e%2e%2fx", "..%5c..%5cx" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/jobs/{id}/activity")).StatusCode);
    }

    [Fact]
    public async Task A_job_without_any_log_has_an_empty_approximate_list()
    {
        using var factory = new CapatazFactory();
        var job = await SeedJobAsync(factory, "job-nolog");
        using var client = factory.CreateClient();

        var body = await GetOkAsync(client, job);

        Assert.True(body.GetProperty("approximate").GetBoolean());
        Assert.False(body.GetProperty("truncated").GetBoolean());
        Assert.Equal(0, body.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task A_new_job_reads_its_activity_file()
    {
        using var factory = new CapatazFactory();
        var job = await SeedJobAsync(factory, "job-new");
        var recorder = factory.Services.GetRequiredService<ToolCallRecorder>();
        using (var run = recorder.Begin(job, "t1", "S1", ToolCallSource.Worker, "w"))
        {
            run.Feed("""{"type":"tool_call","callId":"c1","tool":"Read file","kind":"read","input":{"file_path":"src/A.cs"}}""");
            run.Feed("""{"type":"tool_call_update","callId":"c1","status":"completed"}""");
        }
        using var client = factory.CreateClient();

        var body = await GetOkAsync(client, job);

        Assert.False(body.GetProperty("approximate").GetBoolean());
        var item = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal("read", item.GetProperty("kind").GetString());
        Assert.Equal("ok", item.GetProperty("state").GetString());
        Assert.Equal("S1", item.GetProperty("subtaskId").GetString());
    }

    [Fact]
    public async Task An_old_job_is_rebuilt_from_the_raw_log_without_durations()
    {
        using var factory = new CapatazFactory();
        var job = await SeedJobAsync(factory, "job-old");
        var store = factory.Services.GetRequiredService<IEventStore>();
        var started = await store.AppendAsync("t-old", EventTypes.WorkerStarted, new WorkerStarted("w"), new EventScope(job, "S1"));
        await File.WriteAllLinesAsync(factory.Paths.WorkerLog("t-old"),
        [
            """{"type":"tool_call","callId":"a1","tool":"Read file","kind":"read","input":{"file_path":"src/A.cs"}}""",
            """{"type":"tool_call_update","callId":"a1","status":"completed"}""",
            """{"type":"tool_call","callId":"a2","tool":"npm test","kind":"execute","input":{"command":"npm test"}}""",
            """{"type":"tool_call_update","callId":"a2","status":"failed","exitCode":1,"error":"tests failed"}""",
            """{"type":"tool_call","callId":"a3","tool":"Read file","kind":"read","input":{"file_path":"src/B.cs"}}""",
        ]);
        using var client = factory.CreateClient();

        var body = await GetOkAsync(client, job);

        Assert.True(body.GetProperty("approximate").GetBoolean());
        var items = body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, items.Count);
        Assert.Equal(["ok", "error", "unknown"], items.Select(i => i.GetProperty("state").GetString()));
        Assert.Equal("command", items[1].GetProperty("kind").GetString());
        Assert.Equal(1, items[1].GetProperty("exitCode").GetInt32());
        Assert.All(items, i =>
        {
            Assert.False(i.TryGetProperty("durationMs", out _));
            Assert.Equal("S1", i.GetProperty("subtaskId").GetString());
            Assert.Equal(started.OccurredAt, i.GetProperty("at").GetDateTimeOffset());
        });
    }

    [Fact]
    public async Task The_list_is_cut_to_the_1000_most_recent_calls()
    {
        using var factory = new CapatazFactory();
        var job = await SeedJobAsync(factory, "job-big");
        var store = factory.Services.GetRequiredService<IEventStore>();
        await store.AppendAsync("t-big", EventTypes.WorkerStarted, new WorkerStarted("w"), new EventScope(job, "S1"));
        var lines = new List<string>();
        for (var i = 1; i <= 1005; i++)
            lines.Add($$$"""{"type":"tool_call","callId":"c{{{i}}}","tool":"Read file","kind":"read","input":{"file_path":"f{{{i}}}.cs"}}""");
        await File.WriteAllLinesAsync(factory.Paths.WorkerLog("t-big"), lines);
        using var client = factory.CreateClient();

        var body = await GetOkAsync(client, job);

        Assert.True(body.GetProperty("truncated").GetBoolean());
        var items = body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(1000, items.Count);
        Assert.Equal("f6.cs", items[0].GetProperty("target").GetString());
        Assert.Equal("f1005.cs", items[^1].GetProperty("target").GetString());
    }
}
