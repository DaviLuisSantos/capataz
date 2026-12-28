namespace Capataz.Core.Budget;

public sealed class FreeCallOptions
{
    public bool Enabled { get; set; } = false;
    public bool CollectTelemetry { get; set; }
    internal bool Active => Enabled || CollectTelemetry;
    public int ReservePercent { get; set; } = 80;
    public int UnknownLimit { get; set; } = 3;

    public void Validate()
    {
        if (ReservePercent is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(ReservePercent), ReservePercent, "ReservePercent must be between 0 and 100.");
        if (UnknownLimit < 0)
            throw new ArgumentOutOfRangeException(nameof(UnknownLimit), UnknownLimit, "UnknownLimit must not be negative.");
    }
}
