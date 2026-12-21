using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class ClaudeCatalogTests
{
    private sealed class Fake(string name) : IWorker
    {
        public string Name => name;

        public Task<WorkerResult> RunAsync(string workingDirectory, string prompt, TimeSpan timeLimit,
            Func<OutputLine, ValueTask> onProgress, CancellationToken cancellationToken, WorkerSettings? settings = null) =>
            throw new NotSupportedException();
    }

    private static WorkerCatalog Catalog() =>
        Build.WorkerCatalog(new WorkerRegistry([new Fake("claude"), new Fake("codex")]), Options.Create(new CapatazOptions()), null, null);

    [Fact]
    public void ClaudeHasHaikuSonnetAndOpus() =>
        Assert.Equal(["haiku", "sonnet", "opus"], Catalog().Get("claude").Models);

    [Fact]
    public void ClaudeHasFiveEfforts() =>
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], Catalog().Get("claude").Efforts);

    [Fact]
    public void CodexKeepsLowToHigh() =>
        Assert.Equal(["low", "medium", "high"], Catalog().Get("codex").Efforts);
}
