using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Capataz.Cli.Install;

/// <summary>
/// Keeps the <c>Capataz</c> scheduled task (logon trigger that starts <c>capataz serve</c>) pointing at the install folder in
/// use. Older installs lived in <c>%LOCALAPPDATA%\Capataz\bin</c>; the update publishes to the install folder
/// (<c>%LOCALAPPDATA%\Programs\Capataz</c> by default), so a task left on the old path brings back the old binary at the
/// next logon. The server calls <see cref="Sync"/> at boot: it only edits a task that already exists, never creates one.
/// </summary>
public static partial class StartupTask
{
    public const string TaskName = "Capataz";

    /// <summary>What a task action runs: the program and its arguments.</summary>
    public sealed record Action(string Path, string Arguments);

    [GeneratedRegex("""(?:"(?<p>[^"]*[\\/]capataz\.exe)")|(?<p>[^\s"]*[\\/]capataz\.exe)(?=\s|$)""", RegexOptions.IgnoreCase)]
    private static partial Regex CapatazExe();

    /// <summary>
    /// The action rewritten to run <paramref name="exe"/> where it ran another <c>capataz.exe</c>, either as the program
    /// itself or inside the arguments (<c>conhost.exe --headless "…\capataz.exe" serve</c>); null when the action does not
    /// run <c>capataz.exe</c> or already runs <paramref name="exe"/>. Environment variables in the old path are expanded
    /// before comparing.
    /// </summary>
    public static Action? Retarget(Action action, string exe)
    {
        var path = action.Path.Trim().Trim('"');
        if (Path.GetFileName(path).Equals("capataz.exe", StringComparison.OrdinalIgnoreCase))
            return SamePath(path, exe) ? null : action with { Path = exe };

        var match = CapatazExe().Match(action.Arguments);
        if (!match.Success || SamePath(match.Groups["p"].Value, exe))
            return null;
        var arguments = action.Arguments[..match.Index] + $"\"{exe}\"" + action.Arguments[(match.Index + match.Length)..];
        return action with { Arguments = arguments };
    }

    /// <summary>
    /// Points the existing <c>Capataz</c> task at <paramref name="exe"/> when the running binary is the one in
    /// <paramref name="installDir"/> (a build run from a checkout never takes the task). Returns the old command when the
    /// task was changed, null otherwise. Best effort: a missing task, another OS or a refused update change nothing.
    /// </summary>
    public static string? Sync(string? exe, string? installDir)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(exe) || string.IsNullOrWhiteSpace(installDir)
            || !SamePath(Path.GetDirectoryName(exe) ?? "", installDir))
            return null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return null;
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            dynamic folder = service.GetFolder("\\");
            dynamic task;
            try { task = folder.GetTask(TaskName); }
            catch (Exception ex) when (ex is COMException or FileNotFoundException) { return null; }

            dynamic definition = task.Definition;
            string? old = null;
            dynamic actions = definition.Actions;
            int count = actions.Count;
            for (var i = 1; i <= count; i++) // IActionCollection is 1-based
            {
                dynamic action = actions.Item(i);
                if ((int)action.Type != 0) continue; // TASK_ACTION_EXEC
                var current = new Action((string?)action.Path ?? "", (string?)action.Arguments ?? "");
                if (Retarget(current, exe) is not { } updated) continue;
                old ??= $"{current.Path} {current.Arguments}".Trim();
                action.Path = updated.Path;
                action.Arguments = updated.Arguments;
            }
            if (old is null) return null;

            const int CreateOrUpdate = 6, InteractiveToken = 3;
            int logonType = (int)definition.Principal.LogonType;
            folder.RegisterTaskDefinition(TaskName, definition, CreateOrUpdate, null, null,
                logonType == 0 ? InteractiveToken : logonType);
            return old;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidCastException
                                       or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return null;
        }
    }

    /// <summary>Deletes the <c>Capataz</c> task (uninstall); false when there is none or it cannot be deleted.</summary>
    public static bool Delete()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return false;
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            dynamic folder = service.GetFolder("\\");
            try { folder.GetTask(TaskName); }
            catch (Exception ex) when (ex is COMException or FileNotFoundException) { return false; }
            folder.DeleteTask(TaskName, 0);
            return true;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidCastException
                                       or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return false;
        }
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(a))),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(b))),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
