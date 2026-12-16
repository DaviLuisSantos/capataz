using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Capataz.Core;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Workspaces;

public enum WorkspaceFileUpdateStatus { Updated, NotFound, HashMismatch }

/// <summary>Outcome of an edit; <c>Hash</c> is set only when the file was written.</summary>
public sealed record WorkspaceFileUpdate(WorkspaceFileUpdateStatus Status, string? Hash = null);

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

    // Serializes edits and deletes, so the hash check and the replace happen as one step.
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    /// <summary>SHA-256 (lowercase hex) of the UTF-8 bytes of the text.</summary>
    public static string HashText(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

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

    /// <summary>
    /// Replaces the content of an existing file when <paramref name="expectedHash"/> still matches it. The new text goes
    /// to a temporary file that is then moved over the original, so an interrupted write never leaves a partial file.
    /// </summary>
    public async Task<WorkspaceFileUpdate> UpdateTextFileAsync(
        string workspaceId, string storedName, string content, string expectedHash, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(expectedHash);

        var filePath = ResolveFilePath(workspaceId, storedName);
        var opts = options.Value.Workspaces;

        // Reading strips a leading BOM; drop it here too so the returned hash matches the next read.
        if (content.StartsWith('\uFEFF'))
            content = content[1..];

        var contentBytes = Encoding.UTF8.GetBytes(content);
        if (contentBytes.Length > opts.MaxUploadedFileBytes)
        {
            throw new ArgumentException($"File size {contentBytes.Length} bytes exceeds maximum {opts.MaxUploadedFileBytes} bytes", nameof(content));
        }

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var file = new FileInfo(filePath);
            if (!file.Exists)
                return new WorkspaceFileUpdate(WorkspaceFileUpdateStatus.NotFound);

            var current = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
            if (!string.Equals(HashText(current), expectedHash, StringComparison.OrdinalIgnoreCase))
                return new WorkspaceFileUpdate(WorkspaceFileUpdateStatus.HashMismatch);

            // The file being replaced does not count twice; shrinking is always allowed.
            var totalSize = file.Directory!.EnumerateFiles().Sum(f => f.Length) - file.Length;
            if (contentBytes.Length > file.Length && totalSize + contentBytes.Length > opts.MaxWorkspaceFilesBytes)
            {
                throw new ArgumentException($"Total workspace files would exceed maximum {opts.MaxWorkspaceFilesBytes} bytes", nameof(content));
            }

            var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllBytesAsync(tempPath, contentBytes, ct).ConfigureAwait(false);
                File.Move(tempPath, filePath, overwrite: true);
            }
            finally
            {
                // No-op after a successful move.
                File.Delete(tempPath);
            }

            return new WorkspaceFileUpdate(WorkspaceFileUpdateStatus.Updated, HashText(content));
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void DeleteFile(string workspaceId, string storedName)
    {
        var filePath = ResolveFilePath(workspaceId, storedName);

        _writeGate.Wait();
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        finally
        {
            _writeGate.Release();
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