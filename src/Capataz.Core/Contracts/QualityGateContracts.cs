namespace Capataz.Core.Contracts;

public static class SubtaskKinds
{
    public const string Work = "work";
    public const string Requirements = "requirements";
    public const string Implementation = "implementation";
    public const string Verification = "verification";
    public const string Review = "review";
    public const string Repair = "repair";
    public const string Integration = "integration";
}

public static class TaskVerdicts
{
    public const string Pass = "pass";
    public const string NeedsRevision = "needs_revision";
    public const string Reject = "reject";
}

public sealed record TaskFinding(string Severity, string File, int? Line, string Message);

public sealed record TaskVerdictReport(string Verdict, string Summary, IReadOnlyList<TaskFinding> Findings);
