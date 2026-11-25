namespace Capataz.Core.Workers;

/// <summary>Payload of the transient <c>worker.activity</c> event: one tool call of a running worker.</summary>
public sealed record WorkerActivity(int? Step, string Tool, string? Target, string? Scope, string? Description);
