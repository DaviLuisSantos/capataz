using System.Text.RegularExpressions;

namespace Capataz.Core.Kinds.Engines;

/// <summary>
/// The pages of a HyperFrames film as they are written, index.html and the scenes it mounts: enough of HTML and CSS to know what
/// a box declares. A selector counts for every element it may match, so a declaration is never missed, only seen too often.
/// </summary>
public sealed class ScenePages
{
    private const string Index = "index.html";
    private const int MaxPages = 60;

    // Linear in the length of the page, which a model wrote.
    private static readonly Regex Token = new(
        """<!--.*?-->|<style\b[^>]*>(?<css>.*?)</style\s*>|<script\b[^>]*>(?<js>.*?)</script\s*>|<(?<close>/?)(?<tag>[a-zA-Z][\w-]*)(?<rest>(?:"[^"]*"|'[^']*'|[^>"'])*)>|(?<text>[^<]+)""",
        RegexOptions.NonBacktracking | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static readonly Regex Attribute = new("""(?<name>[^\s"'=/]+)(?:\s*=\s*(?:"(?<a>[^"]*)"|'(?<b>[^']*)'|(?<c>[^\s"']+)))?""", RegexOptions.NonBacktracking);
    private static readonly Regex Comment = new(@"/\*.*?\*/", RegexOptions.NonBacktracking | RegexOptions.Singleline);
    private static readonly Regex Rule = new(@"(?<selectors>[^{};]+)\{(?<body>[^{}]*)\}", RegexOptions.NonBacktracking);
    private static readonly Regex Import = new(@"@import[^;]*", RegexOptions.NonBacktracking);
    private static readonly Regex Size = new(@"\b(height|width|minHeight|minWidth|inset|cssText)\b", RegexOptions.NonBacktracking);
    private static readonly Regex StyleSize = new(@"\.style\.(height|width|minHeight|minWidth|inset|cssText)\b|setProperty\(\s*[""'](height|width|min-height|min-width|inset)[""']", RegexOptions.NonBacktracking);
    private static readonly Regex Pseudo = new(@":[\w-]+(\([^)]*\))?", RegexOptions.NonBacktracking);
    private static readonly Regex Part = new("""\[(?<attr>[\w-]+)(?:\s*=\s*["']?(?<value>[^"'\]]*)["']?)?\s*\]|(?<kind>[#.]?)(?<name>[\w-]+)""", RegexOptions.NonBacktracking);

    private static readonly HashSet<string> Void = new(StringComparer.OrdinalIgnoreCase)
        { "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr" };

    private readonly List<(string Path, Element Root, List<(string Selector, Dictionary<string, string> Set)> Rules)> _pages = [];
    private readonly List<(string Path, string Text)> _scripts = [];
    private readonly HashSet<string> _linked = [];

    public sealed class Element(string tag, Element? parent)
    {
        public string Tag { get; } = tag.ToLowerInvariant();
        public Element? Parent { get; } = parent;
        public Dictionary<string, string> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<Element> Children { get; } = [];
        public bool HasText { get; set; }
        public string? Id => Attributes.GetValueOrDefault("id");
        public IEnumerable<Element> Below => Children.SelectMany(c => c.Below.Prepend(c));
    }

    public IEnumerable<(string Path, Element Element)> Elements => _pages.SelectMany(p => p.Root.Below.Select(e => (p.Path, e)));

    /// <param name="read">Reads a path relative to the project; null when it does not exist.</param>
    public static async Task<ScenePages> ReadAsync(Func<string, Task<string?>> read)
    {
        var pages = new ScenePages();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Index };
        var queue = new Queue<string>(seen);
        while (queue.TryDequeue(out var path))
        {
            if (await read(path).ConfigureAwait(false) is not { } html)
                continue;
            var root = pages.Add(path, html);
            foreach (var mounted in root.Below.Select(e => e.Attributes.GetValueOrDefault("data-composition-src")).OfType<string>())
            {
                var next = mounted.StartsWith("./", StringComparison.Ordinal) ? mounted[2..] : mounted;
                if (next.Length > 0 && next[0] is not ('/' or '\\') && !next.Contains(':') && !next.Split('/', '\\').Contains("..")
                    && seen.Count < MaxPages && seen.Add(next))
                    queue.Enqueue(next);
            }
        }
        return pages;
    }

    private Element Add(string path, string html)
    {
        var root = new Element("", null);
        var rules = new List<(string, Dictionary<string, string>)>();
        var open = root;
        foreach (Match token in Token.Matches(html))
        {
            if (token.Groups["js"].Success)
            {
                _scripts.Add((path, token.Groups["js"].Value));
            }
            else if (token.Groups["css"].Success)
            {
                if (Import.Matches(Comment.Replace(token.Groups["css"].Value, " ")).Any(i => !IsFont(i.Value)))
                    _linked.Add(path);
                foreach (Match rule in Rule.Matches(Comment.Replace(token.Groups["css"].Value, " ")))
                    rules.AddRange(rule.Groups["selectors"].Value.Split(',').Select(s => (s.Trim(), Declarations(rule.Groups["body"].Value))));
            }
            else if (token.Groups["text"].Success)
            {
                open.HasText |= !string.IsNullOrWhiteSpace(token.Groups["text"].Value);
            }
            else if (token.Groups["tag"] is { Success: true, Value: var tag })
            {
                if (token.Groups["close"].Length > 0)
                {
                    // An end tag nobody opened closes nothing.
                    var match = open;
                    while (match is not null && !match.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase))
                        match = match.Parent;
                    open = match?.Parent ?? open;
                    continue;
                }
                var element = new Element(tag, open);
                foreach (Match a in Attribute.Matches(token.Groups["rest"].Value))
                    element.Attributes.TryAdd(a.Groups["name"].Value, a.Groups["a"].Value + a.Groups["b"].Value + a.Groups["c"].Value);
                open.Children.Add(element);
                if (element.Tag == "link" && (element.Attributes.GetValueOrDefault("rel") ?? "").Contains("stylesheet", StringComparison.OrdinalIgnoreCase)
                    && !IsFont(element.Attributes.GetValueOrDefault("href") ?? ""))
                    _linked.Add(path);
                if (!Void.Contains(tag) && !token.Groups["rest"].Value.EndsWith('/'))
                    open = element;
            }
        }
        _pages.Add((path, root, rules));
        return root;
    }

    /// <summary>
    /// What the rules that may match the element and its style attribute give a property, all of them. The rules of index.html
    /// also reach the scenes, which are mounted in it.
    /// </summary>
    public IReadOnlyList<string> Values(string path, Element element, string property)
    {
        var values = _pages.Where(p => p.Path == path || p.Path == Index).SelectMany(p => p.Rules)
            .Where(r => r.Set.ContainsKey(property) && Matches(r.Selector, element))
            .Select(r => r.Set[property]);
        return Declarations(element.Attributes.GetValueOrDefault("style") ?? "").TryGetValue(property, out var own) ? [.. values, own] : [.. values];
    }

    /// <summary>
    /// Whether something this reader does not follow may give the element a size: a stylesheet the page links, or a script that
    /// names the element and sets one.
    /// </summary>
    public bool MayBeSizedElsewhere(string path, Element element)
    {
        if (_linked.Contains(path) || _linked.Contains(Index))
            return true;
        string[] names = [.. (element.Attributes.GetValueOrDefault("class") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), .. element.Id is { Length: > 0 } id ? [id] : Array.Empty<string>()];
        return names.Length > 0 && _scripts.Where(s => s.Path == path || s.Path == Index).Any(s =>
            (Names(s.Text) && StyleSize.IsMatch(s.Text)) || s.Text.Split(';').Any(statement => Names(statement) && Size.IsMatch(statement)));

        bool Names(string text) => names.Any(n => Regex.IsMatch(text, $@"(?<![\w-]){Regex.Escape(n)}(?![\w-])"));
    }

    // A sheet of typefaces sets no size.
    private static bool IsFont(string address) => address.Contains("fonts.googleapis.com", StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string> Declarations(string body)
    {
        var set = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in body.Split(';'))
            if (line.IndexOf(':') is > 0 and var colon)
                set[line[..colon].Trim()] = line[(colon + 1)..].Replace("!important", "", StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant();
        return set;
    }

    private static bool Matches(string selector, Element element)
    {
        if (selector.Contains("::", StringComparison.Ordinal))
            return false;
        var compounds = Pseudo.Replace(selector, "").Replace('>', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // Only the element itself is compared: what a selector asks of its ancestors may be in index.html, where the scene hangs.
        return compounds.Length > 0 && Fits(compounds[^1], element);
    }

    private static bool Fits(string compound, Element element) => Part.Matches(compound).All(part =>
    {
        if (part.Groups["attr"] is { Success: true, Value: var name })
            return element.Attributes.TryGetValue(name, out var value) && (!part.Groups["value"].Success || value == part.Groups["value"].Value);
        var wanted = part.Groups["name"].Value;
        return part.Groups["kind"].Value switch
        {
            "#" => element.Id == wanted,
            "." => (element.Attributes.GetValueOrDefault("class") ?? "").Split((char[]?)null).Contains(wanted),
            _ => element.Tag.Equals(wanted, StringComparison.OrdinalIgnoreCase),
        };
    });
}
