using System.Text;
using System.Text.RegularExpressions;
using Capataz.Core.Contracts;

namespace Capataz.Core.Jobs;

/// <summary>A skill of the repository, as its SKILL.md declares it.</summary>
/// <param name="Path">Relative to the repository root, with forward slashes.</param>
public sealed record RepoSkill(string Name, string Description, string Path);

/// <summary>What a repository keeps for agents: its guide and the list of its skills.</summary>
public sealed record RepoStandards(string? Guide, string? GuideFile, IReadOnlyList<RepoSkill> Skills);

/// <summary>
/// Reads <c>AGENTS.md</c> (or <c>CLAUDE.md</c>) and <c>.agents/skills/*/SKILL.md</c> of a repository. A file that a link
/// takes outside the repository is not read, and a file that cannot be read is left out.
/// </summary>
public static partial class RepoStandardsLoader
{
    private static readonly string[] GuideFiles = ["AGENTS.md", "CLAUDE.md"];
    private const int MaxFrontmatterChars = 8000;
    private const int MaxDescriptionChars = 1024;
    private const int MinSharedWords = 2;

    /// <summary>Words of three letters or more, without accents, that say nothing about what a skill is for.</summary>
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "add", "all", "and", "any", "are", "but", "can", "did", "fix", "for", "get", "has", "her", "his", "how", "its", "let",
        "may", "new", "not", "now", "off", "old", "one", "our", "out", "run", "see", "set", "the", "too", "two", "use", "via",
        "was", "way", "who", "why", "yes", "you",
        "aos", "com", "das", "dos", "ela", "ele", "era", "foi", "sao", "mas", "meu", "nao", "nas", "nem", "nos", "por", "que",
        "sem", "ser", "seu", "sua", "tem", "ter", "uma", "uns", "vai", "ver",
        "about", "after", "also", "asks", "been", "before", "both", "code", "does", "each", "file", "files", "from", "have",
        "into", "like", "make", "more", "must", "need", "needs", "only", "other", "over", "project", "should", "skill",
        "some", "such", "than", "that", "their", "them", "then", "there", "these", "they", "this", "those", "used", "user",
        "uses", "using", "want", "wants", "what", "when", "where", "which", "will", "with", "work", "your",
        "antes", "aqui", "arquivo", "arquivos", "cada", "codigo", "como", "depois", "deve", "essa", "esse", "esta", "este",
        "fazer", "isso", "mais", "mesmo", "muito", "onde", "para", "pela", "pelas", "pelo", "pelos", "pede", "projeto",
        "quando", "quer", "sempre", "sobre", "tambem", "todo", "todos", "usar", "usado", "usuario", "voce",
    };

    /// <summary>Null when the option is off or the repository has neither a guide nor a skill.</summary>
    public static RepoStandards? Load(string repoDir, RepoStandardsOptions o)
    {
        if (!o.Enabled || string.IsNullOrWhiteSpace(repoDir) || !Directory.Exists(repoDir))
            return null;
        var root = System.IO.Path.GetFullPath(repoDir);

        string? guide = null, guideFile = null;
        foreach (var name in GuideFiles)
        {
            if (Read(root, name, o.MaxGuideChars) is { } text && !string.IsNullOrWhiteSpace(text))
            {
                (guide, guideFile) = (text.TrimEnd(), name);
                break;
            }
        }

        var skills = Skills(root, o.MaxSkills);
        return guide is null && skills.Count == 0 ? null : new RepoStandards(guide, guideFile, skills);
    }

    /// <summary>The guide and the list of skills, without their bodies: the same text for every job of one commit.</summary>
    public static string? Catalog(RepoStandards s)
    {
        if (s.Guide is null && s.Skills.Count == 0)
            return null;
        var sb = new StringBuilder();
        sb.AppendLine("## Repository standards");
        if (s.Guide is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"### Guide of the repository ({s.GuideFile})");
            sb.AppendLine(s.Guide);
        }
        if (s.Skills.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Skills of the repository");
            sb.AppendLine("When the task matches the description of a skill below, read its SKILL.md and follow it.");
            foreach (var skill in s.Skills)
                sb.AppendLine($"- {skill.Name}: {skill.Description} ({skill.Path})");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// The bodies of the skills the request names, or shares at least two meaningful words of the description with, best
    /// match first; null when none matches.
    /// </summary>
    public static string? Matching(string repoDir, RepoStandards s, string request, RepoStandardsOptions o)
    {
        if (s.Skills.Count == 0 || o.MaxInjectedSkills <= 0 || string.IsNullOrWhiteSpace(request))
            return null;
        var root = System.IO.Path.GetFullPath(repoDir);
        var asked = Words(request);

        var matches = s.Skills
            .Select(skill =>
            {
                var named = Regex.IsMatch(request, $@"(?<![\w-]){Regex.Escape(skill.Name)}(?![\w-])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                var shared = Words(skill.Description).Count(asked.Contains);
                return (Skill: skill, Named: named, Shared: shared);
            })
            .Where(m => m.Named || m.Shared >= MinSharedWords)
            .OrderByDescending(m => m.Named)
            .ThenByDescending(m => m.Shared)
            .ThenBy(m => m.Skill.Name, StringComparer.Ordinal);

        var sb = new StringBuilder();
        var count = 0;
        foreach (var match in matches)
        {
            if (Read(root, match.Skill.Path, MaxFrontmatterChars + o.MaxSkillBodyChars) is not { } text)
                continue;
            var body = Cut(Split(text).Body.Trim(), o.MaxSkillBodyChars);
            if (body.Length == 0)
                continue;
            sb.AppendLine();
            sb.AppendLine($"## Skill: {match.Skill.Name} ({match.Skill.Path})");
            sb.AppendLine(body);
            if (++count >= o.MaxInjectedSkills)
                break;
        }
        return count == 0 ? null : sb.ToString().Trim();
    }

    private static List<RepoSkill> Skills(string root, int max)
    {
        var found = new List<RepoSkill>();
        var dir = System.IO.Path.Combine(root, ".agents", "skills");
        string[] folders;
        try
        {
            if (!Directory.Exists(dir))
                return found;
            folders = Directory.GetDirectories(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return found;
        }

        foreach (var folder in folders)
        {
            var id = System.IO.Path.GetFileName(folder);
            var path = $".agents/skills/{id}/SKILL.md";
            if (Read(root, path, MaxFrontmatterChars) is not { } text)
                continue;
            var fields = Fields(Split(text).Frontmatter);
            var description = OneLine(fields.GetValueOrDefault("description"));
            if (description.Length == 0)
                continue;
            var name = OneLine(fields.GetValueOrDefault("name"));
            found.Add(new RepoSkill(name.Length == 0 ? id : name, Cut(description, MaxDescriptionChars), path));
        }

        return [.. found.OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Path, StringComparer.Ordinal).Take(Math.Max(0, max))];
    }

    /// <summary>The first <paramref name="maxChars"/> characters of a file of the repository, with LF line ends.</summary>
    private static string? Read(string root, string relative, int maxChars)
    {
        try
        {
            var path = root;
            foreach (var part in relative.Split('/'))
            {
                path = System.IO.Path.Combine(path, part);
                FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
                if (!info.Exists)
                    return null;
                if (info.LinkTarget is not null
                    && (info.ResolveLinkTarget(returnFinalTarget: true) is not { } target || !IsInside(root, target.FullName)))
                    return null;
            }

            using var reader = new StreamReader(path);
            var buffer = new char[Math.Max(0, maxChars)];
            var read = reader.ReadBlock(buffer, 0, buffer.Length);
            if (read > 0 && char.IsHighSurrogate(buffer[read - 1]))
                read--;
            return new string(buffer, 0, read).Replace("\r\n", "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsInside(string root, string path)
    {
        var relative = System.IO.Path.GetRelativePath(root, path);
        return !System.IO.Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static (string[] Frontmatter, string Body) Split(string text)
    {
        var lines = text.Split('\n');
        if (lines[0].TrimEnd() != "---")
            return ([], text);
        var end = Array.FindIndex(lines, 1, l => l.TrimEnd() == "---");
        return end < 0 ? ([], text) : (lines[1..end], string.Join('\n', lines[(end + 1)..]));
    }

    /// <summary>
    /// The top-level <c>key: value</c> pairs of a frontmatter. Not a YAML parser: a value may be quoted, hold a colon,
    /// go on in indented lines or be a <c>|</c> or <c>&gt;</c> block.
    /// </summary>
    private static Dictionary<string, string> Fields(string[] lines)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Length; i++)
        {
            if (TopLevelKey().Match(lines[i]) is not { Success: true } match)
                continue;
            var value = match.Groups[2].Value.Trim();
            var more = new List<string>();
            while (i + 1 < lines.Length && (lines[i + 1].Length == 0 || char.IsWhiteSpace(lines[i + 1][0])))
                more.Add(lines[++i].Trim());

            if (value.Length > 0 && value[0] is '|' or '>')
                value = string.Join(value[0] == '|' ? "\n" : " ", more).Trim();
            else
                value = Unquote(string.Join(' ', more.Prepend(value)).Trim());
            fields[match.Groups[1].Value] = value;
        }
        return fields;
    }

    private static string Unquote(string value) => value switch
    {
        ['"', .. var inner, '"'] => inner.Replace("\\\"", "\"").Replace("\\\\", "\\"),
        ['\'', .. var inner, '\''] => inner.Replace("''", "'"),
        _ => value,
    };

    private static string OneLine(string? value) =>
        value is null ? "" : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Cut(string text, int max) =>
        text.Length <= max ? text : text[..(max > 0 && char.IsHighSurrogate(text[max - 1]) ? max - 1 : Math.Max(0, max))];

    private static HashSet<string> Words(string text) =>
        Word().Matches(AccentFolding.Fold(text)).Select(m => m.Value.ToLowerInvariant())
            .Where(w => w.Any(char.IsLetter) && !StopWords.Contains(w)).ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex(@"^([A-Za-z0-9_-]+):(?:\s+(.*))?$")]
    private static partial Regex TopLevelKey();

    // Three characters, so that acronyms count: sql, api, mcp, a2a.
    [GeneratedRegex(@"[\p{L}\p{N}]{3,}")]
    private static partial Regex Word();
}
