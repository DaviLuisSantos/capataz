using System.Text.RegularExpressions;

namespace Capataz.Core.Verification;

/// <summary>
/// The verification worktree is a clean checkout, without the ignored dependency folders (node_modules). This plans the
/// install that has to run before the test command.
/// </summary>
public static partial class DependencyInstall
{
    private const int MaxDepth = 3;

    /// <summary>
    /// The first lockfile found in a folder wins. The commands ask for dev dependencies, where test runners live: with
    /// NODE_ENV=production they would be left out.
    /// </summary>
    public static IReadOnlyList<(string Lockfile, string Command)> DefaultRules { get; } =
    [
        ("package-lock.json", "npm ci --include=dev --no-audit --no-fund"),
        ("pnpm-lock.yaml", "pnpm install --frozen-lockfile --prod=false"),
        ("yarn.lock", "yarn install --frozen-lockfile --production=false"),
    ];

    [GeneratedRegex(@"\b(npm|npx|pnpm|yarn|node)\b", RegexOptions.IgnoreCase)]
    private static partial Regex UsesNode();

    [GeneratedRegex(@"\b(npm\s+(ci|install|i)|pnpm\s+(install|i)|yarn\s+install)(?![\w-])", RegexOptions.IgnoreCase)]
    private static partial Regex AlreadyInstalls();

    /// <summary>
    /// Folders (relative, "" = root) and the install command of each. Empty when <paramref name="command"/> does not use
    /// Node or already installs. A lockfile at the root covers the whole project; without one, subfolders are searched.
    /// </summary>
    public static IReadOnlyList<(string Directory, string Command)> Plan(
        string worktree, string command, IReadOnlyList<(string Lockfile, string Command)>? rules = null) =>
        PlanSteps(worktree, command, rules).Select(s => (s.Directory, s.Command)).ToList();

    /// <summary>One install to run: the folder (relative, "" = root), its command and the lockfile that chose it.</summary>
    public sealed record InstallStep(string Directory, string Command, string Lockfile);

    /// <summary><see cref="Plan"/> that also says which lockfile each step came from.</summary>
    public static IReadOnlyList<InstallStep> PlanSteps(
        string worktree, string command, IReadOnlyList<(string Lockfile, string Command)>? rules = null)
    {
        if (!UsesNode().IsMatch(command) || AlreadyInstalls().IsMatch(command))
            return [];
        var result = new List<InstallStep>();
        Search(worktree, "", 0, rules ?? DefaultRules, result);
        return result;
    }

    /// <summary>Folder, inside a persistent worktree, that keeps what each install was done from.</summary>
    public const string StampFolder = ".capataz-deps";

    /// <summary>SHA-256 of the step's lockfile and install command: what an install was done from.</summary>
    public static string Fingerprint(string worktree, InstallStep step)
    {
        var lockfile = Path.Combine(worktree, step.Directory, step.Lockfile);
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        sha.AppendData(System.Text.Encoding.UTF8.GetBytes(step.Command + "\n"));
        sha.AppendData(File.ReadAllBytes(lockfile));
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static string StampPath(string worktree, InstallStep step) =>
        Path.Combine(worktree, StampFolder, (step.Directory.Length == 0 ? "_root" : step.Directory.Replace('/', '_')) + ".sha256");

    /// <summary>
    /// True when the step was installed in this persistent worktree from the very same lockfile (and command) and its
    /// <c>node_modules</c> is still there: the install can be skipped.
    /// </summary>
    public static bool IsUpToDate(string worktree, InstallStep step)
    {
        try
        {
            var stamp = StampPath(worktree, step);
            return File.Exists(stamp)
                && Directory.Exists(Path.Combine(worktree, step.Directory, "node_modules"))
                && string.Equals(File.ReadAllText(stamp).Trim(), Fingerprint(worktree, step), StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Records that <paramref name="step"/> was installed from the current lockfile.</summary>
    public static void WriteStamp(string worktree, InstallStep step)
    {
        var stamp = StampPath(worktree, step);
        Directory.CreateDirectory(Path.GetDirectoryName(stamp)!);
        File.WriteAllText(stamp, Fingerprint(worktree, step));
    }

    /// <summary>Forgets the stamp: an install that starts (or fails) must not leave the old one behind.</summary>
    public static void ClearStamp(string worktree, InstallStep step)
    {
        try
        {
            File.Delete(StampPath(worktree, step));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A stamp that stays is wrong at worst for one skipped install; IsUpToDate re-checks the lockfile anyway.
        }
    }

    private static void Search(
        string worktree, string relative, int depth,
        IReadOnlyList<(string Lockfile, string Command)> rules, List<InstallStep> result)
    {
        var folder = Path.Combine(worktree, relative);
        var rule = rules.FirstOrDefault(r => File.Exists(Path.Combine(folder, r.Lockfile)));
        if (rule.Command is not null)
        {
            result.Add(new InstallStep(relative, rule.Command, rule.Lockfile));
            return;
        }
        if (depth == MaxDepth)
            return;
        foreach (var child in System.IO.Directory.EnumerateDirectories(folder).Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(child);
            if (name.StartsWith('.') || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                continue;
            Search(worktree, relative.Length == 0 ? name : $"{relative}/{name}", depth + 1, rules, result);
        }
    }
}
