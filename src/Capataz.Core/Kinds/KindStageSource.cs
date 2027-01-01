using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Media;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Kinds;

/// <summary>
/// The stages of a motion job come from the engine and the timeline of its commit, and those of a document from its entry
/// file; the other kinds declare theirs, and code adds the browser check when it is on and the repository has a preview.
/// </summary>
public sealed class KindStageSource(IOptions<CapatazOptions> options) : IStageSource
{
    private const string DefaultComposition = "Main";
    private const string DefaultEntry = "src/index.ts";

    /// <summary>Whether a code job of this repository is looked at in a browser.</summary>
    public static bool ChecksInBrowser(CapatazOptions options, RepoConfig? repo) =>
        options.BrowserChecks.Enabled
        && !string.IsNullOrWhiteSpace(repo?.PreviewCommand) && !string.IsNullOrWhiteSpace(repo?.PreviewUrl);

    public async Task<IReadOnlyList<CheckStage>> StagesAsync(KindDefinition kind, RepoConfig? repo,
        Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct,
        Func<CancellationToken, Task<IReadOnlyList<string>>>? listFiles = null)
    {
        if (kind.Name == JobKinds.Document)
            return await DocumentStagesAsync(repo, readFile, listFiles, ct);
        if (kind.Name != JobKinds.Motion)
        {
            IReadOnlyList<CheckStage> declared = options.Value.Checks.FactualAudit.Enabled
                ? kind.Checks
                : [.. kind.Checks.Where(s => s.Parse != CheckStage.FactsParse)];
            return kind.Name == JobKinds.Code && ChecksInBrowser(options.Value, repo) ? [.. declared, CheckStage.Browser] : declared;
        }

        var checks = options.Value.Checks;
        var package = await readFile("package.json", ct);
        var engine = EngineDetector.Detect(package, repo) switch
        {
            HyperFramesEngine.EngineName => new HyperFramesEngine(checks.RenderTimeoutSeconds, checks.PromoteWarnings),
            RemotionEngine.EngineName => (IMotionEngine)new RemotionEngine(checks.RenderTimeoutSeconds),
            _ => null,
        };
        if (engine is null)
            return Setup("no motion engine found: add hyperframes or remotion to package.json, or set engine in .capataz.json");

        var json = await readFile("timeline.json", ct);
        if (json is null) return Setup("timeline.json is missing");

        Timeline timeline;
        try
        {
            timeline = TimelineFile.Parse(json);
        }
        catch (InvalidDataException ex)
        {
            // Before the narration gives the scenes their times there is nothing to check.
            return IsDraft(json) ? [] : Setup($"timeline.json is invalid: {ex.Message}");
        }

        // The composition ends up in a shell command: only what Remotion accepts as an id gets there.
        var settings = engine is RemotionEngine ? repo?.Remotion : null;
        var composition = settings?.Composition ?? Composition(json);
        if (!Regex.IsMatch(composition, @"^[\p{L}\p{Nd}][\p{L}\p{Nd}-]*\z"))
            return Setup("timeline.json is invalid: composition takes only letters, digits and hyphens");

        if (settings?.PropsFile is { } path)
        {
            if (!Regex.IsMatch(path, @"^[A-Za-z0-9_][A-Za-z0-9_./-]*\.json\z")
                || path.Split('/').Any(p => p is "" or "." or ".." or ".git"))
                return Setup("remotion.propsFile must be a relative JSON path inside the project");
            var props = await readFile(path, ct);
            if (string.IsNullOrWhiteSpace(props)) return Setup("remotion.propsFile is missing from the commit or empty");
            try
            {
                using var document = JsonDocument.Parse(props);
                if (document.RootElement.ValueKind != JsonValueKind.Object) return Setup("remotion.propsFile must contain a JSON object");
            }
            catch (JsonException) { return Setup("remotion.propsFile contains invalid JSON"); }
        }
        var preview = timeline.Scenes.FirstOrDefault(s => s.Id == settings?.PreviewScene);
        if (settings?.PreviewScene is not null && preview is null)
            return Setup("remotion.previewScene does not exist in timeline.json");
        var count = Math.Round(timeline.DurationSeconds * timeline.Fps, MidpointRounding.AwayFromZero);
        if (!double.IsFinite(count) || count < 1 || count > int.MaxValue)
            return Setup("timeline.json has an invalid frame count");
        var openGl = engine is RemotionEngine
            ? RemotionEngine.OpenGlOf(package, await readFile("remotion.config.ts", ct) ?? await readFile("remotion.config.js", ct))
            : null;
        return engine.Stages(new MotionProject(composition, DefaultEntry, timeline.Width, timeline.Height,
            timeline.Fps, (int)count, settings?.PropsFile, preview, openGl),
            FramePlan.For(timeline, checks.MaxStills), checks.StillScale);
    }

    private async Task<IReadOnlyList<CheckStage>> DocumentStagesAsync(RepoConfig? repo,
        Func<string, CancellationToken, Task<string?>> readFile,
        Func<CancellationToken, Task<IReadOnlyList<string>>>? listFiles, CancellationToken ct)
    {
        var files = listFiles is null ? [] : await listFiles(ct);
        var project = await DocumentEngines.DetectAsync(files, repo, readFile, ct);
        if (project.Entry is not { } entry) return Setup(project.Problem!);

        // The name goes into a shell command.
        if (!Regex.IsMatch(entry, @"^[\p{L}\p{Nd}_][\p{L}\p{Nd} ._-]*\z"))
            return Setup("the name of the document takes only letters, digits, spaces, dots, hyphens and underscores");
        var stages = project.Engine.Stages(entry, files.Contains(MarpEngine.ThemeFile));
        // Last: a document that does not compile has to hear that first.
        return options.Value.Checks.FactualAudit.Enabled ? [.. stages, CheckStage.Facts] : stages;
    }

    private static bool IsDraft(string timelineJson)
    {
        try
        {
            return TimelineFile.ParseDraft(timelineJson) is not null;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static string Composition(string timelineJson)
    {
        using var document = JsonDocument.Parse(timelineJson,
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        return document.RootElement.TryGetProperty("composition", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : DefaultComposition;
    }

    /// <summary>One failing stage that says what the project lacks.</summary>
    private static IReadOnlyList<CheckStage> Setup(string reason)
    {
        // The reason may quote the repository's files: nothing the shell reads as syntax is kept.
        var safe = Regex.Replace(reason, @"[^\p{L}\p{Nd} .,:_/-]", " ");
        return [new("setup", $"node -e \"console.log('{safe}');process.exit(1)\"", "integration")];
    }
}
