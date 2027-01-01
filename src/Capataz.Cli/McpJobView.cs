using Capataz.Core.Contracts;
using System.Globalization;
using System.Text;
using Capataz.Core.Api;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Cli;

/// <summary>
/// What an AI client needs to decide its next step on a job: the outcome, why it failed and what to do now. The full state
/// also carries the prompt, the plan and the routing data, which cost the client context it does not use. Flags are left
/// out when false, except the two that must never be missed (<c>isTerminal</c> and <c>unverified</c>).
/// </summary>
public static class McpJobView
{
    private const int MaxListPrompt = 120;
    private const int MaxReason = 1000;
    private const int MaxTestLines = 30;

    public const string UnverifiedNotice =
        "NOT VERIFIED: no testCommand was given, so no tests were run on this result. Read the diff (capataz_diff_job) and run the tests yourself before relying on it.";

    public const string DoneOutsideNotice =
        "NOT VERIFIED: the worker says it did this outside the repository (see answer). No file changed and there is nothing to merge: check the result there before relying on it, and do not ask for it again without checking.";

    public const string VisualUnverifiedNotice =
        "NOT VERIFIED: the visual result could not be checked (no review, no geometry check, or the review still blocks it). Read the diff (capataz_diff_job) and look at what it renders before relying on it.";

    /// <summary>For a job that delivers text, after what its review said.</summary>
    private const string ReadText = " Read the diff (capataz_diff_job) before relying on it.";

    /// <param name="last">The latest tool call, shown while the job runs.</param>
    public static object Job(JobState job, ToolCall? last = null) => new
    {
        job.Id,
        Status = job.Paused ? "paused" : Reports.StatusName(job.Status),
        Paused = True(job.Paused),
        job.IsTerminal,
        job.Unverified,
        NextStep = NextStep(job),
        LastActivity = job.IsTerminal || last is null ? null : Activity(last),
        Reason = Cut(job.Reason, MaxReason),
        job.FailureKind,
        FailureCategory = CategoryOf(job),
        Detail = DetailOf(job),
        job.Waiting,
        job.EscalatedTo,
        job.Answer,
        job.Warning,
        job.Partial,
        Missing = job.Missing.Count > 0 ? job.Missing : null,
        Swarm = SwarmOf(job),
        job.Duplicate,
        Question = True(job.Question),
        NoChanges = True(job.NoChanges),
        Deferred = True(job.Deferred),
        job.DeferredReason,
        job.WaitsFor,
        ContextCut = True(job.ContextCut),
        VoiceNotMade = True(job.VoiceNotMade),
        Syncing = True(job.Syncing),
        Merged = True(job.Merged),
        Discarded = True(job.Discarded),
        PendingApprovals = job.WaitingApproval ? job.PendingApprovals : null,
        WaitingInput = True(job.WaitingInput),
        PendingQuestions = job.WaitingInput ? job.PendingQuestions : null,
        job.TestCommand,
        LastTestOutput = FailedOutput(job),
        job.IntegrationBranch,
        job.IntegrationCommit,
        job.AutoMerge,
        job.LastSync,
        job.Behind,
        Review = job.ReviewResult is { } review ? new { review.Approved, review.Summary, review.Findings } : null,
        job.ReviewSkipped,
        TextReview = job.TextReview is { } text
            ? new { text.Review?.Approved, text.Review?.Summary, text.Review?.Findings, text.Skipped, text.Unverified, text.Cut, text.Unread, text.Misplaced } : null,
        // The plan is the product of a planOnly job; afterwards the subtasks below say the same.
        Plan = job.Status == JobStatus.Planned ? job.Plan : null,
        Subtasks = job.Status == JobStatus.Planned || job.Subtasks.Count == 0 ? null : job.Subtasks.Select(s => new
        {
            s.Id,
            Title = Cut(s.Title, MaxListPrompt),
            s.Worker,
            s.Status,
            Reason = Cut(s.Reason, MaxReason),
            s.Warning,
            s.Partial,
            Files = s.Files.Count > 0 ? s.Files : null,
            Waiting = WaitOf(job, s),
            s.ContinuesFrom,
            s.AddedBy,
            s.Blocked,
        }).ToList(),
        job.EstimatedCostUsd,
        job.DurationMs,
    };

    /// <summary>How a split job goes; null for one nobody had to decide about.</summary>
    private static object? SwarmOf(JobState job) => job.Swarm is not { } swarm ? null : new
    {
        swarm.Split,
        swarm.Reason,
        swarm.Speedup,
        swarm.Workers,
        Amendments = job.Amendments.Count > 0 ? job.Amendments : null,
        Integrated = job.IsTerminal ? null : job.Subtasks.Where(s => s.Integrated).Select(s => s.Id).ToList() is { Count: > 0 } merged ? merged : null,
    };

    /// <summary>One tool call of a worker, without what only the timeline of the UI needs.</summary>
    public static object Activity(ToolCall call) => new
    {
        call.Seq,
        call.SubtaskId,
        call.Worker,
        call.Tool,
        call.Target,
        call.State,
        call.Error,
        call.DurationMs,
    };

    /// <summary>One job of <c>capataz_wait_all</c>: the stat of the change in place of its diff.</summary>
    public static object Waited(JobState job, string? stat) => new
    {
        JobId = job.Id,
        Status = job.Paused ? "paused" : Reports.StatusName(job.Status),
        Paused = True(job.Paused),
        job.IsTerminal,
        Branch = job.IntegrationBranch,
        job.Unverified,
        Stat = stat,
        job.Answer,
        NextStep = NextStep(job),
        Reason = Cut(job.Reason, MaxReason),
        job.FailureKind,
        FailureCategory = CategoryOf(job),
        Detail = DetailOf(job),
        job.Waiting,
        job.EscalatedTo,
        WaitingApproval = True(job.WaitingApproval),
        PendingApprovals = job.WaitingApproval ? job.PendingApprovals : null,
        WaitingInput = True(job.WaitingInput),
        PendingQuestions = job.WaitingInput ? job.PendingQuestions : null,
        LastTestOutput = FailedOutput(job),
        job.Warning,
    };

    public static object Summary(JobSummary job) => new
    {
        job.Id,
        Status = job.Paused ? "paused" : Reports.StatusName(job.Status),
        Paused = True(job.Paused),
        job.IsTerminal,
        job.Unverified,
        Prompt = Cut(job.Prompt, MaxListPrompt),
        job.RepoPath,
        job.CreatedAt,
        job.DurationMs,
        job.Decision?.Worker,
        Reason = Cut(job.Reason, MaxListPrompt),
        job.FailureKind,
        job.EscalatedTo,
        job.ContinuesFrom,
        job.WaitsFor,
        job.IntegrationBranch,
        Question = True(job.Question),
        NoChanges = True(job.NoChanges),
        Merged = True(job.Merged),
        Discarded = True(job.Discarded),
        WaitingApproval = True(job.WaitingApproval),
        WaitingInput = True(job.WaitingInput),
    };

    /// <summary>What the client should do now, or null when there is nothing left to do.</summary>
    public static string? NextStep(JobState job) =>
        job.Duplicate == true
            ? "No new job was created: this one already has exactly this request. To run it again on purpose, reword the prompt. " + StepOf(job)
            : StepOf(job);

    private static string? StepOf(JobState job)
    {
        const string approve = "Waiting for the user to approve a tool call in the Capataz UI. Tell the user; you cannot approve it.";
        if (job.WaitingInput)
            return "A worker asked a question (pendingQuestions): answer it with capataz_reply_question, then call capataz_wait_job again."
                + (job.WaitingApproval ? " " + approve : "");
        if (job.WaitingApproval)
            return approve;
        if (!job.IsTerminal && job.Waiting is { } wait)
            return WaitingStep(wait.Lead, wait.Until);
        if (job.Subtasks.Select(s => WaitOf(job, s)).FirstOrDefault(w => w is not null) is { } subtaskWait)
            return WaitingStep(subtaskWait.Worker, subtaskWait.Until);
        if (job.WaitsFor is { } waits)
            return $"Not started: it starts by itself when {string.Join(", ", waits.Jobs)} {(waits.Jobs.Count == 1 ? "is" : "are")} {waits.Until}. "
                + (waits.Until == WaitConditions.Merged ? "Merge what it waits for, " : "Wait for it with capataz_wait_job, ")
                + "or start it now with capataz_release_job.";
        if (!job.IsTerminal)
        {
            // While preparing it is not known yet whether a continuation inherits a test command, the job is a question or the folder
            // asks for another kind.
            var untested = string.IsNullOrWhiteSpace(job.TestCommand) && !job.Question && job.ContinuesFrom is null
                && JobKinds.VerifiedByTests(job.Kind);
            return "Still running: call capataz_wait_job."
                + (untested ? " It has no testCommand: if it changes code, the result will NOT be verified." : "");
        }

        if (job.Paused)
            return "Check the pause reason before calling capataz_resume_job. Completed subtasks are kept.";
        return job.Status switch
        {
            JobStatus.Planned => "Review the plan, then run it with capataz_execute_plan.",
            JobStatus.Failed when job.EscalatedTo is { } next => $"Retried automatically as job {next}: follow that one with capataz_wait_job.",
            JobStatus.Failed when job.FailureKind == JobChain.WaitFailed =>
                "It never started, because of the job it waited for (reason). Once that one goes on, capataz_resume_job makes this one wait again; "
                    + "otherwise create it again without waitFor.",
            JobStatus.Failed => "Read reason and the reason of each subtask before trying again; repeating the same request usually fails the same way."
                + RestoredNotice(job) + LeftoverNotice(job),
            JobStatus.Completed when job.Merged || job.Discarded => job.Merged && job.Unverified ? Notice(job) : null,
            JobStatus.Completed when job.Question =>
                "Handled as a read-only question: no file was changed. If you wanted a change, create the job again with question=false.",
            JobStatus.Completed when job.DoneOutside => DoneOutsideNotice,
            JobStatus.Completed when job.NoChanges => "The worker changed no file: there is nothing to merge.",
            JobStatus.Completed when job.UnresolvedBlocking > 0 => BlockingNotice(job),
            JobStatus.Completed when job.Missing.Count > 0 =>
                $"Part of the plan failed and is not in the branch: {string.Join(", ", job.Missing)}. Call capataz_resume_job to run only what is missing, "
                    + "or review what passed with capataz_diff_job and merge it." + (job.Unverified ? " " + Notice(job) : ""),
            JobStatus.Completed when job.Unverified => Notice(job),
            JobStatus.Completed => "Review it with capataz_diff_job, then capataz_merge_job or capataz_discard_job."
                + " For a GitHub pull request instead of a merge, when the user asked for one: capataz_open_pr.",
            _ => null,
        };
    }

    private static string WaitingStep(string who, DateTimeOffset? until) =>
        $"Waiting for the quota of {who}"
            + (until is { } at ? $" until {at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC" : "")
            + ": the job goes on by itself, you do not need to act. Call capataz_wait_job.";

    /// <summary>The quota wait of a subtask; null once the job or the subtask ended, which leaves the recorded wait behind.</summary>
    private static SubtaskWait? WaitOf(JobState job, SubtaskState subtask) =>
        job.IsTerminal || subtask.Status is SubtaskStatus.Succeeded or SubtaskStatus.Failed or SubtaskStatus.Skipped or SubtaskStatus.Cancelled
            ? null : subtask.Waiting;

    /// <summary>What the reason of a subtask the test guard refused says (<c>TestGuard.Describe</c>).</summary>
    private const string TamperReason = "test tamper:";

    /// <summary>Without this the caller only sees a test that fails, and asks for a correction the check would undo again.</summary>
    private static string RestoredNotice(JobState job) => job.RestoredTests.Count == 0
        || (job.LastTestOutput.Count == 0 && !job.Subtasks.Any(s => s.Reason?.Contains(TamperReason, StringComparison.Ordinal) == true)) ? ""
        : $" The job changed existing tests, and the check ran their original version instead: {string.Join(", ", job.RestoredTests)}. "
            + "If the request changes what they assert on purpose (check it in the diff), create a job with "
            + $"continuesFrom: \"{job.Id}\" and testsMayChange: [{string.Join(", ", job.RestoredTests.Select(t => $"\"{t}\""))}]: their new version then counts. "
            + "Without testsMayChange it fails the same way, and a test that is skipped is refused either way.";

    private static string LeftoverNotice(JobState job) => job.IntegrationBranch is not { } branch ? ""
        : job is { FailureKind: "needs_human", IntegrationCommit: not null, Discarded: false }
            ? $" To correct this work, create a job with continuesFrom: \"{job.Id}\": it starts from what is on {branch}, and its diff shows only what it adds."
        : $" A job with continuesFrom starts over without this work; to build on it, pass baseRef: \"{branch}\".";

    private static string BlockingNotice(JobState job) =>
        $"Do not merge: the review has {job.UnresolvedBlocking} blocking finding(s) that nobody fixed (review.findings of capataz_get_job). "
            + $"Create a job with continuesFrom: \"{job.Id}\" whose prompt asks to fix them."
            + (job.Unverified ? " " + Notice(job) : "");

    private static string Notice(JobState job) =>
        job.DoneOutside ? DoneOutsideNotice
        : job.Kind == JobKinds.General ? TextNotice(job.TextReview)
        : string.IsNullOrWhiteSpace(job.TestCommand) && JobKinds.VerifiedByTests(job.Kind) ? UnverifiedNotice : VisualUnverifiedNotice;

    private static string TextNotice(TextFinished? text) => "NOT VERIFIED: " + (text?.Review is not { } review
        ? $"nobody reviewed the text ({text?.Skipped ?? "there was no review"})."
        : Reports.Rejects(review)
            ? "the review of the text did not approve it; its findings are in textReview."
        : text.Misplaced is { Count: > 0 } misplaced
            ? $"the review approved the text, but the job created, changed or deleted files outside the place of the outputs, and the merge would do the same in the folder: {string.Join(", ", misplaced)}."
        : text.Partial ? "the review approved the text, but did not read all of it (too long, or not text): see cut and unread in textReview."
            : "the review approved the text, but the checks of structure and facts did not all pass, or the files changed afterwards.")
        + ReadText;

    private static string? DetailOf(JobState job) =>
        job.Status == JobStatus.Failed ? Cut(job.FailureDetail, MaxReason) : null;

    private static FailureCategory? CategoryOf(JobState job) =>
        job.FailureCategory ?? job.Subtasks.Select(s => s.FailureCategory).FirstOrDefault(c => c is not null);

    private static List<string>? FailedOutput(JobState job) =>
        job.Status == JobStatus.Failed && job.LastTestOutput.Count > 0 ? job.LastTestOutput.TakeLast(MaxTestLines).ToList() : null;

    private static bool? True(bool value) => value ? true : null;

    private static string? Cut(string? text, int max) =>
        text is null || text.Length <= max ? text : string.Concat(text.AsSpan(0, max), "…");
}

/// <summary>Reads the unified diff the server returns, so a client can ask for its summary or for some of its files.</summary>
public static class McpDiff
{
    private const int MaxStat = 2000;
    private const string Header = "diff --git ";

    private sealed record DiffFile(string Path, string? OldPath, int Added, int Removed, bool Binary);

    /// <summary>Lines added and removed per file, like <c>git diff --stat</c>, in at most 2000 characters.</summary>
    public static string Stat(string diff)
    {
        var files = Sections(diff).Select(Read).ToList();
        var total = $" {files.Count} file(s) changed, {files.Sum(f => f.Added)} insertion(s)(+), {files.Sum(f => f.Removed)} deletion(s)(-)";
        // Room kept for the total and for the line that counts the files left out.
        var room = MaxStat - total.Length - 50;
        var text = new StringBuilder();
        var shown = 0;
        foreach (var file in files)
        {
            var line = file.Binary ? $" {file.Path} | Bin" : $" {file.Path} | +{file.Added} -{file.Removed}";
            if (text.Length + line.Length + 1 > room)
                break;
            text.Append(line).Append('\n');
            shown++;
        }
        if (shown < files.Count)
            text.Append($" … {files.Count - shown} more file(s) not shown\n");
        return text.Append(total).ToString();
    }

    /// <summary>The parts of the diff about these files or folders; empty when none is in it.</summary>
    public static string Only(string diff, IReadOnlyList<string> paths)
    {
        var wanted = paths.Select(p => p.Replace('\\', '/').TrimEnd('/'))
            .Select(p => p.StartsWith("./", StringComparison.Ordinal) ? p[2..] : p)
            .ToList();
        bool Wanted(string? path) =>
            path is not null && wanted.Any(w => path == w || path.StartsWith(w + "/", StringComparison.Ordinal));

        return string.Concat(Sections(diff).Where(section =>
        {
            var file = Read(section);
            return Wanted(file.Path) || Wanted(file.OldPath);
        }));
    }

    private static IEnumerable<string> Sections(string diff)
    {
        int Next(int from)
        {
            var at = diff.IndexOf("\n" + Header, from, StringComparison.Ordinal);
            return at < 0 ? -1 : at + 1;
        }

        var start = diff.StartsWith(Header, StringComparison.Ordinal) ? 0 : Next(0);
        while (start >= 0)
        {
            var next = Next(start);
            yield return next < 0 ? diff[start..] : diff[start..next];
            start = next;
        }
    }

    private static DiffFile Read(string section)
    {
        var lines = section.Split('\n');
        string? oldPath = null, path = null;
        int added = 0, removed = 0;
        bool hunk = false, binary = false;
        foreach (var line in lines.Skip(1))
        {
            if (hunk)
            {
                if (line.StartsWith('+'))
                    added++;
                else if (line.StartsWith('-'))
                    removed++;
            }
            else if (line.StartsWith("@@", StringComparison.Ordinal))
                hunk = true;
            else if (line.StartsWith("--- ", StringComparison.Ordinal))
                oldPath ??= Side(line[4..]);
            else if (line.StartsWith("+++ ", StringComparison.Ordinal))
                path = Side(line[4..]);
            else if (line.StartsWith("rename from ", StringComparison.Ordinal))
                oldPath = Unquote(line["rename from ".Length..].TrimEnd('\r'));
            else if (line.StartsWith("rename to ", StringComparison.Ordinal))
                path = Unquote(line["rename to ".Length..].TrimEnd('\r'));
            else if (line.StartsWith("Binary files ", StringComparison.Ordinal) || line.StartsWith("GIT binary patch", StringComparison.Ordinal))
                binary = true;
        }
        path ??= oldPath ?? FromHeader(lines[0].TrimEnd('\r'));
        return new DiffFile(path, oldPath, added, removed, binary);
    }

    /// <summary>The path of a <c>---</c> or <c>+++</c> line; null for <c>/dev/null</c>.</summary>
    private static string? Side(string value)
    {
        var path = Unquote(value.TrimEnd('\r', '\t'));
        return path == "/dev/null" ? null : WithoutPrefix(path);
    }

    /// <summary>For a section with no <c>---</c> line (binary, mode or empty file), where both sides of the header are the same path.</summary>
    private static string FromHeader(string header)
    {
        var sides = header[Header.Length..];
        return WithoutPrefix(Unquote(sides[((sides.Length + 1) / 2)..]));
    }

    private static string WithoutPrefix(string path) =>
        path.StartsWith("a/", StringComparison.Ordinal) || path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path;

    /// <summary>Git quotes a path with accents or control characters, one octal escape per UTF-8 byte.</summary>
    private static string Unquote(string path)
    {
        if (path.Length < 2 || path[0] != '"' || path[^1] != '"')
            return path;
        var inner = path[1..^1];
        var bytes = new List<byte>();
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] != '\\' || i + 1 == inner.Length)
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(inner.Substring(i, 1)));
                continue;
            }
            var next = inner[++i];
            if (next is >= '0' and <= '7' && i + 2 < inner.Length)
            {
                bytes.Add(Convert.ToByte(inner.Substring(i, 3), 8));
                i += 2;
            }
            else
                bytes.Add(next switch { 't' => (byte)'\t', 'n' => (byte)'\n', 'r' => (byte)'\r', _ => (byte)next });
        }
        return Encoding.UTF8.GetString([.. bytes]);
    }
}
