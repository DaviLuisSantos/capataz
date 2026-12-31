using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Capataz.Core.Memory;

namespace Capataz.Core.Workspaces;

/// <summary>One snapshot per turn. Session identity follows the sources, never the query or its matches.</summary>
public sealed class ChatContext
{
    public const string Event = "chat.context";
    public sealed record Seen(string[] Blocks);
    private readonly List<string> _versions = [];
    private readonly List<(string Key, string Text)> _blocks = [];

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public string Version => Hash(JsonSerializer.Serialize(_versions));

    internal void Begin(WorkspaceDetail detail) =>
        _versions.Add(Hash(JsonSerializer.Serialize(new { detail.Workspace.Instructions, detail.ContextItems })));

    internal void Observe(WorkspaceContextItem item, string text) =>
        _versions.Add(item.Id + ":" + Hash(text));

    internal string Select(WorkspaceContextItem item, string content, string? query, string? repo, int limit)
    {
        var version = Hash(content);
        var prefix = $"[{item.Label} · {version[..12]}]\n";
        var available = limit - prefix.Length;
        if (available <= 0) return "";
        var parts = DocumentSections.Split(content);
        var ranked = DocumentSections.Rank(parts, SearchText.Terms(SearchText.Expand(query ?? ""), repo));
        var best = ranked.FirstOrDefault()?.Order ?? 0;
        var chosen = new SortedDictionary<int, string>();
        foreach (var i in ranked.Select(s => s.Order).Append(best).Concat([best - 1, best + 1]).Distinct())
        {
            if (i < 0 || i >= parts.Count) continue;
            var text = DocumentSections.Format(parts[i]);
            if (text.Length > available && chosen.Count > 0) continue;
            if (available <= 0) break;
            chosen[i] = text[..Math.Min(available, text.Length)];
            available -= chosen[i].Length + 2;
        }
        var result = prefix + string.Join("\n\n", chosen.Values);
        foreach (var (order, text) in chosen)
            _blocks.Add((Hash($"{item.Id}:{version}:{order}:{text}"), prefix + text));
        return result;
    }

    public string? Delta(Seen? previous)
    {
        var known = (previous?.Blocks ?? []).ToHashSet(StringComparer.Ordinal);
        var added = _blocks.Where(b => !known.Contains(b.Key)).Select(b => b.Text).ToList();
        return added.Count == 0 ? null : "## Additional project excerpts (partial)\n" + string.Join("\n\n", added);
    }

    public Seen Remember(Seen? previous) =>
        new([.. (previous?.Blocks ?? []).Concat(_blocks.Select(b => b.Key)).Distinct().TakeLast(512)]);
}
