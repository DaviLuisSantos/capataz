using System.Text.Json;

namespace Capataz.Core.Verification;

/// <summary>The command that only compiles (or type-checks) a repository, derived from the commands a job has.</summary>
public static class CompileCheck
{
    /// <summary>The options of a test command: which ones the compile command keeps, and which take a value.</summary>
    private sealed record OptionRules(string[] KeepWithValue, string[] Keep, string[] DropWithValue, string[] Drop);

    private static readonly OptionRules Dotnet = new(
        ["-c", "--configuration", "-f", "--framework", "-r", "--runtime", "-a", "--arch", "--os"],
        ["--nologo"],
        ["--filter", "-l", "--logger", "-s", "--settings", "--results-directory", "-d", "--diag", "--collect",
            "--test-adapter-path", "-e", "--environment", "-v", "--verbosity", "-o", "--output", "--blame-hang-timeout",
            "--blame-crash-dump-type", "--blame-hang-dump-type"],
        ["--no-build", "--no-restore", "--blame", "--blame-crash", "--blame-hang", "-t", "--list-tests"]);

    private static readonly OptionRules Cargo = new(
        ["-p", "--package", "--manifest-path", "--features", "-F", "--target", "--exclude"],
        ["--workspace", "--all", "--all-features", "--no-default-features", "--locked", "--offline", "--release", "-r"],
        ["--test", "--bin", "--example", "--bench", "-j", "--jobs"],
        ["--lib", "--bins", "--tests", "--doc", "--no-fail-fast", "--no-run", "-q", "--quiet", "-v", "--verbose"]);

    /// <summary>
    /// <paramref name="buildCommand"/> when there is one; else what compiles the target of <paramref name="testCommand"/>:
    /// <c>dotnet build</c>, <c>cargo check</c>, or the <c>typecheck</c> script of the root <c>package.json</c>. Null (no
    /// check) for any other command, for one with shell syntax and for one with an option not known here.
    /// </summary>
    /// <remarks>
    /// The .NET command has no <c>--no-restore</c>: the <see cref="Verifier"/> adds it together with its own restore, and
    /// leaves a command that already has it as it is, which would then build without any restore.
    /// </remarks>
    public static string? CommandFor(string repoPath, string? buildCommand, string? testCommand)
    {
        if (!string.IsNullOrWhiteSpace(buildCommand))
            return buildCommand.Trim();
        if (string.IsNullOrWhiteSpace(testCommand) || testCommand.IndexOfAny(['&', '|', ';', '<', '>', '`', '$', '%', '\n', '\r']) >= 0)
            return null;

        var tokens = Tokenize(testCommand);
        return tokens switch
        {
            ["dotnet", "test", .. var rest] => Compile("dotnet build", rest, Dotnet, keepTarget: true),
            ["cargo", "test", .. var rest] => Compile("cargo check", rest, Cargo, keepTarget: false),
            [("npm" or "pnpm" or "yarn") and var manager, _, ..] when HasTypecheck(repoPath) => $"{manager} run typecheck",
            _ => null,
        };
    }

    /// <param name="keepTarget">The argument that is not an option is the project; false = a test name, left out.</param>
    private static string? Compile(string command, string[] args, OptionRules rules, bool keepTarget)
    {
        var kept = new List<string> { command };
        var hasTarget = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
                break; // What follows is for the test runner.
            if (!arg.StartsWith('-') && !IsProperty(arg))
            {
                if (!keepTarget)
                    continue;
                if (hasTarget)
                    return null;
                hasTarget = true;
                kept.Add(arg);
                continue;
            }
            if (keepTarget && IsProperty(arg))
            {
                kept.Add(arg);
                continue;
            }

            var separator = arg.IndexOfAny(['=', ':']);
            var name = separator < 0 ? arg : arg[..separator];
            var keepValue = rules.KeepWithValue.Contains(name, StringComparer.Ordinal);
            if (keepValue || rules.DropWithValue.Contains(name, StringComparer.Ordinal))
            {
                if (keepValue)
                    kept.Add(arg);
                if (separator >= 0)
                    continue;
                if (++i >= args.Length)
                    return null;
                if (keepValue)
                    kept.Add(args[i]);
            }
            else if (rules.Keep.Contains(arg, StringComparer.Ordinal))
                kept.Add(arg);
            else if (!rules.Drop.Contains(arg, StringComparer.Ordinal))
                return null;
        }
        return string.Join(' ', kept);
    }

    private static bool IsProperty(string arg) =>
        arg.StartsWith("-p:", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("/p:", StringComparison.OrdinalIgnoreCase);

    private static bool HasTypecheck(string repoPath)
    {
        try
        {
            var path = Path.Combine(repoPath, "package.json");
            if (!File.Exists(path))
                return false;
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("scripts", out var scripts)
                && scripts.ValueKind == JsonValueKind.Object
                && scripts.TryGetProperty("typecheck", out var script)
                && script.ValueKind == JsonValueKind.String;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Tokens split at spaces; a double-quoted part stays in its token, quotes included.</summary>
    private static string[] Tokenize(string command)
    {
        var tokens = new List<string>();
        var start = -1;
        var quoted = false;
        for (var i = 0; i < command.Length; i++)
        {
            if (command[i] == '"')
                quoted = !quoted;
            if (!quoted && char.IsWhiteSpace(command[i]))
            {
                if (start >= 0)
                    tokens.Add(command[start..i]);
                start = -1;
            }
            else if (start < 0)
            {
                start = i;
            }
        }
        if (start >= 0)
            tokens.Add(command[start..]);
        return [.. tokens];
    }
}
