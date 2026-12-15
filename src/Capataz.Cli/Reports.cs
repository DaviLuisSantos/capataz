using System.Globalization;
using Capataz.Core.Api;
using Capataz.Core.Budget;
using Capataz.Core.Git;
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
    public static string StatusLabel(JobState job) => (job.Unverified, job.Partial is not null) switch
    {
        (true, true) => "completed (unverified, partial)",
        (true, false) => "completed (unverified)",
        (false, true) => "completed (partial)",
        _ => StatusName(job.Status),
    };

    public const string ContextCutMessage =
        "the earlier conversation was too long and was cut: the workers saw only its most recent part";

    public static string PartialMessage(string left) => $"delivered PARTIALLY, still to do: {left}";

    public static string BehindMessage(RemoteBehind behind) =>
        $"the checkout is behind {behind.Upstream} (remote commit {Short(behind.RemoteCommit)}): the workers do not see the newer commits; consider 'git pull'";

    /// <summary>The job's delivery warnings: partial delivery, cut conversation and checkout behind its remote.</summary>
    public static IEnumerable<string> DeliveryWarnings(JobState job)
    {
        if (job.Partial is { } left) yield return PartialMessage(left);
        if (job.ContextCut) yield return ContextCutMessage;
        if (job.Behind is { } behind) yield return BehindMessage(behind);
    }

    /// <summary>The router's decision in one line (shared by <c>run</c>, <c>chat</c> and <c>status</c>).</summary>
    public static string DecisionLine(bool question, string worker, string? model, string? effort, bool plan, string source)
    {
        var who = string.Join(' ', new[] { worker, model, effort }.Where(x => !string.IsNullOrWhiteSpace(x)));
        return $"{(question ? "leitura" : "alteração")} · {who} · {(plan ? "plano" : "direto")}{(source == "rules" ? " · regras" : "")}";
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
            w.WriteLine("No jobs yet.");
            return;
        }
        w.WriteLine($"{"ID",-32} {"STATUS",-10} {"COST",9} {"TIME",8}  {"CREATED (UTC)",-16}  PROMPT");
        foreach (var j in jobs)
            w.WriteLine($"{j.Id,-32} {(j.Partial is not null ? "partial" : j.Unverified ? "unverified" : StatusName(j.Status)),-10} {EventRenderer.Usd(j.EstimatedCostUsd),9} {EventRenderer.Duration(j.DurationMs),8}  {j.CreatedAt.UtcDateTime:yyyy-MM-dd HH:mm}  {(j.Warning is { } warning ? $"[warning: {warning}] " : "")}{OneLine(j.Prompt)}");
    }

    private static string OneLine(string text) =>
        string.Join(" ", text.Split(new[] { (char)13, (char)10 }, StringSplitOptions.RemoveEmptyEntries)).Trim();

    public static void WriteJobDetail(TextWriter w, JobState s)
    {
        w.WriteLine($"Job {s.Id}: {StatusLabel(s)}");
        if (s.Unverified)
            w.WriteLine("  WARNING:   nothing was tested (no test command)");
        if (s.Warning is not null)
            w.WriteLine($"  WARNING:   {s.Warning}");
        foreach (var warning in DeliveryWarnings(s))
            w.WriteLine($"  WARNING:   {warning}");
        w.WriteLine($"  repo:      {s.RepoPath}");
        w.WriteLine($"  prompt:    {Clip(s.Prompt, 100)}");
        w.WriteLine($"  base:      {s.BaseRef} ({Short(s.BaseCommit)})");
        if (s.Decision is { } d)
            w.WriteLine($"  decision:  {DecisionLine(d.Question, d.Worker, d.Model, d.Effort, d.Plan, d.Source)}");
        foreach (var route in s.Routes.Where(x => x.Route.Diverged))
            w.WriteLine($"  route:     {RouteLine(route)}");
        if (s.Reason is not null)
            w.WriteLine($"  reason:    {s.Reason}{(s.FailureKind is not null ? $" [{s.FailureKind}]" : "")}");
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
            w.WriteLine($"  integration branch: {s.IntegrationBranch}");
        if (s.SuggestedMergeCommand is not null)
            w.WriteLine($"  merge with:         {s.SuggestedMergeCommand}");
        var c = s.CostByRole;
        w.WriteLine($"  cost: lead {EventRenderer.Usd(c.Lead)}, workers {EventRenderer.Usd(c.Workers)}, repair {EventRenderer.Usd(c.Repair)}, escalation {EventRenderer.Usd(c.Escalation)}; total {EventRenderer.Usd(s.EstimatedCostUsd)}");
        w.WriteLine($"  duration: {EventRenderer.Duration(s.DurationMs)}");
    }

    public static void WriteHealth(TextWriter w, HealthInfo h)
    {
        var serverMb = h.WorkingSetBytes / 1048576.0;
        var parts = new List<string> { $"server {serverMb:0} MB" };
        var workerCount = h.Workers?.Count ?? 0;
        if (workerCount > 0 || h.WorkersBytes > 0)
            parts.Add($"workers {h.WorkersBytes / 1048576.0:0} MB ({workerCount})");
        if (h.SystemTotalBytes is { } sysTotal && h.SystemAvailableBytes is { } sysAvail)
            parts.Add($"system {(sysTotal - sysAvail) / 1073741824.0:0.#}/{sysTotal / 1073741824.0:0.#} GB");
        w.WriteLine($"Server {h.Status}: version {h.Version}, pid {h.Pid}, {string.Join(", ", parts)}");
        WriteConfigPending(w, h);
    }

    /// <summary>One line when the config files were edited after the server started; nothing otherwise.</summary>
    public static void WriteConfigPending(TextWriter w, HealthInfo? h)
    {
        if (h?.ConfigPendingRestart == true)
            w.WriteLine("config editada em disco, reinício pendente (rode `capataz restart`)");
    }

    public static void WriteBudget(TextWriter w, BudgetStatus b)
    {
        w.WriteLine($"Budget for {b.Month} (UTC)");
        w.WriteLine($"  money (paid workers): {EventRenderer.Usd(b.MoneySpentUsd)} of {(b.MoneyLimitUsd is { } m ? EventRenderer.Usd(m) : "no limit")}{(b.MoneyBlocked ? "  BLOCKED" : "")}");
        if (b.MoneyByProvider is { Count: > 0 })
        {
            foreach (var p in b.MoneyByProvider)
                w.WriteLine($"    {p.Provider}: {EventRenderer.Usd(p.SpentUsd)} ({p.Calls} {(p.Calls == 1 ? "call" : "calls")})");
        }
        w.WriteLine($"  subscription equivalent: {EventRenderer.Usd(b.SubscriptionEquivalentUsd)}");
        w.WriteLine($"  Claude calls today:     {b.ClaudeCallsToday} of {(b.ClaudeCallsPerDay is { } d ? d.ToString(CultureInfo.InvariantCulture) : "no limit")}");
        w.WriteLine($"  Claude calls this week: {b.ClaudeCallsThisWeek} of {(b.ClaudeCallsPerWeek is { } wk ? wk.ToString(CultureInfo.InvariantCulture) : "no limit")}{(b.ClaudeBlocked ? "  BLOCKED" : "")}");
        if (b.BanditLambdaPerUsd is { } lambda)
            w.WriteLine($"  bandit cost weight (paced): {lambda.ToString("0.###", CultureInfo.InvariantCulture)} per US$");
    }

    public static void WriteStats(TextWriter w, StatsReport r)
    {
        w.WriteLine($"Stats {r.From.UtcDateTime:yyyy-MM-dd} .. {r.To.UtcDateTime:yyyy-MM-dd} (UTC)");
        w.WriteLine($"  jobs: {r.Jobs}, approved: {r.Approved} ({r.ApprovalRate * 100:0}%)");
        w.WriteLine($"  total:      {TotalsLine(r.Total)}");
        w.WriteLine($"  lead:       {TotalsLine(r.ByRole.Lead)}");
        w.WriteLine($"  workers:    {TotalsLine(r.ByRole.Workers)}");
        w.WriteLine($"  escalation: {TotalsLine(r.ByRole.Escalation)}");
        if (r.Lead is { } l)
        {
            var avg = l.Plans == 0 ? 0 : (double)l.Turns / l.Plans;
            var models = string.Join(", ", l.PlansByModel.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key} {p.Value}"));
            w.WriteLine($"  lead: {l.Plans} plans (codex {l.CodexPlans}), avg {avg.ToString("0.#", CultureInfo.InvariantCulture)} turns, cache read {l.CacheReadTokens}, write {l.CacheWriteTokens}; by model: {(models.Length == 0 ? "none" : models)}");
        }
        if (r.Routes is { } routes)
        {
            var reasons = string.Join(", ", routes.ByReason.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key} {p.Value}"));
            w.WriteLine($"  routes: {routes.Calls} call(s), {routes.Diverged} diverged; by reason: {reasons}");
        }
        if (r.Reviews is { } rv)
            w.WriteLine($"  reviewed by hand: {rv.Reviewed} (correct {rv.Correct}, wrong {rv.Wrong}, partial {rv.Partial}), false green {rv.FalseGreenRate * 100:0}%");
        if (r.ByWorker.Count > 0)
        {
            w.WriteLine("  by worker:");
            foreach (var x in r.ByWorker)
                w.WriteLine($"    {x.Worker,-8} {(x.Paid ? "paid" : "sub "),-4} {TotalsLine(x.Totals)}");
        }
        if (r.ByDay.Count > 0)
        {
            w.WriteLine("  by day:");
            foreach (var d in r.ByDay)
                w.WriteLine($"    {d.Date} jobs {d.Jobs,3}  {TotalsLine(d.Totals)}");
        }
    }

    private static string TotalsLine(Totals t) =>
        $"{t.Calls} call(s), {t.InputTokens + t.OutputTokens} tokens, cache read {t.CachedInputTokens}, write {t.CacheWriteInputTokens}, money {EventRenderer.Usd(t.Cost.MoneyUsd)}, subscription-equivalent {EventRenderer.Usd(t.Cost.SubscriptionEquivalentUsd)}, {EventRenderer.Duration(t.DurationMs)}{(t.CallsWithoutUsage > 0 ? $", {t.CallsWithoutUsage} without usage data" : "")}";

    private static string Short(string sha) => sha.Length > 10 ? sha[..10] : sha;
}
