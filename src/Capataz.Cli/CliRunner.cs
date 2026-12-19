using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Capataz.Client;
using Capataz.Core;
using Capataz.Cli.Install;
using Capataz.Core.Budget;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Stats;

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

        if (parsed.Command == "remote")
            return RemoteTokenCommand(parsed);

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
                "uninstall" => await UninstallAsync(parsed, client, ct).ConfigureAwait(false),
                "list" => await ListAsync(client, ct).ConfigureAwait(false),
                "status" => await StatusAsync(parsed, client, ct).ConfigureAwait(false),
                "diff" => await DiffAsync(parsed, client, ct).ConfigureAwait(false),
                "cancel" => await CancelAsync(parsed, client, ct).ConfigureAwait(false),
                "steer" => await SteerAsync(parsed, client, ct).ConfigureAwait(false),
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
                _ => Usage($"Unknown command '{parsed.Command}'."),
            };
        }
        catch (ApiException ex)
        {
            stderr.WriteLine($"Error: {ex.Message}");
            return ex.Status == System.Net.HttpStatusCode.BadRequest || (int)ex.Status == 422 ? 2 : 1;
        }
        catch (HttpRequestException ex)
        {
            stderr.WriteLine($"Cannot reach the server at {client.BaseUri}: {ex.Message}");
            stderr.WriteLine("Start it with 'capataz serve'.");
            return 2;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stderr.WriteLine("Interrupted. A job already created keeps running on the server ('capataz cancel <id>' stops it).");
            return 1;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine($"The server at {client.BaseUri} did not answer in time.");
            return 2;
        }
        catch (JsonException ex)
        {
            stderr.WriteLine($"Unexpected response from the server: {ex.Message}");
            return 2;
        }
        catch (InvalidDataException ex)
        {
            stderr.WriteLine($"Error: {ex.Message}");
            return 2;
        }
        catch (InvalidOperationException ex)
        {
            stderr.WriteLine($"Error: {ex.Message}");
            return 2;
        }
    }

    /// <summary>
    /// <c>remote token [--rotate]</c>: reads (or creates) the token file in the local data directory, so it only makes
    /// sense on the server machine; the server picks up a rotation without restarting.
    /// </summary>
    private int RemoteTokenCommand(CliArgs parsed)
    {
        if (parsed.Positionals is not ["token"])
            return Usage("Usage: capataz remote token [--rotate]");
        var directory = DataDirectory
                        ?? Environment.GetEnvironmentVariable("Capataz__DataDirectory")
                        ?? Capataz.Core.DataPaths.DefaultRoot();
        var store = new RemoteToken(directory);
        stdout.WriteLine(parsed.Has("rotate") ? store.Rotate() : store.GetOrCreate());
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
                    return (args, null, "Option '--continue' needs a job id.");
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
            return Usage("chat takes no arguments; type the request at the prompt (or use 'capataz run \"<request>\"').");
        if (args.Get("workers") is { } rawWorkers && CliArgs.SplitList(rawWorkers) is null)
            return Usage("--workers needs at least one worker name.");

        var repo = RepoConfig.Load(WorkingDirectory); // InvalidDataException -> exit 2
        var settings = RunSettings.Resolve(args, repo, WorkingDirectory);
        if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
            return 2;

        var live = Input is null && !Console.IsInputRedirected && !Console.IsOutputRedirected;
        var session = new InteractiveSession(
            client, Input ?? ConsoleStreams.Input(), stdout, stderr,
            new SessionSettings(
                WorkingDirectory, settings.TestCommand, settings.BuildCommand, settings.Workers,
                settings.ForceClaude, settings.DetectedKind, live, ReconnectDelay));
        return await session.RunAsync().ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- run

    private async Task<int> RunJobAsync(CliArgs args, CapatazClient client, CancellationToken ct, string? continuesFrom = null)
    {
        var prompt = args.PositionalText;
        if (string.IsNullOrWhiteSpace(prompt))
            return Usage("run needs a request, e.g. capataz run \"add a --version flag\".");
        if (continuesFrom is not null)
        {
            if (args.Get("worker") is not null)
                return Usage("--continue builds on a job and cannot be combined with --worker.");
            if (args.Get("base") is not null || args.Has("include-uncommitted"))
                return Usage("--continue builds on the job's integration branch and cannot be combined with --base or --include-uncommitted.");
        }
        var question = args.Has("question");
        if (question && args.Has("plan-only"))
            return Usage("--question answers without a plan and cannot be combined with --plan-only.");
        if (question && args.Get("worker") is not null)
            return Usage("Use either --question or --worker, not both.");
        var change = args.Has("change");
        if (question && change)
            return Usage("Use either --question or --change, not both.");

        int? race = null;
        if (args.Get("race") is { } rawRace)
        {
            if (!int.TryParse(rawRace, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n is not (2 or 3))
                return Usage("--race needs 2 or 3.");
            race = n;
            if (args.Has("plan-only"))
                return Usage("--race runs workers in parallel and cannot be combined with --plan-only.");
            if (args.Has("plan"))
                return Usage("--race skips the plan and cannot be combined with --plan.");
            if (question)
                return Usage("--race changes code and cannot be combined with --question.");
            if (args.Get("worker") is not null)
                return Usage("Use either --race or --worker, not both.");
            if (args.Get("model") is not null)
                return Usage("--race picks each worker's model and cannot be combined with --model.");
        }
        if (args.Has("repro") && args.Has("no-repro"))
            return Usage("Use either --repro or --no-repro, not both.");
        if (args.Has("repro") && question)
            return Usage("--repro needs a change and cannot be combined with --question.");
        bool? repro = args.Has("repro") ? true : args.Has("no-repro") ? false : null;
        if (args.Has("scout") && args.Has("no-scout"))
            return Usage("Use either --scout or --no-scout, not both.");
        bool? scout = args.Has("scout") ? true : args.Has("no-scout") ? false : null;

        var repo = RepoConfig.Load(WorkingDirectory); // InvalidDataException -> exit 2
        
        // Resolve --workspace: fetch workspace details and apply its defaults
        var workspaceId = args.Get("workspace");
        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
                return 2;
                
            var workspace = await client.GetWorkspaceAsync(workspaceId, ct);
            if (workspace is null)
            {
                stderr.WriteLine($"Workspace '{workspaceId}' not found.");
                return 2;
            }
            
            // Apply workspace defaults where CLI args not explicitly provided
            var ws = workspace.Workspace;
            if (ws.RepoPath is not null)
                WorkingDirectory = Path.GetFullPath(ws.RepoPath, WorkingDirectory);
            
            // Reload repo config from workspace path if it changed
            if (ws.RepoPath is not null)
                repo = RepoConfig.Load(WorkingDirectory);
            
            // Create a merged repo config with workspace defaults
            repo = repo with
            {
                TestCommand = repo.TestCommand ?? ws.TestCommand,
                BuildCommand = repo.BuildCommand ?? ws.BuildCommand,
                Workers = repo.Workers?.Count > 0 ? repo.Workers : (ws.DefaultWorker is not null ? [ws.DefaultWorker] : repo.Workers),
            };
            
            stdout.WriteLine($"Using workspace '{ws.Name}' ({ws.Id})");
            if (ws.RepoPath is not null)
                stdout.WriteLine($"  Repo path: {ws.RepoPath}");
        }
        
        var settings = RunSettings.Resolve(args, repo, WorkingDirectory);
        if (settings.SkipPlan && settings.ForcePlan)
            return Usage("Use either --plan or --skip-plan, not both.");
        if (settings.SkipPlan && settings.PlanOnly)
            return Usage("--skip-plan runs without a plan and cannot be combined with --plan-only.");
        if (settings.SkipPlan && settings.SingleWorker is not null)
            return Usage("Use either --skip-plan or --worker, not both.");
        if (continuesFrom is not null)
        {
            // The server inherits repo, commands and workers from the job it continues.
            if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
                return 2;
            return await RunFullJobAsync(client, prompt, settings, null, question ? true : change ? false : null, args.Has("review"), ct, race, repro, continuesFrom, scout).ConfigureAwait(false);
        }
        if (settings.DetectedKind is not null)
            stdout.WriteLine($"Detected {settings.DetectedKind} project: build `{settings.BuildCommand ?? "-"}`, test `{settings.TestCommand ?? "-"}`.");
        if (settings.TestCommand is null && settings.SingleWorker is null && !settings.PlanOnly && !question)
            stderr.WriteLine("Warning: no test command (pass --test or set testCommand in .capataz.json); the job will end without verification.");

        if (args.Get("workers") is { } rawWorkers && CliArgs.SplitList(rawWorkers) is null)
            return Usage("--workers needs at least one worker name.");
        if (settings.SingleWorker is not null)
        {
            if (settings.PlanOnly) return Usage("--worker runs a single task and cannot be combined with --plan-only.");
            if (args.Get("workers") is not null) return Usage("Use either --worker or --workers, not both.");
            if (settings.TestCommand is null)
                return Usage("--worker needs a test command: pass --test or set testCommand in .capataz.json.");
        }
        if (settings.IncludeUncommitted && settings.BaseRef is not null)
            return Usage("--include-uncommitted builds on HEAD and cannot be combined with --base.");

        // Uncommitted work is invisible to the worktrees: warn, or capture it in a throwaway commit.
        var baseRef = settings.BaseRef;
        var pending = await UncommittedSnapshot.PendingAsync(WorkingDirectory, ct).ConfigureAwait(false);
        if (pending.Count > 0)
        {
            if (settings.IncludeUncommitted)
            {
                baseRef = await UncommittedSnapshot.CreateAsync(WorkingDirectory, ct).ConfigureAwait(false);
                stderr.WriteLine($"Including {pending.Count} uncommitted change(s) via temporary commit {baseRef[..Math.Min(10, baseRef.Length)]}.");
            }
            else
            {
                stderr.WriteLine($"Warning: {pending.Count} uncommitted change(s) are NOT visible to the workers (use --include-uncommitted to include them):");
                foreach (var p in pending.Take(5))
                    stderr.WriteLine($"  {p}");
                if (pending.Count > 5)
                    stderr.WriteLine($"  ... and {pending.Count - 5} more");
            }
        }

        if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
            return 2;

        if (await client.TryRemoteBehindAsync(WorkingDirectory, ct).ConfigureAwait(false) is { } behind)
            stderr.WriteLine($"Warning: {Reports.BehindMessage(behind)}.");

        return settings.SingleWorker is not null
            ? await RunSingleTaskAsync(client, prompt, settings, baseRef, ct).ConfigureAwait(false)
            : await RunFullJobAsync(client, prompt, settings, baseRef, question ? true : change ? false : null, args.Has("review"), ct, race, repro, scout: scout, defer: args.Has("defer")).ConfigureAwait(false);
    }

    private async Task<int> RunFullJobAsync(CapatazClient client, string prompt, RunSettings s, string? baseRef, bool? question, bool review, CancellationToken ct, int? race = null, bool? repro = null, string? continuesFrom = null, bool? scout = null, bool defer = false)
    {
        var request = continuesFrom is not null
            ? new CreateJobRequest(
                null, prompt, null, null, s.ExplicitWorkers ? s.Workers : null, null,
                s.PlanOnly ? true : null, s.ForceClaude ? true : null,
                s.SkipPlan ? true : s.ForcePlan ? false : null, s.SkipPlan ? true : null,
                ContinuesFrom: continuesFrom, Question: question, Model: s.Model, Effort: s.Effort, Review: review ? true : null,
                Race: race, ReproTest: repro, Scout: scout, Deferrable: defer ? true : null,
                Origin: new JobOrigin("cli", null, null))
            : new CreateJobRequest(
                WorkingDirectory, prompt, s.TestCommand, s.BuildCommand, (question is true || race is not null) && !s.ExplicitWorkers ? null : s.Workers, baseRef,
                s.PlanOnly ? true : null, s.ForceClaude ? true : null,
                s.SkipPlan ? true : s.ForcePlan ? false : null, s.SkipPlan ? true : null,
                Question: question, Model: s.Model, Effort: s.Effort, Review: review ? true : null,
                Race: race, ReproTest: repro, Scout: scout, Deferrable: defer ? true : null,
                Origin: new JobOrigin("cli", null, null));
        var created = await client.CreateJobAsync(request, ct).ConfigureAwait(false);
        stdout.WriteLine(continuesFrom is not null ? $"Job {created.Id} created (continues {continuesFrom})." : $"Job {created.Id} created.");
        if (defer)
        {
            // It may wait for hours: the job is followed later with `capataz job`.
            stdout.WriteLine("Adiável: roda quando não houver outro job e alguma assinatura estiver com cota ociosa.");
            return 0;
        }
        return await FollowJobAsync(client, created.Id, ct).ConfigureAwait(false);
    }

    private async Task<int> FollowJobAsync(CapatazClient client, string jobId, CancellationToken ct, long afterEventId = 0)
    {
        var finished = await FollowAsync(
            client, $"jobs/{jobId}/events",
            async () => (await client.GetJobAsync(jobId, ct).ConfigureAwait(false)).IsTerminal,
            ct, afterEventId).ConfigureAwait(false);
        if (!finished)
        {
            stderr.WriteLine($"Lost the event stream; check with 'capataz status {jobId}'.");
            return 1;
        }

        var final = await client.GetJobAsync(jobId, ct).ConfigureAwait(false);
        stdout.WriteLine();
        stdout.WriteLine($"Job {final.Id}: {Reports.StatusLabel(final)}");
        if (final.Unverified)
            stderr.WriteLine("Warning: completed WITHOUT verification: there was no test command, so nothing was tested.");
        if (final.Warning is not null)
            stderr.WriteLine($"Warning: {final.Warning}");
        foreach (var warning in Reports.DeliveryWarnings(final))
            stderr.WriteLine($"Warning: {warning}");
        if (final.Reason is not null)
            stdout.WriteLine($"  reason: {final.Reason}{(final.FailureKind is not null ? $" [{final.FailureKind}]" : "")}");
        if (final.Status == JobStatus.Failed && final.LastTestOutput.Count > 0)
        {
            stdout.WriteLine("  last test output:");
            foreach (var l in final.LastTestOutput.TakeLast(15))
                stdout.WriteLine($"    {l}");
        }
        Reports.WriteJobFooter(stdout, final);
        if (final.EscalatedTo is { Length: > 0 } next)
        {
            stdout.WriteLine();
            stdout.WriteLine($"Escalated to planned job {next}");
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
        stdout.WriteLine($"Task {id} created ({s.SingleWorker}).");

        var finished = await FollowAsync(
            client, $"tasks/{id}/events",
            async () => (await client.GetTaskAsync(id, ct).ConfigureAwait(false)).TryGetProperty("isTerminal", out var t) && t.ValueKind == JsonValueKind.True,
            ct).ConfigureAwait(false);
        if (!finished)
        {
            stderr.WriteLine($"Lost the event stream for task {id}.");
            return 1;
        }

        var task = await client.GetTaskAsync(id, ct).ConfigureAwait(false);
        var status = Prop(task, "status");
        stdout.WriteLine();
        stdout.WriteLine($"Task {id}: {status} - {Prop(task, "summary")}");
        if (Prop(task, "branch") is { Length: > 0 } branch)
            stdout.WriteLine($"  branch: {branch}");
        if (task.TryGetProperty("workerResult", out var wr) && wr.ValueKind == JsonValueKind.Object)
        {
            var cost = wr.TryGetProperty("estimatedCostUsd", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDecimal(out var d) ? EventRenderer.Usd(d) : "n/a";
            var ms = wr.TryGetProperty("durationMs", out var du) && du.TryGetInt64(out var n) ? EventRenderer.Duration(n) : "n/a";
            stdout.WriteLine($"  cost: {cost}; duration: {ms}");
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
                stderr.WriteLine($"Server not running at {client.BaseUri}; starting it in the background...");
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
                stderr.WriteLine("Could not start the server. Run 'capataz serve' in another terminal.");
                return false;
            default:
                var serverLog = Path.Combine(Path.GetDirectoryName(Doctor.ConfigPath(DataDirectory))!, "logs", "server.log");
                stderr.WriteLine($"The server did not become ready in time. See {serverLog} or run 'capataz serve' to see its output.");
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
            stderr.WriteLine("The desktop app is Windows only (WebView2). Open the Web UI in a browser instead.");
            return 2;
        }
        var exe = DesktopLauncher.Find(
            [Path.GetDirectoryName(Environment.ProcessPath), AppContext.BaseDirectory], File.Exists);
        if (exe is null)
        {
            stderr.WriteLine($"{DesktopLauncher.ExeName} was not found next to capataz. Publish src/Capataz.Desktop and put it beside capataz.exe.");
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
                stderr.WriteLine($"Could not start {exe}.");
                return 2;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            stderr.WriteLine($"Could not start {exe}: {ex.Message}");
            return 2;
        }
        stdout.WriteLine($"Desktop app started ({exe}).");
        return 0;
    }

    private async Task<int> StopAsync(CapatazClient client, CancellationToken ct)
    {
        if (await client.TryHealthAsync(ct).ConfigureAwait(false) is null)
        {
            stdout.WriteLine("Server is not running.");
            return 0;
        }
        await client.StopAsync(ct).ConfigureAwait(false);
        stdout.WriteLine("Server stopping.");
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
            return Usage("Use either --now or --wait.");

        if (await client.TryHealthAsync(ct).ConfigureAwait(false) is not { } old)
        {
            if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
                return 2;
            if (await client.TryHealthAsync(ct).ConfigureAwait(false) is { } started)
                stdout.WriteLine($"Server running: pid {started.Pid} at {client.BaseUri}.");
            return 0;
        }

        JsonElement result;
        try
        {
            result = await client.RestartAsync(!args.Has("now"), ct).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.Status == System.Net.HttpStatusCode.InternalServerError)
        {
            stderr.WriteLine($"The server could not start its replacement ({ex.Message}); the current one (pid {old.Pid}) keeps running with the old config.");
            return 1;
        }

        var running = result.TryGetProperty("runningJobs", out var count) && count.TryGetInt32(out var n) ? n : 0;
        switch (Prop(result, "status"))
        {
            case "restarting":
                stdout.WriteLine($"Restarting the server (pid {old.Pid}).");
                if (running > 0)
                    stdout.WriteLine($"  {running} running job(s) get up to about 30 s to stop; resume an interrupted one with 'capataz resume <id>'.");
                break;
            case "waiting":
                stdout.WriteLine($"Waiting for the running jobs to finish ({running} running). Ctrl+C stops following; the restart stays scheduled.");
                break;
            default:
                stderr.WriteLine("The server did not accept the restart.");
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
                stdout.WriteLine($"Server restarted: pid {health.Pid} at {client.BaseUri}.");
                return 0;
            }
            if (waitingFor > 0)
            {
                var running = health is null ? 0 : health.RunningJobs ?? waitingFor;
                if (running != waitingFor && running > 0)
                    stdout.WriteLine($"  {running} running");
                waitingFor = running;
                deadline = DateTime.UtcNow + RestartTimeout;
            }
            else if (DateTime.UtcNow >= deadline)
            {
                var serverLog = Path.Combine(Path.GetDirectoryName(Doctor.ConfigPath(DataDirectory))!, "logs", "server.log");
                stderr.WriteLine(health is null
                    ? $"The new server did not answer in time. See {serverLog}."
                    : $"The old server (pid {oldPid}) is still running with the old config. See {serverLog}.");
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
                stdout.WriteLine("No update has run yet.");
                return 0;
            }
            stdout.WriteLine($"Update {recorded.Phase}: {recorded.Message}");
            stdout.WriteLine($"  log: {recorded.Log ?? Updater.LogPath(dataDirectory)}");
            return recorded.Phase == "failed" ? 1 : 0;
        }

        var channel = args.Get("channel")?.Trim().ToLowerInvariant();
        if (channel is not null && channel is not (UpdateChannel.Stable or UpdateChannel.Beta))
            return Usage("--channel must be stable or beta.");
        if (args.Has("rollback") && (args.Get("version") is not null || args.Has("check")))
            return Usage("--rollback does not go with --version or --check.");

        if (args.Has("check"))
            return await CheckUpdateAsync(args, client, channel, ct).ConfigureAwait(false);

        // A status file left by an earlier run must not count as this update finishing.
        var requestedAt = DateTime.UtcNow;

        // Off Windows only the installed package updates: a clone in the current folder is not the target.
        var repo = args.Get("repo") ?? (OperatingSystem.IsWindows() ? Updater.FindCheckout(WorkingDirectory) : null);

        if (await client.TryHealthAsync(ct).ConfigureAwait(false) is null)
        {
            if (!Updater.TryResolve(
                    repo, args.Get("install-dir"), BaseConfig.BuildRepoRoot(), dataDirectory, out var target, out var error,
                    binaryDirectory: Path.GetDirectoryName(Environment.ProcessPath)))
            {
                stderr.WriteLine($"Error: {error}");
                return 2;
            }
            if (!Updater.Launch(
                    target, dataDirectory, out var launchError, client.BaseUri.ToString().TrimEnd('/'), channel ?? UpdateOptions.DefaultChannelFor(CurrentVersion.Get()),
                    args.Get("version"), args.Has("rollback"), args.Has("force")))
            {
                stderr.WriteLine($"Error: {launchError}");
                return 2;
            }
            stdout.WriteLine($"Server is not running at {client.BaseUri}; the update runs in the background.");
            stdout.WriteLine($"  log: {Updater.LogPath(dataDirectory)}");
            return args.Has("wait") ? await WaitForUpdateAsync(client, dataDirectory, requestedAt, ct).ConfigureAwait(false) : 0;
        }

        var result = await client.TriggerUpdateAsync(
            !args.Has("now"), repo, args.Get("install-dir"), ct, channel, args.Get("version"), args.Has("rollback"), args.Has("force")).ConfigureAwait(false);
        var status = Prop(result, "status");
        var running = result.TryGetProperty("runningJobs", out var count) && count.TryGetInt32(out var n) ? n : 0;
        switch (status)
        {
            case "updating":
                stdout.WriteLine("Update started: the server installs the new version (from its checkout, or the latest release), then restarts.");
                break;
            case "waiting":
                stdout.WriteLine($"Update scheduled: it starts when the running jobs finish ({running} running).");
                break;
            default:
                stderr.WriteLine("The server did not start the update.");
                return 1;
        }
        stdout.WriteLine($"  log: {Updater.LogPath(dataDirectory)}");
        return args.Has("wait") ? await WaitForUpdateAsync(client, dataDirectory, requestedAt, ct).ConfigureAwait(false) : 0;
    }

    /// <summary>Internal <c>update --apply-detached</c>: the copied executable applies the package update.</summary>
    private async Task<int> ApplyDetachedAsync(CliArgs args, CancellationToken ct)
    {
        var installDir = args.Get("install-dir");
        var dataDir = args.Get("data-dir");
        if (string.IsNullOrWhiteSpace(installDir) || string.IsNullOrWhiteSpace(dataDir))
            return Usage("update --apply-detached needs --install-dir and --data-dir.");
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
        stdout.WriteLine($"Installed: {current}");
        if (latest is null)
        {
            stdout.WriteLine($"Latest ({channel}): none found");
            return 0;
        }
        stdout.WriteLine($"Latest ({channel}): {latest.Version}");
        stdout.WriteLine(SemVersion.Compare(latest.Version, current) > 0
            ? "A newer version is available: run 'capataz update'."
            : "Already up to date.");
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
            stderr.WriteLine("Error: uninstall only works from the installed capataz executable.");
            return 2;
        }
        var dataDirectory = DataDirectory
                            ?? Environment.GetEnvironmentVariable("Capataz__DataDirectory")
                            ?? Capataz.Core.DataPaths.DefaultRoot();
        var keepData = args.Has("keep-data");

        if (!args.Has("yes"))
        {
            stdout.WriteLine($"This removes Capataz from {installDir}" + (keepData ? $" (data kept in {dataDirectory})." : $" and its data in {dataDirectory}."));
            stdout.Write("Continue? [s/N] ");
            var answer = (Input ?? Console.In).ReadLine()?.Trim().ToLowerInvariant();
            if (answer is not ("s" or "sim" or "y" or "yes"))
            {
                stdout.WriteLine("Cancelled.");
                return 1;
            }
        }

        if (await client.TryHealthAsync(ct).ConfigureAwait(false) is not null)
        {
            stdout.WriteLine("Stopping the server.");
            try { await client.StopAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is ApiException or HttpRequestException) { }
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (await client.TryHealthAsync(ct).ConfigureAwait(false) is not null)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    stderr.WriteLine("The server did not stop; nothing was removed.");
                    return 1;
                }
                await Task.Delay(ReconnectDelay, ct).ConfigureAwait(false);
            }
        }
        StopDesktop(installDir);

        var plan = new Uninstaller(new Capataz.Cli.Install.UserEnvironment()).Run(installDir, dataDirectory, keepData);
        stdout.WriteLine(plan.Removed.Count > 0 ? "Removed: " + string.Join(", ", plan.Removed) + "." : "Nothing registered for the user was found.");
        if (plan.InstallDirScheduled)
            stdout.WriteLine($"The folder {installDir} is removed when this command exits" + (plan.DataRemoved ? " (data included)." : "."));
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
    private async Task<int> WaitForUpdateAsync(CapatazClient client, string dataDirectory, DateTime requestedAt, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMinutes(10);
        var statusPath = Updater.StatusPath(dataDirectory);
        UpdateProgress? last = null;
        var downSeen = false;
        while (DateTime.UtcNow < deadline)
        {
            UpdateProgress? progress = null;
            try
            {
                // File times are coarser than DateTime.UtcNow: a status written just after the request can carry an
                // earlier time, so allow 2 s.
                if (File.Exists(statusPath) && File.GetLastWriteTimeUtc(statusPath) >= requestedAt.AddSeconds(-2))
                    progress = Updater.ReadProgress(dataDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                progress = null;
            }
            if (progress is not null && progress.Phase != last?.Phase)
            {
                stdout.WriteLine($"  {progress.Phase}: {progress.Message}");
                last = progress;
            }
            if (progress?.Phase == "failed")
            {
                stderr.WriteLine($"Update failed. See {progress.Log ?? Updater.LogPath(dataDirectory)}.");
                return 1;
            }
            if (progress?.Phase == "cancelled")
            {
                stderr.WriteLine("Update cancelled; nothing was changed.");
                return 1;
            }

            var health = await client.TryHealthAsync(ct).ConfigureAwait(false);
            // "done" without a server answering: the version was already the newest and nothing was started.
            if (health is null && progress?.Phase == "done")
                return 0;
            if (health is not null && (downSeen || progress?.Phase == "done"))
            {
                stdout.WriteLine($"Server updated and running: {health.Version} (pid {health.Pid}) at {client.BaseUri}.");
                return 0;
            }
            if (health is null)
                downSeen = true;
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
        stderr.WriteLine($"The update did not finish in time. See {last?.Log ?? Updater.LogPath(dataDirectory)}.");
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
                stderr.WriteLine($"Server is not running at {client.BaseUri}.");
                return 2;
            }
            Reports.WriteHealth(stdout, health);
            if (await client.TryUpdateAvailableAsync(ct).ConfigureAwait(false) is { Available: true, Latest: { } latest })
                stdout.WriteLine($"Versão {latest} disponível (capataz update)");
            return 0;
        }
        Reports.WriteJobDetail(stdout, await client.GetJobAsync(args.Positionals[0], ct).ConfigureAwait(false));
        return 0;
    }

    private async Task<int> DiffAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1) return Usage("diff needs a job id.");
        stdout.Write(await client.GetJobDiffAsync(args.Positionals[0], ct).ConfigureAwait(false));
        return 0;
    }

    private async Task<int> ResumeAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1) return Usage("resume needs a job id.");
        var state = await client.ResumeJobAsync(args.Positionals[0], ct).ConfigureAwait(false);
        stdout.WriteLine($"Job {state.Id}: resumed ({state.CompletedSubtasks.Count} of {state.Subtasks.Count} subtasks kept).");
        return await FollowJobAsync(client, state.Id, ct, state.LastEventId).ConfigureAwait(false);
    }

    private async Task<int> SyncAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1) return Usage("sync needs a job id.");
        var result = await client.SyncBaseAsync(args.Positionals[0], ct).ConfigureAwait(false);
        stdout.WriteLine($"Sync ({result.Status}){(result.Repaired ? " [repaired]" : "")}: {result.Reason ?? ""}".TrimEnd());
        return result.Status is SyncStatuses.Ok or SyncStatuses.AlreadyUpToDate ? 0 : 1;
    }

    private async Task<int> CancelAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1) return Usage("cancel needs a job id.");
        await client.CancelJobAsync(args.Positionals[0], ct).ConfigureAwait(false);
        stdout.WriteLine($"Job {args.Positionals[0]}: cancel requested.");
        return 0;
    }

    private async Task<int> SteerAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2) return Usage("steer needs a job id and the correction text.");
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
            "turn_interrupt" => "the turn was interrupted and continues with the correction",
            "session_cancel" => "the prompt was cancelled and continues with the correction",
            "restart" => "the worker restarts in the same worktree with the correction",
            var other => other ?? "sent",
        };
        return $"correction sent to subtask {Str(result, "subtaskId")}: {how}.";
    }

    private async Task<int> ReviewAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 2) return Usage("review needs a job id and a verdict (correct, wrong or partial).");
        if (ReviewVerdicts.Parse(args.Positionals[1]) is not { } verdict)
            return Usage($"Unknown verdict '{args.Positionals[1]}': use correct, wrong or partial (certo, errado, parcial).");
        await client.ReviewJobAsync(args.Positionals[0], verdict, args.Get("note"), ct).ConfigureAwait(false);
        stdout.WriteLine($"Job {args.Positionals[0]}: reviewed as {verdict}.");
        return 0;
    }

    private async Task<int> StatsAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (!TryParseDate(args.Get("from"), out var from)) return Usage($"Invalid --from date '{args.Get("from")}' (use yyyy-MM-dd).");
        if (!TryParseDate(args.Get("to"), out var to)) return Usage($"Invalid --to date '{args.Get("to")}' (use yyyy-MM-dd).");
        // A bare date for --to means "through that day".
        if (to is { } end && args.Get("to") is { Length: <= 10 })
            to = end.AddDays(1);
        if (args.Has("repairs"))
        {
            var arms = await client.GetRepairStatsAsync(ct).ConfigureAwait(false);
            stdout.WriteLine("Reparos recentes por worker e gatilho (sucesso, intervalo de Wilson, custo médio, custo por reparo que funcionou):");
            foreach (var a in arms)
                stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {a.Worker} / {a.Trigger} (degrau {a.Rung}): {a.Successes}/{a.Attempts}, {Percent(a.Rate)} [{Percent(a.WilsonLow)}-{Percent(a.WilsonHigh)}], US$ {a.MeanCostUsd:0.0000}, {(a.CostPerSuccessUsd is { } c ? $"US$ {c:0.0000}" : "nenhum funcionou")}"));
            if (arms.Count == 0)
                stdout.WriteLine("  nenhum reparo no período");
        }
        else if (args.Has("trajectory"))
            WriteTrajectory(await client.GetTrajectoryReportAsync(
                args.Get("from") is null ? null : from, args.Get("to") is null ? null : to, ct).ConfigureAwait(false));
        else if (args.Has("duels"))
            WriteDuels(await client.GetDuelReportAsync(ct).ConfigureAwait(false));
        else if (args.Has("quota-weights"))
        {
            if (!QuotaWindows.TryParse(args.Get("window"), out var window))
                return Usage($"Invalid --window '{args.Get("window")}' (use 5h or 7d).");
            return WriteQuotaWeights(await client.GetQuotaWeightsAsync(window, ct).ConfigureAwait(false));
        }
        else if (args.Has("advisor"))
            WriteAdvisor(await client.GetAdvisorReportAsync(from, to, ct).ConfigureAwait(false));
        else
            Reports.WriteStats(stdout, await client.GetStatsAsync(from, to, ct).ConfigureAwait(false));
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
            return Usage($"Invalid --since '{since}' (use <N>d, e.g. 7d).");

        var worker = args.Get("worker");
        var origin = args.Get("origin");

        var report = await client.GetErrorsAsync(days, worker, origin, ct).ConfigureAwait(false);
        if (report.Total == 0)
        {
            stdout.WriteLine($"Nenhuma falha nos ultimos {report.Days} dias");
            return 0;
        }

        stdout.WriteLine($"{report.Total} falhas nos ultimos {report.Days} dias");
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
        if (r.MaxCallsWithoutFileChange > 0) rules.Add($"{r.MaxCallsWithoutFileChange} chamadas sem mudar arquivo");
        if (r.MaxRepeatedCall > 0) rules.Add($"mesma chamada {r.MaxRepeatedCall}x");
        if (r.MaxRepeatedError > 0) rules.Add($"mesmo erro {r.MaxRepeatedError}x");
        stdout.WriteLine($"Trajetória ({(r.EarlyEscalate ? "ligada" : "modo sombra")}; regra: {(rules.Count == 0 ? "nenhuma" : string.Join(" ou ", rules))}):");
        stdout.WriteLine($"  {r.Runs} execuções com trajetória: {r.Failed} falharam, {r.Succeeded} deram certo"
            + (r.WithoutTrajectory > 0 ? $" ({r.WithoutTrajectory} sem chamadas de ferramenta no log, fora da conta)" : ""));
        stdout.WriteLine($"  dispararia em {r.FlaggedFailed}/{r.Failed} que falharam (acertos; {r.CallsSaved} chamadas poupadas)"
            + $" e em {r.FlaggedSucceeded}/{r.Succeeded} que deram certo (falsos positivos)");
        if (r.Escalated > 0)
            stdout.WriteLine($"  {r.Escalated} execução(ões) já escaladas pela regra (fora da conta)");
        foreach (var f in r.Flags)
            stdout.WriteLine($"  {(f.Succeeded ? "FP" : "ok")} {f.TaskId} ({f.Worker}): na chamada {f.RuleAt} de {f.ToolCalls}: {f.Rule}");
    }

    private void WriteDuels(DuelReport r)
    {
        stdout.WriteLine($"Duelos: {r.Duels} registrados");
        foreach (var s in r.Global)
            stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {s.Worker}: escore {s.Score:0.000} (chance de vencer um worker médio {Percent(s.Score / (s.Score + 1))}), {s.Wins}/{s.Duels} vitórias"));
        foreach (var (kind, scores) in r.ByKind.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (scores.Count == 0) continue;
            stdout.WriteLine($"  por tipo de tarefa ({kind}): " + string.Join(", ", scores.Select(s =>
                string.Create(CultureInfo.InvariantCulture, $"{s.Worker} {s.Score:0.000}"))));
        }
        if (r.Duels == 0)
            stdout.WriteLine("  nenhum duelo (ligue Capataz:Duel:Enabled; só roda com cota ociosa)");
    }

    private void WriteAdvisor(AdvisorReport r)
    {
        stdout.WriteLine($"Assessor: {r.Decisions} decisões, concordância {r.Agreed}/{r.Decisions} ({Percent(r.Rate)})");
        stdout.WriteLine($"  claude sugerido sobre worker mais barato: {r.ClaudeOverCheap}");
        if (r.ByRule.Count > 0)
        {
            stdout.WriteLine("  por regra:");
            foreach (var rule in r.ByRule)
                stdout.WriteLine($"    {rule.Rule}: {rule.Agreed}/{rule.Decisions}");
        }
        if (r.Divergences.Count > 0)
        {
            stdout.WriteLine("  divergências (sugerido -> escolhido):");
            foreach (var d in r.Divergences)
                stdout.WriteLine($"    {d.At.UtcDateTime:yyyy-MM-dd} {d.JobId}: {d.Suggested} -> {d.Chosen} [{d.Rule}]");
        }
        stdout.WriteLine($"pronto para ligar: {(r.ReadyToEnable ? "sim" : "não")} " +
            $"(critério: {AdvisorReportService.MinDecisions}+ decisões, concordância de {Percent(AdvisorReportService.MinRate)} ou mais " +
            "e nenhum claude sobre worker mais barato)");
        if (r.OffPolicy is { } offPolicy)
            WriteOffPolicy(offPolicy);
        if (r.KnnPrior is { } knn)
            WriteKnnPrior(knn);
        if (r.PlanTrial is { Count: > 0 } trial)
        {
            stdout.WriteLine("Teste do lead em job pequeno (sucesso, intervalo de Wilson, custo médio, tempo mediano, reescalados):");
            foreach (var arm in trial)
                stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {arm.Arm}: n={arm.N}, {Percent(arm.Rate)} [{Percent(arm.WilsonLow)}-{Percent(arm.WilsonHigh)}], US$ {arm.MeanCostUsd:0.0000}, {arm.MedianSeconds:0} s, {arm.Escalated} reescalados"));
            if (trial.Sum(a => a.N) < 60)
                stdout.WriteLine("  aviso: menos de 60 jobs sorteados; diferenças abaixo de uns 20 pontos ainda não se distinguem do acaso");
        }
        if (r.PlanTrialBySignals is { Count: > 0 } bySignals)
        {
            stdout.WriteLine("  por sinais de pular plano (+signals = pedido curto, projeto conhecido e sem dependência nova):");
            foreach (var arm in bySignals)
                stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"    {arm.Arm}: n={arm.N}, {Percent(arm.Rate)} [{Percent(arm.WilsonLow)}-{Percent(arm.WilsonHigh)}], US$ {arm.MeanCostUsd:0.0000}, {arm.MedianSeconds:0} s, {arm.Escalated} reescalados"));
        }
        if (r.ExplorerTrial is { Count: > 0 } explorer)
        {
            stdout.WriteLine("Teste do explorador antes do lead (aprovação, intervalo de Wilson, custo e turnos médios do lead, tokens de entrada, custo do explorador):");
            foreach (var arm in explorer)
                stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {arm.Arm}: n={arm.N}, {Percent(arm.ApprovedRate)} [{Percent(arm.WilsonLow)}-{Percent(arm.WilsonHigh)}], lead US$ {arm.MeanLeadCostUsd:0.0000}, {arm.MeanLeadTurns:0.0} turnos, {arm.MeanLeadInputTokens:0} tokens, explorador US$ {arm.MeanExplorerCostUsd:0.0000} (propensão média {arm.MeanPropensity:0.00})"));
            if (explorer.Sum(a => a.N) < 20)
                stdout.WriteLine("  aviso: menos de 20 jobs planejados no teste; ainda é cedo para comparar os braços");
        }
    }

    private void WriteOffPolicy(OffPolicyReport r)
    {
        stdout.WriteLine($"Off-policy: {r.Logged} decisões aplicadas pelo bandit");
        stdout.WriteLine("  por braço (sucesso, intervalo de Wilson, custo médio):");
        foreach (var arm in r.Arms)
            stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"    {arm.Arm}: n={arm.N}, {Percent(arm.Rate)} [{Percent(arm.WilsonLow)}-{Percent(arm.WilsonHigh)}], US$ {arm.MeanCostUsd:0.0000}"));
        stdout.WriteLine("  estimativas por política (SNIPS, DR, ESS):");
        foreach (var e in r.Estimates)
            stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"    {e.Policy}: SNIPS {e.Snips:0.00}, DR {e.DoublyRobust:0.00}, ESS {e.Ess:0.0}{(e.Ess < OffPolicy.MinEss ? " (!)" : "")}"));
        if (r.Estimates.Any(e => e.Ess < OffPolicy.MinEss))
            stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  aviso: (!) ESS < {OffPolicy.MinEss:0}, amostra pequena demais para confiar na estimativa"));
    }

    private void WriteKnnPrior(KnnPriorReport r)
    {
        var s = r.Settings;
        stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Prior kNN do bandit (Router:Bandit:KnnPrior; k={s.K}, peso máximo {s.MaxWeight:0.##}, similaridade mínima {s.MinSimilarity:0.##}): {r.LabelledRuns} execuções rotuladas no histórico"));
        if (r.BelowGate)
            stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  aviso: n={r.LabelledRuns} < {r.Gate}, abaixo do mínimo da issue #23; não ligue o prior por estes números"));
        if (r.Without is { } without && r.With is { } with)
        {
            stdout.WriteLine($"  off-policy sobre {r.Logged} decisões aplicadas pelo bandit (SNIPS, DR, ESS):");
            foreach (var e in new[] { without, with })
                stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"    {e.Policy}: SNIPS {e.Snips:0.000}, DR {e.DoublyRobust:0.000}, ESS {e.Ess:0.0}{(e.Ess < OffPolicy.MinEss ? " (!)" : "")}"));
            if (r.Logged < r.Gate)
                stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"    aviso: n={r.Logged} decisões < {r.Gate}; a diferença ainda não se distingue do acaso"));
        }
        else
            stdout.WriteLine("  off-policy: nenhuma decisão aplicada pelo bandit com fim conhecido (sem propensões registradas, SNIPS indisponível)");
        stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  replay preditivo sobre {r.Replayed} execuções do período (só as anteriores como evidência; menor é melhor):"));
        stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"    Brier: sem kNN {r.BrierWithout:0.0000}, com kNN {r.BrierWith:0.0000}; log-loss: sem {r.LogLossWithout:0.0000}, com {r.LogLossWith:0.0000}"));
        stdout.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"    {r.WithNeighbours} com vizinhos: Brier sem kNN {r.BrierTouchedWithout:0.0000}, com kNN {r.BrierTouchedWith:0.0000}"));
    }

    /// <summary>Rounded down, so a rate below the criterion never shows as having reached it.</summary>
    private static string Percent(double rate) =>
        Math.Floor(rate * 100 + 1e-9).ToString("0", CultureInfo.InvariantCulture) + "%";

    private async Task<int> PairedAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 2 || args.Positionals[0] is not ("init" or "run" or "report"))
            return Usage("Use: paired init <file> | paired run <file> | paired report <set|file>.");
        var target = args.Positionals[1];
        var path = Path.GetFullPath(target, WorkingDirectory);
        if (!await EnsureServerAsync(client, ct).ConfigureAwait(false))
            return 2;

        if (args.Positionals[0] == "init")
        {
            if (File.Exists(path))
                return Usage($"'{target}' already exists.");
            var name = args.Get("name") ?? Path.GetFileNameWithoutExtension(path);
            var candidates = await client.GetPairedCandidatesAsync(name, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(path,
                JsonSerializer.Serialize(candidates, new JsonSerializerOptions(Capataz.Core.CapatazJson.Options) { WriteIndented = true }), ct)
                .ConfigureAwait(false);
            stdout.WriteLine($"{candidates.Tasks.Count} tarefas e {candidates.Arms.Count} braços em {path}.");
            stdout.WriteLine("Revise o arquivo (tarefas, braços, modelos e esforços) antes de 'capataz paired run'.");
            return 0;
        }

        PairedSet? set = null;
        if (File.Exists(path))
            set = JsonSerializer.Deserialize<PairedSet>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), Capataz.Core.CapatazJson.Options)
                ?? throw new InvalidDataException($"'{target}' is not a paired set.");
        if (args.Positionals[0] == "report")
        {
            WritePaired(await client.GetPairedReportAsync(set?.Name ?? target, ct).ConfigureAwait(false));
            return 0;
        }

        if (set is null)
            return Usage($"'{target}' was not found.");
        if (string.IsNullOrWhiteSpace(set.Name) || set.Arms is not { Count: > 0 } || set.Tasks is not { Count: > 0 })
            return Usage("A paired set needs a name, at least one arm and at least one task.");
        if (set.Arms.Select(a => a.Name).Distinct(StringComparer.Ordinal).Count() != set.Arms.Count
            || set.Tasks.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() != set.Tasks.Count)
            return Usage("Arm names and task ids must be unique.");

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
                        Origin: new JobOrigin("cli", null, null)), ct)
                        .ConfigureAwait(false);
                    started++;
                    stdout.WriteLine($"{task.Id} / {arm.Name}: job {job.Id}");
                }
                catch (ApiException ex)
                {
                    refused++;
                    stderr.WriteLine($"{task.Id} / {arm.Name}: recusado - {ex.Message}");
                }
            }
        }

        stdout.WriteLine($"{started} jobs criados, {skipped} pares já tinham job, {refused} recusados.");
        if (started > 0 && !args.Has("now"))
            stdout.WriteLine("São adiáveis: rodam um por vez, quando não houver outro job e a assinatura do braço estiver com cota ociosa.");
        return refused > 0 ? 1 : 0;
    }

    private void WritePaired(PairedReport r)
    {
        var c = CultureInfo.InvariantCulture;
        stdout.WriteLine($"Conjunto pareado {r.Set}: {r.Tasks} tarefas, {r.Pending} execuções ainda sem fim"
            + (r.Voided > 0 ? $", {r.Voided} anuladas (sem crédito, canceladas ou interrompidas; 'paired run' as repete)" : ""));
        if (r.Arms.Count == 0)
            return;
        stdout.WriteLine("  por braço (sucesso, intervalo de Wilson, custo médio, tempo mediano):");
        foreach (var arm in r.Arms)
            stdout.WriteLine(string.Create(c,
                $"    {arm.Arm}: {arm.Successes}/{arm.N}, {Percent(arm.Rate)} [{Percent(arm.WilsonLow)}-{Percent(arm.WilsonHigh)}], US$ {arm.MeanCostUsd:0.0000}, {arm.MedianSeconds:0} s{(arm.Unverified > 0 ? $", {arm.Unverified} sem teste" : "")}"));
        if (r.Differences.Count > 0)
        {
            stdout.WriteLine("  diferenças pareadas A - B (IC 95% por bootstrap sobre as tarefas):");
            foreach (var d in r.Differences)
                stdout.WriteLine(string.Create(c,
                    $"    {d.A} - {d.B} (n={d.Tasks}): sucesso {d.RateDiff * 100:+0;-0;0} pts [{d.RateLow * 100:+0;-0;0}, {d.RateHigh * 100:+0;-0;0}], custo US$ {d.CostDiffUsd:+0.0000;-0.0000;0.0000} [{d.CostLow:+0.0000;-0.0000;0.0000}, {d.CostHigh:+0.0000;-0.0000;0.0000}], tempo {d.SecondsDiff:+0;-0;0} s [{d.SecondsLow:+0;-0;0}, {d.SecondsHigh:+0;-0;0}]"));
        }
        if (r.BestArm is not null)
        {
            stdout.WriteLine(string.Create(c,
                $"  nas {r.CompleteTasks} tarefas com fim em todos os braços: melhor braço {r.BestArm} {Percent(r.BestRate)}, oráculo {Percent(r.OracleRate)}, distância {r.Gap * 100:0} pts [{r.GapLow * 100:0}, {r.GapHigh * 100:0}]"));
            if (r.CompleteTasks < 30)
                stdout.WriteLine("  aviso: menos de 30 tarefas completas; a distância ao oráculo ainda não decide nada");
        }
    }

    /// <summary>The fitted token weights, in points of the window per million tokens; exit 1 when the fit was refused.</summary>
    private int WriteQuotaWeights(QuotaWeightsFit f)
    {
        var c = CultureInfo.InvariantCulture;
        stdout.WriteLine($"Pesos de cota por tipo de token (Claude, janela {f.Window}, NNLS sem intercepto):");
        stdout.WriteLine($"  chamadas com 'quota': {f.WithQuota}; fora: {f.Concurrent} com chamada concorrente, {f.Unusable} sem leitura antes, com reset no meio ou sem tokens");
        if (f.Weights is not { } w)
        {
            stdout.WriteLine($"  sem ajuste: {f.Refused}");
            return 1;
        }
        string Points(double perToken) => (perToken * 100 * 1_000_000).ToString("0.0000", c);
        stdout.WriteLine($"  n = {f.Samples}, R² = {(f.RSquared is { } r ? r.ToString("0.000", c) : "n/d")}");
        stdout.WriteLine("  pontos percentuais da janela por milhão de tokens:");
        stdout.WriteLine($"    saída        {Points(w.Output)}");
        stdout.WriteLine($"    cache write  {Points(w.CacheWrite)}");
        stdout.WriteLine($"    cache read   {Points(w.CacheRead)}");
        stdout.WriteLine($"    entrada      {Points(w.Input)}");
        if (w.Output > 0)
            stdout.WriteLine(string.Create(c,
                $"  relativo à saída: cache write {w.CacheWrite / w.Output:0.000}, cache read {w.CacheRead / w.Output:0.000}, entrada {w.Input / w.Output:0.000}"));
        return 0;
    }

    private async Task<int> GoldenAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count != 1 || args.Positionals[0] is not ("init" or "run" or "report"))
            return Usage("Use: golden init [--from-history N] [--force] | golden run [--now] [--force] | golden report.");
        int? limit = null;
        if (args.Get("from-history") is { } raw)
        {
            if (args.Positionals[0] != "init")
                return Usage("--from-history only applies to 'golden init'.");
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0)
                return Usage($"Invalid --from-history '{raw}' (a positive number of candidates).");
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
                stdout.WriteLine($"{result.Set.Tasks.Count} tarefas candidatas em {result.Path}.");
                stdout.WriteLine("Cure o arquivo antes de 'capataz golden run': fique com 30 a 50 tarefas variadas, ajuste o critério de cada uma");
                stdout.WriteLine("(testCommand; checkCommand opcional, um comando a mais que precisa passar no resultado) e tire as triviais.");
                return 0;
            case "report":
                return WriteGolden(await client.GetGoldenReportAsync(ct).ConfigureAwait(false));
        }

        var set = await client.GetGoldenAsync(ct).ConfigureAwait(false);
        if (set is null || set.Tasks is not { Count: > 0 })
            return Usage("There is no golden set yet: run 'capataz golden init' and curate the file first.");
        if (set.Tasks.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() != set.Tasks.Count)
            return Usage("Golden task ids must be unique.");
        if (set.Tasks.FirstOrDefault(t => t.AcceptanceCommand is null) is { } untested)
            return Usage($"Golden task {untested.Id} has no testCommand nor checkCommand: it would have no acceptance criterion.");
        if (!args.Has("force") && (await client.GetGoldenReportAsync(ct).ConfigureAwait(false)).Current is { Pending: > 0 } going)
            return Usage($"The last golden run ({going.Run}) still has {going.Pending} jobs going; wait for it or use --force.");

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
                stderr.WriteLine($"{task.Id}: recusado - {ex.Message}");
            }
        }

        stdout.WriteLine($"Rodada {run}: {started} jobs criados, {refused} recusados.");
        if (started > 0 && !args.Has("now"))
            stdout.WriteLine("São adiáveis: rodam um por vez, quando não houver outro job e houver cota ociosa. Depois: 'capataz golden report'.");
        return refused > 0 ? 1 : 0;
    }

    /// <summary>The golden report; exit 1 (with a warning) when approval fell more than the alert threshold.</summary>
    private int WriteGolden(GoldenReport r)
    {
        var c = CultureInfo.InvariantCulture;
        if (r.Current is not { } current)
        {
            stdout.WriteLine("Nenhuma rodada do golden set ainda ('capataz golden run').");
            return 0;
        }
        string Run(GoldenRun g) => $"{g.Run}: {g.Approved}/{g.Ended} aprovadas ({Percent(g.Rate)})"
            + (g.Pending > 0 ? $", {g.Pending} sem fim" : "") + (g.Voided > 0 ? $", {g.Voided} anuladas" : "");
        stdout.WriteLine($"Golden set, última rodada {Run(current)}");
        if (r.Previous is not { } previous)
        {
            stdout.WriteLine("  primeira rodada: nada a comparar ainda");
            return 0;
        }
        stdout.WriteLine($"  rodada anterior {Run(previous)}");
        if (r.CurrentRate is { } cr && r.PreviousRate is { } pr)
            stdout.WriteLine(string.Create(c,
                $"  nas {r.Common} tarefas com fim nas duas: {Percent(pr)} -> {Percent(cr)} ({-(r.DropPoints ?? 0):+0;-0;0} pts)"));
        else
            stdout.WriteLine("  nenhuma tarefa com fim nas duas rodadas ainda");
        string Mark(bool? ok) => ok switch { true => "ok", false => "falha", null => "-" };
        foreach (var t in r.Tasks.Where(t => t.Change is not "passed" and not "failed"))
            stdout.WriteLine($"    {t.Task}: {Mark(t.Previous)} -> {Mark(t.Current)} ({t.Change}){(t.JobId is { } id ? $" job {id}" : "")}");
        var same = r.Tasks.Count(t => t.Change is "passed" or "failed");
        if (same > 0)
            stdout.WriteLine($"    {same} tarefas sem mudança");
        if (!r.Alert)
            return 0;
        var warning = string.Create(c,
            $"ALERTA: a aprovação do golden set caiu {r.DropPoints:0} pts (limite Golden:AlertDropPoints = {r.AlertDropPoints:0})");
        stdout.WriteLine("  " + warning);
        stderr.WriteLine(warning);
        return 1;
    }

    private async Task<int> ConfigAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count == 0 || args.Positionals[0] != "show")
            return Usage("Usage: capataz config show [prefix] [--origin] [--json]");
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

    // ---------------------------------------------------------------- workspaces

    private async Task<int> WorkspacesAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count == 0)
            return Usage("workspaces needs a subcommand: create, list, get, update, delete, context, instructions.");

        var sub = args.Positionals[0];
        return sub switch
        {
            "create" => await WorkspaceCreateAsync(args, client, ct).ConfigureAwait(false),
            "list" => await WorkspaceListAsync(args, client, ct).ConfigureAwait(false),
            "get" => await WorkspaceGetAsync(args, client, ct).ConfigureAwait(false),
            "update" => await WorkspaceUpdateAsync(args, client, ct).ConfigureAwait(false),
            "delete" => await WorkspaceDeleteAsync(args, client, ct).ConfigureAwait(false),
            "context" => await WorkspaceContextAsync(args, client, ct).ConfigureAwait(false),
            "instructions" => await WorkspaceInstructionsAsync(args, client, ct).ConfigureAwait(false),
            _ => Usage($"Unknown workspaces subcommand '{sub}'."),
        };
    }

    private async Task<int> WorkspaceCreateAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2)
            return Usage("workspaces create needs a name: workspaces create <name> [options]");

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
        stdout.WriteLine($"Workspace '{detail.Workspace.Name}' created with id {detail.Workspace.Id}.");
        return 0;
    }

    private async Task<int> WorkspaceListAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        var includeArchived = args.Has("include-archived");
        var workspaces = await client.ListWorkspacesAsync(includeArchived, ct);
        
        if (workspaces.Count == 0)
        {
            stdout.WriteLine("No workspaces found.");
            return 0;
        }

        foreach (var ws in workspaces)
        {
            var archived = ws.Workspace.ArchivedAt is not null ? " (archived)" : "";
            var active = ws.ActiveThreads > 0 ? $" [{ws.ActiveThreads} active]" : "";
            var ctx = ws.ContextItemCount > 0 ? $" [{ws.ContextItemCount} context]" : "";
            stdout.WriteLine($"{ws.Workspace.Id}  {ws.Workspace.Name}{archived}{active}{ctx}");
            if (!string.IsNullOrWhiteSpace(ws.Workspace.Description))
                stdout.WriteLine($"  {ws.Workspace.Description}");
        }
        return 0;
    }

    private async Task<int> WorkspaceGetAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2)
            return Usage("workspaces get needs an id: workspaces get <id>");

        var detail = await client.GetWorkspaceAsync(args.Positionals[1], ct);
        if (detail is null)
        {
            stderr.WriteLine($"Workspace '{args.Positionals[1]}' not found.");
            return 1;
        }

        var ws = detail.Workspace;
        stdout.WriteLine($"Id:          {ws.Id}");
        stdout.WriteLine($"Name:        {ws.Name}");
        stdout.WriteLine($"Description: {ws.Description ?? "-"}");
        stdout.WriteLine($"Icon:        {ws.Icon ?? "-"}");
        stdout.WriteLine($"Color:       {ws.Color ?? "-"}");
        stdout.WriteLine($"RepoPath:    {ws.RepoPath ?? "-"}");
        stdout.WriteLine($"DefaultBase: {ws.DefaultBaseRef ?? "-"}");
        stdout.WriteLine($"Instructions:{(!string.IsNullOrWhiteSpace(ws.Instructions) ? "\n" + ws.Instructions : " -")}");
        stdout.WriteLine($"MemoryMode:  {ws.MemoryMode}");
        stdout.WriteLine($"DefWorker:   {ws.DefaultWorker ?? "-"}");
        stdout.WriteLine($"DefModel:    {ws.DefaultModel ?? "-"}");
        stdout.WriteLine($"TestCmd:     {ws.TestCommand ?? "-"}");
        stdout.WriteLine($"BuildCmd:    {ws.BuildCommand ?? "-"}");
        stdout.WriteLine($"AutoMerge:   {ws.AutoMerge}");
        stdout.WriteLine($"InstrMode:   {ws.InstructionsMode}");
        stdout.WriteLine($"Archived:    {ws.ArchivedAt?.ToString() ?? "active"}");
        stdout.WriteLine($"Created:     {ws.CreatedAt}");
        stdout.WriteLine($"Updated:     {ws.UpdatedAt}");
        if (!string.IsNullOrWhiteSpace(ws.PendingInstructions))
        {
            stdout.WriteLine($"Pending:     {ws.PendingInstructions}");
            stdout.WriteLine($"PendingAt:   {ws.PendingInstructionsAt}");
            stdout.WriteLine($"PendingWhy:  {ws.PendingInstructionsReason ?? "-"}");
        }

        if (detail.ContextItems.Count > 0)
        {
            stdout.WriteLine();
            stdout.WriteLine("Context Items:");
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
            return Usage("workspaces update needs an id: workspaces update <id> [options]");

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
            stderr.WriteLine($"Workspace '{id}' not found.");
            return 1;
        }
        stdout.WriteLine($"Workspace '{detail.Workspace.Name}' updated.");
        return 0;
    }

    private async Task<int> WorkspaceDeleteAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 2)
            return Usage("workspaces delete needs an id: workspaces delete <id>");

        var deleted = await client.DeleteWorkspaceAsync(args.Positionals[1], ct);
        if (!deleted)
        {
            stderr.WriteLine($"Workspace '{args.Positionals[1]}' not found.");
            return 1;
        }
        stdout.WriteLine("Workspace deleted.");
        return 0;
    }

    private async Task<int> WorkspaceContextAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 3)
            return Usage("workspaces context <id> add|remove <itemId> [options]");

        var id = args.Positionals[1];
        var action = args.Positionals[2];

        return action switch
        {
            "add" => await WorkspaceContextAddAsync(args, client, ct, id).ConfigureAwait(false),
            "remove" => await WorkspaceContextRemoveAsync(args, client, ct, id).ConfigureAwait(false),
            _ => Usage("workspaces context needs 'add' or 'remove'."),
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
            return Usage("--label is required for context add");
        if (string.IsNullOrWhiteSpace(value))
            return Usage("--value is required for context add");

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
            stderr.WriteLine($"Workspace '{id}' not found.");
            return 1;
        }
        stdout.WriteLine($"Context item '{item.Id}' added to workspace '{id}'.");
        return 0;
    }

    private async Task<int> WorkspaceContextRemoveAsync(CliArgs args, CapatazClient client, CancellationToken ct, string id)
    {
        if (args.Positionals.Count < 4)
            return Usage("workspaces context <id> remove <itemId>");

        var itemId = args.Positionals[3];
        var removed = await client.RemoveWorkspaceContextItemAsync(id, itemId, ct);
        if (!removed)
        {
            stderr.WriteLine($"Context item '{itemId}' not found in workspace '{id}'.");
            return 1;
        }
        stdout.WriteLine($"Context item '{itemId}' removed.");
        return 0;
    }

    private async Task<int> WorkspaceInstructionsAsync(CliArgs args, CapatazClient client, CancellationToken ct)
    {
        if (args.Positionals.Count < 3)
            return Usage("workspaces instructions <id> refresh|accept|discard|revert [options]");

        var id = args.Positionals[1];
        var action = args.Positionals[2];

        return action switch
        {
            "refresh" => await WorkspaceInstructionsRefreshAsync(args, client, ct, id).ConfigureAwait(false),
            "accept" => await WorkspaceInstructionsAcceptAsync(args, client, ct, id).ConfigureAwait(false),
            "discard" => await WorkspaceInstructionsDiscardAsync(args, client, ct, id).ConfigureAwait(false),
            "revert" => await WorkspaceInstructionsRevertAsync(args, client, ct, id).ConfigureAwait(false),
            _ => Usage("workspaces instructions needs 'refresh', 'accept', 'discard', or 'revert'."),
        };
    }

    private async Task<int> WorkspaceInstructionsRefreshAsync(CliArgs args, CapatazClient client, CancellationToken ct, string id)
    {
        var forceApply = args.Has("force-apply");
        var result = await client.RefreshWorkspaceInstructionsAsync(id, forceApply, ct);
        if (result is null)
        {
            stderr.WriteLine($"Workspace '{id}' not found.");
            return 1;
        }
        stdout.WriteLine($"Instructions refresh: Updated={result.Updated}, Applied={result.Applied}");
        if (!string.IsNullOrWhiteSpace(result.Reason))
            stdout.WriteLine($"Reason: {result.Reason}");
        if (!string.IsNullOrWhiteSpace(result.Provider))
            stdout.WriteLine($"Provider: {result.Provider}");
        return 0;
    }

    private async Task<int> WorkspaceInstructionsAcceptAsync(CliArgs args, CapatazClient client, CancellationToken ct, string id)
    {
        var detail = await client.AcceptWorkspaceInstructionsAsync(id, ct);
        if (detail is null)
        {
            stderr.WriteLine($"Workspace '{id}' not found or no pending instructions.");
            return 1;
        }
        stdout.WriteLine("Pending instructions accepted and applied.");
        return 0;
    }

    private async Task<int> WorkspaceInstructionsDiscardAsync(CliArgs args, CapatazClient client, CancellationToken ct, string id)
    {
        var detail = await client.DiscardWorkspaceInstructionsAsync(id, ct);
        if (detail is null)
        {
            stderr.WriteLine($"Workspace '{id}' not found or no pending instructions.");
            return 1;
        }
        stdout.WriteLine("Pending instructions discarded.");
        return 0;
    }

    private async Task<int> WorkspaceInstructionsRevertAsync(CliArgs args, CapatazClient client, CancellationToken ct, string id)
    {
        var detail = await client.RevertWorkspaceInstructionsAsync(id, ct);
        if (detail is null)
        {
            stderr.WriteLine($"Workspace '{id}' not found or no previous instructions to revert to.");
            return 1;
        }
        stdout.WriteLine("Instructions reverted to previous version.");
        return 0;
    }

    private static string Prop(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
