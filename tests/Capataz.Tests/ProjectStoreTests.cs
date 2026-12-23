using Capataz.Core;
using Capataz.Core.Git;
using Capataz.Core.Projects;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class ProjectStoreTests
{
    private static ProjectStore NewStore(TempDir data) => new(new DataPaths(data.Path), new WorktreeManager(new GitClient(), Build.Reaper()));

    [Fact]
    public async Task ProjectStore_remembers_last_and_recent_folders_most_recent_first_without_duplicates()
    {
        using var data = new TempDir("capataz-ui");
        var store = NewStore(data);

        Assert.Null((await store.GetFoldersAsync()).Last);
        Assert.Empty((await store.GetFoldersAsync()).Recent);

        await store.RememberFolderAsync(@"C:\work\a");
        await store.RememberFolderAsync(@"C:\work\b");
        await store.RememberFolderAsync(@"c:\WORK\A");

        var folders = await store.GetFoldersAsync();
        Assert.Equal(@"c:\WORK\A", folders.Last);
        Assert.Equal([@"c:\WORK\A", @"C:\work\b"], folders.Recent);
    }

    [Fact]
    public async Task ProjectStore_keeps_at_most_ten_recent_folders_and_persists_them()
    {
        using var data = new TempDir("capataz-ui");
        var store = NewStore(data);
        for (var i = 1; i <= 12; i++)
            await store.RememberFolderAsync($"/work/p{i}");

        var folders = await NewStore(data).GetFoldersAsync();
        Assert.Equal(10, folders.Recent.Count);
        Assert.Equal("/work/p12", folders.Last);
        Assert.Equal("/work/p3", folders.Recent[^1]);
    }

    [Fact]
    public async Task ProjectStore_persists_groups_keeping_each_project_in_one_group()
    {
        using var data = new TempDir("capataz-ui");
        var store = NewStore(data);
        Assert.Empty(await store.GetGroupsAsync());

        await store.SaveGroupsAsync(
        [
            new ProjectGroup(" Trabalho ", ["/work/a", " ", "/work/b"]),
            new ProjectGroup("Pessoal", ["/work/a/", "/work/c"]),
            new ProjectGroup("trabalho", ["/work/d"]),
            new ProjectGroup("  ", ["/work/e"]),
            new ProjectGroup("Vazio", null!),
            null,
        ]);
        // Saving something else must not drop the groups.
        await store.RememberFolderAsync("/work/a");

        var groups = await NewStore(data).GetGroupsAsync();
        Assert.Equal(["Trabalho", "Pessoal", "Vazio"], groups.Select(g => g.Name));
        Assert.Equal(["/work/a", "/work/b", "/work/d"], groups[0].Projects);
        Assert.Equal(["/work/c"], groups[1].Projects);
        Assert.Empty(groups[2].Projects);
    }

    [Fact]
    public async Task ProjectStore_tolerates_a_corrupted_state_file()
    {
        using var data = new TempDir("capataz-ui");
        var store = NewStore(data);
        await File.WriteAllTextAsync(Path.Combine(new DataPaths(data.Path).Root, "ui-state.json"), "{ not json ]");

        Assert.Null((await store.GetFoldersAsync()).Last);

        await store.RememberFolderAsync("/work/ok");
        Assert.Equal("/work/ok", (await store.GetFoldersAsync()).Last);
    }

    [Fact]
    public async Task ProjectStore_reads_commands_from_capataz_json_before_saved_ones()
    {
        using var data = new TempDir("capataz-ui");
        using var repo = await TempGitRepo.CreateAsync();
        var store = NewStore(data);
        await File.WriteAllTextAsync(Path.Combine(repo.Path, ".capataz.json"), """{ "testCommand": "repo test", "buildCommand": "repo build", "kind": "general" }""");

        var root = (await store.GetProjectAsync(repo.Path, default)).Path;
        await store.SaveCommandsAsync(root, "saved test", "saved build");

        var info = await store.GetProjectAsync(repo.Path, default);
        Assert.True(info.IsRepo);
        Assert.True(info.Configured);
        Assert.Equal("repo test", info.TestCommand);
        Assert.Equal("repo build", info.BuildCommand);
        Assert.Equal("general", info.Kind);
    }

    [Fact]
    public async Task ProjectStore_remembers_saved_commands_per_project_without_touching_the_repository()
    {
        using var data = new TempDir("capataz-ui");
        using var repo = await TempGitRepo.CreateAsync();
        var store = NewStore(data);

        var before = await store.GetProjectAsync(repo.Path, default);
        Assert.True(before.IsRepo);
        Assert.False(before.Configured);
        Assert.Null(before.TestCommand);
        Assert.Equal(Path.GetFileName(repo.Path), before.Name);

        await store.SaveCommandsAsync(before.Path, "dotnet test", "dotnet build");

        var after = await NewStore(data).GetProjectAsync(repo.Path, default);
        Assert.True(after.Configured);
        Assert.Equal("dotnet test", after.TestCommand);
        Assert.Equal("dotnet build", after.BuildCommand);
        Assert.Equal(before.Path, after.Path);
        Assert.False(File.Exists(Path.Combine(repo.Path, ".capataz.json")));
    }

    [Fact]
    public async Task ProjectStore_resolves_a_subfolder_to_the_repository_root()
    {
        using var data = new TempDir("capataz-ui");
        using var repo = await TempGitRepo.CreateAsync();
        var sub = Path.Combine(repo.Path, "src", "app");
        Directory.CreateDirectory(sub);
        var store = NewStore(data);

        var root = await store.GetProjectAsync(repo.Path, default);
        var info = await store.GetProjectAsync(sub, default);

        Assert.True(info.IsRepo);
        Assert.Equal(root.Path, info.Path);
    }

    [Fact]
    public async Task ProjectStore_reports_a_folder_that_is_not_a_repository()
    {
        using var data = new TempDir("capataz-ui");
        using var plain = new TempDir("capataz-plain");
        var store = NewStore(data);

        var info = await store.GetProjectAsync(plain.Path, default);

        Assert.False(info.IsRepo);
        Assert.False(info.Configured);
        Assert.Equal(plain.Path, info.Path);
        Assert.Equal(Path.GetFileName(plain.Path), info.Name);
    }

    [Fact]
    public async Task ProjectStore_UnsupportedFolderPicker_returns_unsupported_with_a_message()
    {
        var result = await new UnsupportedFolderPicker().PickAsync(null, default);

        Assert.Equal(FolderPickStatus.Unsupported, result.Status);
        Assert.Null(result.Path);
        Assert.Equal("Este servidor não tem janela para escolher pasta. Digite o caminho.", result.Message);
    }

    [Fact]
    public void ProjectStore_FolderPickers_picks_by_operating_system()
    {
        var picker = FolderPickers.Create();

        if (OperatingSystem.IsWindows())
            Assert.IsType<WindowsFolderPicker>(picker);
        else
            Assert.IsType<UnsupportedFolderPicker>(picker);
    }
}
