namespace Capataz.Cli;

public static class CliApp
{
    /// <summary>Returned by <see cref="RunAsync"/> for <c>serve</c>: the host (Program) should run the server itself.</summary>
    public const int RunServerExitCode = CliRunner.RunServerExitCode;

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        // Ctrl+C stops following a job instead of killing the process mid-write; the job keeps running server-side.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            return await new CliRunner(stdout, stderr, handler).RunAsync(args, cts.Token).ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }
}
