using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Capataz.Tests.Support;

/// <summary>
/// The tests create bare repositories and run git inside them. An environment with
/// <c>safe.bareRepository=explicit</c> (agent sandboxes set it) would fail them for a reason unrelated to the code.
/// </summary>
internal static class HermeticGitConfig
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Read by `capataz mcp` as the origin of a job: a run from inside Claude Code would otherwise leak its session.
        Environment.SetEnvironmentVariable("CLAUDE_CODE_SESSION_ID", null);
        Environment.SetEnvironmentVariable("GIT_CONFIG_PARAMETERS", null);
        Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "3");
        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "safe.bareRepository");
        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", "all");
        // Throwaway repositories: no extra process after each commit to maintain them, and no flush to disk.
        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_1", "maintenance.auto");
        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_1", "false");
        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_2", "core.fsync");
        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_2", "none");
        UseRealGit();
        // A process started in the background by a shell ignores Ctrl+C and passes that on to its children, which would
        // then sit out the whole grace of every test that interrupts one.
        if (OperatingSystem.IsWindows())
            SetConsoleCtrlHandler(IntPtr.Zero, false);
    }

    /// <summary>
    /// The git.exe that Git for Windows puts on PATH (<c>cmd\git.exe</c>) is a launcher that starts the real one: two
    /// processes per call, and the suite makes thousands. Puts the real one first.
    /// </summary>
    private static void UseRealGit()
    {
        if (!OperatingSystem.IsWindows() || Capataz.Core.Processes.ExecutableResolver.Resolve("git") is not { } launcher)
            return;
        var folder = Path.GetDirectoryName(launcher)!;
        if (!string.Equals(Path.GetFileName(folder), "cmd", StringComparison.OrdinalIgnoreCase))
            return;
        foreach (var system in new[] { "ucrt64", "mingw64", "clangarm64" })
        {
            var real = Path.Combine(Path.GetDirectoryName(folder)!, system, "bin");
            if (!File.Exists(Path.Combine(real, "git.exe")))
                continue;
            Environment.SetEnvironmentVariable("PATH", real + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
            return;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(IntPtr handler, [MarshalAs(UnmanagedType.Bool)] bool add);
}
