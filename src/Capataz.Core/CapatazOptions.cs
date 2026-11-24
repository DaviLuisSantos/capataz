namespace Capataz.Core;

public sealed class CapatazOptions
{
    public const string Section = "Capataz";

    /// <summary>Overrides the data directory (default: %LOCALAPPDATA%\Capataz or ~/.local/share/capataz).</summary>
    public string? DataDirectory { get; set; }

    public int MaxConcurrency { get; set; } = 2;

    /// <summary>Loopback port the server listens on.</summary>
    public int Port { get; set; } = 5317;

    public string CodexExecutable { get; set; } = "codex";

    /// <summary>Registers the in-process "fake" worker (for local experiments).</summary>
    public bool EnableFakeWorker { get; set; }
}

/// <summary>Layout of the data directory, which always lives outside the target repository.</summary>
public sealed class DataPaths
{
    public DataPaths(string root)
    {
        Directory.CreateDirectory(root);
        // Workers get paths under Root, so it must be the real (non-redirected) location.
        Root = Processes.RealPath.Resolve(root);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(WorktreesDirectory);
        Directory.CreateDirectory(VerifyDirectory);
    }

    public string Root { get; }
    public string DatabasePath => Path.Combine(Root, "capataz.db");
    public string LogsDirectory => Path.Combine(Root, "logs");
    public string WorktreesDirectory => Path.Combine(Root, "worktrees");
    public string VerifyDirectory => Path.Combine(Root, "verify");

    public string WorkerLog(string taskId) => Path.Combine(LogsDirectory, $"{taskId}.jsonl");
    public string WorkerStderrLog(string taskId) => Path.Combine(LogsDirectory, $"{taskId}.stderr.log");
    public string TaskWorktree(string taskId) => Path.Combine(WorktreesDirectory, taskId);
    public string VerifyWorktree(string taskId) => Path.Combine(VerifyDirectory, taskId);

    public static string DefaultRoot()
    {
        // LocalApplicationData is %LOCALAPPDATA% on Windows and $XDG_DATA_HOME or ~/.local/share on Linux.
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        return Path.Combine(baseDir, OperatingSystem.IsWindows() ? "Capataz" : "capataz");
    }
}
