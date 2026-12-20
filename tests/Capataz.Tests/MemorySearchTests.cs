using System.Text.Json;
using Capataz.Core.Contracts;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Tests;

/// <summary>Tests for <see cref="SqliteMemorySearch"/>.</summary>
public sealed class MemorySearchTests : IDisposable
{
    private const string Repo = "d:/projetos/loja";

    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDir _dir = new();
    private readonly InMemoryDbContextFactory _factory;

    public MemorySearchTests() =>
        _factory = new InMemoryDbContextFactory(new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_dir.Path, "search.db")};Pooling=False").Options);

    public void Dispose() => _dir.Dispose();

    private async Task<CapatazDbContext> OpenAsync()
    {
        var db = _factory.CreateDbContext();
        await TestDb.MigrateAsync(db);
        return db;
    }

    private static async Task<string> MemoryAsync(
        CapatazDbContext db, string text, string[]? files = null, string status = MemoryStatuses.Active,
        string? workspaceId = null, string jobId = "job", DateTimeOffset? createdAt = null, DateTimeOffset? expiresAt = null)
    {
        var record = new RepoMemoryRecord
        {
            RepoKey = Repo,
            Polarity = "negative",
            Text = text,
            FilesJson = JsonSerializer.Serialize(files ?? []),
            SourceJobId = jobId,
            CreatedAt = createdAt ?? Now.AddDays(-2),
            ExpiresAt = expiresAt ?? Now.AddDays(30),
            WorkspaceId = workspaceId,
            Status = status,
        };
        db.RepoMemories.Add(record);
        await db.SaveChangesAsync();
        await SearchIndexWriter.ReplaceAsync(db, "memory", $"{record.Id}", SearchText.Expand(text), default);
        return $"m{record.Id}";
    }

    private static async Task EpisodeAsync(CapatazDbContext db, string jobId, string request, string? workspaceId = null)
    {
        db.JobEpisodes.Add(new JobEpisodeRecord
        {
            JobId = jobId,
            RepoKey = Repo,
            WorkspaceId = workspaceId,
            Request = request,
            FilesJson = "[]",
            Outcome = "failed",
            RepairsJson = "[]",
            Commit = "abc123",
            FinishedAt = Now.AddDays(-1),
        });
        await db.SaveChangesAsync();
        await SearchIndexWriter.ReplaceAsync(db, "episode", jobId, SearchText.Expand(request), default);
    }

    private Task<IReadOnlyList<RetrievalResult>> SearchAsync(MemorySearchRequest request) =>
        new SqliteMemorySearch(_factory).SearchAsync(request, default);

    private static MemorySearchRequest Request(string text) => new(Repo, text, Now, Max: 10);

    [Fact]
    public async Task Cited_file_comes_before_a_text_match()
    {
        await using var db = await OpenAsync();
        var byText = await MemoryAsync(db, "validação do retorno falha no parser", ["src/Other.cs"]);
        var byFile = await MemoryAsync(db, "nada em comum", ["src/WorkerStatus.cs"]);

        var results = await SearchAsync(Request("corrigir a validacao do retorno em WorkerStatus.cs"));

        Assert.Equal([byFile, byText], results.Select(r => r.Id));
        Assert.Equal("cited file: src/WorkerStatus.cs", results[0].Why);
        Assert.Equal("terms: validacao, retorno", results[1].Why);
    }

    [Fact]
    public async Task Project_only_does_not_see_other_projects()
    {
        await using var db = await OpenAsync();
        const string text = "o desconto do carrinho arredonda errado";
        var global = await MemoryAsync(db, text);
        var mine = await MemoryAsync(db, text, workspaceId: "a");
        await MemoryAsync(db, text, workspaceId: "b");
        await EpisodeAsync(db, "ep-b", text, workspaceId: "b");
        var request = Request("revisar desconto do carrinho");

        var projectOnly = await SearchAsync(
            request with { WorkspaceId = "a", MemoryMode = WorkspaceMemoryModes.ProjectOnly });
        var inherit = await SearchAsync(request with { WorkspaceId = "a" });
        var none = await SearchAsync(request);

        Assert.Equal([mine], projectOnly.Select(r => r.Id));
        Assert.Equal(new[] { global, mine }.Order(), inherit.Select(r => r.Id).Order());
        Assert.Equal([global], none.Select(r => r.Id));
    }

    [Fact]
    public async Task Only_active_unexpired_earlier_items_of_other_jobs_come_back()
    {
        await using var db = await OpenAsync();
        const string text = "o desconto do carrinho arredonda errado";
        var active = await MemoryAsync(db, text);
        await MemoryAsync(db, text, status: MemoryStatuses.Candidate);
        await MemoryAsync(db, text, status: MemoryStatuses.Rejected);
        await MemoryAsync(db, text, expiresAt: Now.AddMinutes(-1));
        await MemoryAsync(db, text, jobId: "current");
        await MemoryAsync(db, text, createdAt: Now.AddHours(-1));
        await EpisodeAsync(db, "old", text);

        var results = await SearchAsync(
            Request("desconto do carrinho") with { ExcludeJobId = "current", Before = Now.AddHours(-2) });

        Assert.Equal(new[] { "e:old", active }, results.Select(r => r.Id).Order());
        var episode = results.Single(r => r.Source == "episode");
        Assert.Equal(("episode", "failed", "abc123"), (episode.Kind, episode.Status, episode.Commit));
    }

    [Fact]
    public async Task Unrelated_request_returns_nothing_and_an_identifier_alone_is_enough()
    {
        await using var db = await OpenAsync();
        var id = await MemoryAsync(db, "GetUserById ignora o cache da sessão");

        Assert.Empty(await SearchAsync(Request("atualizar a documentação do site")));
        Assert.Empty(await SearchAsync(Request("revisar o cache")));
        // Part of a longer identifier: only the trigram index finds it.
        Assert.Equal([id], (await SearchAsync(Request("onde userById é usado"))).Select(r => r.Id));
    }
}
