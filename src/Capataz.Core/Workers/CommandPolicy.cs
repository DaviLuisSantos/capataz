using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

/// <summary>
/// The commands a run may execute, by how they begin. It is a guard rail, not a sandbox: a listed program can still do
/// whatever it does with its own arguments.
/// </summary>
public sealed partial class CommandPolicy(IReadOnlyList<string> prefixes)
{
    /// <summary>A run that executes nothing.</summary>
    public static CommandPolicy None { get; } = new([]);

    public IReadOnlyList<string> Prefixes { get; } =
        [.. prefixes.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim())];

    /// <summary>
    /// Whether <paramref name="command"/> is one plain command that begins with a listed prefix and names no path outside
    /// the working folder. Anything the shell would expand, chain or redirect is refused whatever the prefix.
    /// </summary>
    public bool Allows(string command)
    {
        // Before the trim: a line break at the end is still a second line.
        if (command.Contains('\n') || command.Contains('\r')) return false;
        var text = command.Trim();
        if (!Prefixes.Any(p => text.Equals(p, StringComparison.Ordinal) || text.StartsWith(p + " ", StringComparison.Ordinal)))
            return false;
        if (ShellSyntax().IsMatch(text)) return false;

        // The shell drops quotes and escapes inside a word, so "."./x is ../x.
        var unquoted = text.Replace("\"", "").Replace("'", "");
        return !new[] { text, unquoted, unquoted.Replace("\\", "") }.Any(t => OutsidePath().IsMatch(t));
    }

    /// <summary>What a refused command answers to the model.</summary>
    public string Refusal => Prefixes.Count == 0
        ? "command not allowed: this job runs no commands."
        : $"command not allowed: {string.Join(", ", Prefixes)} (one plain command, no pipes, redirects, variables or paths outside the folder).";

    /// <summary>The line of the prompt that tells the worker about the policy.</summary>
    public string PromptRule => Prefixes.Count == 0
        ? "- Do not run shell commands, except to list, search and read files inside the working folder if you have no other tool for that."
        : $"- If you have a shell, besides listing, searching and reading files inside the working folder, the only commands you may run begin with: {string.Join(", ", Prefixes)}. One plain command at a time: no pipes, redirects, variables or paths outside the working folder.";

    // PowerShell also reads typographic quotes (U+2018 to U+201F) as quotes.
    [GeneratedRegex(@"[;&|<>`$(){}\x00\u2018-\u201F]")]
    private static partial Regex ShellSyntax();

    // A rooted path or a URL, a drive (v:0 is a stream), the home folder, and a parent folder; also glued to a short option.
    [GeneratedRegex(@"(?:^|[\s""'=,:])[/\\~]|(?:^|[^A-Za-z0-9])[A-Za-z]:(?![0-9])|(?:^|[\s""'=,:/\\])\.\.(?:$|[\s""',:/\\])|(?:^|[\s""'])-[A-Za-z](?:[/\\~]|\.\.)")]
    private static partial Regex OutsidePath();
}
