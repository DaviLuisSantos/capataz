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
        ["base"] = ["run"],
        ["worker"] = ["run", "errors"],
        ["model"] = ["run"],
        ["race"] = ["run"],
        ["continue"] = ["run"],
        ["effort"] = ["run"],
        ["from"] = ["stats"],
        ["to"] = ["stats"],
        ["since"] = ["errors"],
        ["origin"] = ["errors"],
        ["name"] = ["paired"],
        ["note"] = ["review"],
        ["subtask"] = ["steer"],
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
        ["repo-path"] = ["workspaces"],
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
        // workspaces context add options
        ["kind"] = ["workspaces"],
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
        ["yes"] = ["uninstall"],
        ["keep-data"] = ["uninstall"],
        ["rotate"] = ["remote"],
        ["tray"] = ["desktop"],
        ["origin"] = ["config"],
        ["json"] = ["config"],
        ["force"] = ["golden", "update"],
        ["help"] = ["*"],
        ["pinned"] = ["workspaces"],
        ["force-apply"] = ["workspaces"],
        ["include-archived"] = ["workspaces"],
    };

    public static readonly IReadOnlyList<string> Commands =
        ["serve", "stop", "restart", "run", "chat", "list", "status", "diff", "cancel", "steer", "resume", "review", "sync", "mcp", "stats", "errors", "paired", "golden", "budget", "config", "doctor", "desktop", "remote", "update", "uninstall", "help", "version", "workspaces"];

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
            result.Error = "No command given.";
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
            result.Error = $"Unknown command '{first}'.";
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
                    return result.Fail($"Option '--{name}' does not apply to '{first}'.");
                if (inlineValue is not null)
                    return result.Fail($"Option '--{name}' takes no value.");
                result._flags.Add(name);
            }
            else if (isValue)
            {
                if (!Accepts(valueCommands!, first))
                    return result.Fail($"Option '--{name}' does not apply to '{first}'.");
                if (inlineValue is null)
                {
                    if (i + 1 >= args.Length)
                        return result.Fail($"Option '--{name}' needs a value.");
                    inlineValue = args[++i];
                }
                result._options[name] = inlineValue;
            }
            else
            {
                return result.Fail($"Unknown option '--{name}'.");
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

    public const string Usage = """
        Usage: capataz <command> [options]

        Commands:
          serve                      Run the server in the foreground
          stop                       Stop the running server
          restart [--wait|--now]     Restart the server so it reads the edited config, and follow it until the new one
                                     answers; --wait (default) waits for the running jobs, --now does not
          update [--channel stable|beta] [--version <X>] [--rollback] [--check] [--force] [--now] [--wait]
                 [--status] [--repo <path>] [--install-dir <path>]
                                     Update the installed package (latest release of the channel, default beta; the
                                     files are checked against the release SHA-256) or, from a checkout, publish it
                                     (Windows). By default it waits for the running jobs; --now does not wait and
                                     interrupts them (as --force does), --wait follows the update and the new /health,
                                     --status prints the last update, --check only compares the installed version
                                     with the newest release, --version installs that tag, --rollback goes back to
                                     the previous version (and database backup) kept in the install folder
          uninstall [--keep-data] [--yes]
                                     Stop the server and the desktop and remove the installation (PATH entry,
                                     shortcut, start with Windows, installed apps entry and the folder); the data
                                     directory too unless --keep-data; asks y/N unless --yes
          run "<request>"            Plan and run a job in the current repository
          chat                       Interactive session in the current repository (also: capataz with no arguments
                                     in a terminal): each request is a job, the next one continues from it;
                                     /ajuda lists the slash commands (/status /diff /merge /pergunta /alterar /novo ... /sair)
          list                       List recent jobs
          status [id]                Show a job (or the server health when no id)
          diff <id>                  Print the integration diff of a job
          cancel <id>                Cancel a job
          steer <id> "<text>"        Correct the running worker of a job without cancelling it (--subtask <sid>;
                                     default: the running subtask scheduled last)
          resume <id>                Resume a job the server interrupted, keeping finished subtasks
          review <id> <verdict>      Record your check of an approved job: correct, wrong or partial (also certo,
                                     errado, parcial; --note <text>); counts in the false green rate of stats
          sync <id>                  Sync a completed job's integration branch with current HEAD
          mcp                        Run a stdio MCP server exposing Capataz tools
          stats [--from D] [--to D]  Usage and cost report (default: this month, UTC)
          stats --repairs            Repairs of the last days by worker and trigger: success and cost per working repair
          stats --trajectory         How the early-escalation rule would have fired on past runs (shadow mode; all
                                     history unless --from/--to)
          stats --advisor            How often the rule advisor agreed with the choices made (same period options)
          stats --duels              Duels (two-way races on idle quota): Bradley-Terry score per worker
          stats --quota-weights      Fit by NNLS how much each token kind moves the Claude quota (--window 5h|7d)
          errors [--since <N>d] [--worker <name>] [--origin <source>]  Failures of the last N days grouped by category, with examples (default: 7d)
          paired init <file>         Write a paired set from the tested changes of the past (--name <set>)
          paired run <file>          Run every task of the set in every arm, as deferrable jobs (--now: at once;
                                     --again: also the pairs that already have a job)
          paired report <set|file>   Compare the arms of a paired set, task by task
          golden init                Write golden.json (data directory) from approved jobs of the past, to curate
                                     (--from-history N: at most N candidates, default 50; --force: replace it)
          golden run                 Run every golden task as a deferrable job on its base commit (--now: at once;
                                     --force: even while the last run has jobs going)
          golden report              Approval of the last golden run against the previous one, task by task;
                                     exit 1 when it fell more than Golden:AlertDropPoints
          budget                     Show the monthly budget and Claude call limits
          config show [prefix]       Effective configuration as key = value (--origin: layer of each value;
                                      --json: raw JSON); prefix filters keys (e.g. Router)
          doctor                     Check git, codex, dsh and claude
          version                    Print the version (also --version, -v)
          remote token [--rotate]    Print the access token of remote mode (Capataz:Remote:Listen), creating it
                                     when missing; --rotate replaces it (the old one stops working at once)
          desktop                    Open the desktop app (Windows: capataz-desktop.exe next to capataz.exe), which
                                     starts the server when needed; --job <id> opens a job, --hotkey <keys> sets the
                                     global hotkey (default Ctrl+Alt+K, "off" disables), --tray starts in the tray

        Options for run (--test, --build, --workers and --force-claude also apply to chat):
          --test <cmd>               Test command (default: .capataz.json testCommand, else detected)
          --build <cmd>              Build command (default: .capataz.json buildCommand, else detected)
          --workers a,b              Allowed workers (default: .capataz.json workers)
          --plan-only                Only plan; do not run subtasks
          --skip-plan                No lead: one subtask with the whole request; escalates to a plan on failure
          --plan                     Force the lead to plan (default: the router decides)
          --continue <id>            Continue from a delivered job: builds on its integration branch (not with
                                     --worker, --base or --include-uncommitted)
          --base <ref>               Base ref (default: HEAD)
          --worker <name>            Skip the lead: run one task with this worker (needs --test)
          --include-uncommitted      Include uncommitted and untracked files (temporary commit)
          --force-claude             Ignore the Claude call limits for this job
          --question                 Read-only job: answer the request without changing, building or testing
                                     anything (not with --plan-only or --worker; default: the router decides)
          --change                   Change job: the router may not treat the request as a question
          --model <name>             Worker model (default: the router decides)
          --effort <level>           Worker reasoning effort: low, medium or high (default: the router decides)
          --review                   Run cross-model diff review after integration verification
          --race <2|3>               Race: N workers of different families solve the same request in parallel and the
                                     best verified result wins (not with --plan-only, --plan, --question, --worker
                                     or --model; --workers limits the contestants)
          --repro                    Bug fix: require a test that fails on the base and passes on the fix
                                     (default: detected from the request when there is a test command)
          --no-repro                 Never run the reproduction check (not with --repro)
          --defer                    Deferrable: wait until no other job is running and a subscription has quota
                                     going unused, then run
          --scout                    Run a read-only scout per subtask first and hand its findings to the worker
                                     (default: the server setting; never with --race or --question)
          --no-scout                 Never run the scout (not with --scout)

        Environment: CAPATAZ_URL (default http://127.0.0.1:5317), CAPATAZ_TOKEN (sent as a Bearer token when set)
        
        workspaces [create|list|get|update|delete|context|instructions]  Manage workspaces (projects)
          create <name> [--description <text>] [--icon <emoji>] [--color <hex>] [--repo-path <path>]
               [--default-base-ref <ref>] [--instructions <text>] [--memory-mode inherit|project_only]
               [--default-worker <name>] [--default-model <name>] [--test-command <cmd>] [--build-command <cmd>]
               [--auto-merge true|false] [--instructions-mode manual|suggest|auto] [--archived true|false]
          list [--include-archived]
          get <id>
          update <id> [--description <text>] [--icon <emoji>] [--color <hex>] [--repo-path <path>]
               [--default-base-ref <ref>] [--instructions <text>] [--memory-mode inherit|project_only]
               [--default-worker <name>] [--default-model <name>] [--test-command <cmd>] [--build-command <cmd>]
               [--auto-merge true|false] [--instructions-mode manual|suggest|auto] [--archived true|false]
          delete <id>
          context <id> add [--kind repo_path|note|file] [--label <text>] [--value <text>] [--pinned] [--sort-order <n>]
          context <id> remove <itemId>
          instructions <id> refresh [--force-apply]
          instructions <id> accept
          instructions <id> discard
          instructions <id> revert
        """;
}
