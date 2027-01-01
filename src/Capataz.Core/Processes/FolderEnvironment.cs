using System.Collections.Concurrent;
using System.Diagnostics;

namespace Capataz.Core.Processes;

/// <summary>
/// Variables of a folder: every process started in it or below it gets them, whoever starts it. A worktree has its own port and
/// database this way, in the commands of the worker, in the checks and in the preview.
/// </summary>
public static class FolderEnvironment
{
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Folders =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>False when the folder already has variables: they stay.</summary>
    public static bool TrySet(string folder, IReadOnlyDictionary<string, string> variables) => Folders.TryAdd(Key(folder), variables);

    public static void Remove(string folder) => Folders.TryRemove(Key(folder), out _);

    /// <summary>The variables of the closest folder that has any; null when none has.</summary>
    public static IReadOnlyDictionary<string, string>? For(string? folder)
    {
        if (Folders.IsEmpty || string.IsNullOrEmpty(folder))
            return null;
        for (var at = Key(folder); at is not null; at = Path.GetDirectoryName(at))
            if (Folders.TryGetValue(at, out var variables))
                return variables;
        return null;
    }

    /// <summary>Goes over what the process inherits and over what its caller set.</summary>
    public static void Apply(ProcessStartInfo psi)
    {
        foreach (var (name, value) in For(psi.WorkingDirectory) ?? new Dictionary<string, string>())
            psi.Environment[name] = value;
    }

    private static string Key(string folder) => Path.TrimEndingDirectorySeparator(RealPath.Resolve(folder));
}
