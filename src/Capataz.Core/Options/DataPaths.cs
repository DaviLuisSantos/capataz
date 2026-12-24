using System.Security.Cryptography;
using System.Text;

namespace Capataz.Core;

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
    /// <summary>When the server last started, in UTC.</summary>
    public string LastStartFile => Path.Combine(Root, "last-start.txt");
    public string ArtifactsDirectory => Path.Combine(Root, "artifacts");

    /// <summary>Git directories of the adopted folders, one per folder.</summary>
    public string FoldersDirectory => Path.Combine(Root, "folders");

    /// <summary>The OpenCode worker's own session database, apart from the user's.</summary>
    public string OpenCodeDatabase => Path.Combine(Root, "opencode", "opencode.db");

    public string WorkerLog(string taskId) => Path.Combine(LogsDirectory, $"{taskId}.jsonl");
    public string WorkerStderrLog(string taskId) => Path.Combine(LogsDirectory, $"{taskId}.stderr.log");
    /// <summary>The tool calls of a job (the key is the job id, or the task id for a task without a job).</summary>
    public string ActivityLog(string jobId) => Path.Combine(LogsDirectory, $"{jobId}.activity.jsonl");
    public string TaskWorktree(string taskId) => Path.Combine(WorktreesDirectory, taskId);
    public string VerifyWorktree(string taskId) => Path.Combine(VerifyDirectory, taskId);

    /// <summary>Reusable worktree of question jobs, one per repository.</summary>
    public string QuestionWorktree(string repoPath)
    {
        var key = Processes.RealPath.Resolve(repoPath).ToLowerInvariant();
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(key));
        return Path.Combine(Root, "qworktrees", Convert.ToHexStringLower(hash)[..12]);
    }

    public static string DefaultRoot()
    {
        // LocalApplicationData is %LOCALAPPDATA% on Windows and $XDG_DATA_HOME or ~/.local/share on Linux.
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        return Path.Combine(baseDir, OperatingSystem.IsWindows() ? "Capataz" : "capataz");
    }
}
