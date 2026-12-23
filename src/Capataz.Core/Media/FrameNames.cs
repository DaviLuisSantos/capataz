using System.Globalization;
using System.Text.RegularExpressions;

namespace Capataz.Core.Media;

/// <summary>Tells which planned frame each file of a stills folder shows.</summary>
public static partial class FrameNames
{
    /// <summary>
    /// By the time in the file name ("frame-02-at-1.5s") when every planned frame is found so; else by the number in it when
    /// the names carry planned frame numbers; else by natural order, only when the count agrees; else empty.
    /// </summary>
    public static IReadOnlyDictionary<string, FrameSample> Map(IReadOnlyList<string> names, IReadOnlyList<FrameSample> samples)
    {
        // The engine may add files of its own (an end frame, contact sheets): those get no sample.
        var timed = ByTime(names, samples);
        if (samples.Count > 0 && timed.Count == samples.Count)
            return timed;

        var byFrame = samples.ToDictionary(s => s.Frame);
        var numbered = names.Where(name => Digits().IsMatch(Stem(name))).ToList();

        var map = new Dictionary<string, FrameSample>(StringComparer.Ordinal);
        var used = new HashSet<int>();
        foreach (var name in numbered)
        {
            // A name with several numbers ("frame-00-at-0.3s") does not say which one is the frame.
            var numbers = Digits().Matches(Stem(name));
            if (numbers.Count != 1
                || !int.TryParse(numbers[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var frame)
                || !byFrame.TryGetValue(frame, out var sample)
                || !used.Add(frame))
            {
                map.Clear();
                break;
            }
            map[name] = sample;
        }
        if (map.Count > 0)
            return map;

        // A file without a number beside numbered ones (a contact sheet) is not a frame.
        var files = names.Count == samples.Count ? names : numbered;
        if (files.Count != samples.Count)
            return map;

        foreach (var (name, sample) in files.OrderBy(Natural, StringComparer.Ordinal).Zip(samples.OrderBy(s => s.Frame)))
            map[name] = sample;
        return map;
    }

    private static Dictionary<string, FrameSample> ByTime(IReadOnlyList<string> names, IReadOnlyList<FrameSample> samples)
    {
        var map = new Dictionary<string, FrameSample>(StringComparer.Ordinal);
        foreach (var sample in samples)
        {
            var name = names.FirstOrDefault(n => !map.ContainsKey(n) && Time().Match(Stem(n)) is { Success: true } m
                && Math.Abs(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - sample.Seconds) < 0.002);
            if (name is not null)
                map[name] = sample;
        }
        return map;
    }

    private static string Stem(string name) => Path.GetFileNameWithoutExtension(name);

    private static string Natural(string name) => Digits().Replace(name, m => m.Value.PadLeft(20, '0'));

    [GeneratedRegex(@"-at-([0-9]+(?:\.[0-9]+)?)s$")]
    private static partial Regex Time();

    [GeneratedRegex("[0-9]+")]
    private static partial Regex Digits();
}
