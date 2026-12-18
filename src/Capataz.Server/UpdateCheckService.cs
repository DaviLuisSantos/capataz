using Capataz.Cli.Install;
using Capataz.Core;
using Capataz.Core.Api;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>Last result of the release check. Kept in memory; <c>GET /admin/update/available</c> reads it.</summary>
public sealed class UpdateStatusStore(string current)
{
    private readonly object _lock = new();
    private string? _latest;
    private DateTimeOffset? _checkedAt;
    private string _channel = UpdateOptions.DefaultChannelFor(current);

    public string Current { get; } = current;

    public void Record(string? latest, string channel, DateTimeOffset checkedAt)
    {
        lock (_lock)
        {
            _latest = latest;
            _channel = channel;
            _checkedAt = checkedAt;
        }
    }

    public UpdateAvailability Snapshot(string configuredChannel)
    {
        lock (_lock)
        {
            var channel = _checkedAt is null ? UpdateChannel.Normalize(configuredChannel) : _channel;
            var available = _latest is not null && SemVersion.Compare(_latest, Current) > 0;
            return new UpdateAvailability(Current, _latest, channel, available, _checkedAt);
        }
    }
}

/// <summary>
/// Looks for a newer release a minute after start and every 12 hours while <c>Update:Check</c> is on. It only records
/// what it finds; it never applies an update. A failed check (offline, rate limit) is logged and tried again later.
/// </summary>
public sealed class UpdateCheckService(
    ReleaseFeed feed,
    IOptionsMonitor<CapatazOptions> options,
    UpdateStatusStore store,
    TimeProvider clock,
    ILogger<UpdateCheckService> logger) : BackgroundService
{
    public static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(12);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstDelay, clock, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                await CheckOnceAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(Interval, clock, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One check. Returns false when <c>Update:Check</c> is off or the feed failed.</summary>
    public async Task<bool> CheckOnceAsync(CancellationToken ct)
    {
        var update = options.CurrentValue.Update;
        if (!update.Check)
            return false;
        var channel = UpdateChannel.Normalize(update.Channel);
        try
        {
            var latest = await feed.LatestAsync(channel, ct).ConfigureAwait(false);
            store.Record(latest?.Version, channel, clock.GetUtcNow());
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogDebug(e, "Update check failed.");
            return false;
        }
    }
}
