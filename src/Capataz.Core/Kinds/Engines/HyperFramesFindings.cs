using System.Globalization;
using System.Text.RegularExpressions;
using Capataz.Core.Events;
using Element = Capataz.Core.Kinds.Engines.ScenePages.Element;

namespace Capataz.Core.Kinds.Engines;

/// <summary>
/// What <c>hyperframes check</c> misses or gets wrong, read from the source of the film: a scene that centers its content in a
/// box with no size of its own, and the order of two entrances when the second is only a container.
/// </summary>
public static partial class HyperFramesFindings
{
    public const string CollapsedRule = "scene_container_collapsed", OrderRule = "motion_out_of_order", SilentRule = "audio_none";

    private static readonly string[] Media = ["img", "video", "canvas", "svg", "iframe", "picture"];
    private static readonly string[] Unseen = ["style", "script", "link", "meta", "audio", "br"];
    private static readonly string[] Paint = ["background", "background-color", "background-image", "border", "box-shadow", "outline"];

    /// <param name="narrated">Whether the job generated a voice, so that a film with no sound lost it.</param>
    public static IReadOnlyList<CheckFinding> Refine(IReadOnlyList<CheckFinding> found, ScenePages pages, bool narrated = false) =>
        [.. found.Select(f => narrated && f.Rule == SilentRule ? f with
        {
            Severity = "blocking",
            Message = "The film has a narration of its own and no sound. Play narration/voice.wav in index.html, with an <audio> that has an id, data-start=\"0\" and data-duration; a silent file does not count.",
        } : IsTieWithContainer(f, pages) ? f with
        {
            Severity = "warning",
            Message = f.Message + " Not blocking: the second one is a container, on screen before what it holds comes in.",
        } : f), .. Collapsed(pages)];

    // Both are first seen in the same frame, and the second shows nothing itself: no text, no paint.
    private static bool IsTieWithContainer(CheckFinding finding, ScenePages pages)
    {
        if (finding.Rule != OrderRule || Tie().Match(finding.Message) is not { Success: true } tie || tie.Groups[2].Value != tie.Groups[3].Value)
            return false;
        var named = pages.Elements.Where(e => e.Element.Id == tie.Groups[1].Value).ToList();
        return named.Count > 0 && named.All(e => !e.Element.HasText && !Media.Contains(e.Element.Tag)
            && !new Page(pages, e.Path, 0, 0).Painted(e.Element));
    }

    private static List<CheckFinding> Collapsed(ScenePages pages)
    {
        var findings = new List<CheckFinding>();
        foreach (var (path, root) in pages.Elements.Where(e => IsRoot(e.Element)))
            new Page(pages, path, Number(root.Attributes.GetValueOrDefault("data-width")) ?? 1920,
                Number(root.Attributes.GetValueOrDefault("data-height")) ?? 1080).Look(root, findings);
        return findings;
    }

    private static bool IsRoot(Element e) =>
        e.Attributes.ContainsKey("data-composition-id") && !e.Attributes.ContainsKey("data-composition-src");

    private sealed record Page(ScenePages Pages, string Path, double Width, double Height)
    {
        private IReadOnlyList<string> Of(Element e, params string[] properties) => [.. properties.SelectMany(p => Pages.Values(Path, e, p))];

        public bool Painted(Element e) => Of(e, Paint).Any(v => v is not ("none" or "transparent" or "0"));

        /// <summary>Goes down from the root while a box is all its scene has and nothing says where it goes.</summary>
        public void Look(Element parent, List<CheckFinding> findings)
        {
            // A flex or grid parent is the one that places it.
            if (Of(parent, "display").Any(v => v.Contains("flex") || v.Contains("grid")) || Placed(parent, true))
                return;
            foreach (var child in parent.Children.Where(c => Alone(c, parent)))
            {
                if (child.Attributes.ContainsKey("data-composition-id"))
                    continue;
                if (!CentersBothWays(child))
                {
                    if (!Sized(child, true) || Fills(child, true))
                        Look(child, findings);
                }
                else if (Missing(child) is { Count: > 0 } missing)
                {
                    findings.Add(Finding(child, missing));
                }
            }
        }

        private List<string> Missing(Element box)
        {
            var missing = new List<string>();
            // A box with its own paint or a width of its own is a panel, and one with an offset was put there; one that holds something tall did not collapse.
            if ((Of(box, "width", "max-width").Count > 0 && !Fills(box, false)) || Painted(box) || Placed(box, true) || Placed(box, false)
                || !box.Below.Prepend(box).Any(e => e.HasText) || box.Below.Any(Tall))
                return missing;
            if (Free(box) && !Sized(box, false))
                missing.Add($"width: {Text(Width)}px");
            if (!Sized(box, true))
                missing.Add($"height: {Text(Height)}px");
            return missing;
        }

        private CheckFinding Finding(Element box, List<string> missing)
        {
            var name = box.Id is { Length: > 0 } id ? $"#{id}"
                : box.Attributes.GetValueOrDefault("class")?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is [var first, ..] ? $".{first}"
                : box.Tag;
            var sides = string.Join(" and no ", missing.Select(m => m.Split(':')[0]));
            var elsewhere = Pages.MayBeSizedElsewhere(Path, box);
            return new CheckFinding(elsewhere ? "warning" : "blocking", CollapsedRule,
                $"{name} centers its content but has no {sides} of its own: the box is only as large as the content, which stays at the edge of the frame instead of in the middle. "
                + $"On {name} set {string.Join("; ", missing)}; box-sizing: border-box. class=\"clip\" gives an element no size."
                + (elsewhere ? " Not blocking: a linked stylesheet or a script may set the size." : ""), Path, name);
        }

        private bool CentersBothWays(Element e)
        {
            var display = Of(e, "display");
            if (display.Count == 0 || !display.All(v => v is "flex" or "grid"))
                return false;
            var grid = display.Contains("grid");
            return (Center("align-items", "place-items", 0) || (grid && Center("align-content", "place-content", 0)))
                && (Center("justify-content", "place-content", 1) || (grid && Center("justify-items", "place-items", 1)));

            bool Center(string property, string shorthand, int part)
            {
                List<string> values = [.. Of(e, property), .. Of(e, shorthand).Select(v => v.Split(' ')).Select(v => v[Math.Min(part, v.Length - 1)])];
                return values.Count > 0 && values.All(v => v == "center");
            }
        }

        /// <summary>Whether nothing else shares the scene with it at the same time, so that its place is the frame.</summary>
        private bool Alone(Element e, Element parent) =>
            !Unseen.Contains(e.Tag) && !Of(e, "display").Contains("none")
            && parent.Children.All(other => other == e || Unseen.Contains(other.Tag) || Apart(e, other)
                // Out of the flow it does not push the box; one that is empty is a decoration.
                || (Free(e) ? other.Children.Count == 0 && !other.HasText : Free(other)));

        private bool Free(Element e) => Of(e, "position").Any(v => v is "absolute" or "fixed");

        private bool Sized(Element e, bool height) =>
            (height ? Of(e, "height", "min-height", "block-size", "min-block-size", "aspect-ratio", "inset", "inset-block")
                : Of(e, "width", "min-width", "inline-size", "min-inline-size", "aspect-ratio", "inset", "inset-inline"))
                .Any(v => v is not ("" or "auto" or "none" or "initial" or "unset" or "fit-content" or "min-content" or "max-content"))
            || (Of(e, height ? "top" : "left").Count > 0 && Of(e, height ? "bottom" : "right").Count > 0)
            || Padded(e, height) || (height && Of(e, "line-height").Any(v => !v.EndsWith('%') && Length(v) >= Height / 2));

        /// <summary>Whether equal padding on both sides holds the content away from the edges, as a size would.</summary>
        private bool Padded(Element e, bool height)
        {
            var (from, to) = height ? ("top", "bottom") : ("left", "right");
            var large = (height ? Height : Width) / 4;
            return Of(e, "padding").Select(v => Sides(v, height)).Concat(Of(e, height ? "padding-block" : "padding-inline").Select(Ends))
                    .Any(s => s.From == s.To && Length(s.From) >= large)
                || (Of(e, $"padding-{from}").Any(v => Length(v) >= large) && Of(e, $"padding-{to}").Any(v => Length(v) >= large));
        }

        // A percentage of a padding is of the width, on all four sides; a line-height without a unit is no length.
        private double? Length(string value) =>
            value.EndsWith("vh", StringComparison.Ordinal) ? Number(value[..^2]) * Height / 100
            : value.EndsWith("vw", StringComparison.Ordinal) ? Number(value[..^2]) * Width / 100
            : value.EndsWith("px", StringComparison.Ordinal) ? Number(value[..^2])
            : value.EndsWith('%') ? Number(value[..^1]) * Width / 100 : null;

        private bool Fills(Element e, bool height) =>
            Of(e, "inset", height ? "inset-block" : "inset-inline").Any(Zero)
            || Of(e, height ? "height" : "width").Any(v => v is "100%" or "100vh" or "100vw" || Pixels(v) >= (height ? Height : Width) * 0.95);

        /// <summary>Whether it is pushed along that axis on purpose: an offset, a margin, a transform or uneven padding.</summary>
        private bool Placed(Element e, bool vertical)
        {
            var (from, to) = vertical ? ("top", "bottom") : ("left", "right");
            return Of(e, from, to, $"margin-{from}", $"margin-{to}", vertical ? "margin-block" : "margin-inline", "transform", "translate").Any(v => !Zero(v))
                || Of(e, "margin").Select(v => Sides(v, vertical)).Any(s => !Zero(s.From) || !Zero(s.To))
                || Of(e, "padding").Select(v => Sides(v, vertical)).Any(s => s.From != s.To)
                || Of(e, vertical ? "padding-block" : "padding-inline").Select(Ends).Any(s => s.From != s.To)
                || !Of(e, $"padding-{from}").SequenceEqual(Of(e, $"padding-{to}"));
        }

        /// <summary>The two values of a property such as padding-block; one alone is of both.</summary>
        private static (string From, string To) Ends(string value) =>
            value.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var from, .. var rest] ? (from, rest.LastOrDefault() ?? from) : ("0", "0");

        private static (string From, string To) Sides(string value, bool vertical)
        {
            var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // Top, right, bottom, left; a side that is not given is the one across from it.
            string At(int side) => parts.Length > side ? parts[side] : side < 2 ? parts[0] : At(side - 2);
            return parts.Length == 0 ? ("0", "0") : vertical ? (At(0), At(2)) : (At(3), At(1));
        }

        // Half of the frame, or a picture whose size the source does not say.
        private bool Tall(Element e)
        {
            List<string> heights = [.. Of(e, "height", "min-height")];
            if (e.Attributes.GetValueOrDefault("height") is { Length: > 0 } own)
                heights.Add(own);
            return heights.Count == 0 ? Media.Contains(e.Tag)
                : heights.Any(v => Pixels(v) >= Height / 2 || (v.EndsWith("vh", StringComparison.Ordinal) && Number(v[..^2]) >= 50));
        }
    }

    private static bool Apart(Element a, Element b) =>
        Span(a) is { } x && Span(b) is { } y && (x.End <= y.Start || y.End <= x.Start);

    private static (double Start, double End)? Span(Element e) =>
        Number(e.Attributes.GetValueOrDefault("data-start")) is { } start && Number(e.Attributes.GetValueOrDefault("data-duration")) is { } duration
            ? (start, start + duration) : null;

    private static bool Zero(string value) => value is "" or "none" or "auto" || Number(value.TrimEnd('p', 'x', '%')) == 0;

    private static double? Pixels(string value) => Number(value.EndsWith("px", StringComparison.Ordinal) ? value[..^2] : value);

    private static double? Number(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static string Text(double number) => number.ToString("0.###", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^\S+ should appear before #([\w-]+), but \S+ appears at ([\d.]+)s and \S+ at ([\d.]+)s")]
    private static partial Regex Tie();
}
