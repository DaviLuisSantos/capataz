using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class ColdPreparationLatencyTests
{
    [Fact]
    public void The_executable_is_not_searched_again_within_60_seconds()
    {
        var time = new MutableTime(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
        var scans = 0;
        var lookup = new ExecutableLookup(time, name =>
        {
            scans++;
            return name == "present" ? "/bin/present" : null;
        });

        Assert.Equal("/bin/present", lookup.Resolve("present"));
        Assert.Null(lookup.Resolve("absent"));
        time.Now = time.Now.AddSeconds(59);
        Assert.Equal("/bin/present", lookup.Resolve("present"));
        Assert.Null(lookup.Resolve("absent"));
        Assert.Equal(2, scans);

        time.Now = time.Now.AddSeconds(1);
        Assert.Equal("/bin/present", lookup.Resolve("present"));
        Assert.Equal(3, scans);
    }

    private sealed class SlowBalance : IWorkerBalance
    {
        public async Task<BalanceState> CheckAsync(string worker, CancellationToken ct)
        {
            // The first worker finishes last: the order must not follow completion.
            await Task.Yield();
            return worker == "codex" ? BalanceState.Empty : BalanceState.Unknown;
        }
    }

    [Fact]
    public async Task Eligibility_keeps_the_candidate_order_and_the_exclusions()
    {
        var registry = new WorkerRegistry(new[] { "dsh", "codex", "claude" }
            .Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n })));
        var catalog = Build.WorkerCatalog(registry, Options.Create(new CapatazOptions()), balance: new SlowBalance());

        var result = await catalog.EligibleAsync(["claude", "codex", "missing", "dsh"], false, CancellationToken.None);

        Assert.Equal(["claude", "dsh"], result.Eligible.Select(e => e.Name));
        Assert.Equal(
            [("codex", WorkerExclusions.NoBalance), ("missing", WorkerExclusions.NotRegistered)],
            result.Excluded.Select(x => (x.Name, x.Reason)));
    }
}
