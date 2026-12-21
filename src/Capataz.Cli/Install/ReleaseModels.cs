using System.Globalization;
using System.Reflection;

namespace Capataz.Cli.Install;

public sealed record ReleaseAsset(string Name, string Rid, string Sha256, string? DownloadUrl);

public sealed record ReleaseInfo(string Version, string Tag, string Channel, IReadOnlyList<ReleaseAsset> Assets);

public static class UpdateChannel
{
    public const string Stable = "stable", Beta = "beta";

    public static string Normalize(string? channel) =>
        string.Equals(channel?.Trim(), Stable, StringComparison.OrdinalIgnoreCase) ? Stable : Beta;
}

/// <summary>A parsed SemVer 2.0 version (build metadata is dropped).</summary>
public sealed record SemVersion(int Major, int Minor, int Patch, IReadOnlyList<string> PreRelease)
{
    public static bool TryParse(string? s, out SemVersion version)
    {
        version = new SemVersion(0, 0, 0, []);
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        string[] pre = [];
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            var tail = s[(dash + 1)..];
            if (tail.Length == 0) return false;
            pre = tail.Split('.');
            if (pre.Any(p => p.Length == 0)) return false;
            s = s[..dash];
        }
        var parts = s.Split('.');
        if (parts.Length != 3) return false;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ma) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var mi) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var pa)) return false;
        version = new SemVersion(ma, mi, pa, pre);
        return true;
    }

    /// <summary>Compares by SemVer precedence; an unparsable version sorts below any valid one.</summary>
    public static int Compare(string a, string b)
    {
        var okA = TryParse(a, out var va);
        var okB = TryParse(b, out var vb);
        if (!okA || !okB) return okA == okB ? string.CompareOrdinal(a, b) : okA ? 1 : -1;
        return Compare(va, vb);
    }

    public static int Compare(SemVersion a, SemVersion b)
    {
        var c = a.Major.CompareTo(b.Major);
        if (c != 0) return c;
        c = a.Minor.CompareTo(b.Minor);
        if (c != 0) return c;
        c = a.Patch.CompareTo(b.Patch);
        if (c != 0) return c;
        if (a.PreRelease.Count == 0 || b.PreRelease.Count == 0)
            return b.PreRelease.Count.CompareTo(a.PreRelease.Count); // no pre-release wins
        for (var i = 0; i < Math.Min(a.PreRelease.Count, b.PreRelease.Count); i++)
        {
            var x = a.PreRelease[i];
            var y = b.PreRelease[i];
            var xn = long.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var nx);
            var yn = long.TryParse(y, NumberStyles.None, CultureInfo.InvariantCulture, out var ny);
            c = xn && yn ? nx.CompareTo(ny) : xn ? -1 : yn ? 1 : string.CompareOrdinal(x, y);
            if (c != 0) return c;
        }
        return a.PreRelease.Count.CompareTo(b.PreRelease.Count);
    }
}

public static class CurrentVersion
{
    /// <summary>The running assembly's InformationalVersion without the "+commit" suffix.</summary>
    public static string Get()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(CurrentVersion).Assembly;
        var v = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? asm.GetName().Version?.ToString() ?? "0.0.0";
        var plus = v.IndexOf('+');
        return plus >= 0 ? v[..plus] : v;
    }
}
