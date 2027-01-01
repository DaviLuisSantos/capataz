using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Capataz.Core.Verification;

/// <summary>What a failed build or test said, without what changes from one run to the next.</summary>
/// <param name="FailureCount">Tests that failed, when the output has their total; else the number of different failure lines.</param>
/// <param name="Signatures">The different failure lines, normalized, in order.</param>
/// <param name="DigestHash">The same for two runs that failed the same way.</param>
public sealed record FailureSignatureSet(int FailureCount, IReadOnlyList<string> Signatures, string DigestHash)
{
    /// <summary>The compiler refused the code, so no test ran.</summary>
    public bool IsBuild { get; init; }

    /// <summary><see cref="FailureCount"/> comes from the total the test runner printed.</summary>
    public bool HasTotal { get; init; }

    /// <summary>
    /// Fewer failures of the same nature, or tests that fail where the code did not compile. An output nothing was read from
    /// compares with none.
    /// </summary>
    public bool IsStrictlyBetterThan(FailureSignatureSet other)
    {
        if (Signatures.Count == 0 || other.Signatures.Count == 0)
            return false;
        if (IsBuild != other.IsBuild)
            return other.IsBuild;
        return HasTotal == other.HasTotal
            ? FailureCount < other.FailureCount
            : Signatures.Count < other.Signatures.Count;
    }

    internal string Describe() => IsBuild ? $"{FailureCount} build error(s)" : $"{FailureCount} failure(s)";
}

/// <summary>Reads the failures of a build or test output, so two runs can be compared.</summary>
public static partial class FailureFingerprint
{
    public static FailureSignatureSet Extract(IReadOnlyList<string> outputLines)
    {
        var failures = outputLines.Where(FailureDigest.IsFailure).ToList();
        var build = failures.Where(l => BuildError().IsMatch(l)).ToList();
        // A test that failed before the build broke, in another project, says nothing about the code that does not compile.
        var signatures = (build.Count > 0 ? build : failures)
            .Select(Normalize).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        int? total = null;
        if (build.Count == 0)
            foreach (var line in outputLines)
                if (Total().Match(line) is { Success: true } m && int.TryParse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, out var n))
                    total = (total ?? 0) + n;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', signatures.Order(StringComparer.Ordinal)))))[..12];
        return new FailureSignatureSet(total is > 0 ? total.Value : signatures.Count, signatures, hash)
        {
            IsBuild = build.Count > 0,
            HasTotal = total is > 0,
        };
    }

    private static string Normalize(string line)
    {
        line = Timestamp().Replace(line, "<time>");
        line = Folder().Replace(line, "");
        line = Position().Replace(line, "");
        line = Address().Replace(line, "0x");
        line = Duration().Replace(line, "");
        return Spaces().Replace(line, " ").Trim();
    }

    [GeneratedRegex(@"\berror\s+(?!NU|MSB4181)[A-Z]{1,6}\d+\s*:|\berror\[E\d+\]")]
    private static partial Regex BuildError();

    // dotnet test ("Failed:     2, Passed:"); jest, vitest and pytest ("Tests  2 failed", "2 failed, 3 passed").
    [GeneratedRegex(@"\bFailed:\s*(\d+),|^(?!.*\b(?:Test Files|Test Suites)\b).*?\b(\d+) failed\b")]
    private static partial Regex Total();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:[.,]\d+)?(?:Z|[+-]\d{2}:?\d{2})?")]
    private static partial Regex Timestamp();

    /// <summary>The folders of an absolute path: the file name stays.</summary>
    [GeneratedRegex(@"(?:\b[A-Za-z]:[\\/]|(?<![\w.])/)(?:[^\\/:*?""<>|\r\n()\[\]]+[\\/])+")]
    private static partial Regex Folder();

    [GeneratedRegex(@"\(\d+(?:,\d+)*\)|:line \d+|(?<=\.\w{1,5}):\d+(?::\d+)?")]
    private static partial Regex Position();

    [GeneratedRegex(@"0x[0-9A-Fa-f]+")]
    private static partial Regex Address();

    [GeneratedRegex(@"\[?<?\s?\b\d+(?:[.,]\d+)?\s?m?s\b\]?")]
    private static partial Regex Duration();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
