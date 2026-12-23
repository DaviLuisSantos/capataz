using System.Text.RegularExpressions;
using Capataz.Client.I18n;

namespace Capataz.Cli;

/// <summary>
/// The sentences the server ends the answer of a merge with when it renamed files or folders of the user (<c>BranchMerger</c>), in
/// the language of the interface.
/// </summary>
public static partial class MergeNotice
{
    /// <summary><paramref name="message"/> with those sentences translated; the rest stays as it came.</summary>
    public static string Translate(string message)
    {
        var said = Sentences().Match(message).Groups["said"].Value;
        return Of(message) is { Length: > 0 } notice ? $"{said} {notice}".TrimStart() : message;
    }

    /// <summary>Only those sentences; empty when there is none.</summary>
    public static string Of(string? message)
    {
        var found = Sentences().Match(message ?? "").Groups;
        return string.Join(" ", new[] { "kept", "failed" }
            .Where(name => found[name].Success)
            .Select(name => Texts.T($"cli-events.merge.{name}", ("files", found[name].Value))));
    }

    [GeneratedRegex(@"^(?<said>.*?)(?: What was there was kept as (?<kept>.*?)\.?)?(?: These could not get their name back: (?<failed>.*?)\.?)?$",
        RegexOptions.Singleline)]
    private static partial Regex Sentences();
}
