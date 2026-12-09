using System.Globalization;

namespace Capataz.Core.Workers;

public static class PriceCalculator
{
    /// <summary>Cost in USD. <paramref name="uncached"/> is the input that was not served from cache.</summary>
    public static decimal Cost(ModelPrice price, long cached, long uncached, long output, DateTimeOffset at)
    {
        var cost = (cached * price.CachedInputPerMillion
                    + uncached * price.InputPerMillion
                    + output * price.OutputPerMillion) / 1_000_000m;
        return IsPeak(price, at) ? cost * price.PeakMultiplier : cost;
    }

    /// <summary>The price multiplier at that moment: the price's peak multiplier inside a peak window, otherwise 1.</summary>
    public static decimal PeakMultiplier(ModelPrice price, DateTimeOffset at) => IsPeak(price, at) ? price.PeakMultiplier : 1m;

    public static bool IsPeak(ModelPrice price, DateTimeOffset at)
    {
        var utc = at.ToUniversalTime();
        if (!price.PeakDays.Contains(utc.DayOfWeek))
            return false;
        var time = utc.TimeOfDay;
        foreach (var window in price.PeakWindowsUtc)
        {
            var parts = window.Split('-', 2);
            if (parts.Length == 2
                && TimeSpan.TryParseExact(parts[0].Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out var start)
                && TimeSpan.TryParseExact(parts[1].Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out var end)
                && time >= start && time < end)
                return true;
        }
        return false;
    }
}
