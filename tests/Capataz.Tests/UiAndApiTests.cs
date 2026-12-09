using System.Net;
using System.Net.Http.Json;
using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>The endpoints the web UI and the CLI consume, plus the embedded UI and the Host guard.</summary>
public class UiAndApiTests : IClassFixture<UiAndApiTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }
        public Host() => Client = Factory.CreateClient();
        public void Dispose() => Factory.Dispose();
    }

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public UiAndApiTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
    }

    private IEventStore Store => _factory.Services.GetRequiredService<IEventStore>();

    private async Task<string> SeedJobAsync(string prompt)
    {
        var id = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(id, null);
        await Store.AppendAsync(id, JobEventTypes.JobCreated,
            new JobCreated("C:/repo", prompt, "dotnet test", null, ["dsh", "codex"], "HEAD", "abc", false), scope);
        await Store.AppendAsync(id, JobEventTypes.JobCompleted, new JobCompleted(false, [], []), scope);
        await Task.Delay(5);
        return id;
    }

    [Fact]
    public async Task Serves_the_embedded_ui()
    {
        var index = await _client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.StartsWith("text/html", index.Content.Headers.ContentType?.MediaType + ";");
        Assert.Contains("<title>", await index.Content.ReadAsStringAsync());

        var js = await _client.GetAsync("/app.js");
        Assert.Equal(HttpStatusCode.OK, js.StatusCode);
        Assert.Contains("javascript", js.Content.Headers.ContentType?.MediaType);

        var css = await _client.GetAsync("/app.css");
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("evil.example.com")]
    [InlineData("127.0.0.1.evil.com")]
    [InlineData("192.168.0.10:5317")]
    public async Task Rejects_foreign_host_headers_with_421(string host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Host = host;
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.MisdirectedRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("localhost:5317")]
    [InlineData("127.0.0.1:5317")]
    [InlineData("[::1]:5317")]
    public async Task Accepts_loopback_host_headers(string host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Host = host;
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Health_reports_the_process()
    {
        var health = await _client.GetFromJsonAsync<HealthInfo>("/health", CapatazJson.Options);
        Assert.NotNull(health);
        Assert.Equal("ok", health.Status);
        Assert.Equal(Environment.ProcessId, health.Pid);
        Assert.True(health.WorkingSetBytes > 0);
        Assert.False(string.IsNullOrWhiteSpace(health.Version));
    }

    [Fact]
    public async Task Lists_jobs_newest_first_and_honours_limit()
    {
        var first = await SeedJobAsync("list-first");
        var second = await SeedJobAsync("list-second");

        var all = await _client.GetFromJsonAsync<List<JobSummary>>("/jobs", CapatazJson.Options);
        Assert.NotNull(all);
        var ours = all.Where(j => j.Id == first || j.Id == second).Select(j => j.Id).ToList();
        Assert.Equal([second, first], ours);
        var summary = all.Single(j => j.Id == second);
        Assert.Equal(JobStatus.Completed, summary.Status);
        Assert.True(summary.IsTerminal);
        Assert.Equal("list-second", summary.Prompt);

        var one = await _client.GetFromJsonAsync<List<JobSummary>>("/jobs?limit=1", CapatazJson.Options);
        Assert.NotNull(one);
        Assert.Single(one);
    }

    [Fact]
    public async Task Post_jobs_answers_202_with_the_job_still_preparing()
    {
        using var factory = new CapatazFactory();
        using var client = factory.CreateClient();
        using var repo = await TempGitRepo.CreateAsync();

        var response = await client.PostAsJsonAsync("/jobs", new { repoPath = repo.Path, prompt = "Do it", testCommand = "exit 0" });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var state = await response.Content.ReadFromJsonAsync<JobState>(CapatazJson.Options);
        Assert.NotNull(state);
        Assert.Equal(JobStatus.Preparing, state.Status);
        Assert.Equal($"/jobs/{state.Id}", response.Headers.Location?.OriginalString);

        // The job is in the log from the first moment, so it can be read and followed while it prepares.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/jobs/{state.Id}")).StatusCode);
        await client.PostAsync($"/jobs/{state.Id}/cancel", null);
        await client.WaitForJobTerminalAsync(state.Id);
    }

    [Fact]
    public async Task Execute_accepts_an_optional_body_with_the_workers_and_sync_base_answers_404_for_an_unknown_job()
    {
        var withBody = await _client.PostAsJsonAsync("/jobs/nope/execute", new { workers = new Dictionary<string, string> { ["s1"] = "dsh" } });
        Assert.Equal(HttpStatusCode.NotFound, withBody.StatusCode);

        var withoutBody = await _client.PostAsync("/jobs/nope/execute", null);
        Assert.Equal(HttpStatusCode.NotFound, withoutBody.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/jobs/nope/sync-base", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/jobs/nope/sync-base?wait=true", null)).StatusCode);
    }

    [Fact]
    public async Task Stats_aggregates_seeded_events_for_the_current_month()
    {
        using var factory = new CapatazFactory();
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IEventStore>();

        var id = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(id, null);
        await store.AppendAsync(id, JobEventTypes.JobCreated,
            new JobCreated("C:/repo", "p", "dotnet test", null, ["dsh"], "HEAD", "abc", false), scope);
        var lead = new LeadUsage(new TokenUsage(100, 0, 0, 50, 0), 0.10m, 1000, "m", true);
        await store.AppendAsync(id, JobEventTypes.PlanCreated, new PlanCreated(1, new Plan([]), [], [lead]), scope);
        await store.AppendAsync("t1", EventTypes.WorkerStarted, new WorkerStarted("dsh"), new EventScope(id, "t1"));
        await store.AppendAsync("t1", EventTypes.WorkerFinished,
            new WorkerFinished(0, new TokenUsage(1000, 0, 0, 200, 0), 5000, false, false, null, 0.02m), new EventScope(id, "t1"));
        await store.AppendAsync(id, JobEventTypes.JobCompleted, new JobCompleted(false, [], []), scope);

        var report = await client.GetFromJsonAsync<StatsReport>("/stats", CapatazJson.Options);
        Assert.NotNull(report);
        Assert.Equal(1, report.Jobs);
        Assert.Equal(1, report.Approved);
        Assert.Equal(0.02m, report.Total.Cost.MoneyUsd);
        Assert.Equal(0.10m, report.Total.Cost.SubscriptionEquivalentUsd);
        Assert.Equal(2, report.Total.Calls);
        Assert.Contains(report.ByWorker, w => w.Worker == "dsh" && w.Paid);

        // A range in the past is empty.
        var past = await client.GetFromJsonAsync<StatsReport>("/stats?from=2000-01-01&to=2000-02-01", CapatazJson.Options);
        Assert.NotNull(past);
        Assert.Equal(0, past.Jobs);
    }

    [Theory]
    [InlineData("/stats?from=not-a-date")]
    [InlineData("/stats?from=2026-02-01&to=2026-01-01")]
    public async Task Stats_rejects_bad_ranges(string url)
    {
        var response = await _client.GetAsync(url);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Budget_reports_the_current_month_without_limits()
    {
        var status = await _client.GetFromJsonAsync<BudgetStatus>("/budget", CapatazJson.Options);
        Assert.NotNull(status);
        Assert.Equal(DateTimeOffset.UtcNow.ToString("yyyy-MM"), status.Month);
        Assert.Null(status.MoneyLimitUsd);
        Assert.False(status.MoneyBlocked);
        Assert.False(status.ClaudeBlocked);
    }

    [Fact]
    public async Task Codex_usage_reports_the_windows_of_the_reader()
    {
        using var factory = new CapatazFactory();
        using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddSingleton(
            new CodexUsageReader(
                _ => Task.FromResult("""{"id":2,"result":{"rateLimits":{"primary":{"usedPercent":77,"windowDurationMins":43200}}}}"""),
                TimeProvider.System))));
        using var client = host.CreateClient();

        var status = await client.GetFromJsonAsync<ClaudeUsageStatus>("/codex/usage", CapatazJson.Options);

        Assert.NotNull(status);
        Assert.Null(status.Error);
        var window = Assert.Single(status.Windows);
        Assert.Equal(("primary", 77d, "30 dias"), (window.Kind, window.UsedPercent, window.ResetsText));
    }

    [Fact]
    public async Task Admin_stop_answers_202()
    {
        using var factory = new CapatazFactory();
        using var client = factory.CreateClient();
        var response = await client.PostAsync("/admin/stop", null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }
}
