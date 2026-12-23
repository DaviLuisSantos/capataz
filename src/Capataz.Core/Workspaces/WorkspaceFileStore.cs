using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Capataz.Core;
using Capataz.Core.Artifacts;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Workspaces;

public enum WorkspaceFileUpdateStatus { Updated, NotFound, HashMismatch }

/// <summary>Outcome of an edit; <c>Hash</c> is set only when the file was written.</summary>
public sealed record WorkspaceFileUpdate(WorkspaceFileUpdateStatus Status, string? Hash = null);

/// <summary>
/// Stores uploaded text and binary files for a workspace in <DataDirectory>/workspace-files/{workspaceId}/.
/// Validates extension whitelist, size limits, and prevents path traversal.
/// </summary>
public sealed class WorkspaceFileStore(
    DataPaths paths,
    IOptions<CapatazOptions> options)
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".txt", ".json", ".yaml", ".yml", ".csv", ".xml", ".sql",
        ".cs", ".ts", ".js", ".py", ".svg"
    };

    private static readonly Dictionary<string, string> BinaryMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
        [".pdf"] = "application/pdf",
        [".wav"] = "audio/wav",
        [".mp3"] = "audio/mpeg",
        [".m4a"] = "audio/mp4",
        [".ogg"] = "audio/ogg",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".woff2"] = "font/woff2",
    };

    private const int HeadBytes = 4096;

    private static readonly Regex InvalidChars = new(@"[<>:""/\\|?*\x00-\x1F]", RegexOptions.Compiled);

    // Serializes edits and deletes, so the hash check and the replace happen as one step.
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    /// <summary>True when the file extension names a binary attachment rather than editable text.</summary>
    public static bool IsBinaryName(string fileName) =>
        BinaryMimeTypes.ContainsKey(Path.GetExtension(fileName));

    /// <summary>SHA-256 (lowercase hex) of the UTF-8 bytes of the text.</summary>
    public static string HashText(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>
    /// The name on disk: a prefix that is never repeated, '_' and the name sent. The prefix has no '_' of its own, since
    /// what follows the first one is the visible name (see <see cref="WorkspaceAttachments.ListAsync"/>).
    /// </summary>
    private static string StoredName(string fileName) =>
        $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}_{fileName}";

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

        ValidateFileName(fileName);

        // Validate file size
        var contentBytes = System.Text.Encoding.UTF8.GetBytes(content);
        if (contentBytes.Length > opts.MaxUploadedFileBytes)
        {
            throw new ArgumentException($"File size {contentBytes.Length} bytes exceeds maximum {opts.MaxUploadedFileBytes} bytes", nameof(content));
        }

        // Validate total workspace size
        var workspaceDir = Path.Combine(paths.Root, "workspace-files", workspaceId);
        Directory.CreateDirectory(workspaceDir);

        var totalSize = SumWorkspaceBytes(workspaceDir, binary: false);

        if (totalSize + contentBytes.Length > opts.MaxWorkspaceFilesBytes)
        {
            throw new ArgumentException($"Total workspace files would exceed maximum {opts.MaxWorkspaceFilesBytes} bytes", nameof(content));
        }

        var safeName = StoredName(fileName);
        var filePath = Path.Combine(workspaceDir, safeName);

        await File.WriteAllBytesAsync(filePath, contentBytes, ct).ConfigureAwait(false);

        return safeName;
    }

    /// <summary>
    /// Streams a binary attachment into the workspace after checking its extension, size, and sniffed media type.
    /// </summary>
    public async Task<string> SaveFileAsync(string workspaceId, string fileName, Stream content, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(content);

        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrWhiteSpace(ext) || !BinaryMimeTypes.ContainsKey(ext))
        {
            throw new ArgumentException($"File extension '{ext}' is not allowed for binary uploads", nameof(fileName));
        }

        ValidateFileName(fileName);

        var opts = options.Value.Workspaces;
        var workspaceDir = Path.Combine(paths.Root, "workspace-files", workspaceId);
        Directory.CreateDirectory(workspaceDir);

        var safeName = StoredName(fileName);
        var filePath = Path.Combine(workspaceDir, safeName);
        var tempPath = Path.Combine(workspaceDir, $".{Guid.NewGuid():N}.tmp");

        try
        {
            long total = 0;
            var head = new byte[HeadBytes];
            var headLength = 0;

            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    var remaining = opts.MaxUploadedBinaryBytes - total;
                    var toRead = (int)Math.Min(buffer.Length, remaining + 1);
                    var read = await content.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    total += read;
                    if (total > opts.MaxUploadedBinaryBytes)
                    {
                        throw new ArgumentException($"File size exceeds maximum {opts.MaxUploadedBinaryBytes} bytes", nameof(content));
                    }

                    if (headLength < head.Length)
                    {
                        var take = Math.Min(head.Length - headLength, read);
                        buffer.AsSpan(0, take).CopyTo(head.AsSpan(headLength));
                        headLength += take;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }

            var mime = MimeSniffer.Detect(head.AsSpan(0, headLength), fileName);
            if (!string.Equals(mime, BinaryMimeTypes[ext], StringComparison.Ordinal))
            {
                throw new ArgumentException($"File content type '{mime}' does not match extension '{ext}'", nameof(content));
            }

            var existing = SumWorkspaceBytes(workspaceDir, binary: true);
            if (existing + total > opts.MaxWorkspaceBinaryBytes)
            {
                throw new ArgumentException($"Total workspace binary files would exceed maximum {opts.MaxWorkspaceBinaryBytes} bytes", nameof(content));
            }

            File.Move(tempPath, filePath);
            return safeName;
        }
        finally
        {
            // No-op after a successful move.
            File.Delete(tempPath);
        }
    }

    public async Task<string?> ReadTextFileAsync(string workspaceId, string storedName, CancellationToken ct = default)
    {
        var filePath = ResolveFilePath(workspaceId, storedName);
        if (IsBinaryName(storedName))
            throw new ArgumentException("Binary files cannot be read as text", nameof(storedName));
        if (!File.Exists(filePath))
            return null;

        return await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Absolute path of an existing binary attachment, or null when it is missing or not a binary name.
    /// </summary>
    public string? BinaryPath(string workspaceId, string storedName)
    {
        if (!IsBinaryName(storedName))
            return null;

        var filePath = ResolveFilePath(workspaceId, storedName);
        return File.Exists(filePath) ? Path.GetFullPath(filePath) : null;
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
        if (IsBinaryName(storedName))
            throw new ArgumentException("Binary files cannot be updated as text", nameof(storedName));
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
            var totalSize = file.Directory!.EnumerateFiles()
                .Where(f => !IsBinaryName(f.Name) && f.Extension != ".tmp")
                .Sum(f => f.Length) - file.Length;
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

    /// <summary>Rejects traversal and characters that cannot appear in a stored file name.</summary>
    private static void ValidateFileName(string fileName)
    {
        if (fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.Contains(Path.DirectorySeparatorChar) ||
            fileName.Contains(Path.AltDirectorySeparatorChar) ||
            InvalidChars.IsMatch(fileName))
        {
            throw new ArgumentException("Invalid file name: contains path traversal or invalid characters", nameof(fileName));
        }
    }

    /// <summary>Total bytes of the workspace files that belong to the given category (binary or text).</summary>
    private static long SumWorkspaceBytes(string workspaceDir, bool binary)
    {
        var total = 0L;
        try
        {
            foreach (var file in Directory.EnumerateFiles(workspaceDir))
            {
                // An upload still being written is counted when it is done.
                if (IsBinaryName(file) == binary && !file.EndsWith(".tmp", StringComparison.Ordinal))
                    total += new FileInfo(file).Length;
            }
        }
        catch { /* ignore */ }
        return total;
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