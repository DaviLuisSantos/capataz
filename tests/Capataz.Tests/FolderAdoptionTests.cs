using Capataz.Core;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

[Trait("Category", "Slow")]
public sealed class FolderAdoptionTests : IDisposable
{
    private readonly TempDir _folder = new("capataz-folder");
    private readonly TempDir _data = new("capataz-data");
    private readonly GitClient _git = new();

    public void Dispose()
    {
        _folder.Dispose();
        _data.Dispose();
    }

    private FolderAdoption Adoption(PlainFolderOptions? folders = null) => new(
        _git, new WorktreeManager(_git, Build.Reaper()), new DataPaths(_data.Path),
        Options.Create(new CapatazOptions { PlainFolders = folders ?? new PlainFolderOptions() }));

    private void Write(string name, string content = "x\n")
    {
        var path = Path.Combine(_folder.Path, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private async Task<string[]> TrackedAsync() =>
        (await _git.RunCheckedAsync(_folder.Path, ["ls-files"])).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [Fact]
    public async Task A_plain_folder_gets_a_git_file_and_the_history_lives_in_the_data_directory()
    {
        Write("notes.txt");
        Assert.False(FolderAdoption.IsAdopted(_folder.Path));

        var adopted = await Adoption().AdoptAsync(_folder.Path, [], CancellationToken.None);

        Assert.True(adopted.Initialized);
        Assert.True(File.Exists(Path.Combine(_folder.Path, ".git")));
        Assert.StartsWith(new DataPaths(_data.Path).FoldersDirectory, adopted.GitDir);
        Assert.True(FolderAdoption.IsAdopted(_folder.Path));
        Assert.Equal(["notes.txt"], await TrackedAsync());
        Assert.Equal(adopted.Commit, (await _git.RunCheckedAsync(_folder.Path, ["rev-parse", "HEAD"])).Trim());
        Assert.Empty((await _git.RunCheckedAsync(_folder.Path, ["remote"])).Trim());
    }

    [Fact]
    public async Task Files_over_the_size_limit_and_declared_outputs_are_not_committed()
    {
        Write("small.txt");
        Write("media/raw footage.mov", new string('a', 1_100_000));
        Write("final.mp4");
        Write("out/video.mp4");
        Write("node_modules/pkg/index.js");

        var adopted = await Adoption(new PlainFolderOptions { MaxTrackedFileMb = 1 })
            .AdoptAsync(_folder.Path, ["*.mp4"], CancellationToken.None);

        Assert.Equal(1, adopted.LargeFiles);
        Assert.Equal(["media/raw footage.mov"], FolderAdoption.LargeFiles(_folder.Path));
        Assert.Equal(["small.txt"], await TrackedAsync());
    }

    [Fact]
    public void The_user_profile_and_a_drive_root_are_refused()
    {
        var options = new PlainFolderOptions();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.NotNull(FolderAdoption.Refusal(profile, options));
        Assert.NotNull(FolderAdoption.Refusal(Path.GetPathRoot(_folder.Path)!, options));
        Assert.Null(FolderAdoption.Refusal(_folder.Path, options));
    }

    [Fact]
    public void A_folder_with_too_many_files_is_refused_before_anything_is_added()
    {
        var options = new PlainFolderOptions { MaxFiles = 2 };
        Write("a.txt");
        Write("b.txt");
        Write("node_modules/pkg/index.js");
        Assert.Null(FolderAdoption.Refusal(_folder.Path, options));

        Write("sub/c.txt");

        Assert.Contains("2 files", FolderAdoption.Refusal(_folder.Path, options));
        Assert.False(File.Exists(Path.Combine(_folder.Path, ".git")));
    }

    [Fact]
    public async Task A_second_snapshot_commits_what_changed_in_the_folder()
    {
        var adoption = Adoption();
        var first = await adoption.AdoptAsync(_folder.Path, [], CancellationToken.None);
        Write("new.txt");

        var second = await adoption.SnapshotAsync(_folder.Path, CancellationToken.None);

        Assert.NotEqual(first.Commit, second);
        Assert.Equal(["new.txt"], await TrackedAsync());
        Assert.Equal(second, await adoption.SnapshotAsync(_folder.Path, CancellationToken.None));
    }

    [Fact]
    public async Task A_stage_of_an_adopted_folder_finds_the_large_file_that_is_not_in_the_commit()
    {
        Write("media/raw footage.mov", new string('a', 1_100_000));
        var adopted = await Adoption(new PlainFolderOptions { MaxTrackedFileMb = 1 })
            .AdoptAsync(_folder.Path, [], CancellationToken.None);
        var worktrees = new WorktreeManager(_git, Build.Reaper());
        var runner = new VerifierStageRunner(new Verifier(worktrees), worktrees, new DataPaths(_data.Path));
        var found = false;

        await runner.RunAsync(_folder.Path, adopted.Commit, new CheckStage("render", "echo ok", "integration", "exit"),
            TimeSpan.FromSeconds(60),
            (path, _) =>
            {
                found = File.Exists(Path.Combine(path, "media", "raw footage.mov"));
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.True(found);
        Assert.True(File.Exists(Path.Combine(_folder.Path, "media", "raw footage.mov")));
    }
}
