using System.Text.Json;

namespace Capataz.Core.Fleet;

/// <summary>An event as it leaves an installation: see <see cref="FleetReducer"/> for what is left of the payload.</summary>
/// <param name="Id">The id in the log of the installation that wrote it.</param>
public sealed record FleetEvent(
    long Id, string TaskId, int Seq, string Type, DateTimeOffset OccurredAt, JsonElement Payload, string? JobId, string? SubtaskId);

/// <summary>Where the central installation is in the log of another one.</summary>
/// <param name="Id">Id of the last event read, sent or not; 0 before the first.</param>
/// <param name="Key">
/// Identifies that event (<c>taskId#seq</c>). When the local event with that id has another key, the local log was replaced
/// (an old backup came back) and everything is sent again; the repeated events are ignored.
/// </param>
public sealed record FleetCursor(long Id, string? Key)
{
    public static FleetCursor Start { get; } = new(0, null);
}

/// <param name="Upto">The log was read up to here, including what was left out of <paramref name="Events"/>. Null only asks for the cursor.</param>
public sealed record FleetBatch(Installation Installation, FleetCursor? Upto, IReadOnlyList<FleetEvent> Events);

/// <summary>An installation the central one received data from.</summary>
public sealed record FleetInstallation(
    string Id, string Name, string Version, DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt, long Events);

/// <summary>What the sender did last.</summary>
/// <param name="Error">Why the last attempt failed; null when it worked.</param>
public sealed record FleetSendState(string Hub, DateTimeOffset? LastSuccessAt, string? Error);

/// <summary>Answer of <c>GET /fleet</c>.</summary>
/// <param name="Sending">Null when this installation sends nothing.</param>
public sealed record FleetStatus(
    Installation Installation, bool Receiving, IReadOnlyList<FleetInstallation> Installations, FleetSendState? Sending = null);
