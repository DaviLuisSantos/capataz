namespace Capataz.Client;

/// <summary>How <c>capataz desktop</c> finds and starts capataz-desktop.exe, which ships next to capataz.exe.</summary>
public static class DesktopLauncher
{
    public const string ExeName = "capataz-desktop.exe";

    /// <summary>The first directory holding <see cref="ExeName"/>, as a full path; null when none does.</summary>
    public static string? Find(IEnumerable<string?> directories, Func<string, bool> exists)
    {
        foreach (var dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var candidate = Path.Combine(dir, ExeName);
            if (exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Arguments for the desktop exe: the capataz executable that should serve (skipped under <c>dotnet</c>, where
    /// the desktop falls back to capataz.exe next to itself), then the pass-through options.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string? capatazExe, string? jobId, string? hotkey, bool tray)
    {
        var args = new List<string>();
        if (!string.IsNullOrEmpty(capatazExe)
            && !string.Equals(Path.GetFileNameWithoutExtension(capatazExe), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("--capataz");
            args.Add(capatazExe);
        }
        if (!string.IsNullOrWhiteSpace(jobId)) { args.Add("--job"); args.Add(jobId); }
        if (!string.IsNullOrWhiteSpace(hotkey)) { args.Add("--hotkey"); args.Add(hotkey); }
        if (tray) args.Add("--tray");
        return args;
    }
}
