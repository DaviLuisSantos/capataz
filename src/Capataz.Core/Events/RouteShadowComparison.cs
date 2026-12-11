namespace Capataz.Core.Events;

public sealed record RouteCandidateScore(string Worker, string? Model, string? Effort, double TotalScore, double Propensity, double ShadowPrice);

public sealed record RouteShadowComparison(string Action, string? JobId, string? SubtaskId, int Attempt,
    string LegacyWorker, string? LegacyModel, string? LegacyEffort,
    string? SelectedWorker, string? SelectedModel, string? SelectedEffort,
    bool Diverged, bool Applied, string? BlockReason, double? ShadowPrice, IReadOnlyList<RouteCandidateScore> Top,
    IReadOnlyList<string>? Excluded = null /* "worker: reason" of each candidate the selector left out */);
