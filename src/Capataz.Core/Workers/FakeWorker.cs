using System.Diagnostics;
using System.Text.Json;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

public sealed class FakeWorkerOptions
{
    public string Name { get; set; } = "fake";
    public string FileName { get; set; } = "FAKE_WORKER.txt";
    /// <summary>Simulated work time; honours the time limit and cancellation.</summary>
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;
    /// <summary>File content to write; null = the default text (see <see cref="FakeWorker.Content"/>).</summary>
    public string? Content { get; set; }
    public bool MakeChanges { get; set; } = true;
    public int ExitCode { get; set; }
    /// <summary>Reports that the step limit stopped the run (after writing the file when <see cref="MakeChanges"/>).</summary>
    public bool StepLimitHit { get; set; }
    /// <summary>Simulates a timeout after writing the file when <see cref="MakeChanges"/> is true.</summary>
    public bool TimedOut { get; set; }
    /// <summary>The final message to report; null = the default text for the outcome.</summary>
    public string? FinalMessage { get; set; }
    /// <summary>Reports a failure the way a CLI whose session ended on a denied permission does (after writing the file).</summary>
    public string? FailureReason { get; set; }
    /// <summary>Stderr tail to report, as a CLI that failed with an error does.</summary>
    public string? ErrorTail { get; set; }
}

/// <summary>In-process worker for tests: writes one deterministic file and finishes.</summary>
public sealed class FakeWorker(FakeWorkerOptions options) : IWorker
{
    public FakeWorker() : this(new FakeWorkerOptions()) { }

    public string Name => options.Name;

    public async Task<WorkerResult> RunAsync(
        string workingDirectory,
        string prompt,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken,
        WorkerSettings? settings = null)
    {
        var sw = Stopwatch.StartNew();
        await Emit(onProgress, new { type = "fake.started" });

        using var timeout = new CancellationTokenSource(timeLimit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            if (options.Delay > TimeSpan.Zero)
                await Task.Delay(options.Delay, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var cancelled = cancellationToken.IsCancellationRequested;
            return new WorkerResult(-1, null, null, TimedOut: !cancelled, Cancelled: cancelled, sw.Elapsed);
        }

        if (options.MakeChanges)
        {
            var path = Path.Combine(workingDirectory, options.FileName);
            await File.WriteAllTextAsync(path, options.Content ?? Content(prompt), CancellationToken.None).ConfigureAwait(false);
            await Emit(onProgress, new { type = "fake.file_written", path = options.FileName });
        }

        var usage = new TokenUsage(10, 0, 0, 5, 0);
        await Emit(onProgress, new { type = "turn.completed", usage = new { input_tokens = 10, output_tokens = 5 } });
        if (options.StepLimitHit)
            return new WorkerResult(-1, usage, options.FinalMessage ?? "step limit reached", false, false, sw.Elapsed, StepLimitHit: true);
        if (options.TimedOut)
            return new WorkerResult(-1, usage, options.FinalMessage, TimedOut: true, Cancelled: false, sw.Elapsed);
        var message = options.FinalMessage ?? (options.MakeChanges ? $"Wrote {options.FileName}." : "Nothing to do.");
        return new WorkerResult(options.ExitCode, usage, message, false, false, sw.Elapsed,
            ErrorTail: options.ErrorTail, FailureReason: options.FailureReason);
    }

    public static string Content(string prompt) => $"Written by FakeWorker.\nPrompt: {prompt}\n";

    private static ValueTask Emit(Func<OutputLine, ValueTask> onProgress, object payload) =>
        onProgress(new OutputLine(OutputStream.StdOut, JsonSerializer.Serialize(payload)));
}
