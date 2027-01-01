using Capataz.Core.Config;

namespace Capataz.Core.Privacy;

public static class PrivacyLevels
{
    public const string Any = "any", NoTraining = "no-training", Local = "local";
}

/// <summary>
/// What limits where the content of one repository may go: the configuration and the <c>privacy</c> section of its
/// <c>.capataz.json</c>. A provider is refused when any of them refuses it, so neither loosens the other.
/// </summary>
public sealed class PrivacyRules
{
    private readonly CapatazOptions _options;
    private readonly string _level;
    private readonly IReadOnlyList<string>? _only;

    private PrivacyRules(CapatazOptions options, string level, IReadOnlyList<string>? only) =>
        (_options, _level, _only) = (options, level, only);

    /// <summary>Some provider may be refused.</summary>
    public bool Restricted => _level != PrivacyLevels.Any || _only is not null;

    /// <param name="repoPath">The repository, or any folder inside it or worktree of it; null or empty = a chat outside a repository.</param>
    public static PrivacyRules For(CapatazOptions options, string? repoPath)
    {
        var level = Normalize(options.Privacy.Default);
        IReadOnlyList<string>? only = null;
        if (!string.IsNullOrWhiteSpace(repoPath))
        {
            var folders = Folders(repoPath);
            if (Listed(options.Privacy.LocalOnlyRepos, folders))
                level = PrivacyLevels.Local;
            else if (Listed(options.Privacy.NoTrainingRepos, folders))
                level = Stricter(level, PrivacyLevels.NoTraining);
            foreach (var folder in folders)
            {
                RepoPrivacy? own;
                try
                {
                    own = RepoConfig.Load(folder)?.Privacy;
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    // What the file asks for cannot be read, and it may be a limit.
                    level = PrivacyLevels.Local;
                    continue;
                }
                if (own is null)
                    continue;
                level = Stricter(level, Normalize(own.Level));
                if (own.Providers is { } named)
                    only = only is null ? named : [.. only.Intersect(named, StringComparer.OrdinalIgnoreCase)];
            }
        }
        return new PrivacyRules(options, level, only);
    }

    /// <summary>Some repository may be limited by the configuration, so a call that does not say its repository is not safe.</summary>
    public static bool AnyIn(CapatazOptions options) => Normalize(options.Privacy.Default) != PrivacyLevels.Any
        || options.Privacy.LocalOnlyRepos.Count > 0 || options.Privacy.NoTrainingRepos.Count > 0;

    /// <summary>Why the provider may not receive the content; null when it may.</summary>
    /// <param name="choosing">See <see cref="ProviderDataPolicies.Of"/>.</param>
    public string? Refusal(string provider, string? model, bool choosing)
    {
        if (!Restricted)
            return null;
        if (_only is not null && !ProviderDataPolicies.Stated(_only, [provider], model, choosing))
            return $"{DataScope.RefusalStart}'{provider}' is not in the provider list of this repository ({RepoConfig.FileName}).";
        var use = ProviderDataPolicies.Of(provider, model, _options, choosing).Use;
        var allowed = _level switch
        {
            PrivacyLevels.Any => true,
            PrivacyLevels.NoTraining => use is DataUse.NoTraining or DataUse.Local,
            _ => use == DataUse.Local,
        };
        return allowed ? null : $"{DataScope.RefusalStart}'{provider}' may not receive this repository (level {_level}): {Why(use, _level)}.";
    }

    private static string Why(DataUse use, string level) => level == PrivacyLevels.Local
        ? use == DataUse.Unknown ? "nothing says it runs only on this machine; state it in Privacy:LocalProviders if it does" : "it is not on this machine"
        : use switch
    {
        DataUse.Trains => "it may train on what it receives",
        DataUse.AccountSetting => "whether it trains depends on your account; state it in Privacy:NoTrainingProviders if it does not",
        _ => "its data policy is not known; state it in Privacy:NoTrainingProviders if it does not train",
    };

    /// <summary>A level written wrong is the strictest one: a typo must not send the code out.</summary>
    private static string Normalize(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        null or "" or PrivacyLevels.Any => PrivacyLevels.Any,
        PrivacyLevels.NoTraining => PrivacyLevels.NoTraining,
        _ => PrivacyLevels.Local,
    };

    private static string Stricter(string a, string b) =>
        a == PrivacyLevels.Local || b == PrivacyLevels.Local ? PrivacyLevels.Local
        : a == PrivacyLevels.NoTraining || b == PrivacyLevels.NoTraining ? PrivacyLevels.NoTraining
        : PrivacyLevels.Any;

    /// <summary>The root of the checkout of <paramref name="path"/> and, for a worktree, the one of the repository it belongs to.</summary>
    private static IReadOnlyList<string> Folders(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (var dir = new DirectoryInfo(full); dir is not null; dir = dir.Parent)
        {
            var git = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(git))
                return [dir.FullName];
            if (!File.Exists(git))
                continue;
            // "gitdir: <repository>/.git/worktrees/<name>"
            var target = File.ReadLines(git).FirstOrDefault()?.Split(':', 2) is [_, var value] ? value.Trim() : "";
            var common = target.Length == 0 ? null : new DirectoryInfo(Path.GetFullPath(target, dir.FullName)).Parent?.Parent;
            return common is { Name: ".git", Parent: { } main } ? [dir.FullName, main.FullName] : [dir.FullName];
        }
        return [full];
    }

    private static bool Listed(IEnumerable<string> entries, IReadOnlyList<string> folders) => entries
        .Select(e => Path.TrimEndingDirectorySeparator(e?.Trim() ?? ""))
        .Where(e => e.Length > 0)
        .Any(e => folders.Any(folder => Path.IsPathFullyQualified(e)
            ? Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(e)), folder)
            : Is(e, Path.GetFileName(folder))));

    private static bool Contains(string parent, string folder) =>
        Is(parent, folder) || folder.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static bool Is(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
