namespace Capataz.Core.Budget;

public static class FreeSessionLimit
{
    public static int Ceiling(int? remaining, int reservePercent, int unknownLimit)
    {
        if (reservePercent is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(reservePercent), reservePercent, "Reserve percent must be between 0 and 100.");

        if (unknownLimit < 0)
            throw new ArgumentOutOfRangeException(nameof(unknownLimit), unknownLimit, "Unknown limit must be non-negative.");

        if (remaining is null)
            return unknownLimit;

        if (remaining.Value < 0)
            throw new ArgumentOutOfRangeException(nameof(remaining), remaining.Value, "Remaining count must be non-negative.");

        return (int)((long)remaining.Value * (100 - reservePercent) / 100);
    }
}
