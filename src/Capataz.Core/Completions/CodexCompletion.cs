using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Completions;

/// <summary>
/// Codex in the read-only sandbox: a turn on the shared `codex app-server` when there is one, otherwise (or with
/// <see cref="TextCompletionRequest.OwnProcess"/> or images) one `codex exec`.
/// </summary>
public sealed class CodexCompletion(
    string configured, ModelPrice? price, TimeProvider time, CodexAppServerClient? appServer = null) : ITextCompletion
{
    public string Name => "codex";

    public bool IsAvailable => Unavailable(null) is null;

    public string? Unavailable(string? executable) => appServer is not null ? null : CliCompletion.Missing(executable, configured);

    public bool AcceptsImages => true;

    public static IReadOnlyList<string> Arguments(
        string schemaPath, string outputPath, string folder, string? model, IReadOnlyList<CompletionImage>? images = null)
    {
        List<string> args = ["exec"];
        // -i takes several values: it comes first so that an option ends it, never the final "-".
        foreach (var image in images ?? [])
            args.AddRange(["-i", image.Path]);
        args.AddRange(
        [
            "--json", "-s", "read-only", "--skip-git-repo-check", "--ephemeral",
            "--output-schema", schemaPath, "-o", outputPath, "-C", folder,
        ]);
        if (!string.IsNullOrWhiteSpace(model)) args.AddRange(["-m", model]);
        args.Add("-");
        return args;
    }

    public Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        var images = request.Images ?? [];
        if (images.FirstOrDefault(i => !File.Exists(i.Path)) is { } absent)
            return Task.FromResult(TextCompletionResult.Skipped($"image '{absent.Path}' was not found"));

        return appServer is not null && !request.OwnProcess && images.Count == 0
            ? TurnAsync(appServer, request, ct)
            : ExecAsync(request, ct);
    }

    private async Task<TextCompletionResult> TurnAsync(
        CodexAppServerClient client, TextCompletionRequest request, CancellationToken ct)
    {
        var settings = string.IsNullOrWhiteSpace(request.Model) ? null : new WorkerSettings(request.Model);
        var turn = await client.RunTurnAsync(
            CliCompletion.Folder(request), JsonText.WithSchema(request.Prompt, request.JsonSchema), readOnly: true, settings,
            _ => ValueTask.CompletedTask, request.Timeout, ct).ConfigureAwait(false);

        var error = CliCompletion.Interrupted(turn.TimedOut, turn.Cancelled, request.Timeout)
            ?? (turn.Completed ? null : turn.Error ?? "turn failed");
        return Result(error is null ? turn.FinalMessage : null, error, turn.Tokens, request, turn.Duration);
    }

    private async Task<TextCompletionResult> ExecAsync(TextCompletionRequest request, CancellationToken ct)
    {
        var exe = CliCompletion.Resolve(request, configured, out var missing);
        if (exe is null)
            return TextCompletionResult.Skipped(missing);

        var id = Guid.NewGuid().ToString("N");
        var schemaPath = Path.Combine(Path.GetTempPath(), $"capataz-completion-schema-{id}.json");
        var outputPath = Path.Combine(Path.GetTempPath(), $"capataz-completion-out-{id}.json");
        try
        {
            await File.WriteAllTextAsync(schemaPath, request.JsonSchema, ct).ConfigureAwait(false);
            var folder = CliCompletion.Folder(request);
            var acc = new CodexRunAccumulator();
            var run = await CliCompletion.RunAsync(
                exe, Arguments(schemaPath, outputPath, folder, request.Model, request.Images), folder, request.Prompt,
                acc.Add, request.Timeout, ct, WorkerEnvironment.Overrides(CodexWorker.KeyVariables, folder))
                .ConfigureAwait(false);

            var error = CliCompletion.Interrupted(run.TimedOut, run.Cancelled, request.Timeout)
                ?? (run.ExitCode != 0 ? $"exit {run.ExitCode}" : null);
            var answer = error is not null ? null
                : File.Exists(outputPath) ? await File.ReadAllTextAsync(outputPath, ct).ConfigureAwait(false)
                : acc.FinalMessage;
            return Result(answer, error, acc.Usage, request, run.Duration);
        }
        finally
        {
            try { File.Delete(schemaPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { File.Delete(outputPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private TextCompletionResult Result(
        string? answer, string? error, TokenUsage? usage, TextCompletionRequest request, TimeSpan duration)
    {
        decimal? cost = usage is null || price is null
            ? null
            : PriceCalculator.Cost(price, usage.CachedInputTokens, Math.Max(0, usage.InputTokens - usage.CachedInputTokens),
                usage.OutputTokens, time.GetUtcNow());
        return TextCompletionResult.FromAnswer(answer, error, usage, cost, request.Model, (long)duration.TotalMilliseconds);
    }
}
