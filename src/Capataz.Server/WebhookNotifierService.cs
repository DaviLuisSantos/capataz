using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Streaming;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>
/// Subscribes to <see cref="TaskEventHub"/> and sends asynchronous webhook notifications for configured durable events.
/// Failures or slow endpoints are isolated and never affect jobs or tasks.
/// </summary>
public sealed class WebhookNotifierService(
    TaskEventHub hub,
    IOptions<CapatazOptions> options,
    ILogger<WebhookNotifierService> logger,
    HttpClient? httpClient = null) : BackgroundService
{
    private readonly HttpClient _http = httpClient ?? new HttpClient();
    private readonly bool _ownsClient = httpClient is null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var sub = hub.SubscribeAll();
        await foreach (var e in sub.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            if (!e.Durable)
                continue;
            await DispatchAsync(e, stoppingToken).ConfigureAwait(false);
        }
    }

    public async Task DispatchAsync(StreamEvent e, CancellationToken ct)
    {
        var notifiers = options.Value.Notifiers;
        if (notifiers.Count == 0)
            return;

        foreach (var notifier in notifiers)
        {
            if (string.IsNullOrWhiteSpace(notifier.Url))
                continue;
            if (!MatchesEvent(notifier, e.Type))
                continue;

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, notifier.TimeoutSeconds)));
                using var req = new HttpRequestMessage(HttpMethod.Post, notifier.Url);
                foreach (var (k, v) in notifier.Headers)
                    req.Headers.TryAddWithoutValidation(k, v);
                var body = FormatPayload(notifier.Format, e);
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    logger.LogWarning("Webhook '{Name}' returned {StatusCode} for {Type}", notifier.Name, (int)resp.StatusCode, e.Type);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Webhook '{Name}' failed for event {Type}", notifier.Name, e.Type);
            }
        }
    }

    public static bool MatchesEvent(WebhookNotifierOptions notifier, string eventType) =>
        notifier.Events.Count == 0
        || notifier.Events.Any(pat => string.Equals(pat, "*", StringComparison.Ordinal)
            || string.Equals(pat, eventType, StringComparison.OrdinalIgnoreCase));

    public static string FormatPayload(string format, StreamEvent e)
    {
        var fmt = format?.Trim().ToLowerInvariant() ?? "json";
        var jobRef = e.JobId ?? e.TaskId;
        var summary = $"[Capataz] {e.Type} ({jobRef})";
        return fmt switch
        {
            "discord" => JsonSerializer.Serialize(new { content = summary }, CapatazJson.Options),
            "slack" => JsonSerializer.Serialize(new { text = summary }, CapatazJson.Options),
            _ => JsonSerializer.Serialize(new
            {
                id = e.Id,
                taskId = e.TaskId,
                jobId = e.JobId,
                subtaskId = e.SubtaskId,
                type = e.Type,
                occurredAt = e.OccurredAt,
                payload = e.Data,
            }, CapatazJson.Options),
        };
    }

    public override void Dispose()
    {
        if (_ownsClient)
            _http.Dispose();
        base.Dispose();
    }
}
