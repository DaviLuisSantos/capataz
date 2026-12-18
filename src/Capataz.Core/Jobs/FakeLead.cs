using System.Text.Json;
using System.Text.Json.Nodes;
using Capataz.Core.Events;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>
/// A scripted lead for tests and local experiments: answers come from a queue of plans or errors, one per call. A streamed
/// answer first sends its plan through <see cref="LeadRequest.OnLine"/> the way the Claude CLI streams structured output
/// (see <see cref="PlanStreamParser"/>), then returns its result.
/// </summary>
public sealed class FakeLead(string name = "fake-lead") : ILead
{
    private readonly Lock _gate = new();
    private readonly Queue<(LeadResult Result, IReadOnlyList<string> Lines)> _responses = new();
    private readonly List<LeadRequest> _requests = [];

    public string Name => name;

    /// <summary>Simulated planning time; honours cancellation.</summary>
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;

    /// <summary>Awaited after a streamed answer's lines were sent and before it returns; lets a test hold the lead open.</summary>
    public Func<CancellationToken, Task>? AfterStream { get; set; }

    /// <summary>Awaited before any answer is returned; lets a test synchronize on an external event (e.g. SSE subscription).</summary>
    public Func<CancellationToken, Task>? BeforeReturn { get; set; }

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
        lock (_gate) _responses.Enqueue((new LeadResult(plan, null, Usage()), []));
        return this;
    }

    /// <summary>Queues an unreadable answer (a null plan with the given error).</summary>
    public FakeLead EnqueueError(string error)
    {
        lock (_gate) _responses.Enqueue((new LeadResult(null, error, Usage()), []));
        return this;
    }

    /// <summary>Queues an answer cut by the turn limit.</summary>
    public FakeLead EnqueueMaxTurns()
    {
        lock (_gate) _responses.Enqueue((new LeadResult(null, ClaudeLead.MaxTurnsError, Usage(), HitMaxTurns: true), []));
        return this;
    }

    /// <summary>
    /// Queues an answer that streams <paramref name="streamed"/> and then returns <paramref name="final"/> (the streamed
    /// plan when null), or the error <paramref name="error"/> when given.
    /// </summary>
    public FakeLead EnqueueStreamed(Plan streamed, Plan? final = null, string? error = null, int chunkSize = 40)
    {
        var result = error is not null
            ? new LeadResult(null, error, Usage())
            : new LeadResult(final ?? streamed, null, Usage());
        lock (_gate) _responses.Enqueue((result, PlanStreamParser.SyntheticLines(SchemaOrderJson(streamed), chunkSize)));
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
        AfterStream = null;
        BeforeReturn = null;
    }

    public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
    {
        (LeadResult Result, IReadOnlyList<string> Lines)? streamed = null;
        lock (_gate)
        {
            _requests.Add(request);
            if (_responses.TryPeek(out var head) && head.Lines.Count > 0)
                streamed = _responses.Dequeue();
        }
        if (streamed is { } answer)
        {
            if (request.OnLine is { } onLine)
                foreach (var line in answer.Lines)
                    await onLine(line).ConfigureAwait(false);
            if (AfterStream is { } after)
                await after(ct).ConfigureAwait(false);
        }
        if (Delay > TimeSpan.Zero)
            await Task.Delay(Delay, ct).ConfigureAwait(false);
        if (BeforeReturn is { } beforeReturn)
            await beforeReturn(ct).ConfigureAwait(false);
        if (streamed is { } done)
            return done.Result;
        lock (_gate)
            return _responses.Count > 0
                ? _responses.Dequeue().Result
                : new LeadResult(null, "FakeLead has no queued response.", Usage());
    }

    /// <summary>The plan as a lead writes it: in the schema's order (summary, atomic, subtasks).</summary>
    public static string SchemaOrderJson(Plan plan)
    {
        var root = new JsonObject();
        if (plan.Summary is not null)
            root["summary"] = plan.Summary;
        root["atomic"] = plan.Atomic;
        root["subtasks"] = JsonSerializer.SerializeToNode(plan.Subtasks, CapatazJson.Options);
        return root.ToJsonString();
    }

    private LeadUsage Usage() => new(new TokenUsage(100, 0, 0, 20, 0), 0.01m, 5, name, false);
}
