using Capataz.Core.Completions;
using Capataz.Core.Contracts;
using Capataz.Core.Workers;

namespace Capataz.Tests.Support;

/// <summary>The circuits of <paramref name="open"/> are open.</summary>
internal sealed class CriticHealth(params string[] open) : IWorkerHealth
{
    public List<string> Successes { get; } = [];
    public List<string> Failures { get; } = [];

    public bool IsAvailable(string worker, string? model = null) => !open.Contains(worker);
    public WorkerHealthStatus GetStatus(string worker, string? model = null) => new(worker, IsAvailable(worker), 1, null, "429 rate limit");
    public bool TryAcquire(string worker, string? model = null) => IsAvailable(worker);
    public void RecordSuccess(string worker, string? model = null) => Successes.Add(worker);
    public void RecordFailure(string worker, string reason, string? model = null) => Failures.Add(worker);
}

internal sealed class CriticBudget(bool refuse) : IBudgetGuard
{
    public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId,
        string? subtaskId, bool force, CancellationToken ct) => Decide(worker);

    public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct) => Decide("claude");

    public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) => throw new NotSupportedException();

    private Task<BudgetDecision> Decide(string worker) =>
        Task.FromResult(new BudgetDecision(refuse ? BudgetAction.Refuse : BudgetAction.Allow, worker, refuse ? $"{worker} budget reached" : null));
}

internal sealed class FakeCompletion(string name, string? answer = null, bool available = true, bool images = true)
    : ITextCompletion
{
    public string Name => name;
    public bool IsAvailable => available;
    public bool AcceptsImages => images;
    public TextCompletionRequest? Request { get; private set; }

    public Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        Request = request;
        return Task.FromResult(new TextCompletionResult(answer is not null, answer, null, 0m, null, answer));
    }
}
