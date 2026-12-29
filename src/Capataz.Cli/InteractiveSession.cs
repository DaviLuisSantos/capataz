using System.Globalization;
using System.Net;
using Capataz.Client.I18n;
using Capataz.Core.Api;
using Capataz.Core.Git;
using Capataz.Core.Jobs;

namespace Capataz.Cli;

/// <summary>What a session needs to know about the repository it works in.</summary>
public sealed record SessionSettings(
    string RepoPath,
    string? TestCommand,
    string? BuildCommand,
    IReadOnlyList<string>? Workers,
    bool ForceClaude,
    string? DetectedKind,
    bool Live,
    TimeSpan ReconnectDelay,
    bool LacksTests,
    string? Profile = null);

/// <summary>
/// The conversational CLI: every line is a job request (or a slash command). While the last job of the session is
/// <c>completed</c> with an integration branch (or is a completed question
/// or a job that changed no file), the next request continues from it,
/// until <c>/novo</c>.
/// Ctrl+C while a job is followed stops following (the job keeps running); twice at the prompt leaves the session.
/// </summary>
/// <remarks>
/// The session deliberately uses no cancellation token from the caller: the process-wide Ctrl+C handler cancels that
/// token for good on the first press, but here Ctrl+C only means "stop following".
/// </remarks>
public sealed class InteractiveSession(
    CapatazClient client,
    TextReader input,
    TextWriter stdout,
    TextWriter stderr,
    SessionSettings settings)
{
    private static readonly TimeSpan DoubleInterrupt = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _follow;
    private DateTime _lastInterruptAt = DateTime.MinValue;
    private Task<string?>? _pendingRead;

    private string? _lastJobId;
    private string? _continuesFrom;
    private bool _planNext;
    /// <summary>Mode of the next request: true = question, false = change, null = the server decides.</summary>
    private bool? _questionNext;
    /// <summary>Model, effort and cross-model review applied to every request of the session (null/false: the server decides).</summary>
    private string? _model;
    private string? _effort;
    private bool _review;
    private string? _profileNext;

    /// <summary>Id of the job the next request would continue (null: the next one starts from the repository HEAD).</summary>
    public string? ContinuesFrom => _continuesFrom;

    public async Task<int> RunAsync()
    {
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            Interrupt();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            WriteHeader();
            while (true)
            {
                stdout.Write("> ");
                stdout.Flush();
                var line = await ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                {
                    stdout.WriteLine();
                    return 0;
                }

                line = line.Trim();
                if (line.Length == 0)
                    continue;

                try
                {
                    if (!await HandleAsync(line).ConfigureAwait(false))
                        return 0;
                }
                catch (ApiException ex)
                {
                    stderr.WriteLine(Text("error", ("message", ex.Message)));
                }
                catch (HttpRequestException ex)
                {
                    stderr.WriteLine(Text("unreachable", ("uri", client.BaseUri), ("message", ex.Message)));
                }
                catch (OperationCanceledException)
                {
                    stderr.WriteLine(Text("timeout", ("uri", client.BaseUri)));
                }
                catch (System.Text.Json.JsonException ex)
                {
                    stderr.WriteLine(Text("unexpectedResponse", ("message", ex.Message)));
                }
            }
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static string Text(string name, params (string Name, object? Value)[] args) =>
        Texts.T("cli-events.session." + name, args);

    // ---------------------------------------------------------------- input

    /// <summary>Reads a line without blocking the exit request (a second Ctrl+C at the prompt).</summary>
    private async Task<string?> ReadLineAsync()
    {
        var read = _pendingRead ??= Task.Run(input.ReadLine);
        var done = await Task.WhenAny(read, _exit.Task).ConfigureAwait(false);
        if (done != read)
            return null;
        _pendingRead = null;
        return await read.ConfigureAwait(false);
    }

    private void Interrupt()
    {
        lock (_gate)
        {
            if (_follow is { } follow)
            {
                try
                {
                    follow.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                return;
            }

            var now = DateTime.UtcNow;
            if (now - _lastInterruptAt <= DoubleInterrupt)
            {
                _exit.TrySetResult();
                return;
            }
            _lastInterruptAt = now;
        }
        stdout.WriteLine();
        stdout.WriteLine(Text("interruptAgain"));
    }

    // ---------------------------------------------------------------- dispatch

    private void WriteHeader()
    {
        stdout.WriteLine(Text("title"));
        stdout.WriteLine($"  repo:  {settings.RepoPath}");
        var detected = settings.DetectedKind is { } kind ? " " + Text("detected", ("kind", kind)) : "";
        stdout.WriteLine($"  build: {settings.BuildCommand ?? "-"}   test: {settings.TestCommand ?? "-"}{detected}");
        if (settings.Workers is { Count: > 0 } workers)
            stdout.WriteLine($"  workers: {string.Join(", ", workers)}");
        if (settings.LacksTests)
            stderr.WriteLine(Text("noTestCommand"));
        stdout.WriteLine(Text("intro"));
    }

    /// <summary>Returns false when the session should end.</summary>
    private async Task<bool> HandleAsync(string line)
    {
        if (!line.StartsWith('/'))
        {
            await RequestAsync(line).ConfigureAwait(false);
            return true;
        }

        var parts = line[1..].Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var name = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
        var arg = parts.Length > 1 ? parts[1] : null;

        switch (name)
        {
            case "ajuda" or "help" or "?":
                WriteHelp();
                break;
            case "sair" or "exit" or "quit":
                return false;
            case "novo":
                _continuesFrom = null;
                _planNext = false;
                _questionNext = null;
                _profileNext = null;
                stdout.WriteLine(Text("newConversation"));
                break;
            case "planejar":
                _planNext = true;
                if (_questionNext is true)
                    _questionNext = null;
                if (arg is null)
                    stdout.WriteLine(Text("nextPlanned"));
                else
                    await RequestAsync(arg).ConfigureAwait(false);
                break;
            case "team":
                await TeamAsync(arg).ConfigureAwait(false);
                break;
            case "pergunta":
                _questionNext = true;
                _planNext = false;
                if (arg is null)
                    stdout.WriteLine(Text("nextQuestion"));
                else
                    await RequestAsync(arg).ConfigureAwait(false);
                break;
            case "alterar":
                _questionNext = false;
                if (arg is null)
                    stdout.WriteLine(Text("nextChange"));
                else
                    await RequestAsync(arg).ConfigureAwait(false);
                break;
            case "modelo" or "model":
                _model = string.IsNullOrWhiteSpace(arg) || arg is "-" or "auto" ? null : arg;
                stdout.WriteLine(_model is null
                    ? Text("modelServer")
                    : Text("modelSet", ("model", _model)));
                break;
            case "esforco" or "effort":
                if (string.IsNullOrWhiteSpace(arg) || arg is "-" or "auto")
                {
                    _effort = null;
                    stdout.WriteLine(Text("effortServer"));
                }
                else if (arg.ToLowerInvariant() is "low" or "medium" or "high")
                {
                    _effort = arg.ToLowerInvariant();
                    stdout.WriteLine(Text("effortSet", ("effort", _effort)));
                }
                else
                    stderr.WriteLine(Text("effortInvalid"));
                break;
            case "revisar" or "review":
                if (arg is null || arg.ToLowerInvariant() is "on" or "sim")
                    _review = true;
                else if (arg.ToLowerInvariant() is "off" or "nao")
                    _review = false;
                else
                {
                    stderr.WriteLine(Text("reviewInvalid"));
                    break;
                }
                stdout.WriteLine(Text(_review ? "reviewOn" : "reviewOff"));
                break;
            case "retomar":
                if (RequireJobId(arg, "retomar") is { } resumeId)
                    await ResumeAsync(resumeId).ConfigureAwait(false);
                break;
            case "executar":
                await ExecuteAsync(arg).ConfigureAwait(false);
                break;
            case "status":
                await StatusAsync(arg).ConfigureAwait(false);
                break;
            case "diff":
                if (RequireJobId(arg, "diff") is { } diffId)
                    stdout.Write(await client.GetJobDiffAsync(diffId, CancellationToken.None).ConfigureAwait(false));
                break;
            case "merge":
                if (RequireJobId(arg, "merge") is { } mergeId)
                    WriteMerge(await client.MergeAsync(mergeId, CancellationToken.None).ConfigureAwait(false));
                break;
            case "descartar":
                if (RequireJobId(arg, "descartar") is { } discardId)
                    await DiscardAsync(discardId).ConfigureAwait(false);
                break;
            case "cancelar":
                if (RequireJobId(arg, "cancelar") is { } cancelId)
                {
                    await client.CancelJobAsync(cancelId, CancellationToken.None).ConfigureAwait(false);
                    stdout.WriteLine(Text("cancelRequested", ("id", cancelId)));
                }
                break;
            case "corrigir" or "steer":
                await SteerAsync(arg).ConfigureAwait(false);
                break;
            case "reply" or "responder":
                await ReplyAsync(arg).ConfigureAwait(false);
                break;
            case "retry" or "refazer":
                await RetryAsync(arg).ConfigureAwait(false);
                break;
            case "jobs":
                Reports.WriteJobList(stdout, await client.ListJobsAsync(20, CancellationToken.None).ConfigureAwait(false));
                break;
            case "stats":
                Reports.WriteStats(stdout, await client.GetStatsAsync(null, null, CancellationToken.None).ConfigureAwait(false));
                break;
            case "budget":
                Reports.WriteBudget(stdout, await client.GetBudgetAsync(CancellationToken.None).ConfigureAwait(false));
                break;
            default:
                stdout.WriteLine(Text("unknownCommand", ("name", name)));
                WriteHelp();
                break;
        }
        return true;
    }

    private void WriteHelp()
    {
        // Line by line, so each one ends with the line break of the platform.
        foreach (var line in Text("help").Split('\n'))
            stdout.WriteLine(line);
        stdout.WriteLine(Text("teamHelp"));
    }

    private async Task TeamAsync(string? arg)
    {
        var tokens = (arg ?? "").Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length < 2 || tokens[0] != "--profile" || tokens[1].StartsWith('-'))
        {
            stderr.WriteLine(Text("teamUsage"));
            return;
        }
        var available = await client.GetTeamProfilesAsync(settings.RepoPath, CancellationToken.None).ConfigureAwait(false);
        if (!available.TryGetProperty("slashCommand", out var enabled) || enabled.ValueKind != System.Text.Json.JsonValueKind.True)
        {
            stderr.WriteLine(Text("teamDisabled"));
            return;
        }
        var name = tokens[1];
        if (!available.TryGetProperty("profiles", out var profiles) || !profiles.EnumerateArray().Any(profile =>
            profile.TryGetProperty("name", out var value) && string.Equals(value.GetString(), name, StringComparison.OrdinalIgnoreCase)))
        {
            stderr.WriteLine(Text("teamUnknown", ("profile", name)));
            return;
        }
        _profileNext = name;
        _planNext = true;
        _questionNext = false;
        if (tokens.Length > 2)
            await RequestAsync(string.Join(' ', tokens.Skip(2))).ConfigureAwait(false);
        else
            stdout.WriteLine(Text("teamNext", ("profile", name)));
    }

    private string? RequireJobId(string? arg, string command)
    {
        var id = !string.IsNullOrWhiteSpace(arg) ? arg : _lastJobId;
        if (id is null)
            stderr.WriteLine(Text("needsJobId", ("command", command)));
        return id;
    }

    /// <summary>/corrigir [@subtarefa] texto: corrects the running worker of the session's last job.</summary>
    private async Task SteerAsync(string? arg)
    {
        var (subtask, text) = ParseSteer(arg);
        if (string.IsNullOrWhiteSpace(text))
        {
            stderr.WriteLine(Text("steerUsage"));
            return;
        }
        if (_lastJobId is not { } jobId)
        {
            stderr.WriteLine(Text("steerNeedsJob"));
            return;
        }

        var result = await client.SteerAsync(jobId, subtask, text, CancellationToken.None).ConfigureAwait(false);
        var sub = result.TryGetProperty("subtaskId", out var s) ? s.GetString() : subtask;
        var how = result.TryGetProperty("method", out var m) ? m.GetString() : null;
        stdout.WriteLine(Text("steerSent", ("subtask", sub), ("how", Text(how switch
        {
            "turn_interrupt" => "steerTurnInterrupted",
            "session_cancel" => "steerPromptCancelled",
            "restart" => "steerRestarted",
            _ => "steerDone",
        }))));
    }

    /// <summary>Splits "@sub texto" into the subtask and the text; without "@" the subtask is null.</summary>
    public static (string? Subtask, string? Text) ParseSteer(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
            return (null, null);
        arg = arg.Trim();
        if (!arg.StartsWith('@'))
            return (null, arg);
        var parts = arg[1..].Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (parts.Length > 0 ? parts[0] : null, parts.Length > 1 ? parts[1] : null);
    }

    /// <summary>/reply [@question] answer: answers a worker's question of the session's last job.</summary>
    private async Task ReplyAsync(string? arg)
    {
        var (questionId, answer) = ParseSteer(arg); // same "@target text" form as /corrigir
        if (string.IsNullOrWhiteSpace(answer))
        {
            stderr.WriteLine(Text("replyUsage"));
            return;
        }
        if (_lastJobId is not { } jobId)
        {
            stderr.WriteLine(Text("replyNeedsJob"));
            return;
        }
        if (questionId is null)
        {
            var pending = (await client.GetJobAsync(jobId, CancellationToken.None).ConfigureAwait(false)).PendingQuestions;
            if (pending.Count != 1)
            {
                stderr.WriteLine(pending.Count == 0
                    ? Text("replyNone", ("id", jobId))
                    : Text("replyAmbiguous", ("ids", string.Join(", ", pending.Select(q => q.QuestionId)))));
                return;
            }
            questionId = pending[0].QuestionId;
        }
        await client.ReplyQuestionAsync(jobId, questionId, answer, CancellationToken.None).ConfigureAwait(false);
        stdout.WriteLine(Text("replySent", ("question", questionId)));
    }

    /// <summary>/retry subtask [options]: runs a subtask of the session's last job again; same options as <c>capataz retry</c>.</summary>
    private async Task RetryAsync(string? arg)
    {
        var words = (arg ?? "").Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var parsed = CliArgs.Parse(["retry", .. words]);
        if (parsed.Error is { } error)
        {
            stderr.WriteLine(error);
            return;
        }
        if (parsed.Positionals.Count != 1)
        {
            stderr.WriteLine(Texts.T("cli-run.retry.sessionUsage"));
            return;
        }
        if (_lastJobId is not { } jobId)
        {
            stderr.WriteLine(Texts.T("cli-run.retry.sessionNeedsJob"));
            return;
        }

        var subtaskId = parsed.Positionals[0].TrimStart('@');
        await client.RetrySubtaskAsync(jobId, subtaskId, parsed.Get("worker"), parsed.Get("model"), parsed.Get("effort"),
            parsed.Has("from-scratch"), CancellationToken.None).ConfigureAwait(false);
        stdout.WriteLine(Texts.T("cli-run.retry.sent", ("id", jobId), ("subtask", subtaskId)));
    }

    private async Task StatusAsync(string? arg)
    {
        var id = !string.IsNullOrWhiteSpace(arg) ? arg : _lastJobId;
        if (id is not null)
        {
            Reports.WriteJobDetail(stdout, await client.GetJobAsync(id, CancellationToken.None).ConfigureAwait(false));
            return;
        }

        if (await client.TryHealthAsync(CancellationToken.None).ConfigureAwait(false) is { } health)
            Reports.WriteHealth(stdout, health);
        else
            stderr.WriteLine(Text("serverDown", ("uri", client.BaseUri)));
    }

    private void WriteMerge(MergeResponse result)
    {
        if (result.Status == MergeStatuses.Merged)
        {
            var commit = result.Commit is { Length: > 10 } c ? c[..10] : result.Commit;
            stdout.WriteLine(Text("merged", ("branch", result.Branch), ("commit", commit))
                + (result.Message is { Length: > 0 } m ? $" ({MergeNotice.Translate(m)})" : ""));
            return;
        }

        var reason = result.Status switch
        {
            MergeStatuses.NotFound => Text("mergeNotFound"),
            MergeStatuses.NotFinished => Text("mergeNotFinished"),
            MergeStatuses.NoIntegration => Text("mergeNoIntegration"),
            MergeStatuses.Dirty => Text("mergeDirty"),
            MergeStatuses.Detached => Text("mergeDetached"),
            MergeStatuses.Conflict => Text("mergeConflict"),
            MergeStatuses.Locked => Text("mergeLocked"),
            MergeStatuses.Outdated => Text("mergeOutdated"),
            _ => result.Status,
        };
        stderr.WriteLine(Text("notMerged", ("status", result.Status), ("reason", reason))
            + (result.Message is { Length: > 0 } m2 ? $" - {MergeNotice.Translate(m2)}" : ""));
    }

    private async Task ResumeAsync(string id)
    {
        var state = await client.ResumeJobAsync(id, CancellationToken.None).ConfigureAwait(false);
        _lastJobId = state.Id;
        stdout.WriteLine(Text("resumed", ("id", state.Id), ("done", state.CompletedSubtasks.Count), ("total", state.Subtasks.Count)));
        await FollowWithInterruptAsync(state.Id).ConfigureAwait(false);
    }

    /// <summary>/executar [id] [subtarefa=worker ...]: tokens with "=" swap a worker, the other one is the job id.</summary>
    private async Task ExecuteAsync(string? arg)
    {
        string? id = null;
        var swaps = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in (arg ?? "").Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq > 0 && eq < token.Length - 1)
                swaps[token[..eq]] = token[(eq + 1)..];
            else if (eq < 0 && id is null)
                id = token;
            else
            {
                stderr.WriteLine(Text("executeUsage"));
                return;
            }
        }

        id ??= _lastJobId;
        if (id is null)
        {
            stderr.WriteLine(Text("needsJobId", ("command", "executar")));
            return;
        }

        var state = await client.ExecutePlanAsync(id, swaps.Count > 0 ? swaps : null, CancellationToken.None).ConfigureAwait(false);
        _lastJobId = state.Id;
        stdout.WriteLine(Text("executing", ("id", state.Id),
            ("swaps", swaps.Count > 0 ? $" ({string.Join(", ", swaps.Select(s => $"{s.Key}={s.Value}"))})" : "")));
        await FollowWithInterruptAsync(state.Id).ConfigureAwait(false);
    }

    private async Task DiscardAsync(string id)
    {
        var deleted = await client.DiscardAsync(id, CancellationToken.None).ConfigureAwait(false);
        stdout.WriteLine(deleted.Count == 0
            ? Text("nothingToDelete", ("id", id))
            : Text("branchesDeleted", ("id", id), ("branches", string.Join(", ", deleted))));
        if (id == _continuesFrom)
            _continuesFrom = null; // its integration branch is gone
    }

    // ---------------------------------------------------------------- requests

    private async Task RequestAsync(string prompt)
    {
        if (_questionNext is not true && await LocalGitPrompt.TryAsync(
                client, settings.RepoPath, prompt, confirmed: false, ReadLineAsync, stdout, stderr, CancellationToken.None).ConfigureAwait(false) is not null)
            return;

        var profile = _profileNext ?? settings.Profile;
        _profileNext = null;
        var continuing = _continuesFrom is not null;
        bool? skipPlan = _planNext || profile is not null ? false : null;
        _planNext = false;
        var question = profile is not null ? false : _questionNext;
        _questionNext = null;

        if (!continuing)
            await WarnUncommittedAsync().ConfigureAwait(false);
        if (await client.TryRemoteBehindAsync(settings.RepoPath, CancellationToken.None).ConfigureAwait(false) is { } behind)
            stderr.WriteLine(Text("warning", ("message", BehindText(behind) + ".")));

        var request = continuing
            // The server inherits repo, commands and workers from the job it continues.
            ? new CreateJobRequest(null, prompt, null, null, null, null, null,
                settings.ForceClaude ? true : null, skipPlan, null, _continuesFrom, question,
                Model: _model, Effort: _effort, Review: _review ? true : null,
                Origin: new JobOrigin("cli", null, null), Profile: profile, Chat: profile is not null ? false : null)
            : new CreateJobRequest(settings.RepoPath, prompt, settings.TestCommand, settings.BuildCommand,
                // Configured workers are for changes: a question goes to the server default (DeepSeek, read-only).
                question is true ? null : settings.Workers, null, null,
                settings.ForceClaude ? true : null, skipPlan, Question: question,
                Model: _model, Effort: _effort, Review: _review ? true : null,
                Origin: new JobOrigin("cli", null, null), Profile: profile, Chat: profile is not null ? false : null);

        var created = await client.CreateJobAsync(request, CancellationToken.None).ConfigureAwait(false);
        _lastJobId = created.Id;
        stdout.WriteLine(continuing
            ? Text("jobContinued", ("id", created.Id), ("previous", _continuesFrom))
            : Text("jobCreated", ("id", created.Id)));

        await FollowWithInterruptAsync(created.Id).ConfigureAwait(false);
    }

    /// <summary>Follows a job until it ends; Ctrl+C only stops following (the job keeps running).</summary>
    private async Task FollowWithInterruptAsync(string jobId)
    {
        using var follow = new CancellationTokenSource();
        lock (_gate) _follow = follow;
        try
        {
            await FollowToEndAsync(jobId, follow.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (follow.IsCancellationRequested)
        {
            stdout.WriteLine();
            stdout.WriteLine(Text("stoppedFollowing", ("id", _lastJobId)));
        }
        finally
        {
            lock (_gate)
            {
                _follow = null;
                _lastInterruptAt = DateTime.MinValue;
            }
        }
    }

    private static string BehindText(RemoteBehind behind)
    {
        var commit = behind.RemoteCommit.Length > 10 ? behind.RemoteCommit[..10] : behind.RemoteCommit;
        return Text("behind", ("upstream", behind.Upstream), ("commit", commit));
    }

    private async Task WarnUncommittedAsync()
    {
        try
        {
            var pending = await UncommittedSnapshot.PendingAsync(settings.RepoPath, CancellationToken.None).ConfigureAwait(false);
            if (pending.Count > 0)
                stderr.WriteLine(Text("uncommitted", ("count", pending.Count)));
        }
        catch (InvalidOperationException)
        {
            // Not a git repository or git missing: the server reports that when the job is created.
        }
    }

    /// <summary>Follows the job (and the planned job it escalates to) and prints the outcome of each.</summary>
    private async Task FollowToEndAsync(string jobId, CancellationToken ct)
    {
        var current = jobId;
        while (true)
        {
            var renderer = new LiveRenderer(stdout, settings.Live);
            JobState final;
            try
            {
                var finished = await FollowAsync(current, renderer, ct).ConfigureAwait(false);
                if (!finished)
                {
                    stderr.WriteLine(Text("lostStream", ("id", current)));
                    return;
                }

                final = await client.GetJobAsync(current, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                stderr.WriteLine(Texts.T("cli-run.job.serverStopped", ("id", current)));
                return;
            }
            WriteOutcome(final, renderer.CostUsd, renderer.AnswerShown);
            _lastJobId = final.Id;
            // Only a delivered job (completed with an integration branch), an answered question or a job that changed
            // nothing can be continued; anything else starts over.
            _continuesFrom = final.Status == JobStatus.Planned
                || (final.Status == JobStatus.Completed && (final.Question || final.NoChanges || final.IntegrationBranch is not null))
                ? final.Id : null;

            if (final.EscalatedTo is not { Length: > 0 } next)
                return;
            stdout.WriteLine();
            stdout.WriteLine(Text("escalated", ("id", next)));
            _lastJobId = next;
            current = next;
        }
    }

    private void WriteOutcome(JobState final, decimal liveCost, bool answerShown = false)
    {
        stdout.WriteLine();
        stdout.WriteLine($"Job {final.Id}: {Reports.StatusLabel(final)}");
        if (final.Unverified)
            stderr.WriteLine(Reports.TextUnverified(final) ?? Text("unverified"));
        if (final.Warning is not null)
            stderr.WriteLine(Text("warning", ("message", final.Warning)));
        if (final.Partial is { } left)
            stderr.WriteLine(Text("partial", ("left", left)));
        if (final.ContextCut)
            stderr.WriteLine(Text("contextCut"));
        if (final.Behind is { } behind)
            stderr.WriteLine(Text("warning", ("message", BehindText(behind) + ".")));
        if (final.Reason is not null)
            stdout.WriteLine("  " + Text("reason", ("reason", EventRenderer.Reason(final.Reason)))
                + (final.FailureKind is not null ? $" [{final.FailureKind}]" : ""));
        if (final.Status == JobStatus.Failed && final.LastTestOutput.Count > 0)
        {
            stdout.WriteLine("  " + Text("lastTestOutput"));
            foreach (var l in final.LastTestOutput.TakeLast(15))
                stdout.WriteLine($"    {l}");
        }
        Reports.WriteJobFooter(stdout, final, answerShown: answerShown);
        if (final.Status == JobStatus.Failed && final.Reason?.StartsWith(JobRunner.ShutdownReason, StringComparison.Ordinal) == true)
            stderr.WriteLine(Texts.T("cli-run.job.serverStopped", ("id", final.Id)));
        if (final.UnresolvedBlocking > 0)
            stderr.WriteLine(Texts.Plural("cli-reports.reports.unresolvedBlocking", final.UnresolvedBlocking, ("id", final.Id)));
        if (final.Status == JobStatus.Completed && final.IntegrationBranch is not null)
            stdout.WriteLine("  " + Text("hintDelivered"));
        else if (final.Status == JobStatus.Completed && (final.Question || final.NoChanges))
            stdout.WriteLine("  " + Text("hintContinue"));
        else if (final.Status == JobStatus.Planned)
            stdout.WriteLine("  " + Text("hintPlanned"));
    }

    /// <summary>
    /// Follows the SSE stream until the server closes it and the job is terminal, reconnecting from the last durable
    /// event. Returns false if it gave up.
    /// </summary>
    private async Task<bool> FollowAsync(string jobId, LiveRenderer renderer, CancellationToken ct)
    {
        long last = 0;
        var failures = 0;
        using var ticker = settings.Live ? new CancellationTokenSource() : null;
        var tick = ticker is null ? Task.CompletedTask : TickAsync(renderer, ticker.Token);
        try
        {
            while (true)
            {
                try
                {
                    await client.StreamAsync($"jobs/{Uri.EscapeDataString(jobId)}/events", last, frame =>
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
                catch (ApiException ex) when (ex.Status != HttpStatusCode.NotFound)
                {
                    failures++;
                }

                if ((await client.GetJobAsync(jobId, ct).ConfigureAwait(false)).IsTerminal)
                    return true;
                if (failures >= 5)
                    return false;
                await Task.Delay(settings.ReconnectDelay, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ticker?.Cancel();
            await tick.ConfigureAwait(false);
            renderer.Finish();
        }
    }

    private static async Task TickAsync(LiveRenderer renderer, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                renderer.Tick();
        }
        catch (OperationCanceledException)
        {
        }
    }
}
