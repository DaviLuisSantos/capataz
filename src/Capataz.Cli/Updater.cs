using System.Text.Json;
using Capataz.Cli.Install;
using Capataz.Client;
using Capataz.Client.I18n;
using Capataz.Core;
using Capataz.Core.Processes;

namespace Capataz.Cli;

/// <summary>
/// What a self-update runs: from a source checkout (<see cref="Repo"/>, publishes with <c>dotnet</c>) or, without one, from
/// the installed release package (<see cref="PackageExe"/>, the <c>capataz</c> of the install folder, downloads and applies
/// the new release through a copy of itself).
/// </summary>
public sealed record UpdateTarget(string Repo, string InstallDir, string? PackageExe = null)
{
    /// <summary>True when there is no checkout and the installed package updates itself.</summary>
    public bool IsPackage => PackageExe is not null;
}

/// <summary>
/// What the detached updater last recorded in <c>&lt;data&gt;/update-status.json</c>. <paramref name="Run"/> is the same in
/// every status of one update and differs between updates.
/// </summary>
public sealed record UpdateProgress(string? Phase, string? Message, string? Log, string Run);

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
    public const string DefaultServerUrl = "http://127.0.0.1:5317";

    public static string LogPath(string dataDirectory) => Path.Combine(dataDirectory, "logs", LogFileName);

    public static string StatusPath(string dataDirectory) => Path.Combine(dataDirectory, StatusFileName);

    /// <summary>
    /// Resolves the target from, in order: the arguments, <c>update.json</c> (written by the last update), the repo
    /// recorded when the binary was built, and the default install folder. Without a checkout, falls back to the
    /// installed package: the folder with <c>capataz</c> (<c>capataz.exe</c> on Windows) — the <paramref name="installDir"/> given, else <paramref name="binaryDirectory"/> (where the
    /// running binary lives), else the folder <c>update.json</c> recorded, else the default one.
    /// </summary>
    public static bool TryResolve(
        string? repo, string? installDir, string? buildRepoRoot, string? dataDirectory,
        out UpdateTarget target, out string error, string? binaryDirectory = null, bool? windows = null)
    {
        target = null!;
        var data = string.IsNullOrWhiteSpace(dataDirectory) ? DataPaths.DefaultRoot() : dataDirectory;
        var onWindows = windows ?? OperatingSystem.IsWindows();

        // The checkout path runs a PowerShell script: off Windows only the installed package can update, even when
        // the command runs inside a clone.
        repo = onWindows ? FirstNonEmpty(repo, ReadStateString(data, "repo"), buildRepoRoot) : null;
        if (!string.IsNullOrWhiteSpace(repo))
            repo = FindCheckout(repo) ?? Normalize(repo);

        var script = string.IsNullOrWhiteSpace(repo) ? null : Path.Combine(repo, ScriptRelativePath);
        if (script is null || !File.Exists(script))
        {
            if (TryResolvePackage(installDir, binaryDirectory, ReadStateString(data, "installDir"), onWindows, out target))
            {
                error = "";
                return true;
            }
            error = Texts.T("cli-reports.updater.checkoutNotFound");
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
            error = Texts.T("cli-reports.updater.invalidInstall", ("path", install));
            return false;
        }

        target = new UpdateTarget(repo, install);
        error = "";
        return true;
    }

    /// <summary>The installed package's <c>capataz</c> executable in <paramref name="dir"/>, or null when it is not there.</summary>
    public static string? FindPackageExe(string? dir, bool windows)
    {
        var path = Normalize(dir);
        if (path is null)
            return null;
        var exe = Path.Combine(path, windows ? "capataz.exe" : "capataz");
        return File.Exists(exe) ? exe : null;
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
            if (FindPackageExe(candidate, windows) is { } exe)
            {
                target = new UpdateTarget("", Path.GetDirectoryName(exe)!, exe);
                return true;
            }
        }
        return false;
    }

    /// <summary>The install folder when none is configured: <c>%LOCALAPPDATA%\Programs\Capataz</c> on Windows.</summary>
    public static string DefaultInstallDirectory(bool windows) =>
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
    /// Starts the update detached (it writes the log and the status file itself): the checkout's PowerShell script,
    /// or, for the installed package, a copy of this executable running <see cref="UpdateApplier"/>. The extra arguments
    /// (server URL, channel, fixed version, rollback, force) only matter to the package path. False when the script or the shell could not be found
    /// or the process could not be started.
    /// </summary>
    public static bool Launch(
        UpdateTarget target, string dataDirectory, out string error,
        string serverUrl = DefaultServerUrl, string? channel = null, string? version = null, bool rollback = false, bool force = false)
    {
        if (target.IsPackage)
            return LaunchPackage(target, dataDirectory, serverUrl, channel ?? UpdateOptions.DefaultChannelFor(CurrentVersion.Get()), version, rollback, force, out error);

        if (!OperatingSystem.IsWindows())
        {
            error = Texts.T("cli-reports.updater.windowsOnly");
            return false;
        }

        var script = Path.Combine(target.Repo, ScriptRelativePath);
        if (!File.Exists(script))
        {
            error = Texts.T("cli-reports.updater.scriptNotFound", ("path", script));
            return false;
        }

        var shell = ExecutableResolver.Resolve("pwsh") ?? ExecutableResolver.Resolve("powershell") ?? SystemPowerShell();
        if (shell is null)
        {
            error = Texts.T("cli-reports.updater.noPowerShell");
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

        error = Texts.T("cli-reports.updater.startFailed", ("program", shell));
        return false;
    }

    /// <summary>
    /// Runs the package update: copies this executable to a temp folder (the install folder is replaced, this file
    /// included) and starts it detached with <c>update --apply-detached</c>; no PowerShell or sh.
    /// </summary>
    private static bool LaunchPackage(
        UpdateTarget target, string dataDirectory, string serverUrl, string channel, string? version, bool rollback, bool force,
        out string error)
    {
        var source = Environment.ProcessPath;
        if (string.IsNullOrEmpty(source) || string.Equals(Path.GetFileNameWithoutExtension(source), "dotnet", StringComparison.OrdinalIgnoreCase))
            source = target.PackageExe;
        if (source is null || !File.Exists(source))
        {
            error = Texts.T("cli-reports.updater.noExecutable");
            return false;
        }

        string copy;
        try
        {
            var temp = Path.GetTempPath();
            foreach (var old in Directory.EnumerateDirectories(temp, "capataz-update-*"))
            {
                if (Directory.GetCreationTimeUtc(old) < DateTime.UtcNow.AddDays(-1))
                    try { Directory.Delete(old, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            var dir = Directory.CreateDirectory(Path.Combine(temp, "capataz-update-" + DateTime.UtcNow.Ticks)).FullName;
            copy = Path.Combine(dir, Path.GetFileName(source));
            File.Copy(source, copy, true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = Texts.T("cli-reports.updater.prepareFailed", ("error", ex.Message));
            return false;
        }

        var request = new UpdateRequest(target.InstallDir, dataDirectory, serverUrl, channel, version, rollback, force, null);
        if (ServerBootstrap.StartDetached(copy, UpdateApplier.Arguments(request), Path.GetDirectoryName(copy)))
        {
            error = "";
            return true;
        }

        error = Texts.T("cli-reports.updater.startFailed", ("program", copy));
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
            var pid = root.TryGetProperty("pid", out var p) ? p.ToString() : "";
            return new UpdateProgress(Text(root, "phase"), Text(root, "message"), Text(root, "log"), $"{Text(root, "startedAt")}/{pid}");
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
