using System.Text.RegularExpressions;
using Capataz.Core.Contracts;

namespace Capataz.Core.Kinds;

/// <summary>
/// The figures that a simple sum over the sources gives, though none of them has it written: the total, the average and the row
/// count of a table, those of a group named beside the figure, and the share one given number is of another. What it cannot
/// confirm may still be right: a person has to look.
/// </summary>
internal sealed partial class DerivedFigures
{
    private const int Timeout = 5000;
    private const int MinRows = 3, MaxColumns = 60, MaxGroups = 20, NearNumbers = 4;

    private static readonly HashSet<string> YesNo = new(StringComparer.Ordinal) { "sim", "nao", "yes", "not", "true", "false" };

    private readonly KnownFacts _known;
    private readonly List<Table> _tables = [];

    public DerivedFigures(IEnumerable<string> sources, KnownFacts known)
    {
        _known = known;
        foreach (var source in sources)
        {
            var lines = source.TrimStart('\uFEFF').Split('\n');
            foreach (var delimiter in new[] { ';', '\t', '|', ',' })
                AddTables(lines, delimiter);
        }
    }

    /// <param name="line">The line the figure is in, and where it starts there.</param>
    public bool Confirms(Fact fact, string line, int start)
    {
        var match = FactExtractor.NumberPattern().Match(fact.Text);
        if (!match.Success)
            return false;
        var scale = FactExtractor.Scale(match.Groups["scale"].Value);
        var unit = match.Groups["unit"].Value;
        var percent = unit.StartsWith('%') || unit.StartsWith("p", StringComparison.OrdinalIgnoreCase);
        // Equal to the last digit that is shown.
        var shown = FactExtractor.Values(match.Groups["num"].Value)
            .Select(v => (Value: v * scale, Half: scale / 2 * Unit(v))).ToList();
        bool Is(decimal value) => shown.Any(s => Math.Abs(s.Value - value) <= s.Half);

        var sentence = Sentence(line, start, out var offset);
        if (percent && Shares(sentence, start - offset, fact.Text.Length).Any(Is))
            return true;
        if (_tables.Count == 0)
            return false;

        var (inLine, inSentence) = ($" {Words(line)} ", $" {Words(sentence)} ");
        return _tables.Any(table =>
            (!percent && (Is(table.Rows) || table.Numbers.Any(n => Is(n.Total) || Is(n.Total / n.Count))))
            || table.Groups.Any(group => Named(group, inLine, inSentence).Any(rows => Sums(table, rows, percent).Any(Is))));
    }

    /// <summary>The rows of each group the line names and, together, of those the sentence names.</summary>
    private static IEnumerable<IReadOnlyList<int>> Named(IReadOnlyDictionary<string, List<int>> group, string line, string sentence)
    {
        foreach (var (name, rows) in group)
        {
            if (line.Contains($" {name} ", StringComparison.Ordinal))
                yield return rows;
        }
        var together = group.Where(g => sentence.Contains($" {g.Key} ", StringComparison.Ordinal)).ToList();
        if (together.Count > 1 && together.Count < group.Count)
            yield return [.. together.SelectMany(g => g.Value)];
    }

    private static IEnumerable<decimal> Sums(Table table, IReadOnlyList<int> rows, bool percent)
    {
        yield return percent ? 100m * rows.Count / table.Rows : rows.Count;
        foreach (var column in table.Numbers)
        {
            var values = rows.Select(r => column.Values[r]).OfType<decimal>().ToList();
            if (values.Count == 0)
                continue;
            var sum = values.Sum();
            if (!percent)
            {
                yield return sum;
                yield return sum / values.Count;
            }
            else if (column.Total != 0)
            {
                yield return 100 * sum / column.Total;
            }
        }
    }

    /// <summary>What each given number of the sentence is of a larger one, among those nearest to the figure.</summary>
    private IEnumerable<decimal> Shares(string sentence, int start, int length)
    {
        var near = FactExtractor.NumberPattern().Matches(sentence)
            .Where(m => (m.Index + m.Length <= start || m.Index >= start + length) && !m.Value.Contains('%'))
            .OrderBy(m => Math.Abs(m.Index - start)).Take(NearNumbers)
            .Select(m => FactExtractor.Values(m.Groups["num"].Value).Select(v => v * FactExtractor.Scale(m.Groups["scale"].Value))
                .Where(_known.HasNumber).ToList())
            .ToList();
        return near.SelectMany((parts, i) => near.Where((_, j) => j != i).SelectMany(wholes =>
            parts.SelectMany(part => wholes.Where(whole => part > 0 && part < whole).Select(whole => 100 * part / whole))));
    }

    /// <summary>1 for 45, 0.01 for 45.10: the value of one unit of the last digit.</summary>
    private static decimal Unit(decimal value) => new(1, 0, 0, false, value.Scale);

    private static string Sentence(string line, int start, out int offset)
    {
        offset = 0;
        foreach (Match end in SentenceEnd().Matches(line))
        {
            if (end.Index >= start)
                return line[offset..end.Index];
            offset = end.Index + end.Length;
        }
        return line[offset..];
    }

    private static string Words(string text) => NotWord().Replace(AccentFolding.Fold(text).ToLowerInvariant(), " ").Trim();

    private void AddTables(string[] lines, char delimiter)
    {
        var rows = new List<string[]>();
        foreach (var line in lines)
        {
            var cells = Cells(line, delimiter);
            if (cells is not null && delimiter == '|' && cells.All(c => MarkdownRule().IsMatch(c)))
                continue;
            // Another file may follow with as many columns: its header has no figure in it.
            var header = cells is not null && cells.All(c => c.Length > 0 && !c.Any(char.IsAsciiDigit));
            if (cells is null || (rows.Count > 0 && (cells.Length != rows[0].Length || (header && rows.Count > 1))))
                Close();
            if (cells is not null)
                rows.Add(cells);
        }
        Close();

        void Close()
        {
            if (rows.Count > MinRows && Table.Read(rows) is { } table)
                _tables.Add(table);
            rows.Clear();
        }
    }

    /// <summary>The cells of a row; null when the line is none.</summary>
    private static string[]? Cells(string line, char delimiter)
    {
        line = line.Trim(' ', '\r');
        if (delimiter == '|')
            line = line.Trim('|');
        if (!line.Contains(delimiter))
            return null;
        var cells = new List<string>();
        var (quoted, from) = (false, 0);
        for (var i = 0; i <= line.Length; i++)
        {
            if (i < line.Length && line[i] == '"')
                quoted = !quoted;
            if (i < line.Length && (quoted || line[i] != delimiter))
                continue;
            cells.Add(line[from..i].Trim().Trim('"').Trim());
            from = i + 1;
        }
        return cells.Count is > 1 and <= MaxColumns ? [.. cells] : null;
    }

    private sealed record Column(IReadOnlyList<decimal?> Values, decimal Total, int Count);

    private sealed record Table(int Rows, IReadOnlyList<Column> Numbers, IReadOnlyList<IReadOnlyDictionary<string, List<int>>> Groups)
    {
        /// <summary>Null when it has nothing to add up. The first row is the header.</summary>
        public static Table? Read(IReadOnlyList<string[]> rows)
        {
            var numbers = new List<Column>();
            var groups = new List<IReadOnlyDictionary<string, List<int>>>();
            for (var c = 0; c < rows[0].Length; c++)
            {
                var cells = rows.Skip(1).Select(r => r[c]).ToList();
                if (rows[0][c].Any(char.IsLetter) && ReadNumbers(cells) is { } column)
                    numbers.Add(column);
                else if (ReadGroup(cells) is { } group)
                    groups.Add(group);
            }
            return numbers.Count + groups.Count == 0 ? null : new Table(rows.Count - 1, numbers, groups);
        }

        private static Column? ReadNumbers(IReadOnlyList<string> cells)
        {
            var texts = cells.Select(cell => cell.Length == 0 ? null : Figure().Match(cell)).ToList();
            var filled = texts.OfType<Match>().ToList();
            if (filled.Count * 2 < cells.Count || filled.Any(m => !m.Success))
                return null;
            // "1.234" is read as the other cells of the column are written.
            var plain = filled.Select(m => m.Groups["num"].Value).ToList();
            var comma = plain.Any(n => DecimalComma().IsMatch(n));
            if (comma && plain.Any(n => DecimalPoint().IsMatch(n)))
                return null;
            var values = texts.Select(m => m is null ? (decimal?)null : Value(m, comma)).ToList();
            var given = values.OfType<decimal>().ToList();
            // The numbers of the rows add up to nothing.
            var counter = given.Count == cells.Count && given.Zip(given.Skip(1)).All(p => p.Second == p.First + 1);
            return counter ? null : new Column(values, given.Sum(), given.Count);
        }

        private static decimal? Value(Match match, bool comma)
        {
            var text = match.Groups["num"].Value;
            text = comma ? text.Replace(".", "").Replace(',', '.') : DecimalPoint().IsMatch(text) ? text.Replace(",", "") : text.Replace(".", "").Replace(",", "");
            return decimal.TryParse(text, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var value)
                ? match.Value.StartsWith('-') ? -value : value : null;
        }

        private static Dictionary<string, List<int>>? ReadGroup(IReadOnlyList<string> cells)
        {
            var groups = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (var row = 0; row < cells.Count; row++)
            {
                var name = Words(cells[row]);
                if (name.Length == 0)
                    continue;
                if (!groups.TryGetValue(name, out var rows))
                {
                    if (groups.Count == MaxGroups)
                        return null;
                    groups[name] = rows = [];
                }
                rows.Add(row);
            }
            return groups.Count > 1 && groups.Count < cells.Count && groups.Keys.All(k => k.Length > 2 && k.Any(char.IsLetter) && !YesNo.Contains(k))
                ? groups : null;
        }
    }

    [GeneratedRegex(@"(?<=[\p{L}\d)%""”*])[.!?;][*_""”)]*\s+", RegexOptions.None, Timeout)]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+", RegexOptions.None, Timeout)]
    private static partial Regex NotWord();

    [GeneratedRegex(@"\A:?-+:?\z", RegexOptions.None, Timeout)]
    private static partial Regex MarkdownRule();

    [GeneratedRegex(@"\A-?\s*(?:(?:R\$|US\$|\$|€|£)\s*)?(?<num>\d+(?:[.,]\d+)*)\s*%?\z", RegexOptions.None, Timeout)]
    private static partial Regex Figure();

    [GeneratedRegex(@"\A(?:\d+|\d{1,3}(?:\.\d{3})+),(?:\d{1,2}|\d{4,})\z|\A\d{1,3}(?:\.\d{3})+,\d+\z|\A\d{1,3}(?:\.\d{3}){2,}\z", RegexOptions.None, Timeout)]
    private static partial Regex DecimalComma();

    [GeneratedRegex(@"\A(?:\d+|\d{1,3}(?:,\d{3})+)\.(?:\d{1,2}|\d{4,})\z|\A\d{1,3}(?:,\d{3})+\.\d+\z", RegexOptions.None, Timeout)]
    private static partial Regex DecimalPoint();
}
