using Capataz.Core;
using Capataz.Core.Fleet;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>
/// Sends the usage data to the central installation every <c>Fleet:IntervalSeconds</c> while <c>Fleet:Hub</c> is set. With
/// it out of reach the jobs go on as always; the attempts get further apart and what is pending goes when it is back.
/// </summary>
public sealed class FleetSendService(
    FleetOutbox outbox, Installation installation, IOptions<CapatazOptions> options, TimeProvider time, ILogger<FleetSendService> logger)
    : BackgroundService
{
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(15);

    // No redirects: the token goes to the configured address and nowhere else.
    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };
    private volatile FleetSendState? _state;

    /// <summary>Null when this installation sends nothing.</summary>
    public FleetSendState? State => _state;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var fleet = options.Value.Fleet;
        if (string.IsNullOrWhiteSpace(fleet.Hub))
            return;
        var shown = fleet.Hub.Trim();
        if (FleetSender.ParseHub(fleet.Hub) is not { } hub || string.IsNullOrWhiteSpace(fleet.Token))
        {
            var problem = string.IsNullOrWhiteSpace(fleet.Token) ? "Fleet:Token is empty" : "Fleet:Hub is not an http or https address";
            _state = new FleetSendState(shown, null, problem);
            logger.LogWarning("Usage data is not sent to {Hub}: {Problem}", shown, problem);
            return;
        }

        var sender = new FleetSender(outbox, _http, installation, hub, fleet.Token.Trim());
        _state = new FleetSendState(shown, null, null);
        var every = TimeSpan.FromSeconds(Math.Max(5, fleet.IntervalSeconds));
        var wait = every;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var before = _state;
                try
                {
                    var sent = await sender.SendPendingAsync(stoppingToken).ConfigureAwait(false);
                    _state = new FleetSendState(shown, time.GetUtcNow(), null);
                    wait = every;
                    if (before.Error is not null || before.LastSuccessAt is null)
                        logger.LogInformation("Sending usage data to {Hub}: {Count} events went now", shown, sent);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _state = before with { Error = ex.Message };
                    wait = wait * 2 < MaxWait ? wait * 2 : MaxWait;
                    // Once per outage: a central installation that is off all night is normal.
                    if (before.Error is null)
                        logger.LogWarning("Could not send usage data to {Hub}: {Error}. It goes when the central installation answers.", shown, ex.Message);
                }
                await Task.Delay(wait, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
