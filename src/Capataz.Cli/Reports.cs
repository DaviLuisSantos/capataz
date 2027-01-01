using System.Globalization;
using Capataz.Client.I18n;
using Capataz.Core.Api;
using Capataz.Core.Budget;
using Capataz.Core.Git;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Stats;

namespace Capataz.Cli;

/// <summary>Plain-text renderings of the read-only API results.</summary>
public static class Reports
{
    public static string StatusName(JobStatus status)
    {
        var name = status.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// <summary>
    /// Status name, with "completed (unverified)" for a job that finished without a test command and
    /// "completed (partial)" for one whose worker left something undone.
    /// </summary>
    /// <summary>What a job must reach (see <see cref="WaitConditions"/>), in the user's language.</summary>
    public static string WaitLabel(string until) => until switch
    {
        WaitConditions.Verified => Texts.T("cli-reports.wait.verified"),
        WaitConditions.Merged => Texts.T("cli-reports.wait.merged"),
        _ => Texts.T("cli-reports.wait.completed"),
    };

    /// <summary>"waits for a, b (merged)"; null for a job that waits for none.</summary>
    public static string? WaitText(JobWait? wait) => wait is null ? null
        : Texts.T("cli-reports.wait.text", ("jobs", string.Join(", ", wait.Jobs)), ("until", WaitLabel(wait.Until)));

    public static string StatusLabel(JobState job) => job.Paused ? "paused" : (job.Unverified, job.Partial is not null) switch
    {
        (true, true) => Texts.T("cli-reports.reports.completedUnverifiedPartial"),
        (true, false) => Texts.T("cli-reports.reports.completedUnverified"),
        (false, true) => Texts.T("cli-reports.reports.completedPartial"),
        _ => StatusName(job.Status),
    };

    public static string ContextCutMessage => Texts.T("cli-reports.reports.contextCut");

    public static string PartialMessage(string left) => Texts.T("cli-reports.reports.partial", ("left", left));

    public static string BehindMessage(RemoteBehind behind) =>
        Texts.T("cli-reports.reports.behind", ("upstream", behind.Upstream), ("commit", Short(behind.RemoteCommit)));

    /// <summary>The job's delivery warnings: partial delivery, cut conversation, a voice that was not made and checkout behind its remote.</summary>
    public static IEnumerable<string> DeliveryWarnings(JobState job)
    {
        if (job.Partial is { } left) yield return PartialMessage(left);
        if (job.ContextCut) yield return ContextCutMessage;
        if (job.VoiceNotMade) yield return Texts.T("cli-reports.reports.voiceNotMade");
        if (job.Behind is { } behind) yield return BehindMessage(behind);
    }

    /// <summary>The router's decision in one line (shared by <c>run</c>, <c>chat</c> and <c>status</c>).</summary>
    public static string DecisionLine(bool question, string worker, string? model, string? effort, bool plan, string source)
    {
        var who = string.Join(' ', new[] { worker, model, effort }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var kind = Texts.T(question ? "cli-reports.reports.decisionRead" : "cli-reports.reports.decisionChange");
        var mode = Texts.T(plan ? "cli-reports.reports.decisionPlan" : "cli-reports.reports.decisionDirect");
        var rules = source == "rules" ? " · " + Texts.T("cli-reports.reports.decisionRules") : "";
        return $"{kind} · {who} · {mode}{rules}";
    }

    /// <summary>One divergent route: what was planned, what ran and why.</summary>
    public static string RouteLine(JobRoute route)
    {
        static string Who(params string?[] parts) => string.Join(' ', parts.Where(x => !string.IsNullOrWhiteSpace(x)));
        var r = route.Route;
        return $"{route.Target}: {Who(r.PlannedWorker, r.PlannedModel, r.PlannedEffort)} → {Who(r.Worker, r.Model, r.Effort)} · {r.Reason}";
    }

    public static string Clip(string text, int max)
    {
        var oneLine = text.ReplaceLineEndings(" ").Trim();
        return oneLine.Length <= max ? oneLine : oneLine[..(max - 1)] + "…";
    }

    public static void WriteJobList(TextWriter w, IReadOnlyList<JobSummary> jobs)
    {
        if (jobs.Count == 0)
        {
            w.WriteLine(Texts.T("cli-reports.reports.noJobs"));
            return;
        }
        var cost = Texts.T("cli-reports.reports.columnCost");
        var time = Texts.T("cli-reports.reports.columnTime");
        var created = Texts.T("cli-reports.reports.columnCreated");
        w.WriteLine($"{"ID",-32} {"STATUS",-10} {cost,9} {time,8}  {created,-16}  PROMPT");
        foreach (var j in jobs)
            w.WriteLine($"{j.Id,-32} {(j.Paused ? "paused" : j.Partial is not null ? Texts.T("cli-reports.reports.statusPartial") : j.Unverified ? Texts.T("cli-reports.reports.statusUnverified") : StatusName(j.Status)),-10} {EventRenderer.Usd(j.EstimatedCostUsd),9} {EventRenderer.Duration(j.DurationMs),8}  {j.CreatedAt.UtcDateTime:yyyy-MM-dd HH:mm}  {(j.Warning is { } warning ? Texts.T("cli-reports.reports.listWarning", ("warning", warning)) : "")}{(WaitText(j.WaitsFor) is { } waits ? $"[{waits}] " : "")}{OneLine(j.Prompt)}");
    }

    /// <summary>Why the text, video or document a job delivers is not verified; null for code, which a test command verifies.</summary>
    public static string? TextUnverified(JobState job)
    {
        if (job.DoneOutside)
            return Texts.T("cli-reports.reports.doneOutside");
        if (JobKinds.VerifiedByTests(job.Kind))
            return null;
        if (job.Kind != JobKinds.General)
            return Texts.T("cli-reports.visual.unchecked");
        if (job.TextReview?.Review is not { } review)
            return Texts.T("cli-reports.text.notReviewed", ("reason", OneLine(job.TextReview?.Skipped ?? Texts.T("cli-reports.text.noReview"))));
        return Rejects(review)
            ? Texts.T("cli-reports.text.rejected", ("summary", OneLine(review.Summary)))
            : job.TextReview.Misplaced is { Count: > 0 } misplaced ? Texts.T("cli-reports.text.misplaced", ("files", string.Join(", ", misplaced)))
            : Texts.T(job.TextReview.Partial ? "cli-reports.text.partial" : "cli-reports.text.unchecked");
    }

    internal static bool Rejects(CriticReview review) => !review.Approved || review.Findings.Any(f => f.Severity == "blocking");

    private static string OneLine(string text) =>
        string.Join(" ", text.Split(new[] { (char)13, (char)10 }, StringSplitOptions.RemoveEmptyEntries)).Trim();

    public static void WriteJobDetail(TextWriter w, JobState s)
    {
        w.WriteLine(Texts.T("cli-reports.reports.job", ("id", s.Id), ("status", StatusLabel(s))));
        if (WaitText(s.WaitsFor) is { } waits)
            w.WriteLine("  " + waits);
        if (s.DeferredReason == ProjectGate.Paused)
            w.WriteLine("  " + Texts.T("cli-reports.wait.project"));
        if (s.Unverified)
            w.WriteLine(TextUnverified(s) is { } text
                ? Texts.T("cli-reports.reports.textUnverified", ("reason", text))
                : Texts.T("cli-reports.reports.untested"));
        if (s.Warning is not null)
            w.WriteLine(Texts.T("cli-reports.reports.warning", ("warning", s.Warning)));
        foreach (var warning in DeliveryWarnings(s))
            w.WriteLine(Texts.T("cli-reports.reports.warning", ("warning", warning)));
        w.WriteLine(Texts.T("cli-reports.reports.repo", ("value", s.RepoPath)));
        w.WriteLine(Texts.T("cli-reports.reports.prompt", ("value", Clip(s.Prompt, 100))));
        w.WriteLine(Texts.T("cli-reports.reports.base", ("value", s.BaseRef), ("commit", Short(s.BaseCommit))));
        if (s.Decision is { } d)
            w.WriteLine(Texts.T("cli-reports.reports.decision", ("value", DecisionLine(d.Question, d.Worker, d.Model, d.Effort, d.Plan, d.Source))));
        foreach (var route in s.Routes.Where(x => x.Route.Diverged))
            w.WriteLine(Texts.T("cli-reports.reports.route", ("value", RouteLine(route))));
        if (s.Reason is not null)
            w.WriteLine(Texts.T("cli-reports.reports.reason", ("value", EventRenderer.Reason(s.Reason) + (s.FailureKind is not null ? $" [{s.FailureKind}]" : ""))));
        foreach (var t in s.Subtasks)
            w.WriteLine($"  {t.Id,-6} {t.Status,-10} [{t.Worker}] {Clip(t.Title, 60)}{(t.CostUsd is { } c ? " " + EventRenderer.Usd(c) : "")}");
        WriteJobFooter(w, s);
    }

    /// <summary>Answer (question and no-change jobs), branch, merge command, cost by role and duration (shared by <c>run</c> and <c>status</c>).</summary>
    public static void WriteJobFooter(TextWriter w, JobState s, bool answerShown = false)
    {
        // answerShown: the live renderer already streamed the whole answer, so it is not printed again.
        if (!answerShown && (s.Question || s.NoChanges) && s.Answer is not null)
        {
            w.WriteLine();
            w.WriteLine(s.Answer.TrimEnd());
            w.WriteLine();
        }
        if (s.IntegrationBranch is not null)
            w.WriteLine(Texts.T("cli-reports.reports.integrationBranch", ("value", s.IntegrationBranch)));
        if (s.SuggestedMergeCommand is not null)
            w.WriteLine(Texts.T("cli-reports.reports.mergeWith", ("value", s.SuggestedMergeCommand)));
        var c = s.CostByRole;
        w.WriteLine(Texts.T("cli-reports.reports.cost", ("lead", EventRenderer.Usd(c.Lead)), ("workers", EventRenderer.Usd(c.Workers)), ("repair", EventRenderer.Usd(c.Repair)), ("escalation", EventRenderer.Usd(c.Escalation)), ("total", EventRenderer.Usd(s.EstimatedCostUsd))));
        // Only the deliveries of some kinds are reviewed: without this line the parts would not add up to the total.
        if (c.Review > 0)
            w.WriteLine(Texts.T("cli-reports.reports.reviewCost", ("value", EventRenderer.Usd(c.Review))));
        w.WriteLine(Texts.T("cli-reports.reports.duration", ("value", EventRenderer.Duration(s.DurationMs))));
    }

    public static void WriteArtifacts(TextWriter w, IReadOnlyList<ArtifactInfo> artifacts)
    {
        if (artifacts.Count == 0)
        {
            w.WriteLine(Texts.T("cli-reports.artifacts.none"));
            return;
        }
        var name = Texts.T("cli-reports.artifacts.columnName");
        var role = Texts.T("cli-reports.artifacts.columnRole");
        var type = Texts.T("cli-reports.artifacts.columnType");
        var size = Texts.T("cli-reports.artifacts.columnSize");
        var width = Math.Max(name.Length, artifacts.Max(a => a.Name.Length));
        w.WriteLine($"{name.PadRight(width)}  {role,-12}  {type,-24}  {size,10}");
        foreach (var a in artifacts)
            w.WriteLine($"{a.Name.PadRight(width)}  {a.Role,-12}  {a.Mime,-24}  {FileSize(a.Size),10}");
    }

    private static string FileSize(long bytes) => bytes switch
    {
        < 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1048576.0:0.#} MB"),
    };

    public static void WriteHealth(TextWriter w, HealthInfo h)
    {
        var serverMb = h.WorkingSetBytes / 1048576.0;
        var parts = new List<string> { Texts.T("cli-reports.reports.serverMemory", ("mb", $"{serverMb:0}")) };
        var workerCount = h.Workers?.Count ?? 0;
        if (workerCount > 0 || h.WorkersBytes > 0)
            parts.Add(Texts.T("cli-reports.reports.workersMemory", ("mb", $"{h.WorkersBytes / 1048576.0:0}"), ("count", workerCount)));
        if (h.SystemTotalBytes is { } sysTotal && h.SystemAvailableBytes is { } sysAvail)
            parts.Add(Texts.T("cli-reports.reports.systemMemory", ("used", $"{(sysTotal - sysAvail) / 1073741824.0:0.#}"), ("total", $"{sysTotal / 1073741824.0:0.#}")));
        w.WriteLine(Texts.T("cli-reports.reports.health", ("status", h.Status), ("version", h.Version), ("pid", h.Pid), ("parts", string.Join(", ", parts))));
        WriteConfigPending(w, h);
    }

    /// <summary>One line when the config files were edited after the server started; nothing otherwise.</summary>
    public static void WriteConfigPending(TextWriter w, HealthInfo? h)
    {
        if (h?.ConfigPendingRestart == true)
            w.WriteLine(Texts.T("cli-reports.reports.configPending"));
    }

    public static void WriteBudget(TextWriter w, BudgetStatus b)
    {
        var noLimit = Texts.T("cli-reports.reports.noLimit");
        var blocked = "  " + Texts.T("cli-reports.reports.blocked");
        w.WriteLine(Texts.T("cli-reports.reports.budget", ("month", b.Month)));
        w.WriteLine(Texts.T("cli-reports.reports.budgetMoney", ("spent", EventRenderer.Usd(b.MoneySpentUsd)), ("limit", b.MoneyLimitUsd is { } m ? EventRenderer.Usd(m) : noLimit), ("blocked", b.MoneyBlocked ? blocked : "")));
        if (b.MoneyByProvider is { Count: > 0 })
        {
            foreach (var p in b.MoneyByProvider)
                w.WriteLine(Texts.Plural("cli-reports.reports.providerSpend", p.Calls, ("provider", p.Provider), ("spent", EventRenderer.Usd(p.SpentUsd))));
        }
        w.WriteLine(Texts.T("cli-reports.reports.subscription", ("value", EventRenderer.Usd(b.SubscriptionEquivalentUsd))));
        w.WriteLine(Texts.T("cli-reports.reports.callsToday", ("count", b.ClaudeCallsToday), ("limit", b.ClaudeCallsPerDay is { } d ? d.ToString(CultureInfo.InvariantCulture) : noLimit)));
        w.WriteLine(Texts.T("cli-reports.reports.callsWeek", ("count", b.ClaudeCallsThisWeek), ("limit", b.ClaudeCallsPerWeek is { } wk ? wk.ToString(CultureInfo.InvariantCulture) : noLimit), ("blocked", b.ClaudeBlocked ? blocked : "")));
        if (b.BanditLambdaPerUsd is { } lambda)
            w.WriteLine(Texts.T("cli-reports.reports.bandit", ("value", lambda.ToString("0.###", CultureInfo.InvariantCulture))));
    }

    public static void WriteTiming(TextWriter w, TimingReport r)
    {
        static string Clock(long ms) => $"{ms / 60000:00}:{ms / 1000 % 60:00}";
        foreach (var p in r.Phases)
            w.WriteLine(Texts.T("cli-reports.timing.row", ("phase", p.Phase.PadRight(8)), ("time", Clock(p.Ms)), ("count", p.Count)));
        w.WriteLine(Texts.T("cli-reports.timing.total", ("time", Clock(r.TotalMs))));
        w.WriteLine(Texts.T("cli-reports.timing.overlap"));
    }

    public static void WriteStats(TextWriter w, StatsReport r)
    {
        w.WriteLine(Texts.T("cli-reports.reports.stats", ("from", $"{r.From.UtcDateTime:yyyy-MM-dd}"), ("to", $"{r.To.UtcDateTime:yyyy-MM-dd}")));
        w.WriteLine(Texts.T("cli-reports.reports.statsJobs", ("jobs", r.Jobs), ("approved", r.Approved), ("rate", $"{r.ApprovalRate * 100:0}")));
        w.WriteLine(Texts.T("cli-reports.reports.statsTotal", ("value", TotalsLine(r.Total))));
        w.WriteLine(Texts.T("cli-reports.reports.statsLead", ("value", TotalsLine(r.ByRole.Lead))));
        w.WriteLine(Texts.T("cli-reports.reports.statsWorkers", ("value", TotalsLine(r.ByRole.Workers))));
        w.WriteLine(Texts.T("cli-reports.reports.statsEscalation", ("value", TotalsLine(r.ByRole.Escalation))));
        if (r.Lead is { } l)
        {
            var avg = l.Plans == 0 ? 0 : (double)l.Turns / l.Plans;
            var models = string.Join(", ", l.PlansByModel.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key} {p.Value}"));
            w.WriteLine(Texts.T("cli-reports.reports.statsPlans", ("plans", l.Plans), ("codex", l.CodexPlans), ("turns", avg.ToString("0.#", CultureInfo.InvariantCulture)), ("read", l.CacheReadTokens), ("write", l.CacheWriteTokens), ("models", models.Length == 0 ? Texts.T("cli-reports.reports.none") : models)));
        }
        if (r.Routes is { } routes)
        {
            var reasons = string.Join(", ", routes.ByReason.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key} {p.Value}"));
            w.WriteLine(Texts.T("cli-reports.reports.statsRoutes", ("calls", routes.Calls), ("diverged", routes.Diverged), ("reasons", reasons)));
        }
        if (r.Reviews is { } rv)
            w.WriteLine(Texts.T("cli-reports.reports.statsReviews", ("reviewed", rv.Reviewed), ("correct", rv.Correct), ("wrong", rv.Wrong), ("partial", rv.Partial), ("rate", $"{rv.FalseGreenRate * 100:0}")));
        if (r.Delivery is { } dv)
        {
            static string Share(double x) => $"{x * 100:0}%";
            static string Number(double x) => x.ToString("0.#", CultureInfo.InvariantCulture);
            w.WriteLine(Texts.T("cli-reports.reports.statsDelivery", ("jobs", dv.Jobs), ("first", dv.FirstTry), ("firstRate", Share((double)dv.FirstTry / dv.Jobs)),
                ("helped", dv.Helped), ("helpedRate", Share((double)dv.Helped / dv.Jobs)), ("repairs", Number((double)dv.Repairs / dv.Jobs)), ("minutes", Number(dv.MedianMinutes))));
            if (dv.Checks is { } checks)
            {
                w.WriteLine(Texts.T("cli-reports.reports.statsDeliveryChecks", ("right", dv.ReviewedRight), ("wrong", dv.ReviewedWrong)));
                foreach (var c in checks)
                {
                    Func<double, string> show = c.Metric is DeliveryMetrics.FirstTry or DeliveryMetrics.Helped ? Share : Number;
                    w.WriteLine(Texts.T("cli-reports.reports.statsDeliveryCheck", ("metric", MetricName(c.Metric)), ("right", show(c.Right)), ("wrong", show(c.Wrong))));
                }
            }
        }
        if (r.Swarm is { } s)
        {
            static string Ratio(double? x) => x is { } v ? v.ToString("0.##", CultureInfo.InvariantCulture) + "x" : "-";
            w.WriteLine(Texts.T("cli-reports.reports.statsSwarm", ("jobs", s.Jobs), ("subtasks", s.Subtasks), ("speedup", Ratio(s.Speedup)), ("ceiling", Ratio(s.Ceiling))));
            w.WriteLine(Texts.T("cli-reports.reports.statsSwarmLoss", ("lost", s.Lost), ("ready", s.Ready), ("join", s.FailedAtJoin), ("out", s.OutOfScope), ("changed", s.Changed),
                ("accepted", s.Accepted), ("cost", s.CostPerAccepted is { } each ? EventRenderer.Usd(each) : "-")));
            if (s.Amended > 0)
                w.WriteLine(Texts.T("cli-reports.reports.statsSwarmAmended", ("added", s.Amended), ("delivered", s.AmendedDelivered)));
        }
        if (r.ByOutcome is { Count: > 0 } outcomes)
        {
            w.WriteLine(Texts.T("cli-reports.reports.byOutcome"));
            foreach (var o in outcomes)
                w.WriteLine(Texts.T("cli-reports.reports.outcomeJobs", ("outcome", $"{OutcomeName(o.Outcome),-12}"), ("jobs", $"{o.Jobs,3}"), ("totals", TotalsLine(o.Totals))));
        }
        if (r.ByActivity is { Count: > 0 } activities)
        {
            w.WriteLine(Texts.T("cli-reports.reports.byActivity"));
            foreach (var a in activities)
            {
                var models = string.Join(", ", a.ByModel.Select(m => $"{m.Model} ({m.Totals.Calls})"));
                w.WriteLine(Texts.T("cli-reports.reports.activityJobs", ("activity", ActivityName(a.Activity)),
                    ("jobs", a.Jobs), ("totals", TotalsLine(a.Totals)), ("input", a.Totals.InputTokens),
                    ("output", a.Totals.OutputTokens), ("latency", $"{a.AverageLatencyMs:0.##}"), ("models", models)));
            }
        }
        if (r.ByWorker.Count > 0)
        {
            w.WriteLine(Texts.T("cli-reports.reports.byWorker"));
            foreach (var x in r.ByWorker)
                w.WriteLine($"    {x.Worker,-8} {(x.Paid ? Texts.T("cli-reports.reports.paid") : "sub "),-4} {TotalsLine(x.Totals)}");
        }
        if (r.ByDay.Count > 0)
        {
            w.WriteLine(Texts.T("cli-reports.reports.byDay"));
            foreach (var d in r.ByDay)
                w.WriteLine(Texts.T("cli-reports.reports.dayJobs", ("date", d.Date), ("jobs", $"{d.Jobs,3}"), ("totals", TotalsLine(d.Totals))));
        }
    }

    private static string MetricName(string metric) => metric switch
    {
        DeliveryMetrics.FirstTry => Texts.T("cli-reports.reports.metricFirstTry"),
        DeliveryMetrics.Helped => Texts.T("cli-reports.reports.metricHelped"),
        DeliveryMetrics.Repairs => Texts.T("cli-reports.reports.metricRepairs"),
        DeliveryMetrics.Minutes => Texts.T("cli-reports.reports.metricMinutes"),
        _ => metric,
    };

    private static string ActivityName(string activity) => activity switch
    {
        JobActivities.Conversation => Texts.T("cli-reports.reports.activityConversation"),
        JobActivities.Question => Texts.T("cli-reports.reports.activityQuestion"),
        JobActivities.Planning => Texts.T("cli-reports.reports.activityPlanning"),
        JobActivities.Code => Texts.T("cli-reports.reports.activityCode"),
        JobActivities.Unclassified => Texts.T("cli-reports.reports.activityUnclassified"),
        _ => activity,
    };

    private static string OutcomeName(string outcome) => outcome switch
    {
        JobOutcomes.Used => Texts.T("cli-reports.reports.outcomeUsed"),
        JobOutcomes.Answered => Texts.T("cli-reports.reports.outcomeAnswered"),
        JobOutcomes.Pending => Texts.T("cli-reports.reports.outcomePending"),
        JobOutcomes.Discarded => Texts.T("cli-reports.reports.outcomeDiscarded"),
        JobOutcomes.Failed => Texts.T("cli-reports.reports.outcomeFailed"),
        JobOutcomes.Experiment => Texts.T("cli-reports.reports.outcomeExperiment"),
        JobOutcomes.None => Texts.T("cli-reports.reports.outcomeNone"),
        _ => outcome,
    };

    private static string TotalsLine(Totals t) =>
        Texts.T("cli-reports.reports.totals", ("calls", t.Calls), ("tokens", t.InputTokens + t.OutputTokens), ("read", t.CachedInputTokens), ("write", t.CacheWriteInputTokens), ("money", EventRenderer.Usd(t.Cost.MoneyUsd)), ("subscription", EventRenderer.Usd(t.Cost.SubscriptionEquivalentUsd)), ("duration", EventRenderer.Duration(t.DurationMs)))
        + (t.CallsWithoutUsage > 0 ? Texts.T("cli-reports.reports.withoutUsage", ("count", t.CallsWithoutUsage)) : "");

    private static string Short(string sha) => sha.Length > 10 ? sha[..10] : sha;
}
