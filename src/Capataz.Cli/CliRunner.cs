using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Capataz.Client;
using Capataz.Client.I18n;
using Capataz.Core;
using Capataz.Cli.Install;
using Capataz.Core.Artifacts;
using Capataz.Core.Budget;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workspaces;

namespace Capataz.Cli;

/// <summary>
/// Runs one CLI invocation. Exit codes: 0 success, 1 the job/task did not succeed, 2 usage or connection error,
/// <see cref="RunServerExitCode"/> when the caller should start the server (<c>serve</c>).
/// </summary>
public sealed class CliRunner(
    TextWriter stdout,
    TextWriter stderr,
    HttpMessageHandler? handler = null,
    Func<CancellationToken, Task<bool>>? serverLauncher = null)
{
    public const int RunServerExitCode = -1;

    /// <summary>Repository the commands act on (default: the current directory).</summary>
    public string WorkingDirectory { get; set; } = Directory.GetCurrentDirectory();

    /// <summary>Overrides the data directory used to find <c>config.json</c> (default: env or the platform default).</summary>
    public string? DataDirectory { get; init; }

    /// <summary>Pause between SSE reconnects while a job is still running, and between health checks of <c>restart</c>.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for a freshly started server to answer /health.</summary>
    public TimeSpan ServerStartTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long <c>restart</c> waits for the new server once no job holds the old one (its drain plus the start).</summary>
    public TimeSpan RestartTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>Where the interactive session reads its lines (default: the console). Set by tests.</summary>
    public TextReader? Input { get; init; }

    public async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        // No arguments: the interactive session, but only with a real terminal (or an explicit Input);
        // piped without a command it stays a usage error.
        if (args.Length == 0 && (Input is not null || (!Console.IsInputRedirected && !Console.IsOutputRedirected)))
            args = ["chat"];

        // --continue <jobId> belongs to run only; it is taken out here so the generic parser never sees it.
        string? continuesFrom = null;
        if (args.Length > 0 && args[0] == "run")
        {
            var extracted = ExtractContinue(args);
            if (extracted.Error is not null)
                return Usage(extracted.Error);
            args = extracted.Args;
            continuesFrom = extracted.JobId;
        }

        var parsed = CliArgs.Parse(args);
        if (parsed.Error is not null)
        {
            stderr.WriteLine(parsed.Error);
            stderr.WriteLine();
            stderr.WriteLine(CliArgs.Usage);
            return 2;
        }

        if (parsed.Command == "help" || parsed.Has("help"))
        {
            stdout.WriteLine(CliArgs.Usage);
            return 0;
        }

        if (parsed.Command == "version")
        {
            var assembly = typeof(CliRunner).Assembly;
            var version = System.Reflection.CustomAttributeExtensions
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)?.InformationalVersion
                ?? assembly.GetName().Version?.ToString() ?? "unknown";
            stdout.WriteLine($"capataz {version}");
            return 0;
        }

        if (parsed.Command == "serve")
            return RunServerExitCode;

        if (parsed.Command == "doctor")
            return await DoctorAsync(ct).ConfigureAwait(false);

        if (parsed.Command == "backup" && parsed.Positionals is ["restore", var file])
            return await BackupCommand.RestoreAsync(file, parsed.Has("yes"), DataDirectory, Input ?? Console.In,
                stdout, stderr).ConfigureAwait(false);

        if (parsed.Command == "new")
            return await NewAsync(parsed, ct).ConfigureAwait(false);

        if (parsed.Command == "remote")
            return RemoteCommand(parsed);

        if (parsed.Command == "desktop")
            return LaunchDesktop(parsed);

        if (parsed.Command == "update" && parsed.Has("apply-detached"))
            return await ApplyDetachedAsync(parsed, ct).ConfigureAwait(false);

        using var client = new CapatazClient(CapatazClient.ResolveBaseUri(), handler, CapatazClient.ResolveToken());
        try
        {
            return parsed.Command switch
            {
                "run" => await RunJobAsync(parsed, client, ct, continuesFrom).ConfigureAwait(false),
                "chat" => await ChatAsync(parsed, client, ct).ConfigureAwait(false),
                "stop" => await StopAsync(client, ct).ConfigureAwait(false),
                "restart" => await RestartAsync(parsed, client, ct).ConfigureAwait(false),
                "update" => await UpdateAsync(parsed, client, ct).ConfigureAwait(false),
                "backup" => await BackupCommand.RunAsync(parsed, client, stdout, stderr, ct).ConfigureAwait(false),
                "uninstall" => await UninstallAsync(parsed, client, ct).ConfigureAwait(false),
                "list" => await ListAsync(client, ct).ConfigureAwait(false),
                "status" => await StatusAsync(parsed, client, ct).ConfigureAwait(false),
                "diff" => await DiffAsync(parsed, client, ct).ConfigureAwait(false),
                "artifacts" => await ArtifactsAsync(parsed, client, ct).ConfigureAwait(false),
                "cancel" => await CancelAsync(parsed, client, ct).ConfigureAwait(false),
                "pause" => await PauseAsync(parsed, client, ct).ConfigureAwait(false),
                "release" => await ReleaseAsync(parsed, client, ct).ConfigureAwait(false),
                "pr" => await PullRequestAsync(parsed, client, ct).ConfigureAwait(false),
                "steer" => await SteerAsync(parsed, client, ct).ConfigureAwait(false),
                "reply" => await ReplyAsync(parsed, client, ct).ConfigureAwait(false),
                "retry" => await RetryAsync(parsed, client, ct).ConfigureAwait(false),
                "resume" => await ResumeAsync(parsed, client, ct).ConfigureAwait(false),
                "review" => await ReviewAsync(parsed, client, ct).ConfigureAwait(false),
                "sync" => await SyncAsync(parsed, client, ct).ConfigureAwait(false),
                "mcp" => await McpAsync(client, ct).ConfigureAwait(false),
                "stats" => await StatsAsync(parsed, client, ct).ConfigureAwait(false),
                "errors" => await ErrorsAsync(parsed, client, ct).ConfigureAwait(false),
                "paired" => await PairedAsync(parsed, client, ct).ConfigureAwait(false),
                "golden" => await GoldenAsync(parsed, client, ct).ConfigureAwait(false),
                "config" => await ConfigAsync(parsed, client, ct).ConfigureAwait(false),
                "budget" => await BudgetAsync(client, ct).ConfigureAwait(false),
                "workspaces" => await WorkspacesAsync(parsed, client, ct).ConfigureAwait(false),
                "memory" => await MemoryAsync(parsed, client, ct).ConfigureAwait(false),
                _ => Usage(Texts.T("cli-run.args.unknownCommand", ("command", parsed.Command))),
            };
        }
        catch (ApiException ex)
        {
            stderr.WriteLine(Texts.T("cli-run.error", ("message", ex.Message)));
            return ex.Status == System.Net.HttpStatusCode.BadRequest || (int)ex.Status == 422 ? 2 : 1;
        }
        catch (HttpRequestException ex)
        {
            stderr.WriteLine(Texts.T("cli-run.unreachable", ("url", client.BaseUri), ("message", ex.Message)));
            stderr.WriteLine(Texts.T("cli-run.startIt"));
            return 2;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stderr.WriteLine(Texts.T("cli-run.interrupted"));
            return 1;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine(Texts.T("cli-run.timeout", ("url", client.BaseUri)));
            return 2;
        }
        catch (JsonException ex)
        {
            stderr.WriteLine(Texts.T("cli-run.badResponse", ("message", ex.Message)));
            return 2;
        }
        catch (InvalidDataException ex)
        {
            stderr.WriteLine(Texts.T("cli-run.error", ("message", ex.Message)));
            return 2;
        }
        catch (InvalidOperationException ex)
        {
            stderr.WriteLine(Texts.T("cli-run.error", ("message", ex.Message)));
            return 2;
        }
    }

    /// <summary>
    /// <c>remote token|fleet-token [--rotate]</c>: reads (or creates) the token file in the local data directory, so it only makes
    /// sense on the server machine; the server picks up a change without restarting. <c>remote add|list|revoke</c>: the other tokens
    /// and the browser sessions. <c>remote log</c>: the last sensitive actions.
    /// </summary>
    private int RemoteCommand(CliArgs parsed)
    {
        var days = DefaultTokenDays;
        var known = parsed.Positionals switch
        {
            ["token" or "fleet-token"] => parsed.Get("days") is null,
            ["log" or "list"] or ["revoke", _] => parsed.Get("days") is null && !parsed.Has("rotate"),
            ["add", var name] => !string.IsNullOrWhiteSpace(name) && !parsed.Has("rotate")
                && (parsed.Get("days") is not { } text
                    || (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out days)
                        && days is >= 1 and <= RemoteGrants.MaxTokenDays)),
            _ => false,
        };
        if (!known)
            return Usage(Texts.T("cli-run.remote.usage"));
        var directory = DataDirectory
                        ?? Environment.GetEnvironmentVariable("Capataz__DataDirectory")
                        ?? Capataz.Core.DataPaths.DefaultRoot();
        var audit = new AuditLog(directory);
        if (parsed.Positionals[0] == "log")
            return WriteAudit(audit);
        if (parsed.Positionals[0] is "add" or "list" or "revoke")
            return RemoteGrantsCommand(parsed.Positionals, days, directory, audit);
        var store = parsed.Positionals[0] == "fleet-token" ? new FleetToken(directory) : new RemoteToken(directory);
        if (!parsed.Has("rotate"))
        {
            stdout.WriteLine(store.GetOrCreate());
            return 0;
        }
        stdout.WriteLine(store.Rotate());
        RecordRemote(audit, "token.rotate", parsed.Positionals[0], "done");
        return 0;
    }

    private int RemoteGrantsCommand(IReadOnlyList<string> args, int days, string directory, AuditLog audit)
    {
        var main = new RemoteToken(directory);
        var grants = new RemoteGrants(directory, main, TimeProvider.System);
        try
        {
            switch (args[0])
            {
                case "add":
                    var (secret, created) = grants.AddToken(args[1], days);
                    RecordRemote(audit, "token.create", created.Id, "done");
                    stdout.WriteLine(secret);
                    // Apart from the token, so that a script can capture it alone.
                    stderr.WriteLine(Texts.T("cli-run.remote.added", ("id", created.Id), ("until", Day(created.ExpiresAt))));
                    return 0;
                case "revoke":
                    var revoked = grants.Revoke(args[1]);
                    RecordRemote(audit, "token.revoke", args[1], revoked is null ? "refused" : "done");
                    if (revoked is null)
                        return Usage(Texts.T("cli-run.remote.unknown", ("id", args[1])));
                    stdout.WriteLine(Texts.T("cli-run.remote.revoked", ("id", revoked.Id)));
                    return 0;
                default:
                    if (main.Current() is { } token)
                        stdout.WriteLine($"{AuditLog.TokenId(token)}  {Texts.T("cli-run.remote.main")}");
                    foreach (var g in grants.List())
                        stdout.WriteLine($"{g.Id}  " + Texts.T(
                            g.Kind == RemoteGrants.SessionKind ? "cli-run.remote.session" : "cli-run.remote.token",
                            ("name", g.Name ?? ""), ("parent", g.Parent?[..8] ?? ""), ("address", g.Address ?? "?"),
                            ("since", Day(g.CreatedAt)), ("until", Day(g.ExpiresAt))));
                    return 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine(Texts.T("cli-run.error", ("message", ex.Message)));
            return 1;
        }

        static string Day(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private void RecordRemote(AuditLog audit, string action, string target, string result)
    {
        try
        {
            audit.Append(new AuditEntry(DateTimeOffset.UtcNow, action, target, "cli", null, result));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine(Texts.T("cli-run.error", ("message", ex.Message)));
        }
    }

    private const int DefaultTokenDays = 90;

    private int WriteAudit(AuditLog audit)
    {
        var entries = audit.Last(50);
        if (entries.Count == 0)
            stdout.WriteLine(Texts.T("cli-run.remote.logEmpty"));
        foreach (var e in entries)
            stdout.WriteLine($"{e.At.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z  {e.Result,-7}  {e.Action,-14}  {e.Origin}"
                + (e.Token is null ? "" : $"  token {e.Token}") + (e.Target is null ? "" : $"  {e.Target}"));
        stdout.WriteLine(Texts.T("cli-run.log", ("path", audit.FilePath)));
        return 0;
    }

    private int Usage(string message)
    {
        stderr.WriteLine(message);
        return 2;
    }

    /// <summary>Takes <c>--continue &lt;id&gt;</c> / <c>--continue=&lt;id&gt;</c> out of the arguments of <c>run</c> (after a bare "--" nothing is an option).</summary>
    private static (string[] Args, string? JobId, string? Error) ExtractContinue(string[] args)
    {
        var kept = new List<string>(args.Length);
        string? jobId = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                kept.AddRange(args.Skip(i));
                break;
            }
            if (arg == "--continue" || arg.StartsWith("--continue=", StringComparison.Ordinal))
            {
                string? value;
                if (arg == "--continue")
                    value = i + 1 < args.Length ? args[++i] : null;
                else
                    value = arg["--continue=".Length..];
                if (string.IsNullOrWhiteSpace(value))
                    return (args, null, Texts.T("cli-run.args.continueNeedsId"));
                jobId = value.Trim();
                continue;
            }
            kept.Add(arg);
        }
        return ([.. kept], jobId, null);
    }

    /// <summary>The MCP client starts this process with the server possibly down: bring it up first, keeping stdout for the protocol.</summary>
    private async Task<int> McpAsync(CapatazClient client, CancellationToken ct)
    {
        if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
            return 2;
        return await new McpServer(client, Input ?? ConsoleStreams.Input(), stdout, token => IsInsideWorkerAsync(client, token)).RunAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Asked on every use, not once: the server's pid changes when it restarts.</summary>
    private static async Task<bool> IsInsideWorkerAsync(CapatazClient client, CancellationToken ct) =>
        await client.TryHealthAsync(ct).ConfigureAwait(false) is { } health
        && ProcessAncestry.DescendsFrom(Environment.ProcessId, health.Pid);

    // ---------------------------------------------------------------- chat

    private async Task<int> ChatAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count > 0)
            return Usage(Texts.T("cli-run.chat.noArgs"));
        if (args.Get("workers") is { } rawWorkers && CliArgs.SplitList(rawWorkers) is null)
            return Usage(Texts.T("cli-run.workersNeedName"));

        var repo = RepoConfig.Load(WorkingDirectory); // InvalidDataException -> exit 2
        var settings = RunSettings.Resolve(args, repo, WorkingDirectory);
        if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
            return 2;

        var live = Input is null && !Console.IsInputRedirected && !Console.IsOutputRedirected;
        var session = new InteractiveSession(
            client, Input ?? ConsoleStreams.Input(), stdout, stderr,
            new SessionSettings(
                WorkingDirectory, settings.TestCommand, settings.BuildCommand, settings.Workers,
                settings.ForceClaude, settings.DetectedKind, live, ReconnectDelay, settings.LacksTests,
                Profile: settings.Profile));
        return await session.RunAsync().ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- run

    private async Task<int> RunJobAsync(CliArgs args, CapatazClient client, CancellationToken ct, string? continuesFrom = null)
    {
        var prompt = args.PositionalText;
        if (string.IsNullOrWhiteSpace(prompt))
            return Usage(Texts.T("cli-run.run.needsRequest"));
        if (args.Get("profile") is not null)
        {
            if (string.IsNullOrWhiteSpace(args.Get("profile")))
                return Usage(Texts.T("cli-run.args.needsValue", ("name", "profile")));
            foreach (var incompatible in new[] { "worker", "race", "skip-plan", "question" })
                if (args.Get(incompatible) is not null || args.Has(incompatible))
                    return Usage(Texts.T("cli-run.useEither", ("first", "--profile"), ("second", "--" + incompatible)));
        }
        if (continuesFrom is not null)
        {
            if (args.Get("worker") is not null)
                return Usage(Texts.T("cli-run.run.continueWorker"));
            if (args.Get("base") is not null || args.Has("include-uncommitted"))
                return Usage(Texts.T("cli-run.run.continueBase"));
        }
        var after = CliArgs.SplitList(args.Get("after"));
        if (args.Get("after") is not null && after is null)
            return Usage(Texts.T("cli-run.args.needsValue", ("name", "after")));
        if (after is null && args.Get("until") is not null)
            return Usage(Texts.T("cli-run.run.untilNeedsAfter"));
        if (args.Get("until") is { } rawUntil && (string.IsNullOrWhiteSpace(rawUntil) || WaitConditions.Normalize(rawUntil) is null))
            return Usage(Texts.T("cli-run.run.untilValue", ("values", string.Join(", ", WaitConditions.All))));
        if (after is not null && args.Get("worker") is not null)
            return Usage(Texts.T("cli-run.useEither", ("first", "--after"), ("second", "--worker")));
        var wait = after is null ? null : new JobWait(after, WaitConditions.Normalize(args.Get("until"))!);
        var question = args.Has("question");
        if (question && args.Has("plan-only"))
            return Usage(Texts.T("cli-run.run.questionPlanOnly"));
        if (question && args.Get("worker") is not null)
            return Usage(Texts.T("cli-run.useEither", ("first", "--question"), ("second", "--worker")));
        var change = args.Has("change");
        if (question && change)
            return Usage(Texts.T("cli-run.useEither", ("first", "--question"), ("second", "--change")));

        // A single task has no project: its instructions and files would not reach the worker.
        if (args.Get("worker") is not null && !string.IsNullOrWhiteSpace(args.Get("workspace")))
            return Usage(Texts.T("cli-run.useEither", ("first", "--workspace"), ("second", "--worker")));

        int? race = null;
        if (args.Get("race") is { } rawRace)
        {
            if (!int.TryParse(rawRace, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n is not (2 or 3))
                return Usage(Texts.T("cli-run.run.raceNumber"));
            race = n;
            if (args.Has("plan-only"))
                return Usage(Texts.T("cli-run.run.racePlanOnly"));
            if (args.Has("plan"))
                return Usage(Texts.T("cli-run.run.racePlan"));
            if (question)
                return Usage(Texts.T("cli-run.run.raceQuestion"));
            if (args.Get("worker") is not null)
                return Usage(Texts.T("cli-run.useEither", ("first", "--race"), ("second", "--worker")));
            if (args.Get("model") is not null)
                return Usage(Texts.T("cli-run.run.raceModel"));
        }
        if (args.Has("repro") && args.Has("no-repro"))
            return Usage(Texts.T("cli-run.useEither", ("first", "--repro"), ("second", "--no-repro")));
        if (args.Has("repro") && question)
            return Usage(Texts.T("cli-run.run.reproQuestion"));
        bool? repro = args.Has("repro") ? true : args.Has("no-repro") ? false : null;
        if (args.Has("scout") && args.Has("no-scout"))
            return Usage(Texts.T("cli-run.useEither", ("first", "--scout"), ("second", "--no-scout")));
        bool? scout = args.Has("scout") ? true : args.Has("no-scout") ? false : null;

        var repo = RepoConfig.Load(WorkingDirectory); // InvalidDataException -> exit 2
        
        // Resolve --workspace: fetch workspace details and apply its defaults
        var workspaceId = args.Get("workspace");
        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
                return 2;
                
            var workspace = await ResolveWorkspaceAsync(client, workspaceId, ct).ConfigureAwait(false);
            if (workspace is null)
            {
                stderr.WriteLine(Texts.T("cli-run.workspaces.notFound", ("id", workspaceId)));
                return 2;
            }
            
            // Apply workspace defaults where CLI args not explicitly provided
            var ws = workspace.Workspace;
            workspaceId = ws.Id;
            if (ws.RepoPath is not null)
                WorkingDirectory = Path.GetFullPath(ws.RepoPath, WorkingDirectory);
            
            // Reload repo config from workspace path if it changed
            if (ws.RepoPath is not null)
                repo = RepoConfig.Load(WorkingDirectory);
            
            // Create a merged repo config with workspace defaults
            repo = (repo ?? new RepoConfig(null, null, null)) with
            {
                TestCommand = repo?.TestCommand ?? ws.TestCommand,
                BuildCommand = repo?.BuildCommand ?? ws.BuildCommand,
                Workers = repo?.Workers?.Count > 0 ? repo.Workers : (ws.DefaultWorker is not null ? [ws.DefaultWorker] : repo?.Workers),
            };
            
            stdout.WriteLine(Texts.T("cli-run.run.usingWorkspace", ("name", ws.Name), ("id", ws.Id)));
            if (ws.RepoPath is not null)
                stdout.WriteLine(Texts.T("cli-run.run.repoPath", ("path", ws.RepoPath)));
        }
        
        var settings = RunSettings.Resolve(args, repo, WorkingDirectory);
        if (settings.SkipPlan && settings.ForcePlan)
            return Usage(Texts.T("cli-run.useEither", ("first", "--plan"), ("second", "--skip-plan")));
        if (settings.SkipPlan && settings.PlanOnly)
            return Usage(Texts.T("cli-run.run.skipPlanPlanOnly"));
        if (settings.SkipPlan && settings.SingleWorker is not null)
            return Usage(Texts.T("cli-run.useEither", ("first", "--skip-plan"), ("second", "--worker")));
        if (!question && LocalGitIntent.Refusal(prompt) is not null)
        {
            if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
                return 2;
            if (await LocalGitPrompt.TryAsync(client, WorkingDirectory, prompt, args.Has("yes"),
                    () => Task.FromResult((Input ?? Console.In).ReadLine()), stdout, stderr, ct).ConfigureAwait(false) is { } exitCode)
                return exitCode;
        }
        if (continuesFrom is not null)
        {
            // The server inherits repo, commands and workers from the job it continues.
            if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
                return 2;
            return await RunFullJobAsync(client, prompt, settings, null, question ? true : change ? false : null, args.Has("review"), ct, race, repro, continuesFrom, scout, kind: args.Get("kind"), workspaceId: workspaceId, wait: wait).ConfigureAwait(false);
        }
        if (settings.DetectedKind is not null)
            stdout.WriteLine(Texts.T("cli-run.run.detected", ("kind", settings.DetectedKind), ("build", settings.BuildCommand ?? "-"), ("test", settings.TestCommand ?? "-")));
        if (settings.LacksTests && settings.SingleWorker is null && !settings.PlanOnly && !question)
            stderr.WriteLine(Texts.T("cli-run.run.noTest"));

        if (args.Get("workers") is { } rawWorkers && CliArgs.SplitList(rawWorkers) is null)
            return Usage(Texts.T("cli-run.workersNeedName"));
        if (settings.SingleWorker is not null)
        {
            // A single task has no delivery type.
            if (args.Get("kind") is not null) return Usage(Texts.T("cli-run.useEither", ("first", "--kind"), ("second", "--worker")));
            if (settings.PlanOnly) return Usage(Texts.T("cli-run.run.workerPlanOnly"));
            if (args.Get("workers") is not null) return Usage(Texts.T("cli-run.useEither", ("first", "--worker"), ("second", "--workers")));
            if (settings.TestCommand is null)
                return Usage(Texts.T("cli-run.run.workerNeedsTest"));
        }
        if (settings.IncludeUncommitted && settings.BaseRef is not null)
            return Usage(Texts.T("cli-run.run.uncommittedBase"));

        // Uncommitted work is invisible to the worktrees: warn, or capture it in a throwaway commit.
        var baseRef = settings.BaseRef;
        IReadOnlyList<string> pending = [];
        try
        {
            pending = await UncommittedSnapshot.PendingAsync(WorkingDirectory, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (settings.AdoptFolder)
        {
            // A folder without git has nothing uncommitted to warn about: the server adopts or refuses it.
        }
        if (pending.Count > 0)
        {
            if (settings.IncludeUncommitted)
            {
                baseRef = await UncommittedSnapshot.CreateAsync(WorkingDirectory, ct).ConfigureAwait(false);
                stderr.WriteLine(Texts.T("cli-run.run.including", ("n", pending.Count), ("commit", baseRef[..Math.Min(10, baseRef.Length)])));
            }
            else
            {
                stderr.WriteLine(Texts.T("cli-run.run.notVisible", ("n", pending.Count)));
                foreach (var p in pending.Take(5))
                    stderr.WriteLine($"  {p}");
                if (pending.Count > 5)
                    stderr.WriteLine(Texts.T("cli-run.run.andMore", ("n", pending.Count - 5)));
            }
        }

        if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
            return 2;

        if (await client.TryRemoteBehindAsync(WorkingDirectory, ct).ConfigureAwait(false) is { } behind)
            stderr.WriteLine(Texts.T("cli-run.warning", ("message", $"{Reports.BehindMessage(behind)}.")));

        return settings.SingleWorker is not null
            ? await RunSingleTaskAsync(client, prompt, settings, baseRef, ct).ConfigureAwait(false)
            : await RunFullJobAsync(client, prompt, settings, baseRef, question ? true : change ? false : null, args.Has("review"), ct, race, repro, scout: scout, defer: args.Has("defer"), kind: args.Get("kind"), workspaceId: workspaceId, wait: wait).ConfigureAwait(false);
    }

    private async Task<int> RunFullJobAsync(CapatazClient client, string prompt, RunSettings s, string? baseRef, bool? question, bool review, CancellationToken ct, int? race = null, bool? repro = null, string? continuesFrom = null, bool? scout = null, bool defer = false, string? kind = null, string? workspaceId = null, JobWait? wait = null)
    {
        workspaceId = string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim();
        // A project whose sessions are chats does not make a chat of a run; a continued job stays what it is.
        bool? chat = s.Profile is not null ? false : workspaceId is null || continuesFrom is not null ? null : false;
        if (s.Profile is not null) question = false;
        var request = continuesFrom is not null
            ? new CreateJobRequest(
                null, prompt, null, null, s.ExplicitWorkers ? s.Workers : null, null,
                s.PlanOnly ? true : null, s.ForceClaude ? true : null,
                s.SkipPlan ? true : s.ForcePlan ? false : null, s.SkipPlan ? true : null,
                ContinuesFrom: continuesFrom, Question: question, Model: s.Model, Effort: s.Effort, Review: review ? true : null,
                Race: race, ReproTest: repro, Scout: scout, Deferrable: defer ? true : null, WorkspaceId: workspaceId, Chat: chat,
                Origin: new JobOrigin("cli", null, null), Kind: kind, AdoptFolder: s.AdoptFolder ? true : null, Profile: s.Profile)
            : new CreateJobRequest(
                WorkingDirectory, prompt, s.TestCommand, s.BuildCommand, (question is true || race is not null) && !s.ExplicitWorkers ? null : s.Workers, baseRef,
                s.PlanOnly ? true : null, s.ForceClaude ? true : null,
                s.SkipPlan ? true : s.ForcePlan ? false : null, s.SkipPlan ? true : null,
                Question: question, Model: s.Model, Effort: s.Effort, Review: review ? true : null,
                Race: race, ReproTest: repro, Scout: scout, Deferrable: defer ? true : null, WorkspaceId: workspaceId, Chat: chat,
                Origin: new JobOrigin("cli", null, null), Kind: kind, AdoptFolder: s.AdoptFolder ? true : null, Profile: s.Profile);
        if (wait is not null)
            request = request with { WaitFor = wait.Jobs, WaitUntil = wait.Until };
        var created = await client.CreateJobAsync(request, ct).ConfigureAwait(false);
        stdout.WriteLine(continuesFrom is not null
            ? Texts.T("cli-run.job.continues", ("id", created.Id), ("from", continuesFrom))
            : Texts.T("cli-run.job.created", ("id", created.Id)));
        if (wait is not null)
        {
            // As long as the other jobs take: this one starts by itself, and is followed later.
            stdout.WriteLine(Texts.T("cli-run.job.waiting", ("jobs", string.Join(", ", wait.Jobs)), ("until", Reports.WaitLabel(wait.Until)), ("id", created.Id)));
            return 0;
        }
        if (defer)
        {
            // It may wait for hours: the job is followed later with `capataz job`.
            stdout.WriteLine(Texts.T("cli-run.job.deferred"));
            return 0;
        }
        return await FollowJobAsync(client, created.Id, ct).ConfigureAwait(false);
    }

    private async Task<int> FollowJobAsync(CapatazClient client, string jobId, CancellationToken ct, long afterEventId = 0)
    {
        JobState final;
        try
        {
            var finished = await FollowAsync(
                client, $"jobs/{jobId}/events",
                async () => (await client.GetJobAsync(jobId, ct).ConfigureAwait(false)).IsTerminal,
                ct, afterEventId).ConfigureAwait(false);
            if (!finished)
            {
                stderr.WriteLine(Texts.T("cli-run.job.lostStream", ("id", jobId)));
                return 1;
            }

            final = await client.GetJobAsync(jobId, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            // The job exists and was being followed: a server that no longer answers stopped, and picks it up again.
            stderr.WriteLine(Texts.T("cli-run.job.serverStopped", ("id", jobId)));
            return 1;
        }
        stdout.WriteLine();
        stdout.WriteLine($"Job {final.Id}: {Reports.StatusLabel(final)}");
        if (final.Unverified)
            stderr.WriteLine(Reports.TextUnverified(final) ?? Texts.T("cli-run.job.unverified"));
        if (final.Warning is not null)
            stderr.WriteLine(Texts.T("cli-run.warning", ("message", final.Warning)));
        foreach (var warning in Reports.DeliveryWarnings(final))
            stderr.WriteLine(Texts.T("cli-run.warning", ("message", warning)));
        if (final.Reason is not null)
            stdout.WriteLine(Texts.T("cli-run.job.reason", ("reason", EventRenderer.Reason(final.Reason)), ("kind", final.FailureKind is not null ? $" [{final.FailureKind}]" : "")));
        if (final.Status == JobStatus.Failed && final.LastTestOutput.Count > 0)
        {
            stdout.WriteLine(Texts.T("cli-run.job.lastTestOutput"));
            foreach (var l in final.LastTestOutput.TakeLast(15))
                stdout.WriteLine($"    {l}");
        }
        Reports.WriteJobFooter(stdout, final);
        if (final.Status == JobStatus.Failed && final.Reason?.StartsWith(JobRunner.ShutdownReason, StringComparison.Ordinal) == true)
            stderr.WriteLine(Texts.T("cli-run.job.serverStopped", ("id", final.Id)));
        if (final.UnresolvedBlocking > 0)
            stderr.WriteLine(Texts.Plural("cli-reports.reports.unresolvedBlocking", final.UnresolvedBlocking, ("id", final.Id)));
        if (final.EscalatedTo is { Length: > 0 } next)
        {
            stdout.WriteLine();
            stdout.WriteLine(Texts.T("cli-run.job.escalated", ("id", next)));
            return await FollowJobAsync(client, next, ct).ConfigureAwait(false);
        }
        return final.Status is JobStatus.Completed or JobStatus.Planned ? 0 : 1;
    }

    private async Task<int> RunSingleTaskAsync(CapatazClient client, string prompt, RunSettings s, string? baseRef, CancellationToken ct)
    {
        var created = await client.CreateTaskAsync(new
        {
            repoPath = WorkingDirectory,
            prompt,
            worker = s.SingleWorker,
            testCommand = s.TestCommand,
            baseRef,
            model = s.Model,
            effort = s.Effort,
        }, ct).ConfigureAwait(false);
        var id = created.GetProperty("id").GetString()!;
        stdout.WriteLine(Texts.T("cli-run.task.created", ("id", id), ("worker", s.SingleWorker)));

        var finished = await FollowAsync(
            client, $"tasks/{id}/events",
            async () => (await client.GetTaskAsync(id, ct).ConfigureAwait(false)).TryGetProperty("isTerminal", out var t) && t.ValueKind == JsonValueKind.True,
            ct).ConfigureAwait(false);
        if (!finished)
        {
            stderr.WriteLine(Texts.T("cli-run.task.lostStream", ("id", id)));
            return 1;
        }

        var task = await client.GetTaskAsync(id, ct).ConfigureAwait(false);
        var status = Prop(task, "status");
        stdout.WriteLine();
        stdout.WriteLine(Texts.T("cli-run.task.status", ("id", id), ("status", status), ("summary", Prop(task, "summary"))));
        if (Prop(task, "branch") is { Length: > 0 } branch)
            stdout.WriteLine(Texts.T("cli-run.task.branch", ("branch", branch)));
        if (task.TryGetProperty("workerResult", out var wr) && wr.ValueKind == JsonValueKind.Object)
        {
            var cost = wr.TryGetProperty("estimatedCostUsd", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDecimal(out var d) ? EventRenderer.Usd(d) : Texts.T("cli-run.na");
            var ms = wr.TryGetProperty("durationMs", out var du) && du.TryGetInt64(out var n) ? EventRenderer.Duration(n) : Texts.T("cli-run.na");
            stdout.WriteLine(Texts.T("cli-run.task.cost", ("cost", cost), ("duration", ms)));
        }
        return status == "approved" ? 0 : 1;
    }

    /// <summary>
    /// Follows the SSE stream until the server closes it and the job is terminal, reconnecting from the last
    /// durable event when the connection drops. Returns false if it gave up.
    /// </summary>
    private async Task<bool> FollowAsync(CapatazClient client, string eventsUrl, Func<Task<bool>> isTerminal, CancellationToken ct, long afterEventId = 0)
    {
        var renderer = new EventRenderer(stdout);
        long last = afterEventId;
        var failures = 0;
        while (true)
        {
            try
            {
                await client.StreamAsync(eventsUrl, last, frame =>
                {
                    if (long.TryParse(frame.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > last)
                        last = id;
                    renderer.Render(frame);
                    return Task.CompletedTask;
                }, ct).ConfigureAwait(false);
                failures = 0;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                failures++;
            }

            if (await isTerminal().ConfigureAwait(false))
                return true;
            if (failures >= 5)
                return false;
            await Task.Delay(ReconnectDelay, ct).ConfigureAwait(false);
        }
    }

    // ---------------------------------------------------------------- server lifecycle

    private async Task<bool> EnsureServerAsync(CapatazClient client, CancellationToken ct)
    {
        var launcher = serverLauncher ?? LaunchServerAsync;
        var result = await ServerBootstrap.EnsureAsync(
            async c => await client.TryHealthAsync(c).ConfigureAwait(false) is not null,
            c =>
            {
                stderr.WriteLine(Texts.T("cli-run.server.starting", ("url", client.BaseUri)));
                return launcher(c);
            },
            ServerStartTimeout,
            TimeSpan.FromMilliseconds(500),
            ct).ConfigureAwait(false);

        switch (result)
        {
            case ServerStartResult.AlreadyRunning or ServerStartResult.Started:
                return true;
            case ServerStartResult.LaunchFailed:
                stderr.WriteLine(Texts.T("cli-run.server.launchFailed"));
                return false;
            default:
                var serverLog = Path.Combine(Path.GetDirectoryName(Doctor.ConfigPath(DataDirectory))!, "logs", "server.log");
                stderr.WriteLine(Texts.T("cli-run.server.notReady", ("log", serverLog)));
                return false;
        }
    }

    /// <summary>Starts <c>&lt;this exe&gt; serve</c> detached, without a window.</summary>
    private static Task<bool> LaunchServerAsync(CancellationToken ct)
    {
        if (ServerBootstrap.ServeCommand(Environment.ProcessPath, System.Reflection.Assembly.GetEntryAssembly()?.Location) is not { } command)
            return Task.FromResult(false);
        return Task.FromResult(ServerBootstrap.StartDetached(command.Exe, command.Args, AppContext.BaseDirectory));
    }

    /// <summary>
    /// <c>capataz desktop</c>: starts capataz-desktop.exe (shipped next to capataz.exe) and returns; the desktop app
    /// starts the server itself when /health does not answer.
    /// </summary>
    private int LaunchDesktop(CliArgs parsed)
    {
        if (!OperatingSystem.IsWindows())
        {
            stderr.WriteLine(Texts.T("cli-run.desktop.windowsOnly"));
            return 2;
        }
        var exe = DesktopLauncher.Find(
            [Path.GetDirectoryName(Environment.ProcessPath), AppContext.BaseDirectory], File.Exists);
        if (exe is null)
        {
            stderr.WriteLine(Texts.T("cli-run.desktop.notFound", ("exe", DesktopLauncher.ExeName)));
            return 2;
        }
        // Shell execute: the desktop must not inherit this console's handles, or "capataz desktop | x" would wait for it.
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            Arguments = string.Join(' ', DesktopLauncher.Arguments(Environment.ProcessPath, parsed.Get("job"), parsed.Get("hotkey"), parsed.Has("tray"))
                .Select(a => a.Length == 0 || a.Contains(' ') || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a)),
        };
        try
        {
            using var process = Process.Start(psi);
            if (process is null)
            {
                stderr.WriteLine(Texts.T("cli-run.desktop.couldNotStart", ("exe", exe)));
                return 2;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            stderr.WriteLine(Texts.T("cli-run.desktop.couldNotStartReason", ("exe", exe), ("message", ex.Message)));
            return 2;
        }
        stdout.WriteLine(Texts.T("cli-run.desktop.started", ("exe", exe)));
        return 0;
    }

    private async Task<int> StopAsync(CapatazClient client, CancellationToken ct)
    {
        if (await client.TryHealthAsync(ct).ConfigureAwait(false) is null)
        {
            stdout.WriteLine(Texts.T("cli-run.server.notRunning"));
            return 0;
        }
        await client.StopAsync(ct).ConfigureAwait(false);
        stdout.WriteLine(Texts.T("cli-run.server.stopping"));
        return 0;
    }

    /// <summary>The local checks, plus what only a running server knows: whether it still uses an older config.</summary>
    private async Task<int> DoctorAsync(CancellationToken ct)
    {
        var code = await Doctor.RunAsync(stdout, DataDirectory, ct).ConfigureAwait(false);
        using var client = new CapatazClient(CapatazClient.ResolveBaseUri(), handler, CapatazClient.ResolveToken());
        Reports.WriteConfigPending(stdout, await client.TryHealthAsync(ct).ConfigureAwait(false));
        return code;
    }

    /// <summary>
    /// <c>capataz restart [--wait|--now]</c>: asks the server to replace itself, so it reads the edited config, and
    /// follows <c>/health</c> until another pid answers. Without a server it starts one.
    /// </summary>
    private async Task<int> RestartAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Has("now") && args.Has("wait"))
            return Usage(Texts.T("cli-run.restart.nowOrWait"));

        if (await client.TryHealthAsync(ct).ConfigureAwait(false) is not { } old)
        {
            if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
                return 2;
            if (await client.TryHealthAsync(ct).ConfigureAwait(false) is { } started)
                stdout.WriteLine(Texts.T("cli-run.restart.running", ("pid", started.Pid), ("url", client.BaseUri)));
            return 0;
        }

        JsonElement result;
        try
        {
            result = await client.RestartAsync(!args.Has("now"), ct).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.Status == System.Net.HttpStatusCode.InternalServerError)
        {
            stderr.WriteLine(Texts.T("cli-run.restart.replacementFailed", ("message", ex.Message), ("pid", old.Pid)));
            return 1;
        }

        var running = result.TryGetProperty("runningJobs", out var count) && count.TryGetInt32(out var n) ? n : 0;
        switch (Prop(result, "status"))
        {
            case "restarting":
                stdout.WriteLine(Texts.T("cli-run.restart.restarting", ("pid", old.Pid)));
                if (running > 0)
                    stdout.WriteLine(Texts.T("cli-run.restart.jobsStopping", ("n", running)));
                break;
            case "waiting":
                stdout.WriteLine(Texts.T("cli-run.restart.waiting", ("n", running)));
                break;
            default:
                stderr.WriteLine(Texts.T("cli-run.restart.notAccepted"));
                return 1;
        }
        return await WaitForRestartAsync(client, old.Pid, Prop(result, "status") == "waiting" ? running : 0, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Follows <c>/health</c> until a pid other than <paramref name="oldPid"/> answers. <see cref="RestartTimeout"/> only
    /// counts while no job holds the restart, so a long job does not end the wait.
    /// </summary>
    private async Task<int> WaitForRestartAsync(CapatazClient client, int oldPid, int waitingFor, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + RestartTimeout;
        while (true)
        {
            var health = await client.TryHealthAsync(ct).ConfigureAwait(false);
            if (health is not null && health.Pid != oldPid)
            {
                stdout.WriteLine(Texts.T("cli-run.restart.restarted", ("pid", health.Pid), ("url", client.BaseUri)));
                return 0;
            }
            if (waitingFor > 0)
            {
                var running = health is null ? 0 : health.RunningJobs ?? waitingFor;
                if (running != waitingFor && running > 0)
                    stdout.WriteLine(Texts.T("cli-run.restart.stillRunning", ("n", running)));
                waitingFor = running;
                deadline = DateTime.UtcNow + RestartTimeout;
            }
            else if (DateTime.UtcNow >= deadline)
            {
                var serverLog = Path.Combine(Path.GetDirectoryName(Doctor.ConfigPath(DataDirectory))!, "logs", "server.log");
                stderr.WriteLine(health is null
                    ? Texts.T("cli-run.restart.newNoAnswer", ("log", serverLog))
                    : Texts.T("cli-run.restart.oldRunning", ("pid", oldPid), ("log", serverLog)));
                return 1;
            }
            await Task.Delay(ReconnectDelay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <c>capataz update</c>: asks the running server to publish this checkout (or, without one, install the latest
    /// release package) and restart itself (the updater is detached from the server, so it survives the restart), or runs
    /// the updater directly when no server answers.
    /// </summary>
    private async Task<int> UpdateAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        var dataDirectory = DataDirectory
                            ?? Environment.GetEnvironmentVariable("Capataz__DataDirectory")
                            ?? Capataz.Core.DataPaths.DefaultRoot();

        if (args.Has("status"))
        {
            if (Updater.ReadProgress(dataDirectory) is not { } recorded)
            {
                stdout.WriteLine(Texts.T("cli-run.update.none"));
                return 0;
            }
            stdout.WriteLine(Texts.T("cli-run.update.status", ("phase", recorded.Phase), ("message", recorded.Message)));
            stdout.WriteLine(Texts.T("cli-run.log", ("path", recorded.Log ?? Updater.LogPath(dataDirectory))));
            return recorded.Phase == "failed" ? 1 : 0;
        }

        var channel = args.Get("channel")?.Trim().ToLowerInvariant();
        if (channel is not null && channel is not (UpdateChannel.Stable or UpdateChannel.Beta))
            return Usage(Texts.T("cli-run.update.channel"));
        if (args.Has("rollback") && (args.Get("version") is not null || args.Has("check")))
            return Usage(Texts.T("cli-run.update.rollback"));

        if (args.Has("check"))
            return await CheckUpdateAsync(args, client, channel, ct).ConfigureAwait(false);

        // A status file left by an earlier run must not count as this update finishing.
        var earlier = Updater.ReadProgress(dataDirectory);

        // Off Windows only the installed package updates: a clone in the current folder is not the target.
        var repo = args.Get("repo") ?? (OperatingSystem.IsWindows() ? Updater.FindCheckout(WorkingDirectory) : null);

        if (await client.TryHealthAsync(ct).ConfigureAwait(false) is null)
        {
            if (!Updater.TryResolve(
                    repo, args.Get("install-dir"), BaseConfig.BuildRepoRoot(), dataDirectory, out var target, out var error,
                    binaryDirectory: Path.GetDirectoryName(Environment.ProcessPath)))
            {
                stderr.WriteLine(Texts.T("cli-run.error", ("message", error)));
                return 2;
            }
            if (!Updater.Launch(
                    target, dataDirectory, out var launchError, client.BaseUri.ToString().TrimEnd('/'), channel ?? UpdateOptions.DefaultChannelFor(CurrentVersion.Get()),
                    args.Get("version"), args.Has("rollback"), args.Has("force")))
            {
                stderr.WriteLine(Texts.T("cli-run.error", ("message", launchError)));
                return 2;
            }
            stdout.WriteLine(Texts.T("cli-run.update.background", ("url", client.BaseUri)));
            stdout.WriteLine(Texts.T("cli-run.log", ("path", Updater.LogPath(dataDirectory))));
            return args.Has("wait") ? await WaitForUpdateAsync(client, dataDirectory, earlier, ct).ConfigureAwait(false) : 0;
        }

        var result = await client.TriggerUpdateAsync(
            !args.Has("now"), repo, args.Get("install-dir"), ct, channel, args.Get("version"), args.Has("rollback"), args.Has("force")).ConfigureAwait(false);
        var status = Prop(result, "status");
        var running = result.TryGetProperty("runningJobs", out var count) && count.TryGetInt32(out var n) ? n : 0;
        switch (status)
        {
            case "updating":
                stdout.WriteLine(Texts.T("cli-run.update.started"));
                break;
            case "waiting":
                stdout.WriteLine(Texts.T("cli-run.update.scheduled", ("n", running)));
                break;
            default:
                stderr.WriteLine(Texts.T("cli-run.update.notStarted"));
                return 1;
        }
        stdout.WriteLine(Texts.T("cli-run.log", ("path", Updater.LogPath(dataDirectory))));
        return args.Has("wait") ? await WaitForUpdateAsync(client, dataDirectory, earlier, ct).ConfigureAwait(false) : 0;
    }

    /// <summary>Internal <c>update --apply-detached</c>: the copied executable applies the package update.</summary>
    private async Task<int> ApplyDetachedAsync(CliArgs args, CancellationToken ct)
    {
        var installDir = args.Get("install-dir");
        var dataDir = args.Get("data-dir");
        if (string.IsNullOrWhiteSpace(installDir) || string.IsNullOrWhiteSpace(dataDir))
            return Usage(Texts.T("cli-run.update.applyNeeds"));
        var request = new UpdateRequest(
            installDir, dataDir, args.Get("url") ?? Updater.DefaultServerUrl, args.Get("channel") ?? UpdateOptions.DefaultChannelFor(CurrentVersion.Get()),
            args.Get("version"), args.Has("rollback"), args.Has("force"), args.Get("package-file"));
        return await UpdateApplier.RunAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary><c>capataz update --check</c>: prints the installed version and the newest release of the channel.</summary>
    private async Task<int> CheckUpdateAsync(CliArgs args, CapatazClient client, string? channel, CancellationToken ct)
    {
        var current = CurrentVersion.Get();
        channel ??= (await client.TryUpdateAvailableAsync(ct).ConfigureAwait(false))?.Channel ?? UpdateOptions.DefaultChannelFor(CurrentVersion.Get());
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Capataz-Update");
        var latest = args.Get("version") is { } fixedVersion
            ? await new ReleaseFeed(http).ByVersionAsync(fixedVersion, ct).ConfigureAwait(false)
            : await new ReleaseFeed(http).LatestAsync(channel, ct).ConfigureAwait(false);
        stdout.WriteLine(Texts.T("cli-run.update.installed", ("version", current)));
        if (latest is null)
        {
            stdout.WriteLine(Texts.T("cli-run.update.latestNone", ("channel", channel)));
            return 0;
        }
        stdout.WriteLine(Texts.T("cli-run.update.latest", ("channel", channel), ("version", latest.Version)));
        stdout.WriteLine(SemVersion.Compare(latest.Version, current) > 0
            ? Texts.T("cli-run.update.newer")
            : Texts.T("cli-run.update.upToDate"));
        return 0;
    }

    /// <summary>
    /// <c>capataz uninstall [--keep-data] [--yes]</c>: confirms, stops the server and the desktop, then removes the
    /// installation (<see cref="Uninstaller"/>).
    /// </summary>
    private async Task<int> UninstallAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        var processPath = Environment.ProcessPath;
        var installDir = processPath is null ? null : Path.GetDirectoryName(processPath);
        if (string.IsNullOrEmpty(installDir) || string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            stderr.WriteLine(Texts.T("cli-run.uninstall.onlyInstalled"));
            return 2;
        }
        var dataDirectory = DataDirectory
                            ?? Environment.GetEnvironmentVariable("Capataz__DataDirectory")
                            ?? Capataz.Core.DataPaths.DefaultRoot();
        var keepData = args.Has("keep-data");

        if (!args.Has("yes"))
        {
            stdout.WriteLine(Texts.T(keepData ? "cli-run.uninstall.keepData" : "cli-run.uninstall.withData", ("dir", installDir), ("data", dataDirectory)));
            stdout.Write(Texts.T("cli-run.uninstall.confirm"));
            var answer = (Input ?? Console.In).ReadLine()?.Trim().ToLowerInvariant();
            if (answer is not ("s" or "sim" or "y" or "yes"))
            {
                stdout.WriteLine(Texts.T("cli-run.uninstall.cancelled"));
                return 1;
            }
        }

        if (await client.TryHealthAsync(ct).ConfigureAwait(false) is not null)
        {
            stdout.WriteLine(Texts.T("cli-run.uninstall.stopping"));
            try { await client.StopAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is ApiException or HttpRequestException) { }
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (await client.TryHealthAsync(ct).ConfigureAwait(false) is not null)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    stderr.WriteLine(Texts.T("cli-run.uninstall.didNotStop"));
                    return 1;
                }
                await Task.Delay(ReconnectDelay, ct).ConfigureAwait(false);
            }
        }
        StopDesktop(installDir);

        var plan = new Uninstaller(new Capataz.Cli.Install.UserEnvironment()).Run(installDir, dataDirectory, keepData);
        stdout.WriteLine(plan.Removed.Count > 0
            ? Texts.T("cli-run.uninstall.removed", ("items", string.Join(", ", plan.Removed)))
            : Texts.T("cli-run.uninstall.nothing"));
        if (plan.InstallDirScheduled)
            stdout.WriteLine(Texts.T(plan.DataRemoved ? "cli-run.uninstall.folderWithData" : "cli-run.uninstall.folder", ("dir", installDir)));
        if (plan.Note is not null)
            stdout.WriteLine(plan.Note);
        return 0;
    }

    private static void StopDesktop(string installDir)
    {
        var name = OperatingSystem.IsWindows() ? "capataz-desktop.exe" : "capataz-desktop";
        var exe = Path.Combine(installDir, name);
        // Only the desktop of this installation: another copy (a checkout build, say) stays open.
        var running = UpdateApplier.DesktopProcesses(installDir);
        try
        {
            if (running.Count == 0 || !File.Exists(exe))
                return;
            ServerBootstrap.StartDetached(exe, ["--quit"], installDir);
            foreach (var p in running)
            {
                try { p.WaitForExit(10_000); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        finally
        {
            foreach (var p in running) p.Dispose();
        }
    }

    /// <summary>Follows the status file and the new <c>/health</c> until the server that comes back answers.</summary>
    private async Task<int> WaitForUpdateAsync(CapatazClient client, string dataDirectory, UpdateProgress? earlier, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMinutes(10);
        UpdateProgress? last = null;
        var downSeen = false;
        while (DateTime.UtcNow < deadline)
        {
            // By run, not by time: right after another update, its "done" is recent and would end this wait too early.
            var progress = Updater.ReadProgress(dataDirectory);
            if (progress is not null && progress.Run == earlier?.Run)
                progress = null;
            if (progress is not null && progress.Phase != last?.Phase)
            {
                stdout.WriteLine($"  {progress.Phase}: {progress.Message}");
                last = progress;
            }
            if (progress?.Phase == "failed")
            {
                stderr.WriteLine(Texts.T("cli-run.update.failed", ("log", progress.Log ?? Updater.LogPath(dataDirectory))));
                return 1;
            }
            if (progress?.Phase == "cancelled")
            {
                stderr.WriteLine(Texts.T("cli-run.update.cancelled"));
                return 1;
            }

            var health = await client.TryHealthAsync(ct).ConfigureAwait(false);
            // "done" without a server answering: the version was already the newest and nothing was started.
            if (health is null && progress?.Phase == "done")
                return 0;
            if (health is not null && (downSeen || progress?.Phase == "done"))
            {
                stdout.WriteLine(Texts.T("cli-run.update.done", ("version", health.Version), ("pid", health.Pid), ("url", client.BaseUri)));
                return 0;
            }
            if (health is null)
                downSeen = true;
            await Task.Delay(ReconnectDelay, ct).ConfigureAwait(false);
        }
        stderr.WriteLine(Texts.T("cli-run.update.timeout", ("log", last?.Log ?? Updater.LogPath(dataDirectory))));
        return 1;
    }

    // ---------------------------------------------------------------- read-only commands

    private async Task<int> ListAsync(CapatazClient client, CancellationToken ct)
    {
        Reports.WriteJobList(stdout, await client.ListJobsAsync(20, ct).ConfigureAwait(false));
        return 0;
    }

    private async Task<int> StatusAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count == 0)
        {
            if (await client.TryHealthAsync(ct).ConfigureAwait(false) is not { } health)
            {
                stderr.WriteLine(Texts.T("cli-run.server.notRunningAt", ("url", client.BaseUri)));
                return 2;
            }
            Reports.WriteHealth(stdout, health);
            if (await client.TryUpdateAvailableAsync(ct).ConfigureAwait(false) is { Available: true, Latest: { } latest })
                stdout.WriteLine(Texts.T("cli-run.status.versionAvailable", ("version", latest)));
            return 0;
        }
        Reports.WriteJobDetail(stdout, await client.GetJobAsync(args.Positionals[0], ct).ConfigureAwait(false));
        return 0;
    }

    private async Task<int> DiffAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1) return Usage(Texts.T("cli-run.needsJobId", ("command", "diff")));
        stdout.Write(await client.GetJobDiffAsync(args.Positionals[0], ct).ConfigureAwait(false));
        return 0;
    }

    /// <summary><c>capataz new motion|document|general &lt;folder> [--engine &lt;name>] [--three] [--install-skills]</c>: needs no server.</summary>
    private async Task<int> NewAsync(CliArgs args, CancellationToken ct)
    {
        if (args.Positionals is not [var kind, var folder] || !NewProject.Accepts(kind, args.Get("engine"), args.Has("three")))
            return Usage(Texts.T("cli-run.new.usage"));

        var engine = NewProject.EngineOf(kind, args.Get("engine"), args.Has("three"));
        stdout.WriteLine(Texts.T("cli-run.new.creating", ("kind", engine is null ? kind : $"{kind}, {engine}")));
        var path = Path.GetFullPath(folder, WorkingDirectory);
        if (await NewProject.Default.CreateAsync(kind, engine, path, ct, installSkills: args.Has("install-skills"), three: args.Has("three")).ConfigureAwait(false) is { } problem)
        {
            stderr.WriteLine(problem);
            return 1;
        }
        stdout.WriteLine(Texts.T("cli-run.new.created", ("path", path)));
        return 0;
    }

    /// <summary><c>capataz artifacts &lt;jobId> [--save &lt;dir>]</c>: lists the latest version of each file; <c>--save</c> downloads the final ones.</summary>
    private async Task<int> ArtifactsAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1) return Usage(Texts.T("cli-run.needsJobId", ("command", "artifacts")));
        var latest = (await client.ListArtifactsAsync(args.Positionals[0], ct).ConfigureAwait(false))
            .GroupBy(a => a.Name, StringComparer.Ordinal)
            .Select(g => g.MaxBy(a => a.Version)!)
            .ToList();
        Reports.WriteArtifacts(stdout, latest);
        if (args.Get("save") is not { } save)
            return 0;

        var finals = latest.Where(a => a.Role == ArtifactRoles.Final).ToList();
        if (finals.Count == 0)
        {
            stdout.WriteLine(Texts.T("cli-run.artifacts.noFinal"));
            return 0;
        }
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(save, WorkingDirectory));
        var code = 0;
        foreach (var artifact in finals)
        {
            // The name comes from the server: it must not lead out of the folder.
            var target = Path.GetFullPath(artifact.Name, folder);
            if (!target.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                stderr.WriteLine(Texts.T("cli-run.artifacts.unsafeName", ("name", artifact.Name)));
                code = 1;
                continue;
            }
            try
            {
                await client.DownloadArtifactAsync(artifact.Id, target, ct).ConfigureAwait(false);
                stdout.WriteLine(Texts.T("cli-run.artifacts.saved", ("path", target)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                stderr.WriteLine(Texts.T("cli-run.error", ("message", ex.Message)));
                code = 1;
            }
        }
        return code;
    }

    private async Task<int> ResumeAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1) return Usage(Texts.T("cli-run.needsJobId", ("command", "resume")));
        var state = await client.ResumeJobAsync(args.Positionals[0], ct).ConfigureAwait(false);
        stdout.WriteLine(Texts.T("cli-run.resume.resumed", ("id", state.Id), ("done", state.CompletedSubtasks.Count), ("total", state.Subtasks.Count)));
        return await FollowJobAsync(client, state.Id, ct, state.LastEventId).ConfigureAwait(false);
    }

    private async Task<int> SyncAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1) return Usage(Texts.T("cli-run.needsJobId", ("command", "sync")));
        var result = await client.SyncBaseAsync(args.Positionals[0], ct).ConfigureAwait(false);
        stdout.WriteLine(Texts.T("cli-run.sync.result", ("status", result.Status),
            ("repaired", result.Repaired ? Texts.T("cli-run.sync.repaired") : ""), ("reason", result.Status == SyncStatuses.AlreadySyncing
                ? Texts.T("cli-run.sync.alreadySyncing", ("id", args.Positionals[0])) : result.Reason ?? "")).TrimEnd());
        return result.Status is SyncStatuses.Ok or SyncStatuses.AlreadyUpToDate ? 0 : 1;
    }

    private async Task<int> CancelAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1) return Usage(Texts.T("cli-run.needsJobId", ("command", "cancel")));
        await client.CancelJobAsync(args.Positionals[0], ct).ConfigureAwait(false);
        stdout.WriteLine(Texts.T("cli-run.cancel.requested", ("id", args.Positionals[0])));
        return 0;
    }

    private async Task<int> PauseAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1) return Usage(Texts.T("cli-run.needsJobId", ("command", "pause")));
        var id = args.Positionals[0];
        var result = await client.PauseAsync(id, ct).ConfigureAwait(false);
        if (result.Status is "paused" or "requested")
        {
            stdout.WriteLine(Texts.T(result.Status == "paused" ? "cli-run.pause.paused" : "cli-run.pause.requested", ("id", id)));
            return 0;
        }
        stderr.WriteLine(Texts.T(result.Status == "notFound" ? "cli-run.pause.notFound" : "cli-run.pause.notRunning", ("id", id)));
        return 1;
    }

    private async Task<int> ReleaseAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1) return Usage(Texts.T("cli-run.needsJobId", ("command", "release")));
        var state = await client.ReleaseJobAsync(args.Positionals[0], ct).ConfigureAwait(false);
        stdout.WriteLine(Texts.T("cli-run.release.released", ("id", state.Id)));
        return 0;
    }

    /// <summary><c>capataz pr &lt;jobId> [--title &lt;t>] [--base &lt;branch>] [--draft]</c>: pushes the job's branch and opens or updates its pull request.</summary>
    private async Task<int> PullRequestAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1) return Usage(Texts.T("cli-run.needsJobId", ("command", "pr")));
        var id = args.Positionals[0];
        var request = new CreatePullRequestRequest(args.Get("title"), null, args.Get("base"), args.Has("draft"));
        var result = await client.OpenPullRequestAsync(id, request, ct).ConfigureAwait(false);
        if (result.Status is PullRequestStatuses.Opened or PullRequestStatuses.Updated)
        {
            stdout.WriteLine(Texts.T(result.Status == PullRequestStatuses.Opened ? "cli-run.pr.opened" : "cli-run.pr.updated",
                ("id", id), ("number", result.Number), ("url", result.Url)));
            return 0;
        }
        stderr.WriteLine(Texts.T("cli-run.pr.failed", ("id", id), ("message", result.Message ?? result.Status)));
        return 1;
    }

    private async Task<int> SteerAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2) return Usage(Texts.T("cli-run.steer.needs"));
        var text = string.Join(' ', args.Positionals.Skip(1));
        var result = await client.SteerAsync(args.Positionals[0], args.Get("subtask"), text, ct).ConfigureAwait(false);
        stdout.WriteLine($"Job {args.Positionals[0]}: {DescribeSteer(result)}");
        return 0;
    }

    /// <summary>One line for the answer of a steer: which subtask got the correction and how.</summary>
    internal static string DescribeSteer(System.Text.Json.JsonElement result)
    {
        static string? Str(System.Text.Json.JsonElement e, string name) =>
            e.ValueKind == System.Text.Json.JsonValueKind.Object && e.TryGetProperty(name, out var v)
            && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
        var how = Str(result, "method") switch
        {
            "turn_interrupt" => Texts.T("cli-run.steer.turnInterrupt"),
            "session_cancel" => Texts.T("cli-run.steer.sessionCancel"),
            "restart" => Texts.T("cli-run.steer.restart"),
            var other => other ?? Texts.T("cli-run.steer.other"),
        };
        return Texts.T("cli-run.steer.sent", ("subtask", Str(result, "subtaskId")), ("how", how));
    }

    /// <summary>
    /// <c>capataz reply &lt;jobId> "&lt;answer>" [--question &lt;id>]</c>: answers a worker's question; without
    /// <c>--question</c>, the only pending one.
    /// </summary>
    private async Task<int> ReplyAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2) return Usage(Texts.T("cli-run.reply.needs"));
        var jobId = args.Positionals[0];
        var answer = string.Join(' ', args.Positionals.Skip(1));
        var questionId = args.Get("question");
        if (questionId is null)
        {
            var pending = (await client.GetJobAsync(jobId, ct).ConfigureAwait(false)).PendingQuestions;
            if (pending.Count == 0)
            {
                stderr.WriteLine(Texts.T("cli-run.reply.none", ("id", jobId)));
                return 1;
            }
            if (pending.Count > 1)
                return Usage(Texts.T("cli-run.reply.ambiguous", ("id", jobId), ("ids", string.Join(", ", pending.Select(q => q.QuestionId)))));
            questionId = pending[0].QuestionId;
        }
        await client.ReplyQuestionAsync(jobId, questionId, answer, ct).ConfigureAwait(false);
        stdout.WriteLine(Texts.T("cli-run.reply.sent", ("id", jobId), ("question", questionId)));
        return 0;
    }

    /// <summary><c>capataz retry &lt;jobId> &lt;subtaskId></c>: runs a running subtask again, with another worker when asked.</summary>
    private async Task<int> RetryAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 2) return Usage(Texts.T("cli-run.retry.needs"));
        var (jobId, subtaskId) = (args.Positionals[0], args.Positionals[1]);
        await client.RetrySubtaskAsync(jobId, subtaskId, args.Get("worker"), args.Get("model"), args.Get("effort"),
            args.Has("from-scratch"), ct).ConfigureAwait(false);
        stdout.WriteLine(Texts.T("cli-run.retry.sent", ("id", jobId), ("subtask", subtaskId)));
        return 0;
    }

    private async Task<int> ReviewAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 2) return Usage(Texts.T("cli-run.review.needs"));
        if (ReviewVerdicts.Parse(args.Positionals[1]) is not { } verdict)
            return Usage(Texts.T("cli-run.review.unknownVerdict", ("verdict", args.Positionals[1])));
        await client.ReviewJobAsync(args.Positionals[0], verdict, args.Get("note"), ct).ConfigureAwait(false);
        stdout.WriteLine(Texts.T("cli-run.review.done", ("id", args.Positionals[0]), ("verdict", verdict)));
        return 0;
    }

    private async Task<int> StatsAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (!TryParseDate(args.Get("from"), out var from)) return Usage(Texts.T("cli-run.stats.invalidDate", ("option", "--from"), ("value", args.Get("from"))));
        if (!TryParseDate(args.Get("to"), out var to)) return Usage(Texts.T("cli-run.stats.invalidDate", ("option", "--to"), ("value", args.Get("to"))));
        // A bare date for --to means "through that day".
        if (to is { } end && args.Get("to") is { Length: <= 10 })
            to = end.AddDays(1);
        if (args.Has("timing"))
        {
            if (args.Positionals.Count != 1)
                return Usage(Texts.T("cli-reports.timing.usage"));
            var timing = await client.GetTimingAsync(args.Positionals[0], ct).ConfigureAwait(false);
            if (args.Has("json"))
                stdout.WriteLine(JsonSerializer.Serialize(timing, CapatazJson.Options));
            else
                Reports.WriteTiming(stdout, timing);
        }
        else if (args.Has("repairs"))
        {
            var arms = await client.GetRepairStatsAsync(ct).ConfigureAwait(false);
            stdout.WriteLine(Texts.T("cli-run.repairs.header"));
            foreach (var a in arms)
                stdout.WriteLine(Texts.T("cli-run.repairs.row",
                    ("worker", a.Worker), ("trigger", a.Trigger), ("rung", a.Rung), ("successes", a.Successes), ("attempts", a.Attempts),
                    ("rate", Percent(a.Rate)), ("low", Percent(a.WilsonLow)), ("high", Percent(a.WilsonHigh)),
                    ("cost", Num(a.MeanCostUsd, "0.0000")),
                    ("perSuccess", a.CostPerSuccessUsd is { } c
                        ? Texts.T("cli-run.repairs.cost", ("cost", Num(c, "0.0000")))
                        : Texts.T("cli-run.repairs.noneWorked"))));
            if (arms.Count == 0)
                stdout.WriteLine(Texts.T("cli-run.repairs.none"));
        }
        else if (args.Has("trajectory"))
            WriteTrajectory(await client.GetTrajectoryReportAsync(
                args.Get("from") is null ? null : from, args.Get("to") is null ? null : to, ct).ConfigureAwait(false));
        else if (args.Has("duels"))
            WriteDuels(await client.GetDuelReportAsync(ct).ConfigureAwait(false));
        else if (args.Has("quota-weights"))
        {
            if (!QuotaWindows.TryParse(args.Get("window"), out var window))
                return Usage(Texts.T("cli-run.stats.invalidWindow", ("value", args.Get("window"))));
            return WriteQuotaWeights(await client.GetQuotaWeightsAsync(window, ct).ConfigureAwait(false));
        }
        else if (args.Has("advisor"))
            WriteAdvisor(await client.GetAdvisorReportAsync(from, to, ct).ConfigureAwait(false));
        else
            Reports.WriteStats(stdout, await client.GetStatsAsync(from, to, ct, args.Get("installation")).ConfigureAwait(false));
        return 0;
    }

    /// <summary>
    /// <c>capataz errors [--since &lt;N&gt;d] [--worker &lt;name>] [--origin &lt;source>]</c>: failures of the last N days (default 7), grouped by category,
    /// with their examples. Optional filters by worker name and origin source.
    /// </summary>
    private async Task<int> ErrorsAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        var days = 7;
        if (args.Get("since") is { } since && !TryParseDays(since, out days))
            return Usage(Texts.T("cli-run.errors.invalidSince", ("value", since)));

        var worker = args.Get("worker");
        var origin = args.Get("origin");

        var report = await client.GetErrorsAsync(days, worker, origin, ct).ConfigureAwait(false);
        if (report.Total == 0)
        {
            stdout.WriteLine(Texts.T("cli-run.errors.none", ("days", report.Days)));
            return 0;
        }

        stdout.WriteLine(Texts.Plural("cli-run.errors.header", report.Total, ("days", report.Days)));
        foreach (var category in report.Categories)
        {
            stdout.WriteLine($"{category.Category}  {category.Count}");
            foreach (var example in category.Examples)
                stdout.WriteLine($"  {example.JobId}  {example.Reason}");
        }
        return 0;
    }

    private static bool TryParseDays(string raw, out int days)
    {
        days = 0;
        var text = raw.Trim();
        return text.Length >= 2 && text.EndsWith('d')
            && int.TryParse(text[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out days)
            && days > 0;
    }

    private void WriteTrajectory(TrajectoryReport r)
    {
        var rules = new List<string>();
        if (r.MaxCallsWithoutFileChange > 0) rules.Add(Texts.T("cli-run.trajectory.ruleNoChange", ("n", r.MaxCallsWithoutFileChange)));
        if (r.MaxRepeatedCall > 0) rules.Add(Texts.T("cli-run.trajectory.ruleCall", ("n", r.MaxRepeatedCall)));
        if (r.MaxRepeatedError > 0) rules.Add(Texts.T("cli-run.trajectory.ruleError", ("n", r.MaxRepeatedError)));
        stdout.WriteLine(Texts.T("cli-run.trajectory.header",
            ("mode", Texts.T(r.EarlyEscalate ? "cli-run.trajectory.on" : "cli-run.trajectory.shadow")),
            ("rules", rules.Count == 0 ? Texts.T("cli-run.trajectory.noRule") : string.Join(Texts.T("cli-run.trajectory.or"), rules))));
        stdout.WriteLine(Texts.T("cli-run.trajectory.runs", ("runs", r.Runs), ("failed", r.Failed), ("succeeded", r.Succeeded))
            + (r.WithoutTrajectory > 0 ? Texts.T("cli-run.trajectory.without", ("n", r.WithoutTrajectory)) : ""));
        stdout.WriteLine(Texts.T("cli-run.trajectory.wouldFire",
            ("flaggedFailed", r.FlaggedFailed), ("failed", r.Failed), ("saved", r.CallsSaved),
            ("flaggedSucceeded", r.FlaggedSucceeded), ("succeeded", r.Succeeded)));
        if (r.Escalated > 0)
            stdout.WriteLine(Texts.T("cli-run.trajectory.escalated", ("n", r.Escalated)));
        foreach (var f in r.Flags)
            stdout.WriteLine(Texts.T("cli-run.trajectory.flag",
                ("mark", f.Succeeded ? "FP" : "ok"), ("task", f.TaskId), ("worker", f.Worker),
                ("at", f.RuleAt), ("calls", f.ToolCalls), ("rule", f.Rule)));
    }

    private void WriteDuels(DuelReport r)
    {
        stdout.WriteLine(Texts.T("cli-run.duels.header", ("n", r.Duels)));
        foreach (var s in r.Global)
            stdout.WriteLine(Texts.T("cli-run.duels.row",
                ("worker", s.Worker), ("score", Num(s.Score, "0.000")), ("chance", Percent(s.Score / (s.Score + 1))),
                ("wins", s.Wins), ("duels", s.Duels)));
        foreach (var (kind, scores) in r.ByKind.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (scores.Count == 0) continue;
            stdout.WriteLine(Texts.T("cli-run.duels.byKind", ("kind", kind),
                ("scores", string.Join(", ", scores.Select(s => $"{s.Worker} {Num(s.Score, "0.000")}")))));
        }
        if (r.Duels == 0)
            stdout.WriteLine(Texts.T("cli-run.duels.none"));
    }

    private void WriteAdvisor(AdvisorReport r)
    {
        stdout.WriteLine(Texts.T("cli-run.advisor.header", ("decisions", r.Decisions), ("agreed", r.Agreed), ("rate", Percent(r.Rate))));
        stdout.WriteLine(Texts.T("cli-run.advisor.claudeOverCheap", ("n", r.ClaudeOverCheap)));
        if (r.ByRule.Count > 0)
        {
            stdout.WriteLine(Texts.T("cli-run.advisor.byRule"));
            foreach (var rule in r.ByRule)
                stdout.WriteLine($"    {rule.Rule}: {rule.Agreed}/{rule.Decisions}");
        }
        if (r.Divergences.Count > 0)
        {
            stdout.WriteLine(Texts.T("cli-run.advisor.divergences"));
            foreach (var d in r.Divergences)
                stdout.WriteLine($"    {d.At.UtcDateTime:yyyy-MM-dd} {d.JobId}: {d.Suggested} -> {d.Chosen} [{d.Rule}]");
        }
        stdout.WriteLine(Texts.T("cli-run.advisor.ready",
            ("answer", Texts.T(r.ReadyToEnable ? "cli-run.advisor.yes" : "cli-run.advisor.no")),
            ("decisions", AdvisorReportService.MinDecisions), ("rate", Percent(AdvisorReportService.MinRate))));
        if (r.OffPolicy is { } offPolicy)
            WriteOffPolicy(offPolicy);
        if (r.KnnPrior is { } knn)
            WriteKnnPrior(knn);
        if (r.PlanTrial is { Count: > 0 } trial)
        {
            stdout.WriteLine(Texts.T("cli-run.trial.plan"));
            foreach (var arm in trial)
                stdout.WriteLine("  " + PlanTrialRow(arm));
            if (trial.Sum(a => a.N) < 60)
                stdout.WriteLine(Texts.T("cli-run.trial.planSmall"));
        }
        if (r.PlanTrialBySignals is { Count: > 0 } bySignals)
        {
            stdout.WriteLine(Texts.T("cli-run.trial.bySignals"));
            foreach (var arm in bySignals)
                stdout.WriteLine("    " + PlanTrialRow(arm));
        }
        if (r.ExplorerTrial is { Count: > 0 } explorer)
        {
            stdout.WriteLine(Texts.T("cli-run.trial.explorer"));
            foreach (var arm in explorer)
                stdout.WriteLine(Texts.T("cli-run.trial.explorerRow",
                    ("arm", arm.Arm), ("n", arm.N), ("rate", Percent(arm.ApprovedRate)),
                    ("low", Percent(arm.WilsonLow)), ("high", Percent(arm.WilsonHigh)),
                    ("leadCost", Num(arm.MeanLeadCostUsd, "0.0000")), ("turns", Num(arm.MeanLeadTurns, "0.0")),
                    ("tokens", Num(arm.MeanLeadInputTokens, "0")), ("explorerCost", Num(arm.MeanExplorerCostUsd, "0.0000")),
                    ("propensity", Num(arm.MeanPropensity, "0.00"))));
            if (explorer.Sum(a => a.N) < 20)
                stdout.WriteLine(Texts.T("cli-run.trial.explorerSmall"));
        }
    }

    private static string PlanTrialRow(PlanTrialArm arm) =>
        Texts.T("cli-run.trial.planRow",
            ("arm", arm.Arm), ("n", arm.N), ("rate", Percent(arm.Rate)), ("low", Percent(arm.WilsonLow)), ("high", Percent(arm.WilsonHigh)),
            ("cost", Num(arm.MeanCostUsd, "0.0000")), ("seconds", Num(arm.MedianSeconds, "0")), ("escalated", arm.Escalated));

    private void WriteOffPolicy(OffPolicyReport r)
    {
        stdout.WriteLine(Texts.T("cli-run.offPolicy.header", ("n", r.Logged)));
        stdout.WriteLine(Texts.T("cli-run.offPolicy.byArm"));
        foreach (var arm in r.Arms)
            stdout.WriteLine(Texts.T("cli-run.offPolicy.armRow",
                ("arm", arm.Arm), ("n", arm.N), ("rate", Percent(arm.Rate)), ("low", Percent(arm.WilsonLow)), ("high", Percent(arm.WilsonHigh)),
                ("cost", Num(arm.MeanCostUsd, "0.0000"))));
        stdout.WriteLine(Texts.T("cli-run.offPolicy.estimates"));
        foreach (var e in r.Estimates)
            stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"    {e.Policy}: SNIPS {e.Snips:0.00}, DR {e.DoublyRobust:0.00}, ESS {e.Ess:0.0}{(e.Ess < OffPolicy.MinEss ? " (!)" : "")}"));
        if (r.Estimates.Any(e => e.Ess < OffPolicy.MinEss))
            stdout.WriteLine(Texts.T("cli-run.offPolicy.smallEss", ("min", Num(OffPolicy.MinEss, "0"))));
    }

    private void WriteKnnPrior(KnnPriorReport r)
    {
        var s = r.Settings;
        stdout.WriteLine(Texts.T("cli-run.knn.header",
            ("k", s.K), ("weight", Num(s.MaxWeight, "0.##")), ("similarity", Num(s.MinSimilarity, "0.##")), ("n", r.LabelledRuns)));
        if (r.BelowGate)
            stdout.WriteLine(Texts.T("cli-run.knn.belowGate", ("n", r.LabelledRuns), ("gate", r.Gate)));
        if (r.Without is { } without && r.With is { } with)
        {
            stdout.WriteLine(Texts.T("cli-run.knn.offPolicy", ("n", r.Logged)));
            foreach (var e in new[] { without, with })
                stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"    {e.Policy}: SNIPS {e.Snips:0.000}, DR {e.DoublyRobust:0.000}, ESS {e.Ess:0.0}{(e.Ess < OffPolicy.MinEss ? " (!)" : "")}"));
            if (r.Logged < r.Gate)
                stdout.WriteLine(Texts.T("cli-run.knn.fewDecisions", ("n", r.Logged), ("gate", r.Gate)));
        }
        else
            stdout.WriteLine(Texts.T("cli-run.knn.noOffPolicy"));
        stdout.WriteLine(Texts.T("cli-run.knn.replay", ("n", r.Replayed)));
        stdout.WriteLine(Texts.T("cli-run.knn.scores",
            ("brierWithout", Num(r.BrierWithout, "0.0000")), ("brierWith", Num(r.BrierWith, "0.0000")),
            ("lossWithout", Num(r.LogLossWithout, "0.0000")), ("lossWith", Num(r.LogLossWith, "0.0000"))));
        stdout.WriteLine(Texts.T("cli-run.knn.neighbours",
            ("n", r.WithNeighbours), ("without", Num(r.BrierTouchedWithout, "0.0000")), ("with", Num(r.BrierTouchedWith, "0.0000"))));
    }

    private static string Num(IFormattable value, string format) => value.ToString(format, CultureInfo.InvariantCulture);

    /// <summary>Rounded down, so a rate below the criterion never shows as having reached it.</summary>
    private static string Percent(double rate) =>
        Math.Floor(rate * 100 + 1e-9).ToString("0", CultureInfo.InvariantCulture) + "%";

    private async Task<int> PairedAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 2 || args.Positionals[0] is not ("init" or "run" or "report"))
            return Usage(Texts.T("cli-run.paired.usage"));
        var target = args.Positionals[1];
        var path = Path.GetFullPath(target, WorkingDirectory);
        if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
            return 2;

        if (args.Positionals[0] == "init")
        {
            if (File.Exists(path))
                return Usage(Texts.T("cli-run.paired.exists", ("target", target)));
            var name = args.Get("name") ?? Path.GetFileNameWithoutExtension(path);
            var candidates = await client.GetPairedCandidatesAsync(name, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(path,
                JsonSerializer.Serialize(candidates, new JsonSerializerOptions(Capataz.Core.CapatazJson.Options) { WriteIndented = true }), ct)
                .ConfigureAwait(false);
            stdout.WriteLine(Texts.T("cli-run.paired.written", ("tasks", candidates.Tasks.Count), ("arms", candidates.Arms.Count), ("path", path)));
            stdout.WriteLine(Texts.T("cli-run.paired.review"));
            return 0;
        }

        PairedSet? set = null;
        if (File.Exists(path))
            set = JsonSerializer.Deserialize<PairedSet>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), Capataz.Core.CapatazJson.Options)
                ?? throw new InvalidDataException(Texts.T("cli-run.paired.notSet", ("target", target)));
        if (args.Positionals[0] == "report")
        {
            WritePaired(await client.GetPairedReportAsync(set?.Name ?? target, ct).ConfigureAwait(false));
            return 0;
        }

        if (set is null)
            return Usage(Texts.T("cli-run.paired.notFound", ("target", target)));
        if (string.IsNullOrWhiteSpace(set.Name) || set.Arms is not { Count: > 0 } || set.Tasks is not { Count: > 0 })
            return Usage(Texts.T("cli-run.paired.needs"));
        if (set.Arms.Select(a => a.Name).Distinct(StringComparer.Ordinal).Count() != set.Arms.Count
            || set.Tasks.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() != set.Tasks.Count)
            return Usage(Texts.T("cli-run.paired.unique"));

        var done = args.Has("again")
            ? []
            : (await client.GetPairedReportAsync(set.Name, ct).ConfigureAwait(false)).Cells
                .Select(c => (c.Task, c.Arm)).ToHashSet();
        int started = 0, skipped = 0, refused = 0;
        foreach (var task in set.Tasks)
        {
            // The arms of a task go in a random order, so none of them always gets the fresher quota.
            foreach (var arm in set.Arms.OrderBy(_ => Random.Shared.Next()))
            {
                if (done.Contains((task.Id, arm.Name)))
                {
                    skipped++;
                    continue;
                }
                try
                {
                    var job = await client.CreateJobAsync(new CreateJobRequest(
                        task.Repo, task.Prompt, task.TestCommand, task.BuildCommand, [arm.Worker], task.BaseRef, null,
                        SkipPlan: arm.SkipPlan, EscalateOnFailure: false, Question: false, Model: arm.Model, Effort: arm.Effort,
                        Deferrable: args.Has("now") ? null : true, Paired: new PairedRun(set.Name, task.Id, arm.Name),
                        Origin: new JobOrigin("cli", null, null), Swarm: arm.Swarm), ct)
                        .ConfigureAwait(false);
                    started++;
                    stdout.WriteLine($"{task.Id} / {arm.Name}: job {job.Id}");
                }
                catch (ApiException ex)
                {
                    refused++;
                    stderr.WriteLine(Texts.T("cli-run.paired.refused", ("item", $"{task.Id} / {arm.Name}"), ("message", ex.Message)));
                }
            }
        }

        stdout.WriteLine(Texts.T("cli-run.paired.summary", ("started", started), ("skipped", skipped), ("refused", refused)));
        if (started > 0 && !args.Has("now"))
            stdout.WriteLine(Texts.T("cli-run.paired.deferred"));
        return refused > 0 ? 1 : 0;
    }

    private void WritePaired(PairedReport r)
    {
        stdout.WriteLine(Texts.T("cli-run.paired.header", ("set", r.Set), ("tasks", r.Tasks), ("pending", r.Pending))
            + (r.Voided > 0 ? Texts.T("cli-run.paired.voided", ("n", r.Voided)) : ""));
        if (r.Arms.Count == 0)
            return;
        stdout.WriteLine(Texts.T("cli-run.paired.byArm"));
        foreach (var arm in r.Arms)
            stdout.WriteLine(Texts.T("cli-run.paired.armRow",
                ("arm", arm.Arm), ("successes", arm.Successes), ("n", arm.N), ("rate", Percent(arm.Rate)),
                ("low", Percent(arm.WilsonLow)), ("high", Percent(arm.WilsonHigh)),
                ("cost", Num(arm.MeanCostUsd, "0.0000")), ("seconds", Num(arm.MedianSeconds, "0")),
                ("unverified", arm.Unverified > 0 ? Texts.T("cli-run.paired.unverified", ("n", arm.Unverified)) : "")));
        if (r.Differences.Count > 0)
        {
            const string points = "+0;-0;0", usd = "+0.0000;-0.0000;0.0000";
            stdout.WriteLine(Texts.T("cli-run.paired.differences"));
            foreach (var d in r.Differences)
                stdout.WriteLine(Texts.T("cli-run.paired.differenceRow",
                    ("a", d.A), ("b", d.B), ("n", d.Tasks),
                    ("rate", Num(d.RateDiff * 100, points)), ("rateLow", Num(d.RateLow * 100, points)), ("rateHigh", Num(d.RateHigh * 100, points)),
                    ("cost", Num(d.CostDiffUsd, usd)), ("costLow", Num(d.CostLow, usd)), ("costHigh", Num(d.CostHigh, usd)),
                    ("seconds", Num(d.SecondsDiff, points)), ("secondsLow", Num(d.SecondsLow, points)), ("secondsHigh", Num(d.SecondsHigh, points))));
        }
        if (r.BestArm is not null)
        {
            stdout.WriteLine(Texts.T("cli-run.paired.best",
                ("n", r.CompleteTasks), ("arm", r.BestArm), ("rate", Percent(r.BestRate)), ("oracle", Percent(r.OracleRate)),
                ("gap", Num(r.Gap * 100, "0")), ("low", Num(r.GapLow * 100, "0")), ("high", Num(r.GapHigh * 100, "0"))));
            if (r.CompleteTasks < 30)
                stdout.WriteLine(Texts.T("cli-run.paired.fewTasks"));
        }
    }

    /// <summary>The fitted token weights, in points of the window per million tokens; exit 1 when the fit was refused.</summary>
    private int WriteQuotaWeights(QuotaWeightsFit f)
    {
        var c = CultureInfo.InvariantCulture;
        stdout.WriteLine(Texts.T("cli-run.quota.header", ("window", f.Window)));
        stdout.WriteLine(Texts.T("cli-run.quota.calls", ("calls", f.WithQuota), ("concurrent", f.Concurrent), ("unusable", f.Unusable)));
        if (f.Weights is not { } w)
        {
            stdout.WriteLine(Texts.T("cli-run.quota.noFit", ("reason", f.Refused)));
            return 1;
        }
        string Points(double perToken) => (perToken * 100 * 1_000_000).ToString("0.0000", c);
        stdout.WriteLine($"  n = {f.Samples}, R² = {(f.RSquared is { } r ? r.ToString("0.000", c) : Texts.T("cli-run.na"))}");
        stdout.WriteLine(Texts.T("cli-run.quota.points"));
        stdout.WriteLine(Texts.T("cli-run.quota.output", ("points", Points(w.Output))));
        stdout.WriteLine(Texts.T("cli-run.quota.cacheWrite", ("points", Points(w.CacheWrite))));
        stdout.WriteLine(Texts.T("cli-run.quota.cacheRead", ("points", Points(w.CacheRead))));
        stdout.WriteLine(Texts.T("cli-run.quota.input", ("points", Points(w.Input))));
        if (w.Output > 0)
            stdout.WriteLine(Texts.T("cli-run.quota.relative",
                ("cacheWrite", Num(w.CacheWrite / w.Output, "0.000")), ("cacheRead", Num(w.CacheRead / w.Output, "0.000")),
                ("input", Num(w.Input / w.Output, "0.000"))));
        return 0;
    }

    private async Task<int> GoldenAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1 || args.Positionals[0] is not ("init" or "run" or "report" or "eval"))
            return Usage(Texts.T("cli-run.golden.usage"));
        if (args.Get("run") is not null && args.Positionals[0] != "eval")
            return Usage(Texts.T("cli-run.golden.runOnlyEval"));
        int? limit = null;
        if (args.Get("from-history") is { } raw)
        {
            if (args.Positionals[0] != "init")
                return Usage(Texts.T("cli-run.golden.fromHistoryOnlyInit"));
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0)
                return Usage(Texts.T("cli-run.golden.invalidFromHistory", ("value", raw)));
            limit = n;
        }
        if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
            return 2;

        switch (args.Positionals[0])
        {
            case "init":
                GoldenInitResult result;
                try
                {
                    result = await client.InitGoldenAsync(limit, args.Has("force"), ct).ConfigureAwait(false);
                }
                catch (ApiException ex) when (ex.Status == System.Net.HttpStatusCode.Conflict)
                {
                    return Usage(ex.Message);
                }
                stdout.WriteLine(Texts.T("cli-run.golden.written", ("n", result.Set.Tasks.Count), ("path", result.Path)));
                stdout.WriteLine(Texts.T("cli-run.golden.curate"));
                stdout.WriteLine(Texts.T("cli-run.golden.curateCriterion"));
                return 0;
            case "report":
                return WriteGolden(await client.GetGoldenReportAsync(ct).ConfigureAwait(false));
            case "eval":
                return WriteGoldenEval(await client.GetGoldenEvalAsync(args.Get("run"), ct).ConfigureAwait(false));
        }

        var set = await client.GetGoldenAsync(ct).ConfigureAwait(false);
        if (set is null || set.Tasks is not { Count: > 0 })
            return Usage(Texts.T("cli-run.golden.noSet"));
        if (set.Tasks.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() != set.Tasks.Count)
            return Usage(Texts.T("cli-run.golden.uniqueIds"));
        if (set.Tasks.FirstOrDefault(t => t.AcceptanceCommand is null) is { } untested)
            return Usage(Texts.T("cli-run.golden.noCriterion", ("task", untested.Id)));
        if (!args.Has("force") && (await client.GetGoldenReportAsync(ct).ConfigureAwait(false)).Current is { Pending: > 0 } going)
            return Usage(Texts.T("cli-run.golden.stillRunning", ("run", going.Run), ("n", going.Pending)));

        var run = GoldenService.RunName(DateTimeOffset.UtcNow);
        int started = 0, refused = 0;
        foreach (var task in set.Tasks)
        {
            try
            {
                var job = await client.CreateJobAsync(new CreateJobRequest(
                    task.Repo, task.Prompt, task.AcceptanceCommand, task.BuildCommand,
                    task.Workers is { Count: > 0 } workers ? workers : null, task.BaseRef, null,
                    EscalateOnFailure: false, Question: false, Deferrable: args.Has("now") ? null : true,
                    Paired: new PairedRun(run, task.Id, GoldenService.Arm),
                    Origin: new JobOrigin("cli", null, null)), ct).ConfigureAwait(false);
                started++;
                stdout.WriteLine($"{task.Id}: job {job.Id}");
            }
            catch (ApiException ex)
            {
                refused++;
                stderr.WriteLine(Texts.T("cli-run.paired.refused", ("item", task.Id), ("message", ex.Message)));
            }
        }

        stdout.WriteLine(Texts.T("cli-run.golden.started", ("run", run), ("started", started), ("refused", refused)));
        if (started > 0 && !args.Has("now"))
            stdout.WriteLine(Texts.T("cli-run.golden.deferred"));
        return refused > 0 ? 1 : 0;
    }

    /// <summary>The golden report; exit 1 (with a warning) when approval fell more than the alert threshold.</summary>
    private int WriteGolden(GoldenReport r)
    {
        var c = CultureInfo.InvariantCulture;
        if (r.Current is not { } current)
        {
            stdout.WriteLine(Texts.T("cli-run.golden.noRun"));
            return 0;
        }
        string Run(GoldenRun g) => Texts.T("cli-run.golden.run", ("run", g.Run), ("approved", g.Approved), ("ended", g.Ended), ("rate", Percent(g.Rate)))
            + (g.Pending > 0 ? Texts.T("cli-run.golden.pending", ("n", g.Pending)) : "")
            + (g.Voided > 0 ? Texts.T("cli-run.golden.voided", ("n", g.Voided)) : "");
        stdout.WriteLine(Texts.T("cli-run.golden.last", ("run", Run(current))));
        if (r.Previous is not { } previous)
        {
            stdout.WriteLine(Texts.T("cli-run.golden.first"));
            return 0;
        }
        stdout.WriteLine(Texts.T("cli-run.golden.previous", ("run", Run(previous))));
        if (r.CurrentRate is { } cr && r.PreviousRate is { } pr)
            stdout.WriteLine(Texts.T("cli-run.golden.common",
                ("n", r.Common), ("previous", Percent(pr)), ("current", Percent(cr)), ("points", Num(-(r.DropPoints ?? 0), "+0;-0;0"))));
        else
            stdout.WriteLine(Texts.T("cli-run.golden.noCommon"));
        string Mark(bool? ok) => ok switch { true => "ok", false => Texts.T("cli-run.golden.fail"), null => "-" };
        foreach (var t in r.Tasks.Where(t => t.Change is not "passed" and not "failed"))
            stdout.WriteLine($"    {t.Task}: {Mark(t.Previous)} -> {Mark(t.Current)} ({t.Change}){(t.JobId is { } id ? $" job {id}" : "")}");
        var same = r.Tasks.Count(t => t.Change is "passed" or "failed");
        if (same > 0)
            stdout.WriteLine(Texts.T("cli-run.golden.unchanged", ("n", same)));
        if (!r.Alert)
            return 0;
        var warning = Texts.T("cli-run.golden.alert", ("drop", r.DropPoints?.ToString("0", c)), ("limit", Num(r.AlertDropPoints, "0")));
        stdout.WriteLine("  " + warning);
        stderr.WriteLine(warning);
        return 1;
    }

    /// <summary>The trajectory grades of a golden run; exit 1 (with a warning) when the score fell past the alert threshold.</summary>
    private int WriteGoldenEval(GoldenEvalReport r)
    {
        if (r.Tasks.Count == 0)
        {
            stdout.WriteLine(r.Run is null ? Texts.T("cli-run.golden.noRun") : Texts.T("cli-run.golden.evalNoTasks", ("run", r.Run)));
            return 0;
        }
        static string Score(double? value) => value is { } v ? Num(v, "0.0") : Texts.T("cli-run.na");
        stdout.WriteLine(Texts.T("cli-run.golden.evalHeader", ("run", r.Run)));
        stdout.WriteLine(r.DropPoints is { } drop
            ? Texts.T("cli-run.golden.evalCompared", ("baseline", r.Baseline), ("before", Score(r.BaselineScore)),
                ("score", Score(r.Score)), ("points", Num(-drop, "+0.0;-0.0;0")))
            : Texts.T("cli-run.golden.evalScore", ("score", Score(r.Score))));
        foreach (var t in r.Tasks)
            stdout.WriteLine(Texts.T("cli-run.golden.evalRow",
                ("task", t.Task), ("score", Score(t.Score)), ("mark", t.Approved ? "ok" : Texts.T("cli-run.golden.fail")),
                ("calls", t.ToolCalls), ("repeatedCalls", t.RepeatedCalls), ("repeatedErrors", t.RepeatedErrors),
                ("cost", t.CostUsd is { } cost ? EventRenderer.Usd(cost) : Texts.T("cli-run.na")), ("job", t.JobId ?? "-")));
        if (!r.Regressed)
            return 0;
        var warning = Texts.T("cli-run.golden.evalRegressed", ("drop", Score(r.DropPoints)));
        stdout.WriteLine("  " + warning);
        stderr.WriteLine(warning);
        return 1;
    }

    private async Task<int> ConfigAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count == 0 || args.Positionals[0] != "show")
            return Usage(Texts.T("cli-run.config.usage"));
        var json = await client.GetEffectiveConfigJsonAsync(ct).ConfigureAwait(false);
        if (args.Has("json"))
        {
            stdout.WriteLine(json);
            return 0;
        }
        var prefix = args.Positionals.Count > 1 ? args.Positionals[1] : null;
        ConfigShow.Write(stdout, json, prefix, args.Has("origin"));
        return 0;
    }

    private async Task<int> BudgetAsync(CapatazClient client, CancellationToken ct)
    {
        Reports.WriteBudget(stdout, await client.GetBudgetAsync(ct).ConfigureAwait(false));
        return 0;
    }

    private static bool TryParseDate(string? raw, out DateTimeOffset? value)
    {
        value = null;
        if (raw is null) return true;
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return false;
        value = parsed;
        return true;
    }

    // ---------------------------------------------------------------- memory

    private async Task<int> MemoryAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        var sub = args.Positionals.Count > 0 ? args.Positionals[0] : null;
        var rest = args.Positionals.Skip(1).ToList();
        var valid = sub switch
        {
            "list" => rest.Count == 0,
            "approve" or "reject" or "edit" or "delete" => rest.Count == 1,
            "recall" => rest.Count > 0,
            "eval" => rest is ["init" or "run"],
            _ => false,
        };
        if (!valid)
            return Usage(Texts.T("cli-run.memory.usage"));

        long id = 0;
        if (sub is "approve" or "reject" or "edit" or "delete")
        {
            // Both "12" and "m12", the form recall prints.
            var raw = rest[0].StartsWith('m') ? rest[0][1..] : rest[0];
            if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out id))
                return Usage(Texts.T("cli-run.memory.invalidId", ("value", rest[0])));
        }
        var text = args.Get("text");
        if (sub == "edit" && string.IsNullOrWhiteSpace(text))
            return Usage(Texts.T("cli-run.memory.textRequired"));
        if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
            return 2;

        var repoPath = Path.GetFullPath(args.Get("repo-path") ?? ".", WorkingDirectory);
        try
        {
            switch (sub)
            {
                case "list":
                    var items = await client.ListMemoriesAsync(repoPath, null, args.Get("status"), null, ct).ConfigureAwait(false);
                    if (items.Count == 0)
                        stdout.WriteLine(Texts.T("cli-run.memory.none"));
                    foreach (var item in items)
                        stdout.WriteLine($"m{item.Id}  [{item.Status}] {item.Kind}: {item.Text}");
                    return 0;
                case "approve":
                    await client.ApproveMemoryAsync(id, ct).ConfigureAwait(false);
                    stdout.WriteLine(Texts.T("cli-run.memory.approved", ("id", id)));
                    return 0;
                case "reject":
                    await client.RejectMemoryAsync(id, ct).ConfigureAwait(false);
                    stdout.WriteLine(Texts.T("cli-run.memory.rejected", ("id", id)));
                    return 0;
                case "edit":
                    await client.UpdateMemoryAsync(id, text, null, null, ct).ConfigureAwait(false);
                    stdout.WriteLine(Texts.T("cli-run.memory.updated", ("id", id)));
                    return 0;
                case "delete":
                    await client.DeleteMemoryAsync(id, ct).ConfigureAwait(false);
                    stdout.WriteLine(Texts.T("cli-run.memory.deleted", ("id", id)));
                    return 0;
                case "recall":
                    var results = await client.RecallMemoryAsync(repoPath, string.Join(' ', rest), null, null, null, ct).ConfigureAwait(false);
                    if (results.Count == 0)
                        stdout.WriteLine(Texts.T("cli-run.memory.none"));
                    foreach (var r in results)
                    {
                        stdout.WriteLine($"{r.Id}  [{r.Source}/{r.Kind}] {Num(r.Score, "0.00")} {r.Why}");
                        stdout.WriteLine($"  {r.Text}");
                    }
                    return 0;
                default:
                    return await MemoryEvalAsync(rest[0], args.Has("force"), client, ct).ConfigureAwait(false);
            }
        }
        catch (ApiException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound && sub is "approve" or "reject" or "edit" or "delete")
        {
            stderr.WriteLine(Texts.T("cli-run.memory.notFound", ("id", id)));
            return 1;
        }
    }

    private async Task<int> MemoryEvalAsync(string action, bool force, CapatazClient client, CancellationToken ct)
    {
        if (action == "init")
        {
            try
            {
                var result = await client.InitMemoryEvalAsync(force, ct).ConfigureAwait(false);
                stdout.WriteLine(Texts.T("cli-run.memory.evalWritten", ("n", result.Set.Cases.Count), ("path", result.Path)));
                return 0;
            }
            catch (ApiException ex) when (ex.Status == System.Net.HttpStatusCode.Conflict)
            {
                return Usage(ex.Message);
            }
        }

        if (await client.GetMemoryEvalReportAsync(ct).ConfigureAwait(false) is not { } report)
            return Usage(Texts.T("cli-run.memory.noEvalSet"));
        stdout.WriteLine(Texts.T("cli-run.memory.evalHeader"));
        foreach (var row in report.Rows.OrderBy(r => r.Set, StringComparer.Ordinal).ThenBy(r => r.Category, StringComparer.Ordinal))
            stdout.WriteLine($"{row.Set,-10} {row.Category,-20} {row.Method,-14} {row.Cases,5} {Percent(row.RecallAt5),6} "
                + $"{Percent(row.RecallAt10),6} {Percent(row.RecallAt20),6} {Percent(row.EmptyRate),6}");
        return 0;
    }

    // ---------------------------------------------------------------- workspaces

    private static async Task<WorkspaceDetail?> ResolveWorkspaceAsync(CapatazClient client, string idOrName, CancellationToken ct)
    {
        var query = idOrName.Trim();
        try
        {
            if (await client.GetWorkspaceAsync(query, ct).ConfigureAwait(false) is { } direct)
                return direct;
        }
        catch (ApiException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
        {
            // Not an ID: fall back to case-insensitive exact match by name.
        }

        var all = await client.ListWorkspacesAsync(includeArchived: true, ct).ConfigureAwait(false);
        var match = all.FirstOrDefault(w => string.Equals(w.Workspace.Name, query, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            return null;

        try
        {
            return await client.GetWorkspaceAsync(match.Workspace.Id, ct).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> WorkspacesAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count == 0)
            return Usage(Texts.T("cli-run.workspaces.needsSubcommand"));

        var sub = args.Positionals[0];
        return sub switch
        {
            "create" => await WorkspaceCreateAsync(args, client, ct).ConfigureAwait(false),
            "list" => await WorkspaceListAsync(args, client, ct).ConfigureAwait(false),
            "get" or "show" => await WorkspaceGetAsync(args, client, ct).ConfigureAwait(false),
            "refresh" => await WorkspaceRefreshAsync(args, client, ct).ConfigureAwait(false),
            "update" => await WorkspaceUpdateAsync(args, client, ct).ConfigureAwait(false),
            "delete" => await WorkspaceDeleteAsync(args, client, ct).ConfigureAwait(false),
            "pause" => await WorkspacePauseAsync(args, client, ct).ConfigureAwait(false),
            "resume" => await WorkspaceResumeAsync(args, client, ct).ConfigureAwait(false),
            "context" => await WorkspaceContextAsync(args, client, ct).ConfigureAwait(false),
            "instructions" => await WorkspaceInstructionsAsync(args, client, ct).ConfigureAwait(false),
            _ => Usage(Texts.T("cli-run.workspaces.unknownSubcommand", ("name", sub))),
        };
    }

    private async Task<int> WorkspaceCreateAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2)
            return Usage(Texts.T("cli-run.workspaces.createNeedsName"));

        var name = args.Positionals[1];
        var request = new
        {
            Name = name,
            Description = args.Get("description"),
            Icon = args.Get("icon"),
            Color = args.Get("color"),
            RepoPath = args.Get("repo-path"),
            DefaultBaseRef = args.Get("default-base-ref"),
            Instructions = args.Get("instructions"),
            MemoryMode = args.Get("memory-mode"),
            DefaultWorker = args.Get("default-worker"),
            DefaultModel = args.Get("default-model"),
            TestCommand = args.Get("test-command"),
            BuildCommand = args.Get("build-command"),
            AutoMerge = bool.TryParse(args.Get("auto-merge") ?? "", out var am) ? am : (bool?)null,
            Archived = bool.TryParse(args.Get("archived") ?? "", out var ar) ? ar : (bool?)null,
            InstructionsMode = args.Get("instructions-mode"),
        };

        var detail = await client.CreateWorkspaceAsync(request, ct);
        stdout.WriteLine(Texts.T("cli-run.workspaces.created", ("name", detail.Workspace.Name), ("id", detail.Workspace.Id)));
        return 0;
    }

    private async Task<int> WorkspaceListAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        var includeArchived = args.Has("include-archived");
        var workspaces = await client.ListWorkspacesAsync(includeArchived, ct);
        
        if (workspaces.Count == 0)
        {
            stdout.WriteLine(Texts.T("cli-run.workspaces.none"));
            return 0;
        }

        foreach (var ws in workspaces)
        {
            var archived = ws.Workspace.ArchivedAt is not null ? Texts.T("cli-run.workspaces.archived") : "";
            var paused = ws.Workspace.IsPaused(DateTimeOffset.UtcNow) ? Texts.T("cli-run.workspaces.paused") : "";
            var active = ws.ActiveThreads > 0 ? Texts.T("cli-run.workspaces.active", ("n", ws.ActiveThreads)) : "";
            var ctx = ws.ContextItemCount > 0 ? Texts.T("cli-run.workspaces.context", ("n", ws.ContextItemCount)) : "";
            stdout.WriteLine($"{ws.Workspace.Id}  {ws.Workspace.Name}{archived}{paused}{active}{ctx}");
            if (!string.IsNullOrWhiteSpace(ws.Workspace.Description))
                stdout.WriteLine($"  {ws.Workspace.Description}");
        }
        return 0;
    }

    private async Task<int> WorkspaceGetAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2)
            return Usage(Texts.T("cli-run.workspaces.getNeedsId"));

        var detail = await ResolveWorkspaceAsync(client, args.Positionals[1], ct).ConfigureAwait(false);
        if (detail is null)
        {
            stderr.WriteLine(Texts.T("cli-run.workspaces.notFound", ("id", args.Positionals[1])));
            return 1;
        }

        var ws = detail.Workspace;
        void Field(string name, object? value) =>
            stdout.WriteLine(Texts.T($"cli-run.workspaces.field.{name}", ("value", value)));
        Field("id", ws.Id);
        Field("name", ws.Name);
        Field("description", ws.Description ?? "-");
        Field("icon", ws.Icon ?? "-");
        Field("color", ws.Color ?? "-");
        Field("repoPath", ws.RepoPath ?? "-");
        Field("defaultBase", ws.DefaultBaseRef ?? "-");
        Field("instructions", !string.IsNullOrWhiteSpace(ws.Instructions) ? "\n" + ws.Instructions : " -");
        Field("memoryMode", $"{ws.MemoryMode}");
        Field("defaultWorker", ws.DefaultWorker ?? "-");
        Field("defaultModel", ws.DefaultModel ?? "-");
        Field("testCommand", ws.TestCommand ?? "-");
        Field("buildCommand", ws.BuildCommand ?? "-");
        Field("autoMerge", $"{ws.AutoMerge}");
        Field("instructionsMode", $"{ws.InstructionsMode}");
        Field("archived", ws.ArchivedAt?.ToString() ?? Texts.T("cli-run.workspaces.notArchived"));
        Field("paused", ws.IsPaused(DateTimeOffset.UtcNow) ? PauseText(ws.Pause!) : Texts.T("cli-run.workspaces.notPaused"));
        Field("created", $"{ws.CreatedAt}");
        Field("updated", $"{ws.UpdatedAt}");
        if (!string.IsNullOrWhiteSpace(ws.PendingInstructions))
        {
            Field("pending", ws.PendingInstructions);
            Field("pendingAt", $"{ws.PendingInstructionsAt}");
            Field("pendingWhy", ws.PendingInstructionsReason ?? "-");
        }

        if (detail.ContextItems.Count > 0)
        {
            stdout.WriteLine();
            stdout.WriteLine(Texts.T("cli-run.workspaces.contextItems"));
            foreach (var item in detail.ContextItems)
            {
                var pin = item.Pinned ? " 📌" : "";
                stdout.WriteLine($"  {item.Id} [{item.Kind}] {item.Label}{pin}: {item.Value[..Math.Min(60, item.Value.Length)]}");
            }
        }
        return 0;
    }

    private async Task<int> WorkspaceUpdateAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2)
            return Usage(Texts.T("cli-run.workspaces.updateNeedsId"));

        var id = args.Positionals[1];
        var request = new
        {
            Description = args.Get("description"),
            Icon = args.Get("icon"),
            Color = args.Get("color"),
            RepoPath = args.Get("repo-path"),
            DefaultBaseRef = args.Get("default-base-ref"),
            Instructions = args.Get("instructions"),
            MemoryMode = args.Get("memory-mode"),
            DefaultWorker = args.Get("default-worker"),
            DefaultModel = args.Get("default-model"),
            TestCommand = args.Get("test-command"),
            BuildCommand = args.Get("build-command"),
            AutoMerge = bool.TryParse(args.Get("auto-merge") ?? "", out var am) ? am : (bool?)null,
            Archived = bool.TryParse(args.Get("archived") ?? "", out var ar) ? ar : (bool?)null,
            InstructionsMode = args.Get("instructions-mode"),
        };

        var detail = await client.UpdateWorkspaceAsync(id, request, ct);
        if (detail is null)
        {
            stderr.WriteLine(Texts.T("cli-run.workspaces.notFound", ("id", id)));
            return 1;
        }
        stdout.WriteLine(Texts.T("cli-run.workspaces.updated", ("name", detail.Workspace.Name)));
        return 0;
    }

    private async Task<int> WorkspaceDeleteAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2)
            return Usage(Texts.T("cli-run.workspaces.deleteNeedsId"));

        var deleted = await client.DeleteWorkspaceAsync(args.Positionals[1], ct);
        if (!deleted)
        {
            stderr.WriteLine(Texts.T("cli-run.workspaces.notFound", ("id", args.Positionals[1])));
            return 1;
        }
        stdout.WriteLine(Texts.T("cli-run.workspaces.deleted"));
        return 0;
    }

    private static string PauseText(WorkspacePause pause) =>
        (pause.Until is { } until
            ? Texts.T("cli-run.workspaces.pausedUntil", ("when", until.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)))
            : Texts.T("cli-run.workspaces.pausedOpen"))
        + (pause.Reason is { } why ? $" ({why})" : "");

    private async Task<int> WorkspacePauseAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2)
            return Usage(Texts.T("cli-run.workspaces.pauseNeedsId"));
        DateTimeOffset? until = null;
        if (args.Get("until") is { } raw)
        {
            // Without an offset it is the time of this machine.
            if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
                || parsed <= DateTimeOffset.UtcNow)
                return Usage(Texts.T("cli-run.workspaces.pauseUntilValue"));
            until = parsed;
        }
        if (args.Get("running") is not (null or "finish" or "pause"))
            return Usage(Texts.T("cli-run.workspaces.pauseRunningValue"));

        if (await ResolveWorkspaceAsync(client, args.Positionals[1], ct).ConfigureAwait(false) is not { } found
            || await client.PauseWorkspaceAsync(found.Workspace.Id, args.Get("reason"), until, args.Get("running"), ct).ConfigureAwait(false)
                is not { } detail)
        {
            stderr.WriteLine(Texts.T("cli-run.workspaces.notFound", ("id", args.Positionals[1])));
            return 1;
        }
        stdout.WriteLine(Texts.T("cli-run.workspaces.pauseDone", ("name", detail.Workspace.Name), ("until", PauseText(detail.Workspace.Pause!))));
        return 0;
    }

    private async Task<int> WorkspaceResumeAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2)
            return Usage(Texts.T("cli-run.workspaces.resumeNeedsId"));
        if (await ResolveWorkspaceAsync(client, args.Positionals[1], ct).ConfigureAwait(false) is not { } found
            || await client.ResumeWorkspaceAsync(found.Workspace.Id, ct).ConfigureAwait(false) is not { } detail)
        {
            stderr.WriteLine(Texts.T("cli-run.workspaces.notFound", ("id", args.Positionals[1])));
            return 1;
        }
        stdout.WriteLine(Texts.T("cli-run.workspaces.resumeDone", ("name", detail.Workspace.Name)));
        return 0;
    }

    private async Task<int> WorkspaceContextAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 3)
            return Usage(Texts.T("cli-run.workspaces.contextUsage"));

        var id = args.Positionals[1];
        var action = args.Positionals[2];

        return action switch
        {
            "add" => await WorkspaceContextAddAsync(args, client, ct, id).ConfigureAwait(false),
            "remove" => await WorkspaceContextRemoveAsync(args, client, ct, id).ConfigureAwait(false),
            _ => Usage(Texts.T("cli-run.workspaces.contextAction")),
        };
    }

    private async Task<int> WorkspaceContextAddAsync(CliArgs args, CapatazClient client, CancellationToken ct, string id)
    {
        var kind = args.Get("kind") ?? "note";
        var label = args.Get("label");
        var value = args.Get("value");
        var pinned = args.Has("pinned");
        var sortOrder = int.TryParse(args.Get("sort-order") ?? "", out var so) ? so : (int?)null;

        if (string.IsNullOrWhiteSpace(label))
            return Usage(Texts.T("cli-run.workspaces.labelRequired"));
        if (string.IsNullOrWhiteSpace(value))
            return Usage(Texts.T("cli-run.workspaces.valueRequired"));

        var request = new
        {
            Kind = kind,
            Label = label,
            Value = value,
            Pinned = pinned,
            SortOrder = sortOrder,
        };

        var item = await client.AddWorkspaceContextItemAsync(id, request, ct);
        if (item is null)
        {
            stderr.WriteLine(Texts.T("cli-run.workspaces.notFound", ("id", id)));
            return 1;
        }
        stdout.WriteLine(Texts.T("cli-run.workspaces.itemAdded", ("item", item.Id), ("id", id)));
        return 0;
    }

    private async Task<int> WorkspaceContextRemoveAsync(CliArgs args, CapatazClient client, CancellationToken ct, string id)
    {
        if (args.Positionals.Count < 4)
            return Usage(Texts.T("cli-run.workspaces.removeUsage"));

        var itemId = args.Positionals[3];
        var removed = await client.RemoveWorkspaceContextItemAsync(id, itemId, ct);
        if (!removed)
        {
            stderr.WriteLine(Texts.T("cli-run.workspaces.itemNotFound", ("item", itemId), ("id", id)));
            return 1;
        }
        stdout.WriteLine(Texts.T("cli-run.workspaces.itemRemoved", ("item", itemId)));
        return 0;
    }

    private async Task<int> WorkspaceRefreshAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2)
            return Usage(Texts.T("cli-run.workspaces.refreshNeedsId"));

        var detail = await ResolveWorkspaceAsync(client, args.Positionals[1], ct).ConfigureAwait(false);
        if (detail is null)
        {
            stderr.WriteLine(Texts.T("cli-run.workspaces.notFound", ("id", args.Positionals[1])));
            return 1;
        }
        return await WorkspaceInstructionsRefreshAsync(args, client, ct, detail.Workspace.Id).ConfigureAwait(false);
    }

    private async Task<int> WorkspaceInstructionsAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 3)
            return Usage(Texts.T("cli-run.workspaces.instructionsUsage"));

        var id = args.Positionals[1];
        var action = args.Positionals[2];

        return action switch
        {
            "refresh" => await WorkspaceInstructionsRefreshAsync(args, client, ct, id).ConfigureAwait(false),
            "accept" => await WorkspaceInstructionsAcceptAsync(args, client, ct, id).ConfigureAwait(false),
            "discard" => await WorkspaceInstructionsDiscardAsync(args, client, ct, id).ConfigureAwait(false),
            "revert" => await WorkspaceInstructionsRevertAsync(args, client, ct, id).ConfigureAwait(false),
            _ => Usage(Texts.T("cli-run.workspaces.instructionsAction")),
        };
    }

    private async Task<int> WorkspaceInstructionsRefreshAsync(CliArgs args, CapatazClient client, CancellationToken ct, string id)
    {
        var forceApply = args.Has("force-apply");
        var result = await client.RefreshWorkspaceInstructionsAsync(id, forceApply, ct);
        if (result is null)
        {
            stderr.WriteLine(Texts.T("cli-run.workspaces.notFound", ("id", id)));
            return 1;
        }
        stdout.WriteLine(Texts.T("cli-run.workspaces.refreshed", ("updated", result.Updated), ("applied", result.Applied)));
        if (!string.IsNullOrWhiteSpace(result.Reason))
            stdout.WriteLine(Texts.T("cli-run.workspaces.reason", ("reason", result.Reason)));
        if (!string.IsNullOrWhiteSpace(result.Provider))
            stdout.WriteLine(Texts.T("cli-run.workspaces.provider", ("provider", result.Provider)));
        return 0;
    }

    private async Task<int> WorkspaceInstructionsAcceptAsync(CliArgs args, CapatazClient client, CancellationToken ct, string id)
    {
        var detail = await client.AcceptWorkspaceInstructionsAsync(id, ct);
        if (detail is null)
        {
            stderr.WriteLine(Texts.T("cli-run.workspaces.noPending", ("id", id)));
            return 1;
        }
        stdout.WriteLine(Texts.T("cli-run.workspaces.accepted"));
        return 0;
    }

    private async Task<int> WorkspaceInstructionsDiscardAsync(CliArgs args, CapatazClient client, CancellationToken ct, string id)
    {
        var detail = await client.DiscardWorkspaceInstructionsAsync(id, ct);
        if (detail is null)
        {
            stderr.WriteLine(Texts.T("cli-run.workspaces.noPending", ("id", id)));
            return 1;
        }
        stdout.WriteLine(Texts.T("cli-run.workspaces.discarded"));
        return 0;
    }

    private async Task<int> WorkspaceInstructionsRevertAsync(CliArgs args, CapatazClient client, CancellationToken ct, string id)
    {
        var detail = await client.RevertWorkspaceInstructionsAsync(id, ct);
        if (detail is null)
        {
            stderr.WriteLine(Texts.T("cli-run.workspaces.noPrevious", ("id", id)));
            return 1;
        }
        stdout.WriteLine(Texts.T("cli-run.workspaces.reverted"));
        return 0;
    }

    private static string Prop(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
