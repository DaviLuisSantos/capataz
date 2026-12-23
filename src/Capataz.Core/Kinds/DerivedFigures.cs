using System.Text.RegularExpressions;
using Capataz.Core.Contracts;

namespace Capataz.Core.Kinds;

/// <summary>
/// The figures that a simple sum over the sources gives, though none of them has it written: the total, the average and the row
/// count of a table, those of a group named beside the figure, and the share one given number is of another. Not when the line
/// leaves something out, nor the total of rows of more than one status. What it cannot confirm may still be right: a person has to look.
/// The heuristic is frozen (no real error found in 23 measured jobs): a new case needs a measured real error.
/// </summary>
internal sealed partial class DerivedFigures
{
    private const int Timeout = 5000;
    private const int MinRows = 3, MaxColumns = 60, MaxGroups = 20, NearNumbers = 4;

    // Each adds up rows of a table for a combination of groups no line had before.
    private const int MaxUnions = 200;

    private static readonly HashSet<string> YesNo = new(StringComparer.Ordinal) { "sim", "nao", "yes", "not", "true", "false" };

    private readonly KnownFacts _known;
    private readonly List<Table> _tables = [];
    private int _unions;
    private (string Text, NormalLine Line)? _last;

    public DerivedFigures(IEnumerable<string> sources, KnownFacts known, CancellationToken ct = default)
    {
        _known = known;
        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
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

        // The figures of one line are asked for one after the other.
        if (_last is not { } last || last.Text != line)
            _last = last = (line, new NormalLine(line));
        var inSentence = $" {Words(sentence)} ";
        return _tables.Any(table => !LeavesOut(last.Line.Text, table)
            && ((!percent && !table.Mixed && (Is(table.Rows) || table.Numbers.Any(n => Is(n.Total) || Is(n.Total / n.Count))))
                || table.Groups.Any(group => Named(table, group, last.Line, inSentence, start).Any(sums => (percent ? sums.Shares : sums.Values).Any(Is)))));
    }

    /// <summary>"Sem canceladas": a sum of all the rows is then the wrong one. "Sem sinal" may be the name of a group.</summary>
    private static bool LeavesOut(string line, Table table)
    {
        if (!Exclusion().IsMatch(line))
            return false;
        foreach (var name in table.Groups.SelectMany(g => g.Keys).Where(n => Exclusion().IsMatch($" {n} ")))
            line = line.Replace($" {name} ", " ", StringComparison.Ordinal);
        return Exclusion().IsMatch(line);
    }

    /// <summary>What the rows of the group the figure is of add up to and, together, those of the groups the sentence names.</summary>
    private IEnumerable<Sums> Named(Table table, IReadOnlyDictionary<string, List<int>> group, NormalLine line, string sentence, int start)
    {
        var named = group.Keys.SelectMany(name => line.Find(name).Select(at => (Name: name, At: at))).OrderBy(n => n.At).ToList();
        if (named.Count == 0)
            yield break;
        yield return table.SumsOf(Owner(named, line, start), group, out _)!;

        var together = group.Keys.Where(g => sentence.Contains($" {g} ", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        if (together.Count > 1 && together.Count < group.Count
            && table.SumsOf(string.Join('|', together), group, out var added, _unions < MaxUnions) is { } sums)
        {
            _unions += added ? 1 : 0;
            yield return sums;
        }
    }

    /// <summary>
    /// "Norte: 10 e Sul: 20" gives each figure to the group before it, and "10 no Norte e 20 no Sul" to the one after it.
    /// </summary>
    private static string Owner(List<(string Name, int At)> named, NormalLine line, int start)
    {
        var before = named.LastOrDefault(n => n.At < start).Name;
        var after = named.FirstOrDefault(n => n.At > start).Name;
        var figureFirst = line.FirstFigure < named[0].At && line.LastFigure < named[^1].At;
        return (figureFirst ? after ?? before : before ?? after)!;
    }

    /// <summary>A line in lower case, with no accent and one space between the words, and where each letter was.</summary>
    private sealed class NormalLine
    {
        private readonly List<int> _from = [0];

        public NormalLine(string line)
        {
            var text = new System.Text.StringBuilder(" ");
            for (var i = 0; i < line.Length; i++)
            {
                var letters = Words(line[i].ToString());
                if (letters.Length == 0 && (char.GetUnicodeCategory(line[i]) == System.Globalization.UnicodeCategory.NonSpacingMark || text[^1] == ' '))
                    continue;
                foreach (var c in letters.Length == 0 ? " " : letters)
                {
                    text.Append(c);
                    _from.Add(i);
                }
            }
            Text = text.Append(' ').ToString();
            // A year or the number of an item says nothing of the order.
            var figures = FactExtractor.NumberPattern().Matches(line)
                .Where(m => !YearOrItem().IsMatch(line.AsSpan(m.Index, Math.Min(6, line.Length - m.Index)))).Select(m => m.Index).ToList();
            (FirstFigure, LastFigure) = figures.Count == 0 ? (int.MaxValue, int.MaxValue) : (figures[0], figures[^1]);
        }

        public string Text { get; }

        public int FirstFigure { get; }

        public int LastFigure { get; }

        public IEnumerable<int> Find(string name)
        {
            for (var i = Text.IndexOf($" {name} ", StringComparison.Ordinal); i >= 0; i = Text.IndexOf($" {name} ", i + 1, StringComparison.Ordinal))
                yield return _from[i + 1];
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

    /// <summary>What the rows of a group add up to: their count, and the sum and the average of each column.</summary>
    private sealed record Sums(IReadOnlyList<decimal> Values, IReadOnlyList<decimal> Shares);

    /// <param name="Mixed">Whether the rows have more than one status, such as paid and canceled: few totals are of all of them.</param>
    private sealed record Table(int Rows, IReadOnlyList<Column> Numbers, IReadOnlyList<IReadOnlyDictionary<string, List<int>>> Groups, bool Mixed)
    {
        private readonly Dictionary<(object Group, string Names), Sums> _sums = [];

        /// <summary>The sums of the groups with these names, joined by a bar; null when they are not known yet and may not be added up.</summary>
        public Sums? SumsOf(string names, IReadOnlyDictionary<string, List<int>> group, out bool added, bool add = true)
        {
            added = false;
            if (_sums.TryGetValue((group, names), out var sums) || !add)
                return sums;
            added = true;
            IReadOnlyList<int> rows = [.. names.Split('|').SelectMany(name => group[name])];
            var values = new List<decimal> { rows.Count };
            var shares = new List<decimal> { 100m * rows.Count / Rows };
            foreach (var column in Numbers)
            {
                var given = rows.Select(r => column.Values[r]).OfType<decimal>().ToList();
                if (given.Count == 0)
                    continue;
                var sum = given.Sum();
                values.AddRange([sum, sum / given.Count]);
                if (column.Total != 0)
                    shares.Add(100 * sum / column.Total);
            }
            return _sums[(group, names)] = new Sums(values, shares);
        }

        /// <summary>Null when it has nothing to add up. The first row is the header.</summary>
        public static Table? Read(IReadOnlyList<string[]> rows)
        {
            var numbers = new List<Column>();
            var groups = new List<IReadOnlyDictionary<string, List<int>>>();
            var mixed = false;
            for (var c = 0; c < rows[0].Length; c++)
            {
                var cells = rows.Skip(1).Select(r => r[c]).ToList();
                if (rows[0][c].Any(char.IsLetter) && ReadNumbers(cells) is { } column)
                    numbers.Add(column);
                else if (ReadGroup(cells) is { } group)
                    groups.Add(group);
                mixed |= IsStatus(Words(rows[0][c]), cells);
            }
            return numbers.Count + groups.Count == 0 ? null : new Table(rows.Count - 1, numbers, groups, mixed);
        }

        private static bool IsStatus(string header, IReadOnlyList<string> cells)
        {
            var values = cells.Select(Words).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).Take(MaxGroups + 1).ToList();
            return values.Count is > 1 and <= MaxGroups && (StatusHeader().IsMatch(header) || values.Any(v => StatusValue().IsMatch(v)));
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

    // Read in normalized text, with a space at each end.
    [GeneratedRegex(@" (?:sem|exceto|fora|salvo|exclu(?:i|indo|idos?|idas?)|tirando|descontad[ao]s?|descontando|desconsiderando|nao (?:inclui|conta|considera)\w*|without|exclud(?:es?|ed|ing)|except|net of|not (?:including|counting)|apart from) ",
        RegexOptions.None, Timeout)]
    private static partial Regex Exclusion();

    [GeneratedRegex(@"\b(?:status|situac(?:ao|oes)|situation|fase|etapa|stage)\b", RegexOptions.None, Timeout)]
    private static partial Regex StatusHeader();

    [GeneratedRegex(@"\A(?:cancel|devolv|estorn|reembols|pendent|recusad|inativ|refund|pending|void|reject|declin)", RegexOptions.None, Timeout)]
    private static partial Regex StatusValue();

    [GeneratedRegex(@"\A(?:(?:19|20)\d\d(?![\d.,])|\d{1,2}[.)]\s)", RegexOptions.None, Timeout)]
    private static partial Regex YearOrItem();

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
