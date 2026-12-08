using System.Net;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Streaming;
using Capataz.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class WebhookNotifierTests
{
    [Fact]
    public async Task Dispatches_matching_durable_events_with_formatted_payloads_and_isolates_errors()
    {
        var sent = new List<(string Url, string Body)>();
        var handler = new CaptureHandler(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            lock (sent) sent.Add((req.RequestUri!.ToString(), body));
            return req.RequestUri!.Host == "broken.local"
                ? throw new HttpRequestException("connection refused")
                : new HttpResponseMessage(HttpStatusCode.OK);
        });

        var options = Options.Create(new CapatazOptions
        {
            Notifiers =
            [
                new WebhookNotifierOptions { Name = "json-hook", Url = "http://ok.local/json", Format = "json", Events = ["job.completed"] },
                new WebhookNotifierOptions { Name = "discord-hook", Url = "http://ok.local/discord", Format = "discord", Events = ["job.completed"] },
                new WebhookNotifierOptions { Name = "slack-hook", Url = "http://ok.local/slack", Format = "slack", Events = ["job.completed"] },
                new WebhookNotifierOptions { Name = "broken-hook", Url = "http://broken.local/fail", Format = "json", Events = ["job.completed"] },
            ],
        });

        using var http = new HttpClient(handler);
        var hub = new TaskEventHub();
        var service = new WebhookNotifierService(hub, options, NullLogger<WebhookNotifierService>.Instance, http);

        var ev = new StreamEvent("job-1", 5, "job.completed", DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new { ok = true }), JobId: "job-1", Id: 5);

        await service.DispatchAsync(ev, CancellationToken.None);

        Assert.Equal(4, sent.Count);
        Assert.Contains("\"type\":\"job.completed\"", sent[0].Body);
        Assert.Contains("\"content\":\"[Capataz] job.completed (job-1)\"", sent[1].Body);
        Assert.Contains("\"text\":\"[Capataz] job.completed (job-1)\"", sent[2].Body);
    }

    [Fact]
    public async Task TaskEventHub_SubscribeAll_receives_all_published_events()
    {
        var hub = new TaskEventHub();
        using var sub = hub.SubscribeAll();
        var ev = new StreamEvent("task-1", 1, "job.failed", DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(new { }));

        hub.Publish(ev);

        var read = await sub.Reader.ReadAsync();
        Assert.Equal("job.failed", read.Type);
        Assert.Equal("task-1", read.TaskId);
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => fn(request);
    }
}
