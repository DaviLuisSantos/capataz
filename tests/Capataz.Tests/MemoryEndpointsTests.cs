using System.Net;
using Capataz.Cli;
using Capataz.Core.Memory;
using Capataz.Core.Stats;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>The /memory endpoints, through the real HTTP pipeline and the command-line client.</summary>
public class MemoryEndpointsTests
{
    private static readonly DateTimeOffset Created = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Expires = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static CapatazClient Client(CapatazFactory factory) =>
        new(new Uri("http://localhost/"), factory.Server.CreateHandler());

    private static Task SeedAsync(CapatazFactory factory, string repoPath) =>
        factory.Services.GetRequiredService<IRepoMemoryStore>().AddAsync(
            new RepoMemoryItem(
                ArmStatistics.RepoKey(repoPath), "negative", "O compilador falha quando o gerador de catálogos está desligado",
                ["src/Catalog.cs"], "job-1", Created, Expires, Status: MemoryStatuses.Candidate),
            CancellationToken.None);

    [Fact]
    public async Task List_approve_edit_reject_and_delete_a_memory()
    {
        using var factory = new CapatazFactory();
        using var client = Client(factory);
        using var repo = new TempDir("capataz-memory");
        await SeedAsync(factory, repo.Path);
        var ct = CancellationToken.None;

        var item = Assert.Single(await client.ListMemoriesAsync(repo.Path, null, null, null, ct));
        Assert.Equal(MemoryStatuses.Active, (await client.ApproveMemoryAsync(item.Id, ct)).Status);

        var edited = await client.UpdateMemoryAsync(item.Id, "Texto revisado", null, MemoryKinds.Decision, ct);
        Assert.Equal("Texto revisado", edited.Text);
        Assert.Equal(MemoryKinds.Decision, edited.Kind);
        var secret = await Assert.ThrowsAsync<ApiException>(
            () => client.UpdateMemoryAsync(item.Id, "use token=abc123456", null, null, ct));
        Assert.Equal(HttpStatusCode.BadRequest, secret.Status);

        Assert.Equal(MemoryStatuses.Rejected, (await client.RejectMemoryAsync(item.Id, ct)).Status);
        Assert.True(await client.DeleteMemoryAsync(item.Id, ct));
        var gone = await Assert.ThrowsAsync<ApiException>(() => client.ApproveMemoryAsync(item.Id, ct));
        Assert.Equal(HttpStatusCode.NotFound, gone.Status);
    }

    [Fact]
    public async Task Recall_from_a_worktree_finds_the_memory_of_the_main_repository()
    {
        using var factory = new CapatazFactory();
        using var client = Client(factory);
        using var repo = await TempGitRepo.CreateAsync();
        using var dir = new TempDir("capataz-worktree");
        var worktree = Path.Combine(dir.Path, "wt");
        await repo.Git.RunCheckedAsync(repo.Path, ["worktree", "add", "-q", "--detach", worktree]);
        // As git writes it, which is how the worktree points back to the repository.
        var root = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "--show-toplevel"])).Trim();
        await SeedAsync(factory, root);
        var ct = CancellationToken.None;
        var item = Assert.Single(await client.ListMemoriesAsync(worktree, null, null, null, ct));
        await client.ApproveMemoryAsync(item.Id, ct);

        var found = await client.RecallMemoryAsync(worktree, "o compilador e o gerador de catálogos", null, null, 50, ct);

        Assert.Equal($"m{item.Id}", Assert.Single(found).Id);
    }
}
