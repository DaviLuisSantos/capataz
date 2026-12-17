using Capataz.Tests.Support;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Capataz.Tests;

/// <summary>Starter prompts of a workspace, always on a throwaway database.</summary>
public sealed class WorkspaceStarterPromptTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}.db");

    private DbContextOptions<CapatazDbContext> Options => new DbContextOptionsBuilder<CapatazDbContext>()
        .UseSqlite($"Data Source={_path}")
        .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
        .Options;

    private async Task<SqliteWorkspaceStore> OpenStoreAsync()
    {
        await using var db = new CapatazDbContext(Options);
        await db.Database.MigrateAsync();
        return Build.SqliteWorkspaceStore(new InMemoryDbContextFactory(Options));
    }

    [Fact]
    public async Task Old_database_opens_and_accepts_starter_prompts()
    {
        await using (var db = new CapatazDbContext(Options))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261214224318_AddWorkspaceMcpFields");
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO workspaces (Id, Name, MemoryMode, CreatedAt, UpdatedAt) "
                + "VALUES ('old', 'Antigo', 'inherit', '2026-12-01 00:00:00+00:00', '2026-12-01 00:00:00+00:00')");
        }

        await using var store = await OpenStoreAsync();

        var old = await store.GetAsync("old");
        Assert.Equal("Antigo", old!.Workspace.Name);
        Assert.Null(old.Workspace.StarterPrompts);

        var updated = await store.UpdateAsync("old", new WorkspaceUpsert("Antigo", StarterPrompts: [new("T", "P")]));
        Assert.Single(updated!.Workspace.StarterPrompts!);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Absent_field_keeps_prompts_and_empty_list_clears_them()
    {
        await using var store = await OpenStoreAsync();
        var created = await store.CreateAsync(new WorkspaceUpsert("P", StarterPrompts: [new(" Revisar ", " Revise o diff ")]));
        var id = created.Workspace.Id;
        var expected = new WorkspaceStarterPrompt("Revisar", "Revise o diff");

        var renamed = await store.UpdateAsync(id, new WorkspaceUpsert("Outro nome"));
        Assert.Equal(expected, Assert.Single(renamed!.Workspace.StarterPrompts!));

        var listed = Assert.Single(await store.ListAsync());
        Assert.Equal(expected, Assert.Single(listed.Workspace.StarterPrompts!));

        var cleared = await store.UpdateAsync(id, new WorkspaceUpsert("Outro nome", StarterPrompts: []));
        Assert.Null(cleared!.Workspace.StarterPrompts);
    }

    [Fact]
    public async Task Limits_are_enforced_and_nothing_is_saved()
    {
        await using var store = await OpenStoreAsync();
        var id = (await store.CreateAsync(new WorkspaceUpsert("P", StarterPrompts: [new("T", "P")]))).Workspace.Id;

        IReadOnlyList<WorkspaceStarterPrompt>[] invalid =
        [
            Enumerable.Repeat(new WorkspaceStarterPrompt("T", "P"), 13).ToList(),
            [new(new string('t', 61), "P")],
            [new("T", new string('p', 4001))],
            [new(" ", "P")],
            [new("T", null!)],
        ];
        foreach (var list in invalid)
            await Assert.ThrowsAsync<ArgumentException>(() => store.UpdateAsync(id, new WorkspaceUpsert("Mudou", StarterPrompts: list)));

        var current = (await store.GetAsync(id))!.Workspace;
        Assert.Equal("P", current.Name);
        Assert.Single(current.StarterPrompts!);

        var limit = Enumerable.Repeat(new WorkspaceStarterPrompt(new string('t', 60), new string('p', 4000)), 12).ToList();
        var saved = await store.UpdateAsync(id, new WorkspaceUpsert("P", StarterPrompts: limit));
        Assert.Equal(12, saved!.Workspace.StarterPrompts!.Count);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_path))
            File.Delete(_path);
    }
}
