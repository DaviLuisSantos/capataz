using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Verification;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for binary attachments in WorkspaceFileStore and WorkspaceContextBuilder.</summary>
public class WorkspaceBinaryFilesTests
{
    private static readonly byte[] PngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    private static (WorkspaceFileStore store, string tempRoot) CreateStore()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var paths = new DataPaths(tempRoot);
        var options = Options.Create(new CapatazOptions
        {
            Workspaces = new WorkspaceOptions
            {
                MaxUploadedBinaryBytes = 524288,
                MaxWorkspaceBinaryBytes = 5242880
            }
        });
        var store = new WorkspaceFileStore(paths, options);
        return (store, tempRoot);
    }

    [Fact]
    public async Task A_png_is_stored_and_its_path_is_returned()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";
            var storedName = await store.SaveFileAsync(workspaceId, "photo.png", new MemoryStream(PngBytes));

            Assert.EndsWith("_photo.png", storedName);
            Assert.True(WorkspaceFileStore.IsBinaryName(storedName));

            var path = store.BinaryPath(workspaceId, storedName);
            Assert.NotNull(path);
            Assert.True(File.Exists(path));
            Assert.Equal(PngBytes, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task A_file_whose_bytes_do_not_match_its_extension_is_refused_and_leaves_nothing()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";

            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.SaveFileAsync(workspaceId, "fake.png", new MemoryStream(Encoding.UTF8.GetBytes("not a png"))));

            // ISO base media box claiming the QuickTime brand, uploaded as an .mp4.
            var quickTime = new byte[]
            {
                0x00, 0x00, 0x00, 0x14,
                (byte)'f', (byte)'t', (byte)'y', (byte)'p',
                (byte)'q', (byte)'t', (byte)' ', (byte)' ',
                0x00, 0x00, 0x00, 0x00
            };
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.SaveFileAsync(workspaceId, "movie.mp4", new MemoryStream(quickTime)));

            var workspaceDir = Path.Combine(tempRoot, "workspace-files", workspaceId);
            if (Directory.Exists(workspaceDir))
                Assert.Empty(Directory.EnumerateFileSystemEntries(workspaceDir));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task A_binary_file_never_enters_the_text_context()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var workspaceId = "test-ws";
            var marker = Encoding.UTF8.GetBytes("SECRET_BINARY_MARKER");
            var bytes = PngBytes.Concat(marker).ToArray();
            var storedName = await store.SaveFileAsync(workspaceId, "photo.png", new MemoryStream(bytes));

            var detail = new WorkspaceDetail(
                new Workspace(
                    workspaceId, "Test Project", null, null, null, null, null,
                    "", "inherit", null, null, null, null, null, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                    "manual", null, null, null, null, null, 0),
                new[]
                {
                    new WorkspaceContextItem(
                        "item-1", workspaceId, WorkspaceContextKinds.File,
                        "Photo", storedName, false, 0, DateTimeOffset.UtcNow)
                });

            var filesRoot = Path.Combine(tempRoot, "workspace-files", workspaceId);
            var context = await WorkspaceContextBuilder.BuildAsync(detail, repoRoot: null, filesRoot: filesRoot);

            Assert.NotNull(context);
            Assert.Contains("anexo: Photo, image/png, 1 kB", context);
            Assert.DoesNotContain("SECRET_BINARY_MARKER", context);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task Files_of_the_same_name_sent_at_once_are_all_kept_under_the_visible_name()
    {
        var (store, tempRoot) = CreateStore();
        try
        {
            var texts = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => store.SaveTextFileAsync("ws", "my_notes.md", $"{i}")));
            var images = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => store.SaveFileAsync("ws", "logo.png", new MemoryStream(PngBytes))));

            Assert.Equal(40, texts.Concat(images).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            // What comes after the first '_' is the name shown to the user and to the workers.
            Assert.All(texts, name => Assert.Equal("my_notes.md", name[(name.IndexOf('_') + 1)..]));
            Assert.All(images, name => Assert.Equal("logo.png", name[(name.IndexOf('_') + 1)..]));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task Attachments_are_copied_into_the_worktree_and_stay_out_of_the_commit()
    {
        await using var harness = await CoreHarness.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();
        var files = new WorkspaceFileStore(harness.Paths, Options.Create(new CapatazOptions()));
        var workspaces = Build.SqliteWorkspaceStore(harness.Db, TimeProvider.System);
        var workspace = (await workspaces.CreateAsync(new WorkspaceUpsert("Projeto"))).Workspace.Id;
        var stored = await files.SaveFileAsync(workspace, "logo.png", new MemoryStream(PngBytes));
        // The same name sent again, at another time.
        File.Copy(files.BinaryPath(workspace, stored)!, Path.Combine(WorkspaceAttachments.FilesRoot(harness.Paths, workspace), "2_logo.png"));
        foreach (var value in new[] { stored, "2_logo.png" })
            await workspaces.AddContextItemAsync(workspace, new WorkspaceContextItemCreate(WorkspaceContextKinds.File, "Logo", value, false));

        var attachments = await WorkspaceAttachments.ListAsync(workspaces, harness.Paths, workspace, default);
        WorkspaceAttachments.CopyInto(repo.Path, attachments);
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "novo.txt"), "x");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, WorkspaceAttachments.Folder, WorkspaceAttachments.CopyList),
            "logo.png -> assets/logo.png\nlogo.png -> ../fora.png\nlogo.png -> .git/hooks/x\n../../novo.txt -> b.txt\nnada.png -> c.png\n");
        WorkspaceAttachments.CopyRequested(repo.Path);
        var commit = await harness.Worktrees.CommitAllAsync(repo.Path, "mudança");

        Assert.Equal(["logo.png", "logo-2.png"], attachments.Select(a => a.Name));
        Assert.All(attachments, a => Assert.True(File.Exists(Path.Combine(repo.Path, WorkspaceAttachments.Folder, a.Name))));
        Assert.Contains(".capataz/anexos/logo-2.png", WorkspaceAttachments.WorktreeNote(attachments));
        Assert.Contains("write .capataz/anexos/copiar.txt with", WorkspaceAttachments.WorktreeNote(attachments));
        Assert.Equal(["assets/logo.png", "novo.txt"], commit!.Files.Order());
        Assert.Equal(PngBytes, await File.ReadAllBytesAsync(Path.Combine(repo.Path, "assets", "logo.png")));
        Assert.False(File.Exists(Path.Combine(repo.Path, "..", "fora.png")));
        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "hooks", "x")));
    }

    [Fact]
    public async Task Text_attachments_reach_the_worktree_of_every_kind_but_code()
    {
        await using var harness = await CoreHarness.CreateAsync();
        using var worktree = new TempDir();
        var files = new WorkspaceFileStore(harness.Paths, Options.Create(new CapatazOptions()));
        var workspaces = Build.SqliteWorkspaceStore(harness.Db, TimeProvider.System);
        var workspace = (await workspaces.CreateAsync(new WorkspaceUpsert("Projeto"))).Workspace.Id;
        var table = "nome;preço\n" + new string('x', 500);
        async Task AddAsync(string name, string stored) =>
            await workspaces.AddContextItemAsync(workspace, new WorkspaceContextItemCreate(WorkspaceContextKinds.File, name, stored, false));
        await AddAsync("logo", await files.SaveFileAsync(workspace, "logo.png", new MemoryStream(PngBytes)));
        await AddAsync("Vendas", await files.SaveTextFileAsync(workspace, "vendas.csv", table));
        await AddAsync("Curto", await files.SaveTextFileAsync(workspace, "copiar.txt", "vendas.csv -> fora.csv"));
        await AddAsync("Código", await files.SaveTextFileAsync(workspace, "a.py", "print(1)"));
        Task<IReadOnlyList<WorkspaceAttachment>> ListAsync(string? kind) =>
            WorkspaceAttachments.ListAsync(workspaces, harness.Paths, workspace, default, kind);

        foreach (var kind in new[] { null, "code" })
            Assert.Equal(["logo.png"], (await ListAsync(kind)).Select(a => a.Name));
        foreach (var kind in new[] { "motion", "document", "general" })
            Assert.Equal(["copiar-2.txt", "logo.png", "vendas.csv"], (await ListAsync(kind)).Select(a => a.Name).Order());

        var attachments = await ListAsync("general");
        WorkspaceAttachments.CopyInto(worktree.Path, attachments);
        WorkspaceAttachments.CopyRequested(worktree.Path);
        Assert.Equal(table, await File.ReadAllTextAsync(Path.Combine(worktree.Path, WorkspaceAttachments.Folder, "vendas.csv")));
        Assert.False(File.Exists(Path.Combine(worktree.Path, "fora.csv")));

        // The note of the other files stays word for word the one a job of code gets.
        var note = WorkspaceAttachments.WorktreeNote(attachments)!;
        Assert.StartsWith(WorkspaceAttachments.WorktreeNote(await ListAsync("code")) + "\n\nTexts the user attached, to be read", note);

        // Each content is given once: whole when it is short, else only as a file.
        var detail = (await workspaces.GetAsync(workspace))!;
        async Task<string> ContextAsync(IReadOnlyList<WorkspaceAttachment> given) => (await WorkspaceContextBuilder.BuildWithReportAsync(
            detail, null, maxFileChars: 100, filesRoot: WorkspaceAttachments.FilesRoot(harness.Paths, workspace),
            inWorktree: WorkspaceAttachments.TextPaths(given))).Text!;
        var context = await ContextAsync(attachments);
        Assert.Contains("vendas.csv -> fora.csv", context);
        Assert.Contains("read the whole file in .capataz/anexos/vendas.csv", context);
        Assert.DoesNotContain("preço", context);
        Assert.Contains("preço", await ContextAsync(await ListAsync("code")));
    }

    /// <summary>A repository that tracks <paramref name="tracked"/>, and a general job on it whose project has vendas.csv.</summary>
    private static async Task<(string JobId, JobCreated Job, IWorkspaceStore Workspaces, string Stored)> GeneralJobAsync(
        CoreHarness harness, TempGitRepo repo, string tracked)
    {
        var file = Path.Combine(repo.Path, tracked);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "do projeto");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A", "-f"]);
        await repo.Git.RunCheckedAsync(repo.Path, ["commit", "-qm", "base"]);
        var head = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        var workspaces = Build.SqliteWorkspaceStore(harness.Db, TimeProvider.System);
        var workspace = (await workspaces.CreateAsync(new WorkspaceUpsert("Projeto"))).Workspace.Id;
        var stored = await new WorkspaceFileStore(harness.Paths, Options.Create(new CapatazOptions()))
            .SaveTextFileAsync(workspace, "vendas.csv", "a;b");
        await workspaces.AddContextItemAsync(workspace, new WorkspaceContextItemCreate(WorkspaceContextKinds.File, "Vendas", stored, false));
        var (id, job) = await harness.CreateJobAsync(repo, configure: j => j with
        {
            BaseCommit = head, Kind = "general", WorkspaceId = workspace, PlanOnly = true,
        });
        return (id, job, workspaces, Path.Combine(WorkspaceAttachments.FilesRoot(harness.Paths, workspace), stored));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task An_attachment_never_replaces_a_file_the_project_tracks_in_the_same_folder()
    {
        await using var harness = await CoreHarness.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();
        var (_, job, workspaces, _) = await GeneralJobAsync(harness, repo, ".capataz/anexos/vendas.csv");

        var attachments = await WorkspaceAttachments.ListAsync(
            workspaces, harness.Paths, job.WorkspaceId, default, job.Kind, job.RepoPath, job.BaseCommit);
        WorkspaceAttachments.CopyInto(repo.Path, attachments);

        Assert.Equal("vendas-2.csv", Assert.Single(attachments).Name);
        Assert.Equal("do projeto", await File.ReadAllTextAsync(Path.Combine(repo.Path, WorkspaceAttachments.Folder, "vendas.csv")));
        Assert.Null(await harness.Worktrees.CommitAllAsync(repo.Path, "nada"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_base_that_git_cannot_list_is_logged_and_the_attachments_still_come()
    {
        await using var harness = await CoreHarness.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();
        var (_, job, workspaces, _) = await GeneralJobAsync(harness, repo, "notas.txt");
        var logger = new WarningLogger();

        var attachments = await WorkspaceAttachments.ListAsync(
            workspaces, harness.Paths, job.WorkspaceId, default, job.Kind, job.RepoPath, "nothing", logger);

        Assert.Equal("vendas.csv", Assert.Single(attachments).Name);
        Assert.Contains("nothing", Assert.Single(logger.Warnings));
    }

    private sealed class WarningLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task An_attached_text_that_cannot_be_read_costs_the_reuse_of_the_plan_and_not_the_job()
    {
        await using var harness = await CoreHarness.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();
        var (id, job, workspaces, stored) = await GeneralJobAsync(harness, repo, "notas.txt");
        var options = Options.Create(harness.Options);
        var lead = new FakeLead();
        lead.Enqueue(new Plan([new Subtask("a", "Resumo", "Escreva o resumo", ["out/a.md"], [], "existe", job.AllowedWorkers[0])]));
        var runner = Build.JobRunner(lead, harness.Scheduler, harness.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(harness.Worktrees, harness.Paths, harness.Store),
            new JobVerifier(new Verifier(harness.Worktrees), harness.Worktrees, harness.Store, options, harness.Paths),
            harness.Repair, harness.Worktrees, harness.Paths, harness.Guard, policy: harness.Policy, workspaces: workspaces);

        using (new FileStream(stored, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await runner.RunAsync(id, job, default, default).WaitAsync(TestTimeouts.Flow);

        var created = Assert.Single(await harness.Store.ReadJobAsync(id), e => e.Type == JobEventTypes.PlanCreated);
        Assert.Null(created.GetPayload<PlanCreated>().CacheKey);
    }

    /// <summary>Answers no plan, and keeps what it was given and what it could read.</summary>
    private sealed class ReadingLead : ILead
    {
        public List<(string Directory, string? Note, string? Text)> Seen { get; } = [];

        public string Name => "claude";

        public Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
        {
            var file = Path.Combine(request.RepoPath, WorkspaceAttachments.Folder, "vendas.csv");
            Seen.Add((request.RepoPath, request.ProjectContext, File.Exists(file) ? File.ReadAllText(file) : null));
            return Task.FromResult(new LeadResult(null, "no plan", new LeadUsage(null, null, 0, null, false)));
        }
    }

    [Theory]
    [InlineData("notas.txt", true)]
    // A file where the folder should be: the attachments cannot be copied.
    [InlineData(".capataz/anexos", false)]
    [Trait("Category", "Slow")]
    public async Task The_lead_is_told_it_has_the_texts_only_when_they_are_in_its_checkout(string tracked, bool copied)
    {
        await using var harness = await CoreHarness.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();
        var (id, job, workspaces, _) = await GeneralJobAsync(harness, repo, tracked);
        var options = Options.Create(harness.Options);
        var lead = new ReadingLead();
        var runner = Build.JobRunner(lead, harness.Scheduler, harness.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(harness.Worktrees, harness.Paths, harness.Store),
            new JobVerifier(new Verifier(harness.Worktrees), harness.Worktrees, harness.Store, options, harness.Paths),
            harness.Repair, harness.Worktrees, harness.Paths, harness.Guard, policy: harness.Policy, workspaces: workspaces);

        await runner.RunAsync(id, job, default, default).WaitAsync(TestTimeouts.Flow);

        var (directory, note, text) = lead.Seen[0];
        Assert.NotEqual(repo.Path, directory);
        Assert.Equal(copied ? "a;b" : null, text);
        Assert.Equal(copied, note!.Contains("the folder you work in"));
        Assert.Contains(".capataz/anexos/vendas.csv", note);
        Assert.False(Directory.Exists(directory));
    }
}
