using Capataz.Client.I18n;

namespace Capataz.Cli;

/// <summary>Result of parsing the command line by hand (no package). <see cref="Error"/> set means a usage error (exit 2).</summary>
public sealed class CliArgs
{
    /// <summary>Options that take a value, with the commands that accept them.</summary>
    private static readonly Dictionary<string, string[]> ValueOptions = new(StringComparer.Ordinal)
    {
        ["test"] = ["run", "chat"],
        ["build"] = ["run", "chat"],
        ["workers"] = ["run", "chat"],
        ["base"] = ["run", "pr"],
        ["title"] = ["pr"],
        // "run" is also a command; as an option it names a golden run
        ["run"] = ["golden"],
        ["worker"] = ["run", "errors", "retry"],
        ["model"] = ["run", "retry"],
        ["profile"] = ["run", "chat"],
        ["race"] = ["run"],
        ["continue"] = ["run"],
        ["after"] = ["run"],
        ["until"] = ["run", "workspaces"],
        ["effort"] = ["run", "retry"],
        ["save"] = ["artifacts"],
        ["engine"] = ["new"],
        ["from"] = ["stats"],
        ["to"] = ["stats"],
        ["installation"] = ["stats"],
        ["since"] = ["errors"],
        ["origin"] = ["errors"],
        ["days"] = ["remote"],
        ["name"] = ["paired"],
        ["note"] = ["review"],
        ["subtask"] = ["steer"],
        // "question" is also a flag of run
        ["question"] = ["reply"],
        ["job"] = ["desktop"],
        ["hotkey"] = ["desktop"],
        ["from-history"] = ["golden"],
        ["window"] = ["stats"],
        ["repo"] = ["update"],
        ["install-dir"] = ["update"],
        ["channel"] = ["update"],
        ["version"] = ["update"],
        ["url"] = ["update"],
        ["data-dir"] = ["update"],
        ["package-file"] = ["update"],
        ["workspace"] = ["run"],
        ["description"] = ["workspaces"],
        ["icon"] = ["workspaces"],
        ["color"] = ["workspaces"],
        ["repo-path"] = ["workspaces", "memory"],
        // "status" is also a flag of update
        ["status"] = ["memory"],
        ["text"] = ["memory"],
        ["default-base-ref"] = ["workspaces"],
        ["instructions"] = ["workspaces"],
        ["memory-mode"] = ["workspaces"],
        ["default-worker"] = ["workspaces"],
        ["default-model"] = ["workspaces"],
        ["test-command"] = ["workspaces"],
        ["build-command"] = ["workspaces"],
        ["auto-merge"] = ["workspaces"],
        ["instructions-mode"] = ["workspaces"],
        ["archived"] = ["workspaces"],
        // workspaces pause options
        ["reason"] = ["workspaces"],
        ["running"] = ["workspaces"],
        // workspaces context add options
        // "kind" is also the delivery type of run
        ["kind"] = ["workspaces", "run"],
        ["label"] = ["workspaces"],
        ["value"] = ["workspaces"],
        ["sort-order"] = ["workspaces"],
    };

    /// <summary>Boolean flags, with the commands that accept them ("*" = all).</summary>
    private static readonly Dictionary<string, string[]> Flags = new(StringComparer.Ordinal)
    {
        ["plan-only"] = ["run"],
        ["skip-plan"] = ["run"],
        ["plan"] = ["run"],
        ["include-uncommitted"] = ["run"],
        ["from-scratch"] = ["retry"],
        ["draft"] = ["pr"],
        ["adopt-folder"] = ["run"],
        ["force-claude"] = ["run", "chat"],
        ["question"] = ["run"],
        ["change"] = ["run"],
        ["review"] = ["run"],
        ["repro"] = ["run"],
        ["no-repro"] = ["run"],
        ["defer"] = ["run"],
        ["scout"] = ["run"],
        ["no-scout"] = ["run"],
        ["advisor"] = ["stats"],
        ["timing"] = ["stats"],
        ["repairs"] = ["stats"],
        ["trajectory"] = ["stats"],
        ["duels"] = ["stats"],
        ["quota-weights"] = ["stats"],
        ["now"] = ["paired", "golden", "update", "restart"],
        ["again"] = ["paired"],
        ["wait"] = ["update", "restart"],
        ["status"] = ["update"],
        ["rollback"] = ["update"],
        ["check"] = ["update"],
        ["apply-detached"] = ["update"],
        ["yes"] = ["uninstall", "run", "backup"],
        ["keep-data"] = ["uninstall"],
        ["rotate"] = ["remote"],
        ["tray"] = ["desktop"],
        ["origin"] = ["config"],
        ["json"] = ["config", "stats"],
        ["force"] = ["golden", "update", "memory"],
        ["help"] = ["*"],
        ["pinned"] = ["workspaces"],
        ["force-apply"] = ["workspaces"],
        ["include-archived"] = ["workspaces"],
        ["install-skills"] = ["new"],
        ["three"] = ["new"],
    };

    public static readonly IReadOnlyList<string> Commands =
        ["serve", "stop", "restart", "new", "run", "chat", "list", "status", "diff", "artifacts", "cancel", "pause", "release", "pr", "steer", "reply", "retry", "resume", "review", "sync", "mcp", "stats", "errors", "paired", "golden", "budget", "config", "doctor", "desktop", "remote", "update", "backup", "uninstall", "help", "version", "workspaces", "memory"];

    private readonly Dictionary<string, string> _options = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);
    private readonly List<string> _positionals = [];

    public string? Command { get; private set; }
    public IReadOnlyList<string> Positionals => _positionals;
    public string? Error { get; private set; }

    public bool Has(string flag) => _flags.Contains(flag);

    public string? Get(string option) => _options.GetValueOrDefault(option);

    /// <summary>The positionals joined with single spaces (so <c>run fix the bug</c> works without quotes).</summary>
    public string PositionalText => string.Join(' ', _positionals);

    /// <summary>
    /// Whether the executable's arguments belong to the command-line client: a subcommand other than <c>serve</c>, or
    /// a help or version option. Anything else (no arguments, <c>serve</c>, configuration options) is for the server.
    /// </summary>
    public static bool IsClientCommand(string[] args) =>
        args.Length > 0
        && (IsHelpOption(args[0]) || IsVersionOption(args[0])
            || (!args[0].StartsWith('-') && !string.Equals(args[0], "serve", StringComparison.OrdinalIgnoreCase)));

    private static bool IsHelpOption(string arg) => arg is "--help" or "-h" or "-?";

    private static bool IsVersionOption(string arg) => arg is "--version" or "-v";

    public static CliArgs Parse(string[] args)
    {
        var result = new CliArgs();
        if (args.Length == 0)
        {
            result.Error = Texts.T("cli-run.args.noCommand");
            return result;
        }

        var first = args[0];
        if (IsHelpOption(first))
            first = "help";
        else if (IsVersionOption(first))
            first = "version";
        result.Command = first;
        if (!Commands.Contains(first))
        {
            result.Error = Texts.T("cli-run.args.unknownCommand", ("command", first));
            return result;
        }

        // Everything after a bare "--" is positional.
        var literal = false;
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (literal || !arg.StartsWith("--", StringComparison.Ordinal) || arg.Length == 2)
            {
                if (!literal && arg == "--")
                {
                    literal = true;
                    continue;
                }
                if (!literal && arg is "-h" or "-?")
                {
                    result._flags.Add("help");
                    continue;
                }
                result._positionals.Add(arg);
                continue;
            }

            var name = arg[2..];
            string? inlineValue = null;
            var eq = name.IndexOf('=');
            if (eq >= 0)
            {
                inlineValue = name[(eq + 1)..];
                name = name[..eq];
            }

            var isFlag = Flags.TryGetValue(name, out var flagCommands);
            var isValue = ValueOptions.TryGetValue(name, out var valueCommands);
            // A name may be a boolean flag for one command and a value option for another (origin).
            if (isFlag && (!isValue || Accepts(flagCommands!, first)))
            {
                if (!Accepts(flagCommands, first))
                    return result.Fail(Texts.T("cli-run.args.notApply", ("name", name), ("command", first)));
                if (inlineValue is not null)
                    return result.Fail(Texts.T("cli-run.args.noValue", ("name", name)));
                result._flags.Add(name);
            }
            else if (isValue)
            {
                if (!Accepts(valueCommands!, first))
                    return result.Fail(Texts.T("cli-run.args.notApply", ("name", name), ("command", first)));
                if (inlineValue is null)
                {
                    if (i + 1 >= args.Length)
                        return result.Fail(Texts.T("cli-run.args.needsValue", ("name", name)));
                    inlineValue = args[++i];
                }
                result._options[name] = inlineValue;
            }
            else
            {
                return result.Fail(Texts.T("cli-run.args.unknownOption", ("name", name)));
            }
        }

        return result;
    }

    private static bool Accepts(string[] commands, string command) =>
        commands.Contains("*") || commands.Contains(command);

    private CliArgs Fail(string message)
    {
        Error = message;
        return this;
    }

    /// <summary>Splits "a, b,c" into trimmed non-empty names; null when nothing is left.</summary>
    public static IReadOnlyList<string>? SplitList(string? value)
    {
        if (value is null) return null;
        var parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? null : parts;
    }

    /// <summary>The help text, one per language, with the line endings of the machine.</summary>
    public static string Usage => (Texts.T("cli-run.usage") + "\n" + Texts.T("backup.help")).ReplaceLineEndings();
}
