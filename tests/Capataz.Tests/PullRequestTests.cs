using System.ComponentModel;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

public sealed class PullRequestTests
{
    [Fact]
    public async Task Create_sends_the_body_in_a_file_and_reads_the_number()
    {
        string? body = null;
        var runner = new FakeGh(args =>
        {
            body = File.ReadAllText(args[args.ToList().IndexOf("--body-file") + 1]);
            return Ok("https://github.com/o/r/pull/12\n");
        });

        var created = await new PullRequestClient(runner).CreateAsync(".", "capataz/x", "main", "Title", "Body text", true,
            CancellationToken.None);

        Assert.Null(created.Error);
        Assert.Equal(12, created.Number);
        Assert.Equal("https://github.com/o/r/pull/12", created.Url);
        Assert.Equal("Body text", body);
        var args = Assert.Single(runner.Calls);
        Assert.Equal(["pr", "create", "--head", "capataz/x", "--title", "Title", "--body-file"], args.Take(7));
        Assert.Equal(["--base", "main", "--draft"], args.TakeLast(3));
        Assert.False(File.Exists(args[7]));
    }

    [Fact]
    public async Task Status_reads_failed_and_pending_checks_even_with_exit_code_8()
    {
        var runner = new FakeGh(args => args[1] == "view"
            ? Ok("""{"state":"OPEN","headRefOid":"abc123"}""")
            : new CommandResult(8, false, false, TimeSpan.Zero,
                """[{"name":"build","bucket":"fail","link":"https://github.com/o/r/actions/runs/1/job/2"},{"name":"lint","bucket":"pending","link":""}]""",
                ""));

        var status = await new PullRequestClient(runner).StatusAsync(".", 12, CancellationToken.None);

        Assert.NotNull(status);
        Assert.True(status.IsOpen);
        Assert.Equal("abc123", status.HeadRefOid);
        Assert.Equal(["fail", "pending"], status.Checks.Select(c => c.Bucket));
        Assert.Null(status.Checks[1].Link);
    }

    [Fact]
    public async Task Threads_skip_the_resolved_ones_and_follow_the_pages()
    {
        const string page1 = """
            {"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":true,"endCursor":"C1"},"nodes":[
              {"id":"T1","isResolved":true,"path":"a.cs","line":1,"first":{"nodes":[{"id":"c1","body":"done","authorAssociation":"OWNER","author":{"login":"ana"}}]},"last":{"nodes":[{"id":"c1"}]}},
              {"id":"T2","isResolved":false,"path":"b.cs","line":null,"first":{"nodes":[{"id":"c2","body":"rename it","authorAssociation":"MEMBER","author":{"login":"bia"}}]},"last":{"nodes":[{"id":"c3"}]}}
            ]}}}}}
            """;
        const string page2 = """
            {"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":false,"endCursor":null},"nodes":[]}}}}}
            """;
        var runner = new FakeGh(args => Ok(args.Contains("cursor=C1") ? page2 : page1));

        var threads = await new PullRequestClient(runner).ThreadsAsync(".", 12, CancellationToken.None);

        var thread = Assert.Single(threads!);
        Assert.Equal(new PrThread("T2", "b.cs", null, "bia", "MEMBER", "rename it", "c3"), thread);
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public async Task A_missing_gh_is_a_result_and_not_an_exception()
    {
        var client = new PullRequestClient(new FakeGh(_ => throw new Win32Exception("not found")));

        var created = await client.CreateAsync(".", "b", null, "t", "body", false, CancellationToken.None);

        Assert.Contains("not found", created.Error);
        Assert.Null(await client.StatusAsync(".", 1, CancellationToken.None));
        Assert.Null(await client.ThreadsAsync(".", 1, CancellationToken.None));
        Assert.Null(await client.IssuesAsync(".", "capataz", CancellationToken.None));
    }

    [Fact]
    public void The_text_of_a_pull_request_has_no_local_path()
    {
        var state = new JobState
        {
            Id = "j1",
            Status = JobStatus.Completed,
            RepoPath = @"D:\work\app",
            Prompt = "Fix D:\\work\\app\\src\\a.cs\nSee C:\\Users\\someone\\notes.txt and /home/someone/log.txt",
            TestCommand = "dotnet test",
            AllowedWorkers = [],
            BaseRef = "HEAD",
            BaseCommit = "abc",
            Tokens = new TokenUsage(0, 0, 0, 0, 0),
        };

        var body = PullRequestService.Body(state);

        Assert.Equal(@"Fix .\src\a.cs", PullRequestService.Title(state));
        Assert.DoesNotContain("someone", body);
        Assert.DoesNotContain(@"D:\", body);
        Assert.Contains("Tests passed.", body);
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData("OPEN", "updated", 7, "capataz/first")]
    [InlineData("MERGED", "opened", 8, "capataz/second")]
    public async Task A_later_job_updates_the_pull_request_only_while_it_is_open(string pull, string status, int number, string branch)
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var origin = new TempDir("capataz-origin");
        await repo.Git.RunCheckedAsync(origin.Path, ["init", "-q", "--bare"]);
        await repo.Git.RunCheckedAsync(repo.Path, ["remote", "add", "origin", origin.Path]);
        await repo.Git.RunCheckedAsync(repo.Path, ["branch", "capataz/second"]);
        var gh = new FakeGh(args => args[1] switch
        {
            "view" => Ok($$"""{"state":"{{pull}}","headRefOid":"abc"}"""),
            "checks" => Ok("[]"),
            _ => Ok("https://github.com/o/r/pull/8\n"),
        });
        using var factory = new CapatazFactory();
        using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(new PullRequestClient(gh))));
        var store = host.Services.GetRequiredService<IEventStore>();
        await FinishedAsync("first", null);
        await store.AppendAsync("first", JobEventTypes.JobPullRequest,
            new JobPullRequest(7, "https://github.com/o/r/pull/7", "capataz/first", "c1", "opened", "ui"), new EventScope("first", null));
        await FinishedAsync("second", "first");

        var response = await host.Services.GetRequiredService<PullRequestService>()
            .OpenAsync("second", new CreatePullRequestRequest(), "ui", CancellationToken.None);

        Assert.Equal((status, number, branch), (response.Status, response.Number, response.Branch));
        Assert.Equal(repo.InitialCommit, (await repo.Git.RunCheckedAsync(origin.Path, ["rev-parse", $"refs/heads/{branch}"])).Trim());

        async Task FinishedAsync(string id, string? continues)
        {
            await store.AppendAsync(id, JobEventTypes.JobCreated, new JobCreated(repo.Path, "Fix it", "git --version", null, ["fake"], "HEAD",
                repo.InitialCommit, false, ContinuesFrom: continues), new EventScope(id, null));
            await store.AppendAsync(id, JobEventTypes.JobCompleted, new JobCompleted(false, [], [], $"capataz/{id}", repo.InitialCommit),
                new EventScope(id, null));
        }
    }

    private static CommandResult Ok(string stdout) => new(0, false, false, TimeSpan.Zero, stdout, "");

    private sealed class FakeGh(Func<IReadOnlyList<string>, CommandResult> answer) : ICommandRunner
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout,
            CancellationToken ct)
        {
            Calls.Add(arguments);
            return Task.FromResult(answer(arguments));
        }
    }
}
