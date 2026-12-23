using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Projects;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>The /ui endpoints, jobs without a plan, discard and the repo filter, through the real HTTP pipeline.</summary>
public class UiEndpointsTests : IClassFixture<UiEndpointsTests.Host>
{
    public sealed class FakePicker : IFolderPicker
    {
        public FolderPickResult Result { get; set; } = new(FolderPickStatus.Cancelled, null, null);
        public string? LastInitialPath { get; private set; }

        public Task<FolderPickResult> PickAsync(string? initialPath, CancellationToken ct)
        {
            LastInitialPath = initialPath;
            return Task.FromResult(Result);
        }
    }

    /// <summary>The TestServer has no remote address; requests carrying this header pretend to come from loopback.</summary>
    private sealed class LocalStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nxt) =>
            {
                if (context.Request.Headers.ContainsKey("X-Test-Local"))
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
                await nxt();
            });
            next(app);
        };
    }

    public sealed class Host : IDisposable
    {
        private readonly CapatazFactory _root = new();
        public FakePicker Picker { get; } = new();
        public WebApplicationFactoryHandle Factory { get; }
        public HttpClient Client { get; }

        public Host()
        {
            Factory = new WebApplicationFactoryHandle(_root.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            {
                services.AddSingleton<IFolderPicker>(Picker);
                services.AddSingleton<IStartupFilter, LocalStartupFilter>();
            })), _root);
            Client = Factory.Inner.CreateClient();
        }

        public void Dispose()
        {
            Client.Dispose();
            Factory.Inner.Dispose();
            _root.Dispose();
        }
    }

    public sealed record WebApplicationFactoryHandle(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Inner, CapatazFactory Root);

    private const string PassingBuild = "exit 0";
    private const string NeedsFixedFile = "git cat-file -e HEAD:fixed.txt";

    private readonly Host _host;
    private readonly CapatazFactory _root;
    private readonly HttpClient _client;

    public UiEndpointsTests(Host host)
    {
        _host = host;
        _root = host.Factory.Root;
        _client = host.Client;
        _root.Lead.Reset();
        _root.ResetWorkers();
        host.Picker.Result = new FolderPickResult(FolderPickStatus.Cancelled, null, null);
    }

    private static string Key(string path) => path.Replace('\\', '/').TrimEnd('/').ToUpperInvariant();

    private static HttpRequestMessage Local(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Test-Local", "1");
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return request;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(CapatazJson.Options));

    private Task<JobState> CreateSkipPlanJobAsync(string repo, string worker, string testCommand = PassingBuild) =>
        _client.CreateJobAsync(new
        {
            repoPath = repo,
            prompt = "Build the thing",
            testCommand,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { worker },
            skipPlan = true,
        });

    // ---- embedded UI files ----

    [Theory]
    [InlineData("/inter-latin-400-normal.woff2", "font/woff2")]
    [InlineData("/inter-latin-600-normal.woff", "font/woff")]
    [InlineData("/jetbrains-mono-latin-400-normal.woff2", "font/woff2")]
    public async Task Serves_the_fonts_the_stylesheet_asks_for(string url, string contentType)
    {
        var response = await _client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task A_font_that_was_not_embedded_is_not_found() =>
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/nope-400-normal.woff2")).StatusCode);

    // ---- browse ----

    [Theory]
    [InlineData("/ui/browse")]
    [InlineData("/ui/repos")]
    public async Task Browse_endpoints_answer_only_to_loopback(string url)
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(Local(HttpMethod.Get, url))).StatusCode);
    }

    // ---- pick-folder ----

    [Fact]
    public async Task Pick_folder_refuses_a_request_that_is_not_local()
    {
        var response = await _client.PostAsync("/ui/pick-folder", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Pick_folder_answers_501_with_a_clear_message_when_unsupported()
    {
        _host.Picker.Result = new FolderPickResult(FolderPickStatus.Unsupported, null, "Sem janela aqui. Digite o caminho.");

        var response = await _client.SendAsync(Local(HttpMethod.Post, "/ui/pick-folder"));

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.Equal("Sem janela aqui. Digite o caminho.", (await JsonAsync(response)).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Pick_folder_answers_204_when_cancelled()
    {
        var response = await _client.SendAsync(Local(HttpMethod.Post, "/ui/pick-folder", new { initialPath = "C:\\x" }));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("C:\\x", _host.Picker.LastInitialPath);
    }

    [Fact]
    public async Task Pick_folder_returns_the_path_and_remembers_the_folder()
    {
        using var repo = await TempGitRepo.CreateAsync();
        _host.Picker.Result = new FolderPickResult(FolderPickStatus.Picked, repo.Path, null);

        var response = await _client.SendAsync(Local(HttpMethod.Post, "/ui/pick-folder"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(repo.Path, (await JsonAsync(response)).GetProperty("path").GetString());
        var folders = await _client.GetFromJsonAsync<JsonElement>("/ui/folders", CapatazJson.Options);
        Assert.Equal(Key(repo.Path), Key(folders.GetProperty("last").GetString()!));
    }

    // ---- folders and project ----

    [Fact]
    public async Task Folders_remember_the_last_and_the_recent_ones_most_recent_first()
    {
        using var first = await TempGitRepo.CreateAsync();
        using var second = await TempGitRepo.CreateAsync();

        (await _client.PostAsJsonAsync("/ui/folders", new { path = first.Path })).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync("/ui/folders", new { path = second.Path })).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync("/ui/folders", new { path = first.Path })).EnsureSuccessStatusCode();

        var folders = await _client.GetFromJsonAsync<JsonElement>("/ui/folders", CapatazJson.Options);
        var recent = folders.GetProperty("recent").EnumerateArray().Select(e => Key(e.GetString()!)).ToList();
        Assert.Equal(Key(first.Path), Key(folders.GetProperty("last").GetString()!));
        Assert.Equal(Key(first.Path), recent[0]);
        Assert.Equal(Key(second.Path), recent[1]);
        Assert.Equal(recent.Count, recent.Distinct().Count());
    }

    [Fact]
    public async Task A_folder_that_is_not_a_repo_is_reported_and_not_remembered()
    {
        using var dir = new TempDir("capataz-plain");

        var response = await _client.PostAsJsonAsync("/ui/folders", new { path = dir.Path });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var info = await JsonAsync(response);
        Assert.False(info.GetProperty("isRepo").GetBoolean());
        Assert.False(info.GetProperty("configured").GetBoolean());
        var folders = await _client.GetFromJsonAsync<JsonElement>("/ui/folders", CapatazJson.Options);
        Assert.DoesNotContain(folders.GetProperty("recent").EnumerateArray(), e => Key(e.GetString()!) == Key(dir.Path));
    }

    [Fact]
    public async Task Saving_commands_makes_the_project_configured_without_touching_the_repo()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var before = await _client.GetFromJsonAsync<JsonElement>($"/ui/project?path={Uri.EscapeDataString(repo.Path)}", CapatazJson.Options);
        Assert.True(before.GetProperty("isRepo").GetBoolean());
        Assert.False(before.GetProperty("configured").GetBoolean());

        var put = await _client.PutAsJsonAsync("/ui/project", new { path = repo.Path, testCommand = "dotnet test", buildCommand = "dotnet build" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var after = await _client.GetFromJsonAsync<JsonElement>($"/ui/project?path={Uri.EscapeDataString(repo.Path)}", CapatazJson.Options);
        Assert.True(after.GetProperty("configured").GetBoolean());
        Assert.Equal("dotnet test", after.GetProperty("testCommand").GetString());
        Assert.Equal("dotnet build", after.GetProperty("buildCommand").GetString());
        Assert.False(File.Exists(Path.Combine(repo.Path, ".capataz.json")));
        Assert.Empty((await repo.Git.RunCheckedAsync(repo.Path, ["status", "--porcelain"])).Trim());
    }

    [Fact]
    public async Task Saving_commands_rejects_a_non_repo_but_accepts_an_empty_test_command()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var dir = new TempDir("capataz-plain");

        var notRepo = await _client.PutAsJsonAsync("/ui/project", new { path = dir.Path, testCommand = "x" });
        var empty = await _client.PutAsJsonAsync("/ui/project", new { path = repo.Path, testCommand = "  ", buildCommand = "make" });

        Assert.Equal(HttpStatusCode.BadRequest, notRepo.StatusCode);
        // An empty test command means "this project has no tests": saved, and the job will end unverified.
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        var info = (await empty.Content.ReadFromJsonAsync<ProjectInfo>(CapatazJson.Options))!;
        Assert.Null(info.TestCommand);
        Assert.Equal("make", info.BuildCommand);
        Assert.False(info.Configured);
        Assert.Equal(CommandSources.Saved, info.CommandSource);
    }

    [Fact]
    public async Task A_folder_without_git_that_cannot_be_adopted_says_why()
    {
        using var dir = new TempDir("capataz-plain");
        using var enabled = _root.WithWebHostBuilder(b => b.UseSetting("Capataz:PlainFolders:Enabled", "true"));
        using var client = enabled.CreateClient();

        Task<ProjectInfo?> Inspect(HttpClient http, string path) =>
            http.GetFromJsonAsync<ProjectInfo>($"/ui/project?path={Uri.EscapeDataString(path)}", CapatazJson.Options);
        var drive = await Inspect(client, Path.GetPathRoot(dir.Path)!);
        var plain = await Inspect(client, dir.Path);
        var disabled = await Inspect(_client, dir.Path);

        Assert.Contains("is the root of a drive", drive!.Refusal);
        Assert.Null(plain!.Refusal);
        Assert.Contains("PlainFolders:Enabled is off", disabled!.Refusal);
    }

    // ---- remote ----

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Remote_reports_the_upstream_commit_the_checkout_lacks()
    {
        using var repo = await BehindRepo.CreateAsync();

        var json = await _client.GetFromJsonAsync<JsonElement>($"/ui/remote?path={Uri.EscapeDataString(repo.Local.Path)}", CapatazJson.Options);

        var behind = json.GetProperty("behind");
        Assert.Equal("origin/main", behind.GetProperty("upstream").GetString());
        Assert.Equal(repo.RemoteCommit, behind.GetProperty("remoteCommit").GetString());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Remote_answers_an_explicit_null_without_a_warning_and_requires_a_path()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var response = await _client.GetAsync($"/ui/remote?path={Uri.EscapeDataString(repo.Path)}");
        var missing = await _client.GetAsync("/ui/remote");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await JsonAsync(response)).GetProperty("behind").ValueKind);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    // ---- jobs ----

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Get_jobs_filters_by_repo_and_carries_reason_and_skip_plan()
    {
        using var repoA = await TempGitRepo.CreateAsync();
        using var repoB = await TempGitRepo.CreateAsync();
        var failed = await CreateSkipPlanJobAsync(repoA.Path, "fake-stubborn", NeedsFixedFile);
        var other = await CreateSkipPlanJobAsync(repoB.Path, "fake-a");
        await _client.ReadJobEventsAsync(failed.Id);
        await _client.ReadJobEventsAsync(other.Id);

        // Different case, other separators and a trailing slash still match.
        var spelled = repoA.Path.Replace('\\', '/').ToUpperInvariant() + "/";
        var list = await _client.GetFromJsonAsync<JsonElement>($"/jobs?repo={Uri.EscapeDataString(spelled)}", CapatazJson.Options);

        var only = Assert.Single(list.EnumerateArray());
        Assert.Equal(failed.Id, only.GetProperty("id").GetString());
        Assert.Equal("failed", only.GetProperty("status").GetString());
        Assert.Equal("needs_human", only.GetProperty("failureKind").GetString());
        Assert.False(string.IsNullOrWhiteSpace(only.GetProperty("reason").GetString()));
        Assert.True(only.GetProperty("skipPlan").GetBoolean());

        var all = await _client.GetFromJsonAsync<JsonElement>("/jobs", CapatazJson.Options);
        Assert.Contains(all.EnumerateArray(), j => j.GetProperty("id").GetString() == other.Id);
    }

    [Fact]
    public async Task Discard_answers_404_for_an_unknown_job()
    {
        var response = await _client.PostAsync("/jobs/nope/discard", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Discard_answers_409_while_the_job_runs_and_200_with_the_deleted_branches_after()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var running = await CreateSkipPlanJobAsync(repo.Path, "fake-slow");

        var tooEarly = await _client.PostAsync($"/jobs/{running.Id}/discard", null);
        Assert.Equal(HttpStatusCode.Conflict, tooEarly.StatusCode);
        (await _client.PostAsync($"/jobs/{running.Id}/cancel", null)).EnsureSuccessStatusCode();
        await _client.WaitForJobTerminalAsync(running.Id);

        var done = await CreateSkipPlanJobAsync(repo.Path, "fake-a");
        await _client.ReadJobEventsAsync(done.Id);
        var integration = (await _client.GetJobAsync(done.Id)).IntegrationBranch!;

        var response = await _client.PostAsync($"/jobs/{done.Id}/discard", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var deleted = (await JsonAsync(response)).GetProperty("deleted").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains(integration, deleted);
    }

    [Fact]
    public async Task Get_workers_returns_catalog_in_the_configured_order_and_includes_configured_command_workers()
    {
        var list = await _client.GetFromJsonAsync<JsonElement>("/ui/workers", CapatazJson.Options);
        var items = list.EnumerateArray().ToList();
        Assert.True(items.Count >= 3);
        var order = new CapatazOptions().Router.OrderFor(null)!;
        var positions = items.Select(w => w.GetProperty("name").GetString()!)
            .Where(n => order.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Select(n => order.ToList().FindIndex(o => string.Equals(o, n, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        Assert.Equal(positions.OrderBy(p => p).ToList(), positions);

        var dsh = items.Single(w => w.GetProperty("name").GetString() == "dsh");
        Assert.Equal("money", dsh.GetProperty("billing").GetString());
        Assert.True(dsh.GetProperty("needsPlan").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(dsh.GetProperty("description").GetString()));

        using var custom = _root.WithWebHostBuilder(b => b.UseSetting("Capataz:Workers:antigravity:Command:Executable", "agy")
            .UseSetting("Capataz:Workers:antigravity:CostRank", "30")
            .UseSetting("Capataz:Workers:antigravity:Description", "Antigravity CLI"));
        using var client = custom.CreateClient();
        var customList = await client.GetFromJsonAsync<JsonElement>("/ui/workers", CapatazJson.Options);
        var agy = Assert.Single(customList.EnumerateArray(), w => w.GetProperty("name").GetString() == "antigravity");
        Assert.Equal("subscription", agy.GetProperty("billing").GetString());
        Assert.Equal(30, agy.GetProperty("costRank").GetInt32());
        Assert.Equal("Antigravity CLI", agy.GetProperty("description").GetString());
    }

    [Fact]
    public async Task Get_workers_says_why_an_unhealthy_worker_is_out()
    {
        var reason = "Login expired " + new string('x', 300) + "\nsecond line";
        using var sick = _root.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddSingleton<IWorkerHealth>(new SickWorker("dsh", reason))));
        using var client = sick.CreateClient();

        var list = await client.GetFromJsonAsync<JsonElement>("/ui/workers", CapatazJson.Options);

        var dsh = list.EnumerateArray().Single(w => w.GetProperty("name").GetString() == "dsh");
        Assert.False(dsh.GetProperty("healthy").GetBoolean());
        Assert.Equal(reason[..200], dsh.GetProperty("unhealthyReason").GetString());
        Assert.All(list.EnumerateArray().Where(w => w.GetProperty("name").GetString() != "dsh"),
            w => Assert.False(w.TryGetProperty("unhealthyReason", out var other) && other.ValueKind == JsonValueKind.String));
    }

    private sealed class SickWorker(string name, string reason) : IWorkerHealth
    {
        public bool IsAvailable(string worker, string? model = null) => worker != name;
        public bool TryAcquire(string worker, string? model = null) => worker != name;
        public void RecordSuccess(string worker, string? model = null) { }
        public void RecordFailure(string worker, string reason, string? model = null) { }

        public WorkerHealthStatus GetStatus(string worker, string? model = null) =>
            new(worker, worker != name, 1, null, reason, model);
    }
}
