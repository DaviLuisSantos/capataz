using System;
using System.IO;
using System.Threading.Tasks;
using Capataz.Core.Workspaces;
using Xunit;

namespace Capataz.Tests;

/// <summary>Tests for WorkspaceContextBuilder.</summary>
public class WorkspaceContextBuilderTests
{
    [Fact]
    public async Task Returns_null_when_no_instructions_and_no_items()
    {
        var detail = new WorkspaceDetail(
            new Workspace(
                Id: Guid.CreateVersion7().ToString("N"),
                Name: "Test",
                Description: null,
                Icon: null,
                Color: null,
                RepoPath: null,
                DefaultBaseRef: null,
                Instructions: null,
                MemoryMode: WorkspaceMemoryModes.Inherit,
                DefaultWorker: null,
                DefaultModel: null,
                TestCommand: null,
                BuildCommand: null,
                AutoMerge: null,
                ArchivedAt: null,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow),
            ContextItems: []);

        var result = await WorkspaceContextBuilder.BuildAsync(detail, repoRoot: null);
        Assert.Null(result);
    }

    [Fact]
    public async Task Includes_instructions_notes_and_repo_files_in_order()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var file1 = Path.Combine(tempDir, "file1.txt");
            var file2 = Path.Combine(tempDir, "file2.txt");
            await File.WriteAllTextAsync(file1, "Content of file 1");
            await File.WriteAllTextAsync(file2, "Content of file 2");

            var detail = new WorkspaceDetail(
                new Workspace(
                    Id: Guid.CreateVersion7().ToString("N"),
                    Name: "Test",
                    Description: null,
                    Icon: null,
                    Color: null,
                    RepoPath: tempDir,
                    DefaultBaseRef: null,
                    Instructions: "Follow these instructions",
                    MemoryMode: WorkspaceMemoryModes.Inherit,
                    DefaultWorker: null,
                    DefaultModel: null,
                    TestCommand: null,
                    BuildCommand: null,
                    AutoMerge: null,
                    ArchivedAt: null,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow),
                ContextItems:
                [
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.Note, "Pinned Note", "This is pinned", Pinned: true, SortOrder: 0, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.Note, "Regular Note", "This is regular", Pinned: false, SortOrder: 1, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "File 1", "file1.txt", Pinned: false, SortOrder: 2, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "File 2", "file2.txt", Pinned: false, SortOrder: 3, DateTimeOffset.UtcNow),
                ]);

            var result = await WorkspaceContextBuilder.BuildAsync(detail, tempDir);
            Assert.NotNull(result);
            Assert.Contains("## Project instructions", result);
            Assert.Contains("Follow these instructions", result);
            Assert.Contains("## Project knowledge", result);
            Assert.Contains("### Pinned Note", result);
            Assert.Contains("This is pinned", result);
            Assert.Contains("### Regular Note", result);
            Assert.Contains("This is regular", result);
            Assert.Contains("### File 1", result);
            Assert.Contains("Content of file 1", result);
            Assert.Contains("### File 2", result);
            Assert.Contains("Content of file 2", result);

            // Verify order: pinned first, then sort order
            var pinnedIdx = result.IndexOf("### Pinned Note", StringComparison.Ordinal);
            var regularIdx = result.IndexOf("### Regular Note", StringComparison.Ordinal);
            var file1Idx = result.IndexOf("### File 1", StringComparison.Ordinal);
            var file2Idx = result.IndexOf("### File 2", StringComparison.Ordinal);
            Assert.True(pinnedIdx < regularIdx);
            Assert.True(regularIdx < file1Idx);
            Assert.True(file1Idx < file2Idx);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Rejects_path_traversal_and_absolute_paths()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var secretFile = Path.Combine(tempDir, "secret.txt");
            await File.WriteAllTextAsync(secretFile, "SECRET DATA");

            var detail = new WorkspaceDetail(
                new Workspace(
                    Id: Guid.CreateVersion7().ToString("N"),
                    Name: "Test",
                    Description: null,
                    Icon: null,
                    Color: null,
                    RepoPath: tempDir,
                    DefaultBaseRef: null,
                    Instructions: null,
                    MemoryMode: WorkspaceMemoryModes.Inherit,
                    DefaultWorker: null,
                    DefaultModel: null,
                    TestCommand: null,
                    BuildCommand: null,
                    AutoMerge: null,
                    ArchivedAt: null,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow),
                ContextItems:
                [
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "Traversal", "../secret.txt", Pinned: false, SortOrder: 0, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "Absolute", secretFile, Pinned: false, SortOrder: 1, DateTimeOffset.UtcNow),
                ]);

            var result = await WorkspaceContextBuilder.BuildAsync(detail, tempDir);
            // Should not contain the secret content
            Assert.NotNull(result);
            Assert.DoesNotContain("SECRET DATA", result);
            Assert.DoesNotContain("### Traversal", result);
            Assert.DoesNotContain("### Absolute", result);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Truncates_large_files_and_moves_overflow_to_read_on_demand_list()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var largeFile = Path.Combine(tempDir, "large.txt");
            var largeContent = new string('x', WorkspaceContextBuilder.MaxFileChars + 1000);
            await File.WriteAllTextAsync(largeFile, largeContent);

            var detail = new WorkspaceDetail(
                new Workspace(
                    Id: Guid.CreateVersion7().ToString("N"),
                    Name: "Test",
                    Description: null,
                    Icon: null,
                    Color: null,
                    RepoPath: tempDir,
                    DefaultBaseRef: null,
                    Instructions: null,
                    MemoryMode: WorkspaceMemoryModes.Inherit,
                    DefaultWorker: null,
                    DefaultModel: null,
                    TestCommand: null,
                    BuildCommand: null,
                    AutoMerge: null,
                    ArchivedAt: null,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow),
                ContextItems:
                [
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "Large File", "large.txt", Pinned: false, SortOrder: 0, DateTimeOffset.UtcNow),
                ]);

            // Use a budget large enough for the header + truncated content
            var result = await WorkspaceContextBuilder.BuildAsync(detail, tempDir, maxChars: 10000);
            Assert.NotNull(result);
            Assert.Contains("[... truncated]", result);
            // File was truncated but fit in budget, so no overflow list
            Assert.DoesNotContain("### Additional project files (read on demand)", result);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Moves_overflow_files_to_read_on_demand_when_budget_exceeded()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var file1 = Path.Combine(tempDir, "file1.txt");
            var file2 = Path.Combine(tempDir, "file2.txt");
            await File.WriteAllTextAsync(file1, new string('a', 3000));
            await File.WriteAllTextAsync(file2, new string('b', 3000));

            var detail = new WorkspaceDetail(
                new Workspace(
                    Id: Guid.CreateVersion7().ToString("N"),
                    Name: "Test",
                    Description: null,
                    Icon: null,
                    Color: null,
                    RepoPath: tempDir,
                    DefaultBaseRef: null,
                    Instructions: null,
                    MemoryMode: WorkspaceMemoryModes.Inherit,
                    DefaultWorker: null,
                    DefaultModel: null,
                    TestCommand: null,
                    BuildCommand: null,
                    AutoMerge: null,
                    ArchivedAt: null,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow),
                ContextItems:
                [
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "File 1", "file1.txt", Pinned: false, SortOrder: 0, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "File 2", "file2.txt", Pinned: false, SortOrder: 1, DateTimeOffset.UtcNow),
                ]);

            // Budget too small for both files
            var result = await WorkspaceContextBuilder.BuildAsync(detail, tempDir, maxChars: 4000);
            Assert.NotNull(result);
            Assert.Contains("### Additional project files (read on demand)", result);
            Assert.Contains("- file2.txt", result);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    private static WorkspaceDetail MakeDetail(string? instructions, string? repoPath, IReadOnlyList<WorkspaceContextItem> items) =>
        new(
            new Workspace(
                Id: Guid.CreateVersion7().ToString("N"),
                Name: "Test",
                Description: null,
                Icon: null,
                Color: null,
                RepoPath: repoPath,
                DefaultBaseRef: null,
                Instructions: instructions,
                MemoryMode: WorkspaceMemoryModes.Inherit,
                DefaultWorker: null,
                DefaultModel: null,
                TestCommand: null,
                BuildCommand: null,
                AutoMerge: null,
                ArchivedAt: null,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow),
            ContextItems: items);

    [Fact]
    public async Task BuildWithReport_reports_instructions_and_totals()
    {
        const string instructions = "Follow these instructions";
        var detail = MakeDetail(instructions, repoPath: null, items: []);

        var result = await WorkspaceContextBuilder.BuildWithReportAsync(detail, repoRoot: null);

        Assert.NotNull(result.Text);
        Assert.Equal(instructions.Length, result.InstructionsChars);
        Assert.False(result.InstructionsTruncated);
        Assert.Equal(WorkspaceContextBuilder.DefaultMaxChars, result.BudgetChars);
        Assert.Equal(result.Text!.Length, result.TotalChars);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task BuildWithReport_truncates_instructions_when_budget_is_small()
    {
        var detail = MakeDetail(new string('a', 500), repoPath: null, items: []);

        var result = await WorkspaceContextBuilder.BuildWithReportAsync(detail, repoRoot: null, maxChars: 50);

        Assert.NotNull(result.Text);
        Assert.True(result.InstructionsTruncated);
        Assert.InRange(result.InstructionsChars, 1, 500);
        Assert.Equal(50, result.BudgetChars);
        Assert.True(result.TotalChars <= 50);
    }

    [Fact]
    public async Task BuildWithReport_truncates_large_file_and_reports_chars()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var content = new string('x', WorkspaceContextBuilder.MaxFileChars + 1000);
            await File.WriteAllTextAsync(Path.Combine(tempDir, "large.txt"), content);

            var detail = MakeDetail(
                instructions: null,
                repoPath: tempDir,
                items: [new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "Large File", "large.txt", Pinned: false, SortOrder: 0, DateTimeOffset.UtcNow)]);

            var result = await WorkspaceContextBuilder.BuildWithReportAsync(detail, tempDir, maxChars: 10000);

            Assert.NotNull(result.Text);
            Assert.Contains("[... truncated]", result.Text);
            var item = Assert.Single(result.Items);
            Assert.True(item.Truncated);
            Assert.False(item.Overflow);
            Assert.False(item.Missing);
            Assert.Equal(content.Length, item.OriginalChars);
            Assert.Equal(WorkspaceContextBuilder.MaxFileChars, item.IncludedChars);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task BuildWithReport_takes_the_matching_section_of_a_large_file()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var filler = string.Concat(Enumerable.Repeat("## Other\nnothing to see here\n", 700));
            var content = "# Manual\n" + filler + "## Billing\nThe invoice rounding uses banker rules.\n";
            await File.WriteAllTextAsync(Path.Combine(tempDir, "manual.md"), content);

            var detail = MakeDetail(
                instructions: null,
                repoPath: tempDir,
                items: [new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "Manual", "manual.md", Pinned: false, SortOrder: 0, DateTimeOffset.UtcNow)]);

            var result = await WorkspaceContextBuilder.BuildWithReportAsync(detail, tempDir, query: "fix the invoice rounding");

            Assert.True(content.Length > 20_000);
            Assert.Contains("banker rules", result.Text);
            Assert.Contains("[partial file:", result.Text);
            Assert.DoesNotContain("nothing to see here", result.Text);
            Assert.True(Assert.Single(result.Items).Truncated);

            var unmatched = await WorkspaceContextBuilder.BuildWithReportAsync(detail, tempDir, query: "kubernetes");
            var noQuery = await WorkspaceContextBuilder.BuildWithReportAsync(detail, tempDir);
            Assert.Equal(noQuery.Text, unmatched.Text);
            Assert.Contains("[... truncated]", noQuery.Text);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task BuildWithReport_honors_custom_max_file_chars()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempDir, "file.txt"), new string('y', 500));

            var detail = MakeDetail(
                instructions: null,
                repoPath: tempDir,
                items: [new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "File", "file.txt", Pinned: false, SortOrder: 0, DateTimeOffset.UtcNow)]);

            var result = await WorkspaceContextBuilder.BuildWithReportAsync(detail, tempDir, maxChars: 10000, maxFileChars: 100);

            var item = Assert.Single(result.Items);
            Assert.True(item.Truncated);
            Assert.Equal(500, item.OriginalChars);
            Assert.Equal(100, item.IncludedChars);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task BuildWithReport_marks_overflow_files()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempDir, "file1.txt"), new string('a', 3000));
            await File.WriteAllTextAsync(Path.Combine(tempDir, "file2.txt"), new string('b', 3000));

            var detail = MakeDetail(
                instructions: null,
                repoPath: tempDir,
                items:
                [
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "File 1", "file1.txt", Pinned: false, SortOrder: 0, DateTimeOffset.UtcNow),
                    new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "File 2", "file2.txt", Pinned: false, SortOrder: 1, DateTimeOffset.UtcNow),
                ]);

            var result = await WorkspaceContextBuilder.BuildWithReportAsync(detail, tempDir, maxChars: 4000);

            Assert.NotNull(result.Text);
            Assert.Contains("### Additional project files (read on demand)", result.Text);
            Assert.Equal(2, result.Items.Count);
            Assert.False(result.Items[0].Overflow);
            Assert.True(result.Items[1].Overflow);
            Assert.Equal(0, result.Items[1].IncludedChars);
            Assert.Equal(3000, result.Items[1].OriginalChars);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task BuildWithReport_marks_missing_files()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"capataz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var detail = MakeDetail(
                instructions: null,
                repoPath: tempDir,
                items: [new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.RepoPath, "Traversal", "../secret.txt", Pinned: false, SortOrder: 0, DateTimeOffset.UtcNow)]);

            var result = await WorkspaceContextBuilder.BuildWithReportAsync(detail, tempDir);

            var item = Assert.Single(result.Items);
            Assert.True(item.Missing);
            Assert.Equal(0, item.IncludedChars);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task BuildAsync_matches_report_text()
    {
        var detail = MakeDetail("Instructions", repoPath: null, items:
        [
            new WorkspaceContextItem(Guid.CreateVersion7().ToString("N"), "ws", WorkspaceContextKinds.Note, "Note", "Some note", Pinned: false, SortOrder: 0, DateTimeOffset.UtcNow),
        ]);

        var report = await WorkspaceContextBuilder.BuildWithReportAsync(detail, repoRoot: null);
        var text = await WorkspaceContextBuilder.BuildAsync(detail, repoRoot: null);

        Assert.Equal(report.Text, text);
        Assert.Equal(report.TotalChars, text?.Length ?? 0);
    }
}
