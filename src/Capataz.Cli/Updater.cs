using System.Text.Json;
using Capataz.Client;
using Capataz.Core;
using Capataz.Core.Processes;

namespace Capataz.Cli;

/// <summary>The source checkout to publish from and the folder to publish into for a self-update.</summary>
public sealed record UpdateTarget(string Repo, string InstallDir);

/// <summary>What the detached updater last recorded in <c>&lt;data&gt;/update-status.json</c>.</summary>
public sealed record UpdateProgress(string? Phase, string? Message, string? Log);

/// <summary>
/// Finds and starts <c>scripts/Update-Capataz.ps1</c> detached, so the update survives the server stopping to swap
/// the binaries. Shared by the server (<c>POST /admin/update</c>) and <c>capataz update</c>.
/// </summary>
public static class Updater
{
    public const string ScriptRelativePath = "scripts/Update-Capataz.ps1";
    public const string StateFileName = "update.json";
    public const string StatusFileName = "update-status.json";
    public const string LogFileName = "update.log";

    public static string LogPath(string dataDirectory) => Path.Combine(dataDirectory, "logs", LogFileName);

    public static string StatusPath(string dataDirectory) => Path.Combine(dataDirectory, StatusFileName);

    /// <summary>
    /// Resolves the target from, in order: the arguments, <c>update.json</c> (written by the last update), the repo
    /// recorded when the binary was built, and the default install folder.
    /// </summary>
    public static bool TryResolve(
        string? repo, string? installDir, string? buildRepoRoot, string? dataDirectory,
        out UpdateTarget target, out string error)
    {
        target = null!;
        var data = string.IsNullOrWhiteSpace(dataDirectory) ? DataPaths.DefaultRoot() : dataDirectory;

        repo = FirstNonEmpty(repo, ReadStateString(data, "repo"), buildRepoRoot);
        if (!string.IsNullOrWhiteSpace(repo))
            repo = FindCheckout(repo) ?? Normalize(repo);

        var script = string.IsNullOrWhiteSpace(repo) ? null : Path.Combine(repo, ScriptRelativePath);
        if (script is null || !File.Exists(script))
        {
            error = "The Capataz checkout was not found. Pass --repo <path-to-the-checkout> (it must contain scripts/Update-Capataz.ps1).";
            return false;
        }

        var install = FirstNonEmpty(installDir, ReadStateString(data, "installDir"));
        if (string.IsNullOrWhiteSpace(install))
            install = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "Capataz");
        try
        {
            install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(install));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"The install folder is not a valid path: {install}.";
            return false;
        }

        target = new UpdateTarget(repo, install);
        error = "";
        return true;
    }

    /// <summary>
    /// Whether a folder asked for over HTTP is the one the server would use anyway. The server runs the script found in
    /// the checkout, so a caller (an agent's worktree, say) must not be able to choose it.
    /// </summary>
    public static bool IsSameFolder(string? requested, string actual) =>
        string.IsNullOrWhiteSpace(requested)
        || string.Equals(FindCheckout(requested) ?? Normalize(requested), Normalize(actual), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Starts the script in <c>-Detached</c> mode (it writes the log and the status file itself). False when the
    /// script or PowerShell could not be found or the process could not be started.
    /// </summary>
    public static bool Launch(UpdateTarget target, string dataDirectory, out string error)
    {
        if (!OperatingSystem.IsWindows())
        {
            error = "The updater publishes win-x64 with a PowerShell script; it is Windows only.";
            return false;
        }

        var script = Path.Combine(target.Repo, ScriptRelativePath);
        if (!File.Exists(script))
        {
            error = $"The updater script was not found at {script}.";
            return false;
        }

        var shell = ExecutableResolver.Resolve("pwsh") ?? ExecutableResolver.Resolve("powershell") ?? SystemPowerShell();
        if (shell is null)
        {
            error = "PowerShell (pwsh or powershell.exe) was not found.";
            return false;
        }

        var args = new List<string>
        {
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Detached",
            "-Repo", target.Repo, "-InstallDir", target.InstallDir, "-DataDir", dataDirectory,
        };
        if (ServerBootstrap.StartDetached(shell, args, target.Repo))
        {
            error = "";
            return true;
        }

        error = $"Could not start {shell}.";
        return false;
    }

    /// <summary>The last status the updater wrote; null when it never ran.</summary>
    public static UpdateProgress? ReadProgress(string dataDirectory)
    {
        try
        {
            var path = StatusPath(dataDirectory);
            if (!File.Exists(path))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            return new UpdateProgress(Text(root, "phase"), Text(root, "message"), Text(root, "log"));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The checkout that contains <c>scripts/Update-Capataz.ps1</c>, walking up from <paramref name="path"/> (a subfolder
    /// of the repo works); null when there is none.
    /// </summary>
    public static string? FindCheckout(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            var dir = new DirectoryInfo(Path.GetFullPath(path));
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, ScriptRelativePath)))
                    return Path.TrimEndingDirectorySeparator(dir.FullName);
                dir = dir.Parent;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return null;
    }

    private static string? Normalize(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? ReadStateString(string dataDirectory, string name)
    {
        try
        {
            var path = Path.Combine(dataDirectory, StateFileName);
            if (!File.Exists(path))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object ? Text(root, name) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static string? SystemPowerShell()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(path) ? path : null;
    }
}
