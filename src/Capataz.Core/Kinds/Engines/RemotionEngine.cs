using System.Globalization;
using System.Text.RegularExpressions;
using Capataz.Core.Media;

namespace Capataz.Core.Kinds.Engines;

/// <summary>The stages of a Remotion project. Props, when a command needs them, go in a file, never inline.</summary>
public sealed class RemotionEngine(int? renderTimeoutSeconds = null, IReadOnlyList<string>? promoteWarnings = null)
    : IMotionEngine
{
    public const string EngineName = "remotion";

    /// <summary>A Remotion project does not depend on HyperFrames: its narration runs this version.</summary>
    public const string NarrationCliVersion = "0.10.63";

    /// <summary>Relative worktree path where <c>CheckPipeline</c> materializes the Remotion geometry inspector.</summary>
    public const string GeometryScriptPath = ".capataz/remotion-geometry.mjs";

    /// <summary>Relative worktree path where <c>CheckPipeline</c> writes the planned frames JSON.</summary>
    public const string GeometryFramesPath = ".capataz/frames.json";

    /// <summary>Manifest resource name of the embedded <c>remotion-geometry.mjs</c> script.</summary>
    public const string GeometryResourceName = "Capataz.Core.Kinds.Engines.remotion-geometry.mjs";

    private static readonly string[] OpenGlRenderers = ["angle", "angle-egl", "egl", "swangle", "swiftshader", "vulkan"];

    /// <summary>The script that draws frames of a scene in one picture, so that the worker sees what it wrote.</summary>
    public const string LookScriptPath = ".capataz/look/look.mjs";

    /// <summary>
    /// Puts the script in the worktree of a Remotion project when the prompt speaks of it, in a folder that git ignores, with the
    /// renderer of the project already chosen.
    /// </summary>
    public static void GiveLook(string prompt, string worktree)
    {
        var package = Path.Combine(worktree, "package.json");
        if (!prompt.Contains(LookScriptPath, StringComparison.Ordinal) || !File.Exists(package)
            || File.ReadAllText(package) is not { } json || !json.Contains("\"remotion\"", StringComparison.Ordinal))
            return;
        var config = Directory.EnumerateFiles(worktree, "remotion.config.*").Select(File.ReadAllText).FirstOrDefault();
        using var stream = typeof(RemotionEngine).Assembly.GetManifestResourceStream("Capataz.Core.Kinds.Engines.remotion-look.mjs")!;
        using var reader = new StreamReader(stream);
        var script = Path.Combine(worktree, LookScriptPath);
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(script)!, ".gitignore"), "*\n");
        File.WriteAllText(script, reader.ReadToEnd().Replace("const GL = null;", OpenGlOf(json, config) is { } gl ? $"const GL = '{gl}';" : "const GL = null;",
            StringComparison.Ordinal));
    }

    public string Name => EngineName;

    /// <summary>
    /// The renderer <c>remotion.config</c> asks for; without one, a project that uses three.js gets one that has WebGL (the GPU, or
    /// software on a Linux server); null for the others. The geometry stage does not go through the CLI, so it has to be told.
    /// </summary>
    public static string? OpenGlOf(string? packageJson, string? config)
    {
        // A line that is commented out asks for nothing. The value goes into a shell command: only a known name gets there.
        var asked = Regex.Match(config ?? "", """^(?!\s*//).*setChromiumOpenGlRenderer\(\s*["']([a-z-]+)["']""", RegexOptions.Multiline);
        if (asked.Success && OpenGlRenderers.Contains(asked.Groups[1].Value))
            return asked.Groups[1].Value;
        return packageJson is not null && Regex.IsMatch(packageJson, "\"(three|@remotion/three)\"\\s*:")
            ? OperatingSystem.IsLinux() ? "swangle" : "angle"
            : null;
    }

    public IReadOnlyList<NarrationCommand> NarrationCommands(string voice, string language) =>
        HyperFramesNarration.Commands(["--yes", $"hyperframes@{NarrationCliVersion}"], voice, language);

    public IReadOnlyList<CheckStage> Stages(MotionProject project, IReadOnlyList<FrameSample> samples, double scale)
    {
        var frames = string.Join(",", samples.Select(s => s.Frame.ToString(CultureInfo.InvariantCulture)));
        var size = scale.ToString("0.###", CultureInfo.InvariantCulture);
        var stageFrames = new StageFrames(samples, project.Width, project.Height, project.Fps, project.DurationInFrames, project.PropsFile);
        var props = project.PropsFile is null ? "" : $" --props={project.PropsFile}";
        var gl = project.OpenGl is null ? "" : $" --gl={project.OpenGl}";
        var geometryGl = project.OpenGl is null ? "" : $" {project.OpenGl}";
        var preview = new List<CheckStage>();
        if (project.Preview is { } scene && project.Fps is { } fps && project.DurationInFrames is { } count)
        {
            // Remotion accepts inclusive endpoints. Keep a half second of each adjacent transition.
            var first = Math.Clamp((int)Math.Floor((scene.Start - .5) * fps), 0, count - 1);
            var last = (int)Math.Clamp(Math.Ceiling((scene.Start + scene.Duration + .5) * fps) - 1, first, count - 1);
            preview.Add(new("scene-preview",
                $"npx remotion render {project.Composition} out/.capataz/scene.mp4 --frames={first}-{last} --scale={size}{props}{gl}",
                "integration", Collect: ["out/.capataz/scene.mp4"], TimeoutSeconds: renderTimeoutSeconds));
        }

        return
        [
            new("lint", "npx tsc --noEmit", "subtask"),
            // A subtask gets one repair for its lint and goes on: a type error left here renders an empty frame, not a failure.
            new("types", "npx tsc --noEmit --noUnusedLocals false", "integration"),
            new("geometry",
                $"node {GeometryScriptPath} {project.Composition} {GeometryFramesPath}{geometryGl}",
                "integration", Parse: "findings-json",
                Frames: stageFrames with { Samples = FramePlan.Denser(samples) },
                PromoteWarnings: promoteWarnings),
            .. preview,
            new("stills",
                $"npx remotion render {project.Composition} out/.capataz/frames --sequence --frames={frames} --scale={size} --image-format=jpeg{props}{gl}",
                "integration", Collect: ["out/.capataz/frames/**"],
                Frames: stageFrames),
            new("render", $"npx remotion render {project.Composition} out/video.mp4{props}{gl}", "final",
                Collect: ["out/video.mp4"], TimeoutSeconds: renderTimeoutSeconds),
        ];
    }
}
