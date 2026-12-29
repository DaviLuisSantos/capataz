namespace Capataz.Core;

/// <summary>
/// Usage data of several installations in one place. One of them is the central one (<see cref="Receive"/>); the others
/// send it their events (<see cref="Hub"/>), without prompts, answers, code or file names. Off by default.
/// </summary>
public sealed class FleetOptions
{
    /// <summary>Name this installation shows on the central one. Null/empty = the name of the machine.</summary>
    public string? Name { get; set; }

    /// <summary>Address of the central installation, e.g. <c>http://10.147.17.5:5317</c>. Null/empty = nothing is sent.</summary>
    public string? Hub { get; set; }

    /// <summary>Token of the central installation, printed there by <c>capataz remote fleet-token</c>.</summary>
    public string? Token { get; set; }

    /// <summary>This is the central installation: it accepts the events of the others.</summary>
    public bool Receive { get; set; }

    /// <summary>Seconds between two checks for events to send.</summary>
    public int IntervalSeconds { get; set; } = 60;
}
