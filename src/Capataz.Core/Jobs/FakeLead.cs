using Capataz.Core.Events;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>
/// A scripted lead for tests and local experiments: answers come from a queue of plans or errors, one per call.
/// </summary>
public sealed class FakeLead(string name = "fake-lead") : ILead
{
    private readonly Lock _gate = new();
    private readonly Queue<LeadResult> _responses = new();
    private readonly List<LeadRequest> _requests = [];

    public string Name => name;

    /// <summary>Simulated planning time; honours cancellation.</summary>
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;

    public int Calls
    {
        get { lock (_gate) return _requests.Count; }
    }

    public IReadOnlyList<LeadRequest> Requests
    {
        get { lock (_gate) return [.. _requests]; }
    }

    public FakeLead Enqueue(Plan plan)
    {
        lock (_gate) _responses.Enqueue(new LeadResult(plan, null, Usage()));
        return this;
    }

    /// <summary>Queues an unreadable answer (a null plan with the given error).</summary>
    public FakeLead EnqueueError(string error)
    {
        lock (_gate) _responses.Enqueue(new LeadResult(null, error, Usage()));
        return this;
    }

    /// <summary>Queues an answer cut by the turn limit.</summary>
    public FakeLead EnqueueMaxTurns()
    {
        lock (_gate) _responses.Enqueue(new LeadResult(null, ClaudeLead.MaxTurnsError, Usage(), HitMaxTurns: true));
        return this;
    }

    public void Reset()
    {
        lock (_gate)
        {
            _responses.Clear();
            _requests.Clear();
        }
        Delay = TimeSpan.Zero;
    }

    public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
    {
        lock (_gate) _requests.Add(request);
        if (Delay > TimeSpan.Zero)
            await Task.Delay(Delay, ct).ConfigureAwait(false);
        lock (_gate)
            return _responses.Count > 0
                ? _responses.Dequeue()
                : new LeadResult(null, "FakeLead has no queued response.", Usage());
    }

    private LeadUsage Usage() => new(new TokenUsage(100, 0, 0, 20, 0), 0.01m, 5, name, false);
}
