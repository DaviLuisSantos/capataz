namespace Capataz.Core.Contracts;

public enum BudgetAction { Allow, Swap, Refuse }

public sealed record BudgetDecision(BudgetAction Action, string Worker, string? Reason);

public interface IBudgetGuard
{
    Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId, string? subtaskId, bool force, CancellationToken ct);

    /// <summary>Allow or Refuse.</summary>
    Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct);

    Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct);

    /// <summary>Estimated cost (USD) of one more run of <paramref name="worker"/>, for reserving quota ahead of it.</summary>
    Task<decimal> EstimateCostAsync(string worker, CancellationToken ct) => Task.FromResult(0m);

    /// <summary>What the paid workers (<c>Budget.MoneyWorkers</c>) cost between <paramref name="from"/> and <paramref name="to"/>.</summary>
    Task<decimal> MoneySpentAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct) => Task.FromResult(0m);
}
