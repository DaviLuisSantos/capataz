using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Capataz.Client.I18n;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Kinds;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Processes;

namespace Capataz.Cli;

/// <summary><c>capataz new</c>: a folder ready for a motion, document or general job, with its first commit.</summary>
/// <param name="run">Runs a program in a folder: program, arguments, folder.</param>
public sealed class NewProject(Func<string, IReadOnlyList<string>, string, CancellationToken, Task<ProcOutput>> run)
{
    private static readonly JsonSerializerOptions ConfigJson = new()
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly string[] Ignored = ["node_modules/", "out/", ".capataz/"];

    // The packages of a 3D video. Those of Remotion take the version of the project; the others were seen working together
    // (postprocessing 6.39 does not accept three 0.188).
    private static readonly string[] ThreeOfRemotion = ["@remotion/three", "@remotion/transitions", "@remotion/media-utils"];

    private static readonly (string Name, string Version)[] ThreePackages =
    [
        ("three", "~0.187.0"), ("@types/three", "~0.187.0"), ("@react-three/fiber", "^9.8.2"),
        ("@react-three/postprocessing", "^3.2.3"), ("postprocessing", "^6.39.6"),
    ];

    public static NewProject Default { get; } = new((program, args, folder, ct) =>
        program == "git" ? Proc.GitAsync(folder, args, ct: ct)
        : ExecutableResolver.Resolve(program) is { } path ? Proc.RunAsync(path, args, folder, timeout: TimeSpan.FromMinutes(5), ct: ct)
        : Task.FromResult(new ProcOutput(127, false, "", Texts.T("cli-run.new.noProgram", ("program", program)))));

    /// <summary>The engine used when <c>--engine</c> is not given; null for an unknown kind or an engine of another kind.</summary>
    /// <param name="three">A video with three.js, which only Remotion makes.</param>
    public static string? EngineOf(string kind, string? engine, bool three = false)
    {
        if (three)
            return kind == JobKinds.Motion && engine is null or RemotionEngine.EngineName ? RemotionEngine.EngineName : null;
        string[] engines = kind switch
        {
            JobKinds.Motion => [HyperFramesEngine.EngineName, RemotionEngine.EngineName],
            JobKinds.Document => [TypstEngine.EngineName, MarpEngine.EngineName],
            _ => [],
        };
        return engine is null ? engines.FirstOrDefault() : engines.FirstOrDefault(e => e == engine.Trim().ToLowerInvariant());
    }

    /// <summary>Whether the command can make this kind with this <c>--engine</c>; <c>general</c> has no engine, so it takes none.</summary>
    public static bool Accepts(string kind, string? engine, bool three = false) =>
        kind == JobKinds.General ? engine is null && !three : EngineOf(kind, engine, three) is not null;

    /// <summary>Null when the project was made, else why not.</summary>
    /// <param name="engine">A result of <see cref="EngineOf"/>; null for <c>general</c>.</param>
    public async Task<string?> CreateAsync(string kind, string? engine, string folder, CancellationToken ct, bool installSkills = false, bool three = false)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (File.Exists(folder) || (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()))
            return Texts.T("cli-run.new.notEmpty", ("path", folder));

        if (kind == JobKinds.Motion)
        {
            // The name goes to a .cmd and becomes the name of an npm package.
            var name = Path.GetFileName(folder);
            if (!Regex.IsMatch(name, @"^[a-z0-9][a-z0-9._-]*\z"))
                return Texts.T("cli-run.new.badName", ("name", name));
            var parent = Path.GetDirectoryName(folder)!;
            Directory.CreateDirectory(parent);
            // The skills of HyperFrames go to the user's own folders and reach every project: installing them is opt-in (--install-skills).
            string[] scaffold = engine == HyperFramesEngine.EngineName
                ? installSkills
                    ? ["--yes", "hyperframes", "init", name, "--example", "blank", "--non-interactive"]
                    : ["--yes", "hyperframes", "init", name, "--example", "blank", "--non-interactive", "--skip-skills"]
                : ["--yes", "create-video@latest", "--yes", "--blank", name];
            if (await StepAsync("npx", scaffold, parent, ct).ConfigureAwait(false) is { } failed)
                return failed;
            if (installSkills && engine == RemotionEngine.EngineName)
            {
                Directory.CreateDirectory(folder);
                if (await StepAsync("npx", ["--yes", "remotion", "skills", "add"], folder, ct).ConfigureAwait(false) is { } skillsFailed)
                    return skillsFailed;
            }
        }

        if (three && await AddThreeAsync(folder, ct).ConfigureAwait(false) is { } threeFailed)
            return threeFailed;

        Directory.CreateDirectory(folder);
        await WriteAsync(folder, RepoConfig.FileName, JsonSerializer.Serialize(new { kind, engine }, ConfigJson)).ConfigureAwait(false);
        if (kind == JobKinds.Motion)
        {
            await WriteAsync(folder, "DESIGN.md", MotionTemplates.Design).ConfigureAwait(false);
            await WriteAsync(folder, "timeline.json", MotionTemplates.Timeline).ConfigureAwait(false);
        }
        else if (engine == TypstEngine.EngineName)
        {
            await WriteAsync(folder, "main.typ", $"= {Path.GetFileName(folder)}").ConfigureAwait(false);
        }
        else if (kind == JobKinds.Document)
        {
            await WriteAsync(folder, "main.md", $"---\nmarp: true\n---\n\n# {Path.GetFileName(folder)}").ConfigureAwait(false);
        }
        // No BRIEF.md for general: every worker reads the one of the root, and a task writes its contract in .capataz-work/, which is
        // committed. Nor is out/ ignored: it holds what the user asked for, not something a command can make again.
        string[] ignored = kind == JobKinds.General ? [".capataz/"]
            : engine == HyperFramesEngine.EngineName ? [.. Ignored, ".hyperframes/"] : Ignored;
        await IgnoreAsync(Path.Combine(folder, ".gitignore"), ignored).ConfigureAwait(false);

        // create-video already made the repository.
        if (!Directory.Exists(Path.Combine(folder, ".git"))
            && await StepAsync("git", ["init", "--quiet"], folder, ct).ConfigureAwait(false) is { } noRepo)
            return noRepo;
        return await StepAsync("git", ["add", "-A"], folder, ct).ConfigureAwait(false)
            ?? await StepAsync("git", ["commit", "--quiet", "-m", "chore: capataz new"], folder, ct).ConfigureAwait(false);
    }

    /// <summary>Declares the packages of a 3D video; installs them only when the engine had already installed its own.</summary>
    private async Task<string?> AddThreeAsync(string folder, CancellationToken ct)
    {
        var path = Path.Combine(folder, "package.json");
        var package = JsonNode.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false))!.AsObject();
        if (package["dependencies"] is not JsonObject dependencies)
            package["dependencies"] = dependencies = [];
        var remotion = dependencies["remotion"]?.GetValue<string>() ?? "latest";
        foreach (var name in ThreeOfRemotion)
            dependencies[name] = remotion;
        foreach (var (name, version) in ThreePackages)
            dependencies[name] = version;
        await WriteAsync(folder, "package.json", package.ToJsonString(ConfigJson)).ConfigureAwait(false);
        return File.Exists(Path.Combine(folder, "package-lock.json"))
            ? await StepAsync("npm", ["install", "--no-audit", "--no-fund"], folder, ct).ConfigureAwait(false)
            : null;
    }

    private async Task<string?> StepAsync(string program, string[] args, string folder, CancellationToken ct)
    {
        var output = await run(program, args, folder, ct).ConfigureAwait(false);
        if (output.Success)
            return null;
        var said = string.IsNullOrWhiteSpace(output.StdErr) ? output.StdOut : output.StdErr;
        return Texts.T("cli-run.new.failed", ("command", $"{program} {string.Join(' ', args)}"), ("error", said.Trim()));
    }

    private static Task WriteAsync(string folder, string name, string text) =>
        File.WriteAllTextAsync(Path.Combine(folder, name), text.ReplaceLineEndings("\n").TrimEnd() + "\n");

    private static async Task IgnoreAsync(string path, string[] ignored)
    {
        var lines = File.Exists(path) ? (await File.ReadAllLinesAsync(path).ConfigureAwait(false)).ToList() : [];
        lines.AddRange(ignored.Where(i => !lines.Any(l => l.Trim().Trim('/') == i.Trim('/'))));
        await File.WriteAllTextAsync(path, string.Join('\n', lines) + "\n").ConfigureAwait(false);
    }
}
