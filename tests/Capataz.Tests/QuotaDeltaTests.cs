using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;

namespace Capataz.Tests;

/// <summary>The per-call quota delta kept on worker.finished for later calibration.</summary>
public class QuotaDeltaTests
{
    private static RateLimitSnapshot Snap(double five, double seven, DateTimeOffset at) => new("claude", five, seven, null, null, at);

    [Fact]
    public void A_call_keeps_the_reading_before_it_and_its_own_last_one()
    {
        var telemetry = new RateLimitTelemetry();
        var t0 = DateTimeOffset.UnixEpoch.AddDays(1);
        telemetry.Report(Snap(0.10, 0.50, t0));

        using var call = telemetry.BeginCall("claude");
        Assert.Null(call.Delta);
        call.Report(Snap(0.12, 0.51, t0.AddMinutes(1)));
        call.Report(Snap(0.15, 0.52, t0.AddMinutes(2)));

        var d = call.Delta!;
        Assert.Equal((0.10, 0.15, 0.50, 0.52, t0, t0.AddMinutes(2), 0),
            (d.FiveHourBefore, d.FiveHourAfter, d.SevenDayBefore, d.SevenDayAfter, d.BeforeAt, d.AfterAt, d.Concurrent));
        Assert.Equal(0.15, telemetry.Latest("claude")?.FiveHourUtilization);
    }

    [Fact]
    public void Overlapping_calls_are_counted_and_released()
    {
        var telemetry = new RateLimitTelemetry();
        var at = DateTimeOffset.UnixEpoch;

        var first = telemetry.BeginCall("claude");
        using (var second = telemetry.BeginCall("claude"))
        {
            first.Report(Snap(0.2, 0.2, at));
            second.Report(Snap(0.3, 0.3, at));
            Assert.Equal(1, first.Delta!.Concurrent);
            Assert.Equal(1, second.Delta!.Concurrent);
        }
        first.Dispose();
        first.Dispose(); // idempotent

        using var alone = telemetry.BeginCall("claude");
        alone.Report(Snap(0.4, 0.4, at));
        Assert.Equal(0, alone.Delta!.Concurrent);
    }

    [Fact]
    public void Worker_finished_stays_backward_compatible()
    {
        var old = JsonSerializer.SerializeToElement(new WorkerFinished(0, null, 10, false, false, "ok"), CapatazJson.Options);
        Assert.False(old.TryGetProperty("quota", out _));

        var legacy = JsonSerializer.Deserialize<WorkerFinished>("""{"exitCode":0,"durationMs":5,"timedOut":false,"cancelled":false}""", CapatazJson.Options)!;
        Assert.Null(legacy.Quota);

        var delta = new QuotaDelta("claude", 0.1, 0.2, null, 0.3, null, DateTimeOffset.UnixEpoch, 2);
        var json = JsonSerializer.Serialize(new WorkerFinished(0, null, 10, false, false, "ok", Quota: delta), CapatazJson.Options);
        Assert.Contains("\"quota\":{\"source\":\"claude\",\"fiveHourBefore\":0.1,\"fiveHourAfter\":0.2,\"sevenDayAfter\":0.3", json);
        Assert.Equal(delta, JsonSerializer.Deserialize<WorkerFinished>(json, CapatazJson.Options)!.Quota);
    }
}
