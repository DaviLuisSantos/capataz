using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Git;
using Capataz.Client.I18n;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>The same local Git request through the API, the CLI and MCP, on one server.</summary>
public sealed class LocalGitClientsTests : IDisposable
{
    private readonly CapatazFactory _root = new();
    private readonly WebApplicationFactory<Program> _factory;

    public LocalGitClientsTests() => _factory = _root.WithWebHostBuilder(b =>
        b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, LoopbackFilter>()));

    public void Dispose()
    {
        _factory.Dispose();
        _root.Dispose();
    }

    /// <summary>The TestServer has no remote address; a local client comes from loopback.</summary>
    private sealed class LoopbackFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nxt) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                return nxt();
            });
            next(app);
        };
    }

    [Fact]
    public async Task Every_client_shows_the_preview_and_only_acts_when_confirmed()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Task<string> G(params string[] args) => new GitClient().RunCheckedAsync(repo.Path, args);
        File.WriteAllText(Path.Combine(repo.Path, "a.txt"), "staged");
        await G("add", "a.txt");
        File.WriteAllText(Path.Combine(repo.Path, "b.txt"), "loose");
        var head = await G("rev-parse", "HEAD");
        const string Prompt = "commit do staged";

        using var http = _factory.CreateClient();
        var api = await (await http.PostAsJsonAsync("/local-git", new LocalGitRequest(repo.Path, Prompt))).Content
            .ReadFromJsonAsync<LocalGitResult>(CapatazJson.Options);
        var mcp = await McpAsync(repo.Path, Prompt);
        var (declined, shown, _) = await CliAsync(repo.Path, Prompt, "n");

        Assert.Null(api!.Blocked);
        Assert.Equal(["a.txt"], api.Files);
        Assert.Equal("a.txt", Assert.Single(mcp.GetProperty("result").GetProperty("files").EnumerateArray()).GetString());
        Assert.Contains("only after they agree", mcp.GetProperty("nextStep").GetString());
        Assert.Contains("a.txt", shown);
        Assert.Equal(1, declined);
        Assert.Equal(head, await G("rev-parse", "HEAD"));

        Assert.Equal(0, (await CliAsync(repo.Path, Prompt, "s")).Code);
        Assert.Equal("a.txt", (await G("diff", "--name-only", "HEAD^", "HEAD")).Trim());
        Assert.Equal("?? b.txt", (await G("status", "--porcelain")).Trim());
    }

    [Fact]
    public async Task Every_client_refuses_a_mixed_request_and_no_job_is_created()
    {
        using var repo = await TempGitRepo.CreateAsync();
        const string Prompt = "faz o commit e corrige o bug";
        using var http = _factory.CreateClient();

        var api = await (await http.PostAsJsonAsync("/local-git", new LocalGitRequest(repo.Path, Prompt))).Content
            .ReadFromJsonAsync<LocalGitResult>(CapatazJson.Options);
        var job = await http.PostAsJsonAsync("/jobs", new { repoPath = repo.Path, prompt = Prompt });
        var task = await http.PostAsJsonAsync("/tasks", new { repoPath = repo.Path, prompt = Prompt, worker = "fake-a", testCommand = "true" });
        var mcp = await McpAsync(repo.Path, Prompt);
        var (code, _, error) = await CliAsync(repo.Path, Prompt, "s");

        Assert.Equal(LocalGitBlocks.Mixed, api!.Blocked?.Code);
        Assert.Equal(HttpStatusCode.BadRequest, job.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, task.StatusCode);
        Assert.Equal(LocalGitBlocks.Mixed, mcp.GetProperty("result").GetProperty("blocked").GetProperty("code").GetString());
        Assert.Equal(1, code);
        Assert.Contains(Texts.T("cli-run.localGit.blocked.mixed"), error);
        Assert.Equal("[]", await http.GetStringAsync("/jobs"));
    }

    private async Task<(int Code, string Out, string Error)> CliAsync(string repo, string prompt, string answer)
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var runner = new CliRunner(stdout, stderr, _factory.Server.CreateHandler()) { WorkingDirectory = repo, Input = new StringReader(answer) };
        var code = await runner.RunAsync(["run", prompt], CancellationToken.None);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private async Task<JsonElement> McpAsync(string repo, string prompt)
    {
        var server = new McpServer(
            new CapatazClient(new Uri("http://localhost:5317/"), _factory.Server.CreateHandler()), new StringReader(""), new StringWriter());
        var line = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name = "capataz_local_git", arguments = new { repoPath = repo, prompt } },
        });
        using var answer = JsonDocument.Parse((await server.HandleLineAsync(line, CancellationToken.None))!);
        var text = answer.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        return JsonDocument.Parse(text).RootElement.Clone();
    }
}
