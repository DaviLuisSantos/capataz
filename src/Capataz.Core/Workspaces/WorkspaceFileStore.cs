using System.Text.RegularExpressions;
using Capataz.Core;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Workspaces;

/// <summary>
/// Stores uploaded text files for a workspace in <DataDirectory>/workspace-files/{workspaceId}/.
/// Validates extension whitelist, size limits, and prevents path traversal.
/// </summary>
public sealed class WorkspaceFileStore(
    DataPaths paths,
    IOptions<CapatazOptions> options)
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".txt", ".json", ".yaml", ".yml", ".csv", ".xml", ".sql",
        ".cs", ".ts", ".js", ".py"
    };

    private static readonly Regex InvalidChars = new(@"[<>:""/\\|?*\x00-\x1F]", RegexOptions.Compiled);

    public async Task<string> SaveTextFileAsync(string workspaceId, string fileName, string content, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var opts = options.Value.Workspaces;

        // Validate extension
        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrWhiteSpace(ext) || !AllowedExtensions.Contains(ext))
        {
            throw new ArgumentException($"File extension '{ext}' is not allowed. Allowed: {string.Join(", ", AllowedExtensions)}", nameof(fileName));
        }

        // Validate file name for traversal and invalid chars
        if (fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.Contains(Path.DirectorySeparatorChar) ||
            fileName.Contains(Path.AltDirectorySeparatorChar) ||
            InvalidChars.IsMatch(fileName))
        {
            throw new ArgumentException("Invalid file name: contains path traversal or invalid characters", nameof(fileName));
        }

        // Validate file size
        var contentBytes = System.Text.Encoding.UTF8.GetBytes(content);
        if (contentBytes.Length > opts.MaxUploadedFileBytes)
        {
            throw new ArgumentException($"File size {contentBytes.Length} bytes exceeds maximum {opts.MaxUploadedFileBytes} bytes", nameof(content));
        }

        // Validate total workspace size
        var workspaceDir = Path.Combine(paths.Root, "workspace-files", workspaceId);
        Directory.CreateDirectory(workspaceDir);

        var totalSize = 0L;
        try
        {
            foreach (var file in Directory.EnumerateFiles(workspaceDir))
            {
                totalSize += new FileInfo(file).Length;
            }
        }
        catch { /* ignore */ }

        if (totalSize + contentBytes.Length > opts.MaxWorkspaceFilesBytes)
        {
            throw new ArgumentException($"Total workspace files would exceed maximum {opts.MaxWorkspaceFilesBytes} bytes", nameof(content));
        }

        // Generate safe name (timestamp + original name to avoid collisions)
        var safeName = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}_{fileName}";
        var filePath = Path.Combine(workspaceDir, safeName);

        await File.WriteAllBytesAsync(filePath, contentBytes, ct).ConfigureAwait(false);

        return safeName;
    }

    public async Task<string?> ReadTextFileAsync(string workspaceId, string storedName, CancellationToken ct = default)
    {
        var filePath = ResolveFilePath(workspaceId, storedName);
        if (!File.Exists(filePath))
            return null;

        return await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
    }

    public void DeleteFile(string workspaceId, string storedName)
    {
        var filePath = ResolveFilePath(workspaceId, storedName);

        if (File.Exists(filePath))
        {
            File.Delete(filePath);
        }

        // Clean up empty directory
        try
        {
            var workspaceDir = Path.Combine(paths.Root, "workspace-files", workspaceId);
            if (Directory.Exists(workspaceDir) && !Directory.EnumerateFileSystemEntries(workspaceDir).Any())
            {
                Directory.Delete(workspaceDir);
            }
        }
        catch { /* ignore */ }
    }

    /// <summary>Validates the stored name and returns the absolute path inside the workspace directory.</summary>
    private string ResolveFilePath(string workspaceId, string storedName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(storedName);

        // Validate stored name doesn't contain traversal
        if (storedName.Contains("..", StringComparison.Ordinal) ||
            storedName.Contains(Path.DirectorySeparatorChar) ||
            storedName.Contains(Path.AltDirectorySeparatorChar))
        {
            throw new ArgumentException("Invalid stored name", nameof(storedName));
        }

        var workspaceDir = Path.Combine(paths.Root, "workspace-files", workspaceId);
        var filePath = Path.Combine(workspaceDir, storedName);

        // Ensure the file is within the workspace directory (anti-traversal)
        var workspaceDirFull = Path.GetFullPath(workspaceDir);
        var filePathFull = Path.GetFullPath(filePath);

        if (!filePathFull.StartsWith(workspaceDirFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && filePathFull != workspaceDirFull)
        {
            throw new ArgumentException("Path traversal detected", nameof(storedName));
        }

        return filePath;
    }
}