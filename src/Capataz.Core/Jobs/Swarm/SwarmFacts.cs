using System.Text;
using Capataz.Core.Contracts;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>
/// What the workers of a job found and changed that matters to the next ones, kept only when it can be confirmed in their commit.
/// </summary>
public sealed class SwarmFacts
{
    public const int MaxChars = 1_500;

    private readonly List<(string Subtask, string? File, string Text)> _facts = [];

    /// <summary>Keeps what is true at <paramref name="commit"/>. A failure to read the repository keeps nothing.</summary>
    /// <param name="fileExists">Whether a path exists in the commit of the worker.</param>
    /// <param name="diff">What the worker changed; asked only when it says it changed something.</param>
    public async Task AddAsync(string subtask, WorkerHandoff handoff, Func<string, Task<bool>> fileExists, Func<Task<string>> diff)
    {
        foreach (var found in handoff.Found)
        {
            var file = PathOf(found.Subject);
            if (ContextPacket.IsSafe(file) && await fileExists(file).ConfigureAwait(false))
                _facts.Add((subtask, file, $"{found.Subject}: {found.Text}"));
        }
        if (handoff.Changed.Count == 0)
            return;
        var lines = (await diff().ConfigureAwait(false)).Split('\n')
            .Where(l => l.Length > 0 && l[0] is '+' or '-').ToList();
        foreach (var changed in handoff.Changed)
        {
            // "Foo.Bar(int x)" is confirmed by its name.
            var name = changed.Subject.Split('(', '<')[0].Trim().Split('.', ' ', ':', '#')[^1];
            if (name.Length > 1 && lines.Exists(l => l.Contains(name, StringComparison.Ordinal)))
                _facts.Add((subtask, null, $"changed {changed.Subject}: {changed.Text}"));
        }
    }

    /// <summary>What <paramref name="subtask"/> is told, first what is about its own files; null when there is nothing.</summary>
    public string? For(Subtask subtask)
    {
        var own = subtask.Files.Concat(subtask.ContextFiles ?? []).ToList();
        var sb = new StringBuilder();
        foreach (var (from, _, text) in _facts.Where(f => f.Subtask != subtask.Id)
            .OrderBy(f => f.File is null ? 1 : own.Any(o => PlanValidator.Overlaps(o, f.File)) ? 0 : 2))
        {
            var line = $"- {text} ({from})\n";
            if (sb.Length + line.Length <= MaxChars)
                sb.Append(line);
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    private static string PathOf(string subject)
    {
        var colon = subject.IndexOf(':');
        return colon > 0 ? subject[..colon] : subject;
    }
}
