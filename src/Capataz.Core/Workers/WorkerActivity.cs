using System.Text.Json.Serialization;

namespace Capataz.Core.Workers;

/// <summary>Payload of the transient <c>worker.activity</c> event: one tool call of a running worker.</summary>
/// <param name="Input">
/// A short hash of the call's whole input, when known: two edits of one file with different text are different calls,
/// so only a truly repeated call counts as a loop (<see cref="StuckDetector"/>). Not sent to clients.
/// </param>
public sealed record WorkerActivity(
    int? Step, string Tool, string? Target, string? Scope, string? Description,
    [property: JsonIgnore] string? Input = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind = null,
    [property: JsonIgnore] bool? Changed = null);
