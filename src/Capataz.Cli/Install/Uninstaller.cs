using Capataz.Client;
using Capataz.Client.I18n;

namespace Capataz.Cli.Install;

/// <summary>What <see cref="Uninstaller.Run"/> did: the user-profile items removed and whether the folder removal was scheduled.</summary>
public sealed record UninstallPlan(
    IReadOnlyList<string> Removed,
    bool InstallDirScheduled,
    bool DataRemoved,
    string? Note);

/// <summary>
/// Undoes an installation: PATH entry, Uninstall key, shortcut, Run entry and link are removed right away; the install
/// folder (in use by this very process) is removed by a detached helper that waits for this process to exit.
/// </summary>
public sealed class Uninstaller(
    IUserEnvironment env,
    Func<string, IReadOnlyList<string>, bool>? startDetached = null,
    int? waitForPid = null)
{
    public UninstallPlan Run(string installDir, string dataDirectory, bool keepData)
    {
        installDir = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        dataDirectory = Path.GetFullPath(dataDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var removed = new List<string>();
        if (env.RemoveFromPath(installDir)) removed.Add("PATH");
        if (env.RemoveUninstallEntry()) removed.Add(Texts.T("cli-reports.uninstaller.uninstallEntry"));
        if (env.RemoveShortcut()) removed.Add(Texts.T("cli-reports.uninstaller.shortcut"));
        if (env.RemoveRunEntry()) removed.Add(Texts.T("cli-reports.uninstaller.runEntry"));
        if (env.RemoveLink(installDir)) removed.Add(Texts.T("cli-reports.uninstaller.link"));
        if (env.RemoveScheduledTask()) removed.Add(Texts.T("cli-reports.uninstaller.scheduledTask"));

        var dataInside = IsInside(dataDirectory, installDir);
        string? note = null;
        var deletes = new List<string>();
        if (keepData && dataInside)
        {
            note = Texts.T("cli-reports.uninstaller.dataInside", ("path", dataDirectory));
        }
        else
        {
            deletes.Add(installDir);
            if (!keepData && !dataInside && Directory.Exists(dataDirectory)) deletes.Add(dataDirectory);
        }

        var scheduled = deletes.Count > 0 && ScheduleRemoval(deletes);
        if (deletes.Count > 0 && !scheduled) note = Texts.T("cli-reports.uninstaller.removeManually", ("path", installDir));
        return new UninstallPlan(removed, scheduled, scheduled && !keepData, note);
    }

    private static bool IsInside(string path, string root) =>
        path.StartsWith(root + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
        || path.Equals(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private bool ScheduleRemoval(IReadOnlyList<string> folders)
    {
        var pid = waitForPid ?? Environment.ProcessId;
        var start = startDetached ?? ((exe, args) => ServerBootstrap.StartDetached(exe, args));
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var script = WindowsScript(pid, folders);
                var file = Path.Combine(Path.GetTempPath(), $"capataz-uninstall-{DateTime.UtcNow.Ticks}.cmd");
                File.WriteAllText(file, script);
                return start("cmd.exe", ["/c", file]);
            }
            return start("/bin/sh", ["-c", UnixScript(pid, folders)]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>cmd script: waits for the pid to leave, removes the folders, then deletes itself.</summary>
    public static string WindowsScript(int pid, IReadOnlyList<string> folders)
    {
        var rd = string.Join("\r\n", folders.Select(f => $"rd /s /q \"{f}\""));
        return "@echo off\r\n:wait\r\n"
            + $"tasklist /fi \"PID eq {pid}\" 2>nul | find \"{pid}\" >nul\r\n"
            + "if not errorlevel 1 (ping -n 2 127.0.0.1 >nul & goto wait)\r\n"
            + rd + "\r\n(goto) 2>nul & del \"%~f0\"\r\n";
    }

    /// <summary>sh command: waits for the pid to leave, then removes the folders.</summary>
    public static string UnixScript(int pid, IReadOnlyList<string> folders) =>
        $"while kill -0 {pid} 2>/dev/null; do sleep 1; done; rm -rf " + string.Join(' ', folders.Select(f => $"'{f.Replace("'", "'\\''")}'"));
}
