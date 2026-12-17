using System.Text.Json;
using Capataz.Client;
using Capataz.Core;
using Capataz.Core.Processes;

namespace Capataz.Cli;

/// <summary>
/// What a self-update runs: from a source checkout (<see cref="Repo"/>, publishes with <c>dotnet</c>) or, without one, from
/// the installed release package (<see cref="PackageScript"/> sits beside <c>capataz</c> and downloads the new release).
/// </summary>
public sealed record UpdateTarget(string Repo, string InstallDir, string? PackageScript = null)
{
    /// <summary>True when there is no checkout and the installed package's own script does the update.</summary>
    public bool IsPackage => PackageScript is not null;
}

/// <summary>What the detached updater last recorded in <c>&lt;data&gt;/update-status.json</c>.</summary>
public sealed record UpdateProgress(string? Phase, string? Message, string? Log);

/// <summary>
/// Finds and starts <c>scripts/Update-Capataz.ps1</c> detached, so the update survives the server stopping to swap
/// the binaries. Shared by the server (<c>POST /admin/update</c>) and <c>capataz update</c>.
/// </summary>
public static class Updater
{
    public const string ScriptRelativePath = "scripts/Update-Capataz.ps1";
    public const string WindowsPackageScript = "Update-Capataz.ps1";
    public const string LinuxPackageScript = "install.sh";
    public const string StateFileName = "update.json";
    public const string StatusFileName = "update-status.json";
    public const string LogFileName = "update.log";

    public static string LogPath(string dataDirectory) => Path.Combine(dataDirectory, "logs", LogFileName);

    public static string StatusPath(string dataDirectory) => Path.Combine(dataDirectory, StatusFileName);

    /// <summary>
    /// Resolves the target from, in order: the arguments, <c>update.json</c> (written by the last update), the repo
    /// recorded when the binary was built, and the default install folder. Without a checkout, falls back to the
    /// installed package: the folder with <c>Update-Capataz.ps1</c> (Windows) or <c>install.sh</c> (Linux) beside
    /// <c>capataz</c> — the <paramref name="installDir"/> given, else <paramref name="binaryDirectory"/> (where the
    /// running binary lives), else the folder <c>update.json</c> recorded, else the default one.
    /// </summary>
    public static bool TryResolve(
        string? repo, string? installDir, string? buildRepoRoot, string? dataDirectory,
        out UpdateTarget target, out string error, string? binaryDirectory = null, bool? windows = null)
    {
        target = null!;
        var data = string.IsNullOrWhiteSpace(dataDirectory) ? DataPaths.DefaultRoot() : dataDirectory;

        repo = FirstNonEmpty(repo, ReadStateString(data, "repo"), buildRepoRoot);
        if (!string.IsNullOrWhiteSpace(repo))
            repo = FindCheckout(repo) ?? Normalize(repo);

        var script = string.IsNullOrWhiteSpace(repo) ? null : Path.Combine(repo, ScriptRelativePath);
        if (script is null || !File.Exists(script))
        {
            if (TryResolvePackage(installDir, binaryDirectory, ReadStateString(data, "installDir"), windows ?? OperatingSystem.IsWindows(), out target))
            {
                error = "";
                return true;
            }
            error = "The Capataz checkout was not found. Pass --repo <path-to-the-checkout> (it must contain scripts/Update-Capataz.ps1), "
                + "or run it from the installed package (Update-Capataz.ps1 or install.sh beside capataz).";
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

    /// <summary>The installed package's update script in <paramref name="dir"/>, or null when it is not there.</summary>
    public static string? FindPackageScript(string? dir, bool windows)
    {
        var path = Normalize(dir);
        if (path is null)
            return null;
        var script = Path.Combine(path, windows ? WindowsPackageScript : LinuxPackageScript);
        return File.Exists(script) && File.Exists(Path.Combine(path, windows ? "capataz.exe" : "capataz")) ? script : null;
    }

    private static bool TryResolvePackage(string? installDir, string? binaryDirectory, string? recordedDir, bool windows, out UpdateTarget target)
    {
        target = null!;
        // A folder named on purpose is the only candidate; otherwise the running binary wins over what an old run recorded.
        var candidates = !string.IsNullOrWhiteSpace(installDir)
            ? new[] { installDir }
            : new[] { binaryDirectory, recordedDir, DefaultInstallDirectory(windows) };
        foreach (var candidate in candidates)
        {
            if (FindPackageScript(candidate, windows) is { } script)
            {
                target = new UpdateTarget("", Path.GetDirectoryName(script)!, script);
                return true;
            }
        }
        return false;
    }

    private static string DefaultInstallDirectory(bool windows) =>
        windows
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Capataz")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "opt", "capataz");

    /// <summary>
    /// Whether a folder asked for over HTTP is the one the server would use anyway. The server runs the script found in
    /// the checkout, so a caller (an agent's worktree, say) must not be able to choose it.
    /// </summary>
    public static bool IsSameFolder(string? requested, string actual) =>
        string.IsNullOrWhiteSpace(requested)
        || string.Equals(FindCheckout(requested) ?? Normalize(requested), Normalize(actual), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Starts the script in detached mode (it writes the log and the status file itself): the checkout's PowerShell script,
    /// or the installed package's one, which downloads the release. False when the script or the shell could not be found
    /// or the process could not be started.
    /// </summary>
    public static bool Launch(UpdateTarget target, string dataDirectory, out string error)
    {
        if (target.IsPackage)
            return LaunchPackage(target, dataDirectory, out error);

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

    /// <summary>The arguments that run the installed package's script detached; the shell to run them with is the platform shell.</summary>
    public static IReadOnlyList<string> PackageArguments(UpdateTarget target, string dataDirectory, bool windows) =>
        windows
            ?
            [
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", target.PackageScript!, "-Detached", "-FromRelease",
                "-InstallDir", target.InstallDir, "-DataDir", dataDirectory,
            ]
            :
            [
                target.PackageScript!, "--detached", "--install-dir", target.InstallDir, "--data-dir", dataDirectory,
            ];

    private static bool LaunchPackage(UpdateTarget target, string dataDirectory, out string error)
    {
        var windows = OperatingSystem.IsWindows();
        var shell = windows
            ? ExecutableResolver.Resolve("pwsh") ?? ExecutableResolver.Resolve("powershell") ?? SystemPowerShell()
            : "/bin/sh";
        if (shell is null)
        {
            error = "PowerShell (pwsh or powershell.exe) was not found.";
            return false;
        }

        // Not the install folder: the script replaces the files in it, itself included.
        if (ServerBootstrap.StartDetached(shell, PackageArguments(target, dataDirectory, windows), Path.GetTempPath()))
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
