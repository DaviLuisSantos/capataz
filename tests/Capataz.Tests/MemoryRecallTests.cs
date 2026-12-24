using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Streaming;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Tests for <see cref="MemoryRecall"/>, on the real stores and search.</summary>
public sealed class MemoryRecallTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDir _dir = new();
    private readonly InMemoryDbContextFactory _factory;
    private readonly RepoMemoryOptions _options = new();
    private readonly SqliteRepoMemoryStore _memory;
    private readonly SqliteEpisodeStore _episodes;
    private readonly SqliteEventStore _events;

    public MemoryRecallTests()
    {
        _factory = new InMemoryDbContextFactory(new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_dir.Path, "recall.db")};Pooling=False").Options);
        _memory = new SqliteRepoMemoryStore(_factory);
        _episodes = new SqliteEpisodeStore(_factory);
        _events = new SqliteEventStore(_factory, new TaskEventHub(), TimeProvider.System);
    }

    public void Dispose() => _dir.Dispose();

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private async Task<MemoryRecall> RecallAsync()
    {
        await using var db = _factory.CreateDbContext();
        await TestDb.MigrateAsync(db);
        return new MemoryRecall(_memory, new SqliteMemorySearch(_factory), _episodes,
            new SqliteWorkspaceStore(_factory, TimeProvider.System), _events,
            Options.Create(new CapatazOptions { Memory = _options }), new FixedTime(), NullLogger<MemoryRecall>.Instance);
    }

    private static JobCreated Job(string repo, string prompt, string commit = "HEAD", string? workspaceId = null) =>
        new(repo, prompt, null, null, ["cheap"], "HEAD", commit, false, WorkspaceId: workspaceId);

    private Task AddAsync(
        string repo, string text, string sourceJob, string? workspaceId = null, params MemoryCitation[] citations) =>
        _memory.AddAsync(new RepoMemoryItem(
            ArmStatistics.RepoKey(repo), "negative", text, [.. citations.Select(c => c.Path)], sourceJob,
            Now.AddDays(-2), Now.AddDays(30), workspaceId, Citations: citations), default);

    private async Task<List<MemoryInjected>> InjectedAsync(string jobId) =>
        (await _events.ReadAsync(jobId))
            .Where(e => e.Type == JobEventTypes.MemoryInjected)
            .Select(e => e.GetPayload<MemoryInjected>())
            .ToList();

    [Fact]
    public async Task A_lesson_of_a_project_returns_to_it_and_not_to_another_one()
    {
        var recall = await RecallAsync();
        await AddAsync(_dir.Path, "# Parser\r\nvalidação do retorno falha", "old", "ws-a");
        const string prompt = "corrigir a validacao do retorno";

        var same = await recall.ForJobAsync("job-a", Job(_dir.Path, prompt, workspaceId: "ws-a"), default);
        var other = await recall.ForJobAsync("job-b", Job(_dir.Path, prompt, workspaceId: "ws-b"), default);

        var id = Assert.Single(Assert.Single(await InjectedAsync("job-a")).Items).Id;
        Assert.Equal($"- [{id}] evite: Parser validação do retorno falha (origem: job old)", same);
        Assert.Null(other);
        Assert.Empty(await InjectedAsync("job-b"));

        var paired = Job(_dir.Path, prompt, workspaceId: "ws-a") with { Paired = new("set", "t1", "arm") };
        Assert.Null(await recall.ForJobAsync("job-c", paired, default));
    }

    [Fact]
    public async Task A_missing_citation_drops_the_lesson_and_a_changed_one_is_flagged()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "A.cs"), "class A;\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "B.cs"), "class B;\n");
        var before = await CommitAsync(repo);
        var blobs = await MemoryCitations.BlobsAsync(repo.Git, repo.Path, before, ["A.cs", "B.cs"], default);
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "A.cs"), "class A { }\n");
        File.Delete(Path.Combine(repo.Path, "B.cs"));
        var after = await CommitAsync(repo);
        var recall = await RecallAsync();
        await AddAsync(repo.Path, "o construtor exige registro no container", "one",
            citations: [new MemoryCitation("A.cs", Blob: blobs["A.cs"])]);
        await AddAsync(repo.Path, "datas dos testes usam fuso fixo", "two",
            citations: [new MemoryCitation("B.cs", Blob: blobs["B.cs"])]);

        var text = await recall.ForJobAsync("job", Job(repo.Path, "ajustar A.cs e B.cs", after), default);

        var item = Assert.Single(Assert.Single(await InjectedAsync("job")).Items);
        Assert.Equal("o arquivo mudou desde então, confira", item.Warning);
        Assert.Equal($"- [{item.Id}] evite: o construtor exige registro no container "
            + "(arquivos: A.cs; origem: job one; o arquivo mudou desde então, confira)", text);
    }

    [Fact]
    public async Task A_held_out_job_is_recorded_and_receives_nothing()
    {
        var recall = await RecallAsync();
        await AddAsync(_dir.Path, "validação do retorno falha no parser", "old");
        var job = Job(_dir.Path, "corrigir a validacao do retorno");
        _options.HoldoutPercent = 100;

        var text = await recall.ForJobAsync("job", job, default);

        Assert.Null(text);
        var injected = Assert.Single(await InjectedAsync("job"));
        Assert.True(injected.HeldOut);
        Assert.Single(injected.Items);
    }

    [Fact]
    public async Task A_repair_receives_the_detail_of_another_job()
    {
        var recall = await RecallAsync();
        var repoKey = ArmStatistics.RepoKey(_dir.Path);
        foreach (var (jobId, detail) in new[] { ("job", "o próprio job"), ("old", "Resolveu:\nregistrar no container") })
            await _episodes.UpsertAsync(new JobEpisode(jobId, repoKey, null, "registrar o serviço no container", [],
                "completed", true, [], detail, null, Now.AddDays(-1)), default);
        await _events.AppendAsync("job", JobEventTypes.JobCreated,
            Job(_dir.Path, "registrar o serviço"), new EventScope("job", null));

        var text = await recall.ForRepairAsync("job", _dir.Path, "serviço ausente no container", default);

        Assert.Equal("Resolveu:\nregistrar no container", text);
        var injected = Assert.Single(await InjectedAsync("job"));
        Assert.Equal("repair", injected.Target);
        Assert.Equal("e:old", Assert.Single(injected.Items).Id);
    }

    private static async Task<string> CommitAsync(TempGitRepo repo)
    {
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "files"]);
        return (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
    }
}
