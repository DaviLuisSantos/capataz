using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Media;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Kinds;

/// <summary>
/// The stages of a motion job come from the engine and the timeline of its commit; the other kinds declare theirs.
/// </summary>
public sealed class KindStageSource(IOptions<CapatazOptions> options) : IStageSource
{
    private const string DefaultComposition = "Main";
    private const string DefaultEntry = "src/index.ts";

    public async Task<IReadOnlyList<CheckStage>> StagesAsync(KindDefinition kind, RepoConfig? repo,
        Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct)
    {
        if (kind.Name != JobKinds.Motion) return kind.Checks;

        var checks = options.Value.Checks;
        var engine = EngineDetector.Detect(await readFile("package.json", ct), repo) switch
        {
            HyperFramesEngine.EngineName => new HyperFramesEngine(checks.RenderTimeoutSeconds),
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
        var composition = Composition(json);
        if (!Regex.IsMatch(composition, @"^[\p{L}\p{Nd}][\p{L}\p{Nd}-]*\z"))
            return Setup("timeline.json is invalid: composition takes only letters, digits and hyphens");

        return engine.Stages(new MotionProject(composition, DefaultEntry, timeline.Width, timeline.Height),
            FramePlan.For(timeline, checks.MaxStills), checks.StillScale);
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
