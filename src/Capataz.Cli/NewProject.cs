using System.Text.Json;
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
    private static readonly JsonSerializerOptions ConfigJson = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static readonly string[] Ignored = ["node_modules/", "out/", ".capataz/"];

    public static NewProject Default { get; } = new((program, args, folder, ct) =>
        program == "git" ? Proc.GitAsync(folder, args, ct: ct)
        : ExecutableResolver.Resolve(program) is { } path ? Proc.RunAsync(path, args, folder, timeout: TimeSpan.FromMinutes(5), ct: ct)
        : Task.FromResult(new ProcOutput(127, false, "", Texts.T("cli-run.new.noProgram", ("program", program)))));

    /// <summary>The engine used when <c>--engine</c> is not given; null for an unknown kind or an engine of another kind.</summary>
    public static string? EngineOf(string kind, string? engine)
    {
        string[] engines = kind switch
        {
            JobKinds.Motion => [HyperFramesEngine.EngineName, RemotionEngine.EngineName],
            JobKinds.Document => [TypstEngine.EngineName, MarpEngine.EngineName],
            _ => [],
        };
        return engine is null ? engines.FirstOrDefault() : engines.FirstOrDefault(e => e == engine.Trim().ToLowerInvariant());
    }

    /// <summary>Whether the command can make this kind with this <c>--engine</c>; <c>general</c> has no engine, so it takes none.</summary>
    public static bool Accepts(string kind, string? engine) =>
        kind == JobKinds.General ? engine is null : EngineOf(kind, engine) is not null;

    /// <summary>Null when the project was made, else why not.</summary>
    /// <param name="engine">A result of <see cref="EngineOf"/>; null for <c>general</c>.</param>
    public async Task<string?> CreateAsync(string kind, string? engine, string folder, CancellationToken ct, bool installSkills = false)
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
