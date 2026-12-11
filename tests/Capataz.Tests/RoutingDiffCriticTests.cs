using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The reviewer asks the multidimensional selector (Review action): shadow records, active reorders.</summary>
public class RoutingDiffCriticTests
{
    private const string ReviewJson = "{\"approved\":true,\"summary\":\"ok\",\"findings\":[]}";
    private const string Diff = "diff --git a/a.cs b/a.cs\n--- a/a.cs\n+++ b/a.cs\n@@ -1 +1 @@\n-x\n+y\n";

    private sealed class FakeCatalog(params string[] names) : IWorkerCatalog
    {
        public IReadOnlyList<WorkerEntry> All { get; } = names.Select(Entry).ToList();
        public WorkerEntry Get(string name) => Entry(name);
        public Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct, int? promptTokens = null) =>
            Task.FromResult(new Eligibility(All, []));
        private static WorkerEntry Entry(string n) =>
            new(n, n, WorkerBilling.Subscription, false, false, [], [], 50, null, false, false, false, false);
    }

    private sealed class FakeSelector(string provider) : IRouteSelector
    {
        public List<RouteSelectionRequest> Requests { get; } = [];
        public Task<RouteSelectionResult> SelectAsync(RouteSelectionRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            var entry = new WorkerEntry(provider, provider, WorkerBilling.Subscription, false, false, [], [], 50, null, false, false, false, false);
            return Task.FromResult(new RouteSelectionResult(true, new RouteCandidate(provider, null, null, entry, null), "test", [], []));
        }
    }

    private sealed class FakeSink : IRouteShadowSink
    {
        public List<RouteShadowComparison> Items { get; } = [];
        public Task RecordAsync(RouteShadowComparison comparison, CancellationToken ct)
        {
            Items.Add(comparison);
            return Task.CompletedTask;
        }
    }

    private static async Task<string> WriteFakeAsync(TempDir dir)
    {
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.txt"), ReviewJson);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-cli.cmd");
            await File.WriteAllTextAsync(exe, "@echo off\r\nmore > nul\r\ntype \"%~dp0out.txt\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-cli.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\ncat > /dev/null\ncat \"$(dirname \"$0\")/out.txt\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return exe;
    }

    private static CapatazOptions Options(string exe, string mode)
    {
        var o = new CapatazOptions();
        o.Critic.Provider = "claude";
        o.Critic.FallbackProvider = "dsh";
        o.Critic.Executable = exe;
        o.Critic.TimeoutSeconds = 30;
        o.Router.Multidimensional.Mode = mode;
        return o;
    }

    private static CriticRequest Request(string repo) => new(repo, "change x to y", Diff, "codex");

    [Fact]
    public async Task Legacy_mode_never_calls_the_selector()
    {
        using var dir = new TempDir("capataz-critic-route");
        var selector = new FakeSelector("dsh");
        var critic = new DiffCritic(Microsoft.Extensions.Options.Options.Create(Options(await WriteFakeAsync(dir), "legacy")),
            selector: selector, catalog: new FakeCatalog("claude", "dsh"));

        var review = await critic.ReviewAsync(Request(dir.Path), CancellationToken.None);

        Assert.NotNull(review);
        Assert.Equal("claude", review.Provider);
        Assert.Empty(selector.Requests);
    }

    [Fact]
    public async Task Shadow_records_the_comparison_and_keeps_the_legacy_reviewer()
    {
        using var dir = new TempDir("capataz-critic-route");
        var selector = new FakeSelector("dsh");
        var sink = new FakeSink();
        var critic = new DiffCritic(Microsoft.Extensions.Options.Options.Create(Options(await WriteFakeAsync(dir), "shadow")),
            selector: selector, shadowSink: sink, catalog: new FakeCatalog("claude", "dsh"));

        var review = await critic.ReviewAsync(Request(dir.Path), CancellationToken.None);

        Assert.NotNull(review);
        Assert.Equal("claude", review.Provider);
        var req = Assert.Single(selector.Requests);
        Assert.Equal(RouteAction.Review, req.Action);
        Assert.Equal(["claude", "dsh"], req.Candidates);
        Assert.False(string.IsNullOrEmpty(req.AuthorModelFamily));
        var item = Assert.Single(sink.Items);
        Assert.Equal("claude", item.LegacyWorker);
        Assert.Equal("dsh", item.SelectedWorker);
        Assert.False(item.Applied);
    }

    [Fact]
    public async Task Active_uses_the_selected_reviewer()
    {
        using var dir = new TempDir("capataz-critic-route");
        // Legacy would pick dsh (the primary); the selector picks claude, which the fake CLI can answer for.
        var o = Options(await WriteFakeAsync(dir), "active");
        o.Critic.Provider = "dsh";
        o.Critic.FallbackProvider = "claude";
        var critic = new DiffCritic(Microsoft.Extensions.Options.Options.Create(o),
            selector: new FakeSelector("claude"), shadowSink: new FakeSink(), catalog: new FakeCatalog("claude", "dsh"));

        var review = await critic.ReviewAsync(Request(dir.Path), CancellationToken.None);

        Assert.NotNull(review);
        Assert.Equal("claude", review.Provider);
    }

    [Fact]
    public async Task Without_catalog_the_selector_is_ignored()
    {
        using var dir = new TempDir("capataz-critic-route");
        var selector = new FakeSelector("dsh");
        var critic = new DiffCritic(Microsoft.Extensions.Options.Options.Create(Options(await WriteFakeAsync(dir), "active")),
            selector: selector);

        var review = await critic.ReviewAsync(Request(dir.Path), CancellationToken.None);

        Assert.NotNull(review);
        Assert.Equal("claude", review.Provider);
        Assert.Empty(selector.Requests);
    }
}
