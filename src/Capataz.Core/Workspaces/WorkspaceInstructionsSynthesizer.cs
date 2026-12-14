using System.Text;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Workspaces;

/// <summary>
/// Synthesizes living project instructions from workspace context, recent memories, and job history.
/// Follows the same provider-fallback pattern as RepoMemoryConsolidator.
/// </summary>
public sealed class WorkspaceInstructionsSynthesizer(
    IWorkspaceStore workspaces,
    IEventStore store,
    IRepoMemoryStore? memory,
    IOptions<CapatazOptions> options,
    TimeProvider time,
    IOllamaClient? ollama = null,
    IOpenRouterClient? openRouter = null,
    IGeminiClient? gemini = null)
{
    // We need a common interface for chat with JSON schema
    private interface ILlmWithSchema
    {
        bool IsAvailable { get; }
        Task<string?> ChatWithSchemaAsync(string prompt, string schema, TimeSpan timeout, CancellationToken ct);
    }

    private sealed class OllamaWrapper(IOllamaClient client) : ILlmWithSchema
    {
        public bool IsAvailable => client.IsEnabled;
        public async Task<string?> ChatWithSchemaAsync(string prompt, string schema, TimeSpan timeout, CancellationToken ct)
        {
            var result = await client.ChatAsync(prompt, schema, timeout, ct, think: false).ConfigureAwait(false);
            return result.Content;
        }
    }

    private sealed class OpenRouterWrapper(IOpenRouterClient client) : ILlmWithSchema
    {
        public bool IsAvailable => client.IsEnabled;
        public async Task<string?> ChatWithSchemaAsync(string prompt, string schema, TimeSpan timeout, CancellationToken ct)
        {
            var result = await client.ChatAsync(prompt, schema, timeout, ct).ConfigureAwait(false);
            return result.Content;
        }
    }

    private sealed class GeminiWrapper(IGeminiClient client) : ILlmWithSchema
    {
        public bool IsAvailable => client.IsAvailable;
        public async Task<string?> ChatWithSchemaAsync(string prompt, string schema, TimeSpan timeout, CancellationToken ct)
        {
            var result = await client.GenerateAsync(prompt, schema, timeout, ct).ConfigureAwait(false);
            return result.Content;
        }
    }

    private const int MaxFiles = 10;
    private const int MaxFindings = 3;
    private const int MaxMessageLength = 200;
    private const int MaxRecentJobs = 10;

    private static readonly string InstructionsSchema = JsonSerializer.Serialize(new
    {
        type = "object",
        additionalProperties = false,
        properties = new Dictionary<string, object>
        {
            ["updated"] = new { type = "boolean" },
            ["instructions"] = new { type = new[] { "string", "null" } },
            ["reason"] = new { type = new[] { "string", "null" } },
        },
        required = new[] { "updated", "instructions", "reason" },
    });

    public async Task<InstructionsRefreshResult?> RefreshAsync(string workspaceId, bool forceApply = false, CancellationToken ct = default)
    {
        var detail = await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
        if (detail is null)
            return null;

        var workspace = detail.Workspace;
        var contextItems = detail.ContextItems;

        // Collect context from workspace instructions + context items
        var contextSb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(workspace.Instructions))
        {
            contextSb.AppendLine("=== Current Project Instructions ===");
            contextSb.AppendLine(workspace.Instructions);
            contextSb.AppendLine();
        }

        if (contextItems.Count > 0)
        {
            contextSb.AppendLine("=== Workspace Context Items ===");
            foreach (var item in contextItems.Take(MaxFiles))
            {
                contextSb.AppendLine($"[{item.Kind}] {item.Label}: {Truncate(item.Value, MaxMessageLength)}");
            }
            contextSb.AppendLine();
        }

        // Collect recent repo memories for this workspace (using RelevantAsync with empty prompt to get recent)
        if (memory is not null)
        {
            var repoKey = !string.IsNullOrWhiteSpace(workspace.RepoPath)
                ? ArmStatistics.RepoKey(workspace.RepoPath)
                : null;

            if (!string.IsNullOrEmpty(repoKey))
            {
                var now = time.GetUtcNow();
                var memories = await memory.RelevantAsync(repoKey, "", [], MaxFindings, now, workspaceId, workspace.MemoryMode, ct).ConfigureAwait(false);
                if (memories.Count > 0)
                {
                    contextSb.AppendLine("=== Recent Repository Lessons ===");
                    foreach (var mem in memories)
                    {
                        contextSb.AppendLine($"[{mem.Polarity}] {mem.Text} (files: {string.Join(", ", mem.Files)})");
                    }
                    contextSb.AppendLine();
                }
            }
        }

        // Collect last 10 jobs in this workspace
        var jobSummaries = await GetRecentJobSummariesAsync(workspaceId, MaxRecentJobs, ct).ConfigureAwait(false);
        if (jobSummaries.Count > 0)
        {
            contextSb.AppendLine("=== Recent Job Summaries ===");
            foreach (var job in jobSummaries)
            {
                contextSb.AppendLine($"- {job}");
            }
            contextSb.AppendLine();
        }

        // If we have no context at all, don't try to synthesize
        if (contextSb.Length == 0)
        {
            // Reset counter since there's nothing to learn
            await workspaces.IncrementCompletedJobsAsync(workspaceId, ct).ConfigureAwait(false);
            return new InstructionsRefreshResult(false, false, null, "No context available for synthesis", "none", detail);
        }

        // Try each provider in order
        foreach (var provider in options.Value.Memory.EffectiveProviders)
        {
            var enabled = provider switch
            {
                "openrouter" => openRouter is { IsEnabled: true },
                "gemini" => gemini is { IsAvailable: true },
                "ollama" => ollama is { IsEnabled: true },
                _ => false
            };

            if (!enabled)
                continue;

            var synthesized = await TrySynthesizeAsync(
                provider,
                contextSb.ToString(),
                workspace.Instructions,
                options.Value.Workspaces.MaxInstructionsChars,
                ct).ConfigureAwait(false);

            if (synthesized is null)
                continue;

            var (updated, instructions, reason) = synthesized.Value;

            if (!updated || string.IsNullOrWhiteSpace(instructions))
            {
                // Reset counter since LLM said no update needed
                await workspaces.IncrementCompletedJobsAsync(workspaceId, ct).ConfigureAwait(false);
                return new InstructionsRefreshResult(false, false, null, reason ?? "No relevant updates found", provider, detail);
            }

            // Apply or save pending based on mode
            var applyNow = forceApply || string.Equals(workspace.InstructionsMode, WorkspaceInstructionsModes.Auto, StringComparison.OrdinalIgnoreCase);
            WorkspaceDetail? updatedDetail;
            if (applyNow)
            {
                updatedDetail = await workspaces.ApplyInstructionsAsync(workspaceId, instructions!, reason, true, ct).ConfigureAwait(false);
                return new InstructionsRefreshResult(true, true, instructions, reason, provider, updatedDetail!);
            }
            else
            {
                updatedDetail = await workspaces.SavePendingInstructionsAsync(workspaceId, instructions!, reason, ct).ConfigureAwait(false);
                return new InstructionsRefreshResult(true, false, instructions, reason, provider, updatedDetail!);
            }
        }

        // Fallback: deterministic template (no LLM available)
        var fallbackResult = GenerateFallbackInstructions(workspace, contextItems);
        if (!fallbackResult.Updated || string.IsNullOrWhiteSpace(fallbackResult.Instructions))
        {
            await workspaces.IncrementCompletedJobsAsync(workspaceId, ct).ConfigureAwait(false);
            return new InstructionsRefreshResult(false, false, null, fallbackResult.Reason ?? "No relevant updates found", "template", detail);
        }

        var applyFallback = forceApply || string.Equals(workspace.InstructionsMode, WorkspaceInstructionsModes.Auto, StringComparison.OrdinalIgnoreCase);
        WorkspaceDetail? fallbackDetail;
        if (applyFallback)
        {
            fallbackDetail = await workspaces.ApplyInstructionsAsync(workspaceId, fallbackResult.Instructions!, fallbackResult.Reason, true, ct).ConfigureAwait(false);
            return new InstructionsRefreshResult(true, true, fallbackResult.Instructions, fallbackResult.Reason, "template", fallbackDetail!);
        }
        else
        {
            fallbackDetail = await workspaces.SavePendingInstructionsAsync(workspaceId, fallbackResult.Instructions!, fallbackResult.Reason, ct).ConfigureAwait(false);
            return new InstructionsRefreshResult(true, false, fallbackResult.Instructions, fallbackResult.Reason, "template", fallbackDetail!);
        }
    }

    private async Task<(bool Updated, string? Instructions, string? Reason)?> TrySynthesizeAsync(
        string provider,
        string context,
        string? currentInstructions,
        int maxChars,
        CancellationToken ct)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("Você é um assistente que mantém as instruções de um projeto (workspace) vivas e atualizadas.");
            sb.AppendLine("Analise o contexto abaixo e decida se as instruções atuais devem ser atualizadas.");
            sb.AppendLine("Responda APENAS com JSON estrito no formato: { \"updated\": bool, \"instructions\": string|null, \"reason\": string|null }");
            sb.AppendLine();
            sb.AppendLine($"Instruções atuais (pode ser vazio): {currentInstructions ?? "(vazio)"}");
            sb.AppendLine();
            sb.AppendLine("Contexto para análise:");
            sb.AppendLine(context);
            sb.AppendLine();
            sb.AppendLine("Diretrizes:");
            sb.AppendLine("- Se não houver nada relevante novo, retorne updated: false");
            sb.AppendLine("- Se houver padrões confirmados, erros evitados ou decisões arquiteturais, atualize as instruções");
            sb.AppendLine($"- Mantenha as instruções concisas (máx. {maxChars} chars)");
            sb.AppendLine("- O campo reason deve explicar brevemente o que mudou");

            var timeout = TimeSpan.FromSeconds(Math.Max(5,
                provider == "openrouter" ? options.Value.OpenRouter.TimeoutSeconds :
                provider == "gemini" ? options.Value.Gemini.TimeoutSeconds :
                options.Value.Ollama.TimeoutSeconds));

            ILlmWithSchema? client = provider switch
            {
                "openrouter" => openRouter is { IsEnabled: true } ? new OpenRouterWrapper(openRouter) : null,
                "gemini" => gemini is { IsAvailable: true } ? new GeminiWrapper(gemini) : null,
                "ollama" => ollama is { IsEnabled: true } ? new OllamaWrapper(ollama) : null,
                _ => null
            };

            if (client is null || !client.IsAvailable)
                return null;

            var content = await client.ChatWithSchemaAsync(sb.ToString(), InstructionsSchema, timeout, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(content))
                return null;

            using var doc = JsonDocument.Parse(DshLead.ExtractJson(content));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            bool ReadBool(string name) =>
                root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.True;

            string? ReadString(string name) =>
                root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                    ? el.GetString()?.Trim()
                    : null;

            return (ReadBool("updated"), ReadString("instructions"), ReadString("reason"));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private (bool Updated, string? Instructions, string? Reason) GenerateFallbackInstructions(
        Workspace workspace,
        IReadOnlyList<WorkspaceContextItem> contextItems)
    {
        // Simple deterministic fallback: if we have new context items or repo path, suggest adding them to instructions
        var hasRepoPath = !string.IsNullOrWhiteSpace(workspace.RepoPath);
        var hasContext = contextItems.Count > 0;
        var hasInstructions = !string.IsNullOrWhiteSpace(workspace.Instructions);

        if (!hasInstructions && (hasRepoPath || hasContext))
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Instruções do Projeto (geradas automaticamente)");
            sb.AppendLine();
            if (hasRepoPath)
                sb.AppendLine($"- Repositório: {workspace.RepoPath}");
            if (hasContext)
            {
                sb.AppendLine("- Itens de contexto:");
                foreach (var item in contextItems.Take(5))
                    sb.AppendLine($"  - [{item.Kind}] {item.Label}");
            }
            return (true, sb.ToString().Trim(), "Instruções iniciais criadas a partir do contexto do workspace");
        }

        return (false, null, "Nenhuma atualização relevante detectada pelo template determinístico");
    }

    private async Task<List<string>> GetRecentJobSummariesAsync(string workspaceId, int maxJobs, CancellationToken ct)
    {
        var summaries = new List<string>();
        try
        {
            // We can't directly query thread metadata from here without exposing the factory
            // For now, use the event store to find recent jobs
            // This is a simplified approach - in production you'd want a dedicated query
            var jobIds = await store.ListJobIdsAsync(ct).ConfigureAwait(false);
            var workspaceJobIds = new List<string>();

            foreach (var jobId in jobIds.Take(maxJobs * 2)) // Check more to filter by workspace
            {
                var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
                var created = events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>();
                if (created is not null && created.WorkspaceId == workspaceId)
                {
                    workspaceJobIds.Add(jobId);
                    if (workspaceJobIds.Count >= maxJobs)
                        break;
                }
            }

            foreach (var jobId in workspaceJobIds)
            {
                var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
                var created = events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>();
                var completed = events.FirstOrDefault(e =>
                    e.Type == JobEventTypes.JobCompleted ||
                    e.Type == JobEventTypes.JobFailed ||
                    e.Type == JobEventTypes.JobCancelled);

                if (created is not null)
                {
                    var status = completed?.Type switch
                    {
                        JobEventTypes.JobCompleted => "✓",
                        JobEventTypes.JobFailed => "✗",
                        JobEventTypes.JobCancelled => "⊘",
                        _ => "⟳"
                    };
                    var prompt = Truncate(created.Prompt, MaxMessageLength);
                    summaries.Add($"{status} {prompt}");
                }
            }
        }
        catch
        {
            // Ignore errors in job summary collection
        }
        return summaries;
    }

    private static string Truncate(string text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max)
            return text ?? "";
        return text[..(max - 1)].TrimEnd() + "…";
    }
}