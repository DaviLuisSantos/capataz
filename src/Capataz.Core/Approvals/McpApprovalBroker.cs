using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;

namespace Capataz.Core.Approvals;

/// <summary>The user's answer to one request. <paramref name="Message"/> is what the model reads when it is a no.</summary>
public sealed record McpApprovalAnswer(bool Allow, string? Message = null);

public enum McpDecideStatus { Ok, NotPending }

/// <summary>
/// Holds the MCP tool calls that wait for the user. A run opens a <see cref="McpApprovalRun"/> and gets a secret token;
/// the CLI of the worker sends that token with every request, so a request only reaches the job it belongs to.
/// Anything that goes wrong is a refusal: no answer in time, an unknown token, an input too long to be read.
/// </summary>
public sealed class McpApprovalBroker(IEventStore store, TimeProvider time)
{
    /// <summary>The path of the approval server inside Capataz.</summary>
    public const string Path = "/mcp-approval";

    /// <summary>How long a request waits for the user before it is refused.</summary>
    public static readonly TimeSpan WaitLimit = TimeSpan.FromMinutes(10);

    /// <summary>Time limit of a run that may ask: the waiting counts against it.</summary>
    public const int RunTimeoutSeconds = 3600;

    /// <summary>A longer input is refused: the user would not be able to review it.</summary>
    public const int MaxInputChars = 20_000;

    private static readonly JsonSerializerOptions Readable = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed record Pending(string JobId, TaskCompletionSource<McpApprovalAnswer> Answer);

    private readonly ConcurrentDictionary<string, string> _jobByToken = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);

    /// <summary>Opens the approvals of one worker run; dispose it when the run ends.</summary>
    public McpApprovalRun Begin(string jobId)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _jobByToken[token] = jobId;
        // Removed only while it still points at this job: a later run may have adopted the secret meanwhile.
        return new McpApprovalRun(token, () => _jobByToken.TryRemove(new KeyValuePair<string, string>(token, jobId)));
    }

    /// <summary>
    /// Sends the requests made with <paramref name="token"/> (the secret of an earlier run, kept by a live process) to
    /// <paramref name="jobId"/> until the handle is disposed.
    /// </summary>
    public IDisposable Adopt(string token, string jobId)
    {
        _jobByToken[token] = jobId;
        return new McpApprovalRun(token, () => _jobByToken.TryRemove(new KeyValuePair<string, string>(token, jobId)));
    }

    /// <summary>What a worker needs to send the requests of <paramref name="run"/> here.</summary>
    public McpApprovalEndpoint EndpointFor(McpApprovalRun run, string jobId, int port) =>
        new($"http://127.0.0.1:{port}{Path}", run.Token, token => Adopt(token, jobId));

    public bool IsKnown(string token) => _jobByToken.ContainsKey(token);

    /// <summary>Records the request, waits for the user and returns the answer.</summary>
    public async Task<McpApprovalAnswer> RequestAsync(string token, string toolName, JsonElement input, CancellationToken ct)
    {
        if (!_jobByToken.TryGetValue(token, out var jobId))
            return new McpApprovalAnswer(false, "Esta execução não pode pedir aprovação.");

        var text = JsonSerializer.Serialize(input, Readable);
        if (text.Length > MaxInputChars)
            return new McpApprovalAnswer(false, "Recusado: o conteúdo é grande demais para o usuário revisar. Divida em partes menores.");

        var id = Guid.CreateVersion7().ToString("N");
        var (server, tool) = McpAccess.Split(toolName);
        var pending = new Pending(jobId, new TaskCompletionSource<McpApprovalAnswer>(TaskCreationOptions.RunContinuationsAsynchronously));
        _pending[id] = pending;
        try
        {
            await store.AppendAsync(jobId, JobEventTypes.ApprovalRequested,
                new ApprovalRequested(id, server, tool, text), new EventScope(jobId, null), ct).ConfigureAwait(false);

            McpApprovalAnswer answer;
            try
            {
                answer = await pending.Answer.Task.WaitAsync(WaitLimit, time, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Whoever removes the entry decides: an answer given at this very moment wins.
                answer = _pending.TryRemove(id, out _)
                    ? new McpApprovalAnswer(false, "O usuário não respondeu a tempo. Não tente de novo; avise que a ação não foi feita.")
                    : await pending.Answer.Task.ConfigureAwait(false);
            }

            // Recorded before the tool may run.
            await store.AppendAsync(jobId, JobEventTypes.ApprovalDecided,
                new ApprovalDecided(id, server, tool, answer.Allow, answer.Message),
                new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
            return answer;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>The user's decision. Only the first one counts.</summary>
    public McpDecideStatus Decide(string jobId, string approvalId, bool allow)
    {
        if (!_pending.TryGetValue(approvalId, out var pending) || pending.JobId != jobId
            || !_pending.TryRemove(approvalId, out _))
            return McpDecideStatus.NotPending;
        pending.Answer.TrySetResult(allow
            ? new McpApprovalAnswer(true)
            : new McpApprovalAnswer(false, "O usuário recusou esta ação. Não tente de novo; siga sem ela."));
        return McpDecideStatus.Ok;
    }
}

/// <summary>The approvals of one worker run. <see cref="Token"/> stops working when it is disposed.</summary>
public sealed class McpApprovalRun(string token, Action close) : IDisposable
{
    public string Token => token;

    public void Dispose() => close();
}
