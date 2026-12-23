using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>The way of what a worker writes in an ignored <c>out/</c>: commit, checks, artifacts, merge and the next job.</summary>
[Trait("Category", "Slow")]
public sealed class GeneralDeliveryTests : IDisposable
{
    private readonly CapatazFactory _factory = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly Writer _writer = new();
    private readonly GitClient _git = new();

    public GeneralDeliveryTests()
    {
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Configure<CapatazOptions>(o =>
            {
                o.Router.Enabled = false;
                o.PlainFolders.Enabled = true;
            });
            services.AddSingleton<IWorker>(_writer);
        }));
        _host.CreateClient();
    }

    public void Dispose()
    {
        _host.Dispose();
        _factory.Dispose();
    }

    /// <summary>Each run takes the next step.</summary>
    private sealed class Writer : IWorker
    {
        public Queue<Action<string>> Steps { get; } = new();

        public string Name => "dsh";

        public Task<WorkerResult> RunAsync(string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Steps.Dequeue()(workingDirectory);
            return Task.FromResult(new WorkerResult(0, null, "Done.", false, false, TimeSpan.Zero));
        }
    }

    private static Action<string> Write(string name, string content) => root =>
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    };

    private async Task<JobState> RunAsync(string repo, string? testCommand = null, CallerPlanRequest? plan = null)
    {
        var service = _host.Services.GetRequiredService<JobService>();
        var id = (await service.AcceptAsync(new CreateJobRequest(repo, "Resuma as notas", testCommand, null, ["dsh"], null, null,
            SkipPlan: plan is null ? true : null, AdoptFolder: true, Kind: "general", Plan: plan))).Id;
        var deadline = DateTime.UtcNow + TestTimeouts.Flow;
        JobState job;
        while (!(job = (await service.GetAsync(id))!).IsTerminal)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Job {id} did not finish.");
            await Task.Delay(20);
        }
        return job;
    }

    private Task<MergeResponse> MergeAsync(JobState job) =>
        _host.Services.GetRequiredService<JobMerger>().MergeAsync(job.Id, CancellationToken.None);

    [Theory]
    [InlineData(null, null)]
    [InlineData("\uFEFFpublico: diretoria\r\nsem jargao", ".*\n")]
    public async Task The_contract_and_the_parts_of_a_long_text_stay_out_of_the_root(string? brief, string? ignored)
    {
        using var folder = new TempDir("capataz-general");
        Write("notas.txt", "Tudo certo.\n")(folder.Path);
        // The parts reach the next worker by the commit, whatever the project ignores.
        if (ignored is not null)
            File.WriteAllText(Path.Combine(folder.Path, ".gitignore"), ignored);
        var own = Path.Combine(folder.Path, "BRIEF.md");
        if (brief is not null)
            File.WriteAllText(own, brief);
        var before = brief is null ? null : File.ReadAllBytes(own);
        string[] files = [".capataz-work/BRIEF.md", ".capataz-work/parts/a.md", ".capataz-work/parts/b.md", "out/resumo.md"];
        foreach (var file in files)
            _writer.Steps.Enqueue(Write(file, "# Resumo\n"));
        CallerSubtaskRequest Subtask(int i, params string[] dependsOn) =>
            new($"s{i}", $"Escrever {files[i]}", $"Escreva {files[i]} a partir de notas.txt.", [files[i]], dependsOn, $"{files[i]} existe.", "dsh");

        // Each one after the other, so each takes its own step.
        var job = await RunAsync(folder.Path, plan: new CallerPlanRequest([Subtask(0), Subtask(1, "s0"), Subtask(2, "s1"), Subtask(3, "s2")]));

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        var merge = await MergeAsync(job);

        Assert.True(merge.Status == MergeStatuses.Merged, merge.Message);
        Assert.Equal("out/resumo.md", Assert.Single(job.Artifacts).Name);
        Assert.StartsWith("# Resumo", File.ReadAllText(Path.Combine(folder.Path, "out", "resumo.md")));
        Assert.False(Directory.Exists(Path.Combine(folder.Path, "parts")));
        Assert.Equal(before, File.Exists(own) ? File.ReadAllBytes(own) : null);
        Assert.Equal(files[..3], (await _git.RunCheckedAsync(folder.Path, ["ls-files", ".capataz-work"])).Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task In_a_folder_without_git_the_text_is_repaired_kept_delivered_and_seen_by_the_next_job()
    {
        using var folder = new TempDir("capataz-general");
        Write("notas.txt", "Tudo certo.\n")(folder.Path);
        Write("out/resumo.md", "do usuario\n")(folder.Path);
        // The first run writes in the wrong place: only the repair creates the file, in a folder git ignores.
        _writer.Steps.Enqueue(Write("resumo.md", "# Resumo\n"));
        _writer.Steps.Enqueue(root =>
        {
            Write("out/resumo.md", "# Resumo\n\nVeja as [notas](../notas.txt).\n")(root);
            Write("resumo.md", "")(root);
        });

        var job = await RunAsync(folder.Path);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.True(job.Unverified);
        Assert.Equal("out/resumo.md", Assert.Single(job.Artifacts).Name);
        var checks = (await _host.Services.GetRequiredService<IEventStore>().ReadJobAsync(job.Id))
            .Where(e => e.Type == JobEventTypes.CheckFinished).Select(e => e.GetPayload<CheckFinished>()).ToList();
        Assert.Equal([("outputs", false), ("outputs", true), ("facts", true)], checks.Select(c => (c.Stage, c.Passed)));

        var merge = await MergeAsync(job);

        Assert.True(merge.Status == MergeStatuses.Merged, merge.Message);
        Assert.Contains("out/resumo.anterior.md", merge.Message);
        Assert.StartsWith("# Resumo", File.ReadAllText(Path.Combine(folder.Path, "out", "resumo.md")));
        Assert.False(File.Exists(Path.Combine(folder.Path, "resumo.md")));
        Assert.Equal("do usuario\n", File.ReadAllText(Path.Combine(folder.Path, "out", "resumo.anterior.md")));

        // What the user changes in it meanwhile is there too.
        File.AppendAllText(Path.Combine(folder.Path, "out", "resumo.md"), "nota do usuario\n");
        var seen = "";
        _writer.Steps.Enqueue(root =>
        {
            seen = File.ReadAllText(Path.Combine(root, "out", "resumo.md"));
            Write("out/resumo.md", "# Curto\n")(root);
        });
        var next = await RunAsync(folder.Path);
        merge = await MergeAsync(next);

        Assert.Contains("nota do usuario", seen);
        Assert.True(merge.Status == MergeStatuses.Merged, merge.Message);
        Assert.Equal("# Curto\n", File.ReadAllText(Path.Combine(folder.Path, "out", "resumo.md")));
    }

    [Fact]
    public async Task In_a_repository_that_ignores_out_the_text_is_committed_and_nothing_else_ignored_is()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Write(".gitignore", "out/\n*.log\n")(repo.Path);
        await _git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await _git.RunCheckedAsync(repo.Path, ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "ignore"]);
        _writer.Steps.Enqueue(root =>
        {
            Write("out/dados.csv", "nome,valor\nAna,1\n")(root);
            Write("out/nota.log", "x")(root);
            Write("out/.oculto/a.md", "x")(root);
        });

        var job = await RunAsync(repo.Path, "git --version");
        var merge = await MergeAsync(job);

        Assert.True(merge.Status == MergeStatuses.Merged, merge.Message);
        // The test command says nothing of the text.
        Assert.True(job.Unverified);
        Assert.Equal("out/dados.csv", Assert.Single(job.Artifacts).Name);
        Assert.Equal("out/dados.csv", (await _git.RunCheckedAsync(repo.Path, ["ls-files", "out"])).Trim());
        Assert.True(File.Exists(Path.Combine(repo.Path, "out", "dados.csv")));
        Assert.DoesNotContain(await _host.Services.GetRequiredService<IEventStore>().ReadJobAsync(job.Id), e => e.Type == JobEventTypes.ArtifactsExported);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_the_setup_generated_is_no_delivery_and_the_case_of_a_name_does_not_matter(bool byFixCommand)
    {
        using var repo = await TempGitRepo.CreateAsync();
        Write(".gitignore", "out/\n")(repo.Path);
        Write(".capataz.json", """{"setupCommand":"mkdir out && echo gerado> out/gerado.md","fixCommand":"echo a,b> out/OUTRO.CSV"}""")(repo.Path);
        await _git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await _git.RunCheckedAsync(repo.Path, ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "setup"]);
        // Nothing in out/ but the file of the setup: the check or the test has to say so, and a repair writes the output.
        _writer.Steps.Enqueue(Write("rascunho.dat", "x"));
        if (!byFixCommand)
            _writer.Steps.Enqueue(Write("out/OUTRO.CSV", "nome,valor\nAna,1\n"));

        var job = await RunAsync(repo.Path, byFixCommand ? "git ls-files --error-unmatch out/OUTRO.CSV" : null);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Empty(_writer.Steps);
        Assert.Equal("out/OUTRO.CSV", (await _git.RunCheckedAsync(repo.Path, ["ls-tree", "-r", "--name-only", job.IntegrationBranch!, "out/"])).Trim());
    }
}
