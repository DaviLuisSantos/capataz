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
        string worktree, string command, IReadOnlyList<(string Lockfile, string Command)>? rules = null)
    {
        if (!UsesNode().IsMatch(command) || AlreadyInstalls().IsMatch(command))
            return [];
        var result = new List<(string, string)>();
        Search(worktree, "", 0, rules ?? DefaultRules, result);
        return result;
    }

    private static void Search(
        string worktree, string relative, int depth,
        IReadOnlyList<(string Lockfile, string Command)> rules, List<(string, string)> result)
    {
        var folder = Path.Combine(worktree, relative);
        var rule = rules.FirstOrDefault(r => File.Exists(Path.Combine(folder, r.Lockfile)));
        if (rule.Command is not null)
        {
            result.Add((relative, rule.Command));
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
