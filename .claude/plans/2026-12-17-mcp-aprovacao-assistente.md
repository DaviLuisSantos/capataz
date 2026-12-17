# Plano: assistente com MCP e aprovação na tela (passos 1 e 2)

Escrito para ser executado por qualquer modelo, inclusive os gratuitos. Todo o código está pronto aqui: o trabalho é copiar, colar e rodar os comandos.

## O que muda para o usuário

Hoje uma conversa sem repositório pode receber servidores MCP (e-mail, navegador, agenda), mas na prática eles não funcionam, e se funcionassem agiriam sem perguntar. Depois deste plano:

1. O worker `claude` consegue usar os servidores MCP.
2. Ferramenta que só lê roda direto. Qualquer outra para e mostra um cartão **Aprovar / Recusar** com o conteúdo inteiro da ação.
3. A conversa com MCP vai para um worker que sabe pedir aprovação. Worker que não sabe fica sem o servidor, e a conversa avisa.

**Fora deste plano** (passos 3 e 4): conectar um servidor real de e-mail ou de navegador, e tarefas agendadas ou de várias etapas.

## Regras para quem executa

1. Faça **uma tarefa por vez, na ordem**: T0, T1, T2... Cada uma depende das anteriores. Não faça duas ao mesmo tempo.
   Se o contexto do modelo for pequeno, abra uma conversa por tarefa e cole só estas regras e a tarefa.
2. Mexa **só** nos arquivos citados na tarefa.
3. **ENCONTRE / TROQUE POR**: ache o trecho exato no arquivo e troque pelo novo. O trecho aparece **uma única vez**. Pode ser só um pedaço de uma linha.
4. Dentro de um arquivo, faça as edições na ordem em que estão escritas.
5. **Criar o arquivo**: copie o conteúdo inteiro, sem resumir, sem `...` e sem traduzir comentários.
6. Se não achar um trecho, ou achar mais de um: **pare**. Não adapte. Responda com o número da tarefa, o arquivo e o trecho.
7. Não "melhore" nada, não renomeie, não apague comentários e não instale pacotes.
8. Cada tarefa termina com **Verificar**. Só siga se o resultado for o esperado. Se falhar, releia as edições da tarefa e compare letra por letra. Falhou de novo: pare e mostre o erro.
9. Não rode a suíte completa antes da T11. Nunca use `-p:AllTests=true`.
10. Não faça commit nem push, a menos que o usuário peça. Se pedir, a mensagem **não** leva `Co-Authored-By`.

Os comandos rodam na raiz do repositório (`D:\Projetos\capataz`), em PowerShell. Avisos (`warning`) que já existiam no build podem ser ignorados.

## Por que é assim (não mude)

Tudo abaixo foi testado em 2026-12-17 com o Claude CLI 2.1.351.

| Fato | Consequência no código |
| --- | --- |
| `--safe-mode` desliga também os servidores de `--mcp-config`. Por isso o MCP nunca conectou no worker `claude` | Com MCP, o argumento não é usado. `--restricted` continua e ignora as configurações e os hooks do usuário |
| `--allowedTools mcp__x__*` executa tudo sem perguntar | Só entram os `ReadTools` e os servidores `Trusted` |
| Ferramenta fora da lista chama a indicada em `--permission-prompt-tool` | O Capataz publica um servidor MCP mínimo, `capataz_approval`, só para responder isso |
| Sem `timeout` no servidor, o CLI desiste em cerca de 60 s | O JSON leva `timeout` de 11 minutos. Uma espera de 5 min 30 s funcionou |
| No protocolo ACP (Antigravity), o Capataz não consegue barrar a chamada | Esses workers só recebem servidores `Trusted` |

Decisões:

- **Na dúvida, recusa**: sem resposta, token desconhecido, conteúdo grande demais ou pedido cancelado não executam nada.
- **O servidor MCP não é levado a sério quando diz que uma ferramenta "só lê"**. Quem decide é o usuário, em `ReadTools`.
- **Nunca repetir** uma execução que teve MCP, nem com outro worker: ela poderia enviar o mesmo e-mail duas vezes.
- O token de cada execução fica no arquivo temporário do MCP, nunca na linha de comando nem nos eventos.

## Mapa das tarefas

| Tarefa | O que entrega | Depende de |
| --- | --- | --- |
| T0 | Preparação | nada |
| T1 | Configuração e regra de acesso | T0 |
| T2 | Eventos e estado do pedido | T1 |
| T3 | Quem guarda os pedidos de aprovação | T2 |
| T4 | Argumentos do worker `claude` | T3 |
| T5 | Endpoints HTTP | T3 |
| T6 | Ligação com a conversa e escolha do worker | T4, T5 |
| T7 | Dados na interface | T2 |
| T8 | Cartão Aprovar / Recusar | T7 |
| T9 | Configurações | T7 |
| T10 | Documentação | T6 |
| T11 | Verificação final | todas |
| T12 | Teste com o Claude de verdade | T11 |

Entre a T4 e a T6 o produto fica num estado intermediário seguro: o que não é de leitura é recusado.

---

## Ondas (execução com plano-paralelo)

Nesta execução o orquestrador roda os comandos de **Verificar**. O executor só edita: não roda `dotnet`, `npm` nem `git`, porque outra tarefa pode estar em andamento na mesma pasta.

| Onda | Tarefas | modelo / esforço | Estado |
| --- | --- | --- | --- |
| 1 | T1 | sonnet / low | concluída |
| 2 | T2 | sonnet / low | concluída |
| 3 | T3, T7 | sonnet / low | concluída |
| 4 | T4, T5, T8, T9 | sonnet / low | concluída |
| 5 | T6 (medium), T10 (low) | sonnet | concluída |
| 6 | T11 | orquestrador | concluída |

T12 fica fora: gasta assinatura e pede autorização própria.

---

## T0 — Preparação

Rode:

~~~powershell
git status --short
~~~

Se aparecer qualquer arquivo modificado além deste plano, **pare** e pergunte ao usuário o que fazer com ele.

Este plano foi conferido sobre a `main` no commit `3e9ee7a` (PR 83). Se a `main` já tiver andado, siga mesmo assim: a regra 6 avisa se algum trecho mudou.

Com a árvore limpa:

~~~powershell
git switch -c mcp-aprovacao
~~~

Se a pasta `src/Capataz.Web/node_modules` não existir:

~~~powershell
npm --prefix src/Capataz.Web ci
~~~

---

## T1 — Configuração e regra de acesso

Dois campos novos por servidor MCP (`ReadTools`, `Trusted`), o que cada worker sabe fazer com MCP, e a classe que decide.

**Arquivo:** `src/Capataz.Core/CapatazOptions.cs`

Edição 1 de 1. ENCONTRE:

~~~csharp
    public List<string>? Args { get; set; }
    public Dictionary<string, string>? Env { get; set; }
}
~~~

TROQUE POR:

~~~csharp
    public List<string>? Args { get; set; }
    public Dictionary<string, string>? Env { get; set; }

    /// <summary>Tools that only read and run without asking. Every other tool asks the user first.</summary>
    public List<string>? ReadTools { get; set; }

    /// <summary>Every tool of this server runs without asking. Only for a server that cannot do harm.</summary>
    public bool Trusted { get; set; }
}
~~~

**Arquivo:** `src/Capataz.Core/Workers/IWorker.cs`

Edição 1 de 3. ENCONTRE:

~~~csharp
    IReadOnlyDictionary<string, string>? Env = null);
~~~

TROQUE POR:

~~~csharp
    IReadOnlyDictionary<string, string>? Env = null,
    IReadOnlyList<string>? ReadTools = null,
    bool Trusted = false);

/// <summary>The address and the secret of the approval server of one run.</summary>
public sealed record McpApprovalEndpoint(string Url, string Token);
~~~

Edição 2 de 3. ENCONTRE:

~~~csharp
read-only local tools, no edit-only instruction.</param>
~~~

TROQUE POR:

~~~csharp
read-only local tools, no edit-only instruction.</param>
/// <param name="McpApproval">Where the run asks the user about an MCP tool; null = what is not pre-approved is refused.</param>
~~~

Edição 3 de 3. ENCONTRE:

~~~csharp
bool ChatMode = false);
~~~

TROQUE POR:

~~~csharp
bool ChatMode = false, McpApprovalEndpoint? McpApproval = null);
~~~

**Arquivo:** `src/Capataz.Core/Workers/WorkerCatalog.cs`

Edição 1 de 6. ENCONTRE:

~~~csharp
/// <summary>Direct: never part of a plan.
~~~

TROQUE POR:

~~~csharp
/// <summary>
/// What a worker does with MCP servers. None: it cannot use them. TrustedOnly: it uses them but Capataz cannot stop a
/// call, so it only gets trusted servers. Gated: every call that is not pre-approved asks the user.
/// </summary>
public enum McpSupport { None, TrustedOnly, Gated }

/// <summary>Direct: never part of a plan.
~~~

Edição 2 de 6. ENCONTRE:

~~~csharp
bool Enabled = true, bool SimpleOnly = false);
~~~

TROQUE POR:

~~~csharp
bool Enabled = true, bool SimpleOnly = false,
    McpSupport Mcp = McpSupport.None);
~~~

Edição 3 de 6. ENCONTRE:

~~~csharp
ModelFamily: "anthropic", MaxContextTokens: 1_000_000),
~~~

TROQUE POR:

~~~csharp
ModelFamily: "anthropic", MaxContextTokens: 1_000_000,
            Mcp: McpSupport.Gated),
~~~

Edição 4 de 6. ENCONTRE:

~~~csharp
                    Enabled: profile.Enabled)
~~~

TROQUE POR:

~~~csharp
                    Enabled: profile.Enabled, Mcp: McpSupport.TrustedOnly)
~~~

Edição 5 de 6. ENCONTRE:

~~~csharp
AnswersInPlace: false, Enabled: acp.Enabled)
~~~

TROQUE POR:

~~~csharp
AnswersInPlace: false, Enabled: acp.Enabled,
                    Mcp: McpSupport.TrustedOnly)
~~~

Edição 6 de 6. ENCONTRE:

~~~csharp
                    false, false, false, false));
~~~

TROQUE POR:

~~~csharp
                    false, false, false, false, Mcp: McpSupport.TrustedOnly));
~~~

**Criar o arquivo:** `src/Capataz.Core/Approvals/McpAccess.cs`

~~~csharp
using System.Text;
using Capataz.Core.Workers;

namespace Capataz.Core.Approvals;

/// <summary>Which MCP servers a worker may receive, and which of their tools run without asking the user.</summary>
public static class McpAccess
{
    /// <summary>Name of the MCP server Capataz itself adds to a run; no configured server may use it.</summary>
    public const string ApprovalServer = "capataz_approval";

    /// <summary>The only tool of <see cref="ApprovalServer"/>.</summary>
    public const string ApprovalTool = "approve";

    /// <summary>The tool name the Claude CLI calls to ask for a permission.</summary>
    public const string ApprovalToolFullName = "mcp__" + ApprovalServer + "__" + ApprovalTool;

    /// <summary>True when the worker may be given this server.</summary>
    public static bool CanUse(McpSupport support, bool trusted) =>
        support == McpSupport.Gated || (support == McpSupport.TrustedOnly && trusted);

    /// <summary>The servers of the list the worker may receive, in the same order.</summary>
    public static IReadOnlyList<ResolvedMcpServer> Usable(McpSupport support, IReadOnlyList<ResolvedMcpServer> servers) =>
        [.. servers.Where(s => CanUse(support, s.Trusted))];

    /// <summary>
    /// The tools that run without asking: every tool of a trusted server, and the <c>ReadTools</c> of the others.
    /// A wildcard inside <c>ReadTools</c> is ignored, so a typing mistake never allows a whole server.
    /// </summary>
    public static IReadOnlyList<string> PreApproved(IReadOnlyList<ResolvedMcpServer> servers)
    {
        var tools = new List<string>();
        foreach (var server in servers)
        {
            var prefix = $"mcp__{Normalize(server.Name)}__";
            if (server.Trusted)
            {
                tools.Add(prefix + "*");
                continue;
            }
            foreach (var tool in server.ReadTools ?? [])
            {
                if (string.IsNullOrWhiteSpace(tool) || tool.Contains('*'))
                    continue;
                tools.Add(prefix + Normalize(tool.Trim()));
            }
        }
        return tools;
    }

    /// <summary>The server and the tool of a full name such as <c>mcp__mail__send_mail</c>.</summary>
    public static (string Server, string Tool) Split(string fullName)
    {
        const string start = "mcp__";
        if (!fullName.StartsWith(start, StringComparison.Ordinal))
            return ("", fullName);
        var rest = fullName[start.Length..];
        var cut = rest.IndexOf("__", StringComparison.Ordinal);
        return cut <= 0 ? ("", rest) : (rest[..cut], rest[(cut + 2)..]);
    }

    /// <summary>Letters, digits, '_' and '-' stay; anything else becomes '_'.</summary>
    private static string Normalize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        return sb.ToString();
    }
}
~~~

**Criar o arquivo:** `tests/Capataz.Tests/McpAccessTests.cs`

~~~csharp
using Capataz.Core;
using Capataz.Core.Approvals;
using Capataz.Core.Workers;

namespace Capataz.Tests;

/// <summary>Which MCP servers a worker receives and which tools run without asking.</summary>
public class McpAccessTests
{
    private static readonly ResolvedMcpServer Mail = new("mail", "http", Url: "https://mail.test", ReadTools: ["list_mail", "read.mail"]);
    private static readonly ResolvedMcpServer Docs = new("docs", "http", Url: "https://docs.test", Trusted: true);

    [Fact]
    public void Only_read_tools_and_trusted_servers_run_without_asking()
    {
        Assert.Equal(["mcp__mail__list_mail", "mcp__mail__read_mail", "mcp__docs__*"], McpAccess.PreApproved([Mail, Docs]));
    }

    [Fact]
    public void Nothing_is_allowed_without_an_exact_tool_name()
    {
        Assert.Empty(McpAccess.PreApproved([Mail with { ReadTools = null }, Mail with { ReadTools = ["*", "send_*", " "] }]));
    }

    [Fact]
    public void Each_kind_of_worker_gets_only_the_servers_it_may_use()
    {
        Assert.Equal([Mail, Docs], McpAccess.Usable(McpSupport.Gated, [Mail, Docs]));
        Assert.Equal([Docs], McpAccess.Usable(McpSupport.TrustedOnly, [Mail, Docs]));
        Assert.Empty(McpAccess.Usable(McpSupport.None, [Mail, Docs]));
    }

    [Fact]
    public void Only_claude_can_ask_the_user()
    {
        Assert.Equal(McpSupport.Gated, WorkerDefaults.Resolve("claude", new CapatazOptions()).Mcp);
        Assert.Equal(McpSupport.None, WorkerDefaults.Resolve("gemini", new CapatazOptions()).Mcp);
    }
}
~~~

**Verificar:**

~~~powershell
dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~McpAccessTests"
~~~

Esperado: 4 testes aprovados, 0 falhas.

---

## T2 — Eventos e estado do pedido

Três eventos gravados no histórico, a lista de aprovações pendentes no estado do job, e as linhas na CLI.

**Arquivo:** `src/Capataz.Core/Events/JobEvents.cs`

Edição 1 de 2. ENCONTRE:

~~~csharp
    public const string SubtaskSteered = "subtask.steered";
~~~

TROQUE POR:

~~~csharp
    public const string SubtaskSteered = "subtask.steered";
    /// <summary>An MCP tool call waits for the user: see <see cref="Events.ApprovalRequested"/>.</summary>
    public const string ApprovalRequested = "approval.requested";
    /// <summary>The user (or the time limit) answered: see <see cref="Events.ApprovalDecided"/>.</summary>
    public const string ApprovalDecided = "approval.decided";
    /// <summary>MCP servers left out of a run: see <see cref="Events.McpSkipped"/>.</summary>
    public const string McpSkipped = "mcp.skipped";
~~~

Edição 2 de 2. ENCONTRE:

~~~csharp
public sealed record SubtaskSteered(string SubtaskId, string TaskId, string Text, string Method);
~~~

TROQUE POR:

~~~csharp
public sealed record SubtaskSteered(string SubtaskId, string TaskId, string Text, string Method);

/// <summary>An MCP tool call that waits for the user. <paramref name="Input"/> is the whole input, as indented JSON.</summary>
public sealed record ApprovalRequested(string ApprovalId, string Server, string Tool, string Input);

public sealed record ApprovalDecided(string ApprovalId, string Server, string Tool, bool Allowed, string? Reason = null);

/// <summary>The servers <paramref name="Worker"/> did not receive because it cannot ask the user before using them.</summary>
public sealed record McpSkipped(string Worker, IReadOnlyList<string> Servers);
~~~

**Arquivo:** `src/Capataz.Core/Jobs/JobState.cs`

Edição 1 de 5. ENCONTRE:

~~~csharp
    public IReadOnlyList<string>? McpServers { get; init; }
~~~

TROQUE POR:

~~~csharp
    public IReadOnlyList<string>? McpServers { get; init; }
    /// <summary>MCP tool calls that wait for the user; always empty once the job ended.</summary>
    public IReadOnlyList<ApprovalRequested> PendingApprovals { get; init; } = [];
    public bool WaitingApproval => PendingApprovals.Count > 0;
~~~

Edição 2 de 5. ENCONTRE:

~~~csharp
        string? reviewSkipped = null;
~~~

TROQUE POR:

~~~csharp
        string? reviewSkipped = null;
        var approvals = new List<ApprovalRequested>();
~~~

Edição 3 de 5. ENCONTRE:

~~~csharp
            if (e.Type == JobEventTypes.ScoutFinished)
~~~

TROQUE POR:

~~~csharp
            if (e.Type == JobEventTypes.ApprovalRequested)
            {
                approvals.Add(e.GetPayload<ApprovalRequested>());
                continue;
            }

            if (e.Type == JobEventTypes.ApprovalDecided)
            {
                var decided = e.GetPayload<ApprovalDecided>();
                approvals.RemoveAll(a => a.ApprovalId == decided.ApprovalId);
                continue;
            }

            if (e.Type == JobEventTypes.ScoutFinished)
~~~

Edição 4 de 5. ENCONTRE:

~~~csharp
            if (e.Type == JobEventTypes.JobResumed)
            {
~~~

TROQUE POR:

~~~csharp
            if (e.Type == JobEventTypes.JobResumed)
            {
                approvals.Clear();
~~~

Edição 5 de 5. ENCONTRE:

~~~csharp
            McpServers = created.McpServers,
~~~

TROQUE POR:

~~~csharp
            McpServers = created.McpServers,
            PendingApprovals = terminal ? [] : approvals,
~~~

**Arquivo:** `src/Capataz.Core/Api/ApiModels.cs`

Edição 1 de 1. ENCONTRE:

~~~csharp
    string? WorkspaceId = null,
    bool Chat = false);
~~~

TROQUE POR:

~~~csharp
    string? WorkspaceId = null,
    bool Chat = false,
    bool WaitingApproval = false);
~~~

**Arquivo:** `src/Capataz.Server/JobSummaryCache.cs`

Edição 1 de 1. ENCONTRE:

~~~csharp
s.WorkspaceId, s.Chat);
~~~

TROQUE POR:

~~~csharp
s.WorkspaceId, s.Chat,
            s.WaitingApproval);
~~~

**Arquivo:** `src/Capataz.Cli/LiveRenderer.cs`

Edição 1 de 1. ENCONTRE:

~~~csharp
JobEventTypes.AdvisorAnswered, JobEventTypes.SubtaskSteered,
~~~

TROQUE POR:

~~~csharp
JobEventTypes.AdvisorAnswered, JobEventTypes.SubtaskSteered,
        JobEventTypes.ApprovalRequested, JobEventTypes.ApprovalDecided, JobEventTypes.McpSkipped,
~~~

**Arquivo:** `src/Capataz.Cli/EventRenderer.cs`

Edição 1 de 1. ENCONTRE:

~~~csharp
            case JobEventTypes.SubtaskSteered:
~~~

TROQUE POR:

~~~csharp
            case JobEventTypes.ApprovalRequested:
                return $"waiting for your approval in the Web UI: {Str(p, "server")} / {Str(p, "tool")}";
            case JobEventTypes.ApprovalDecided:
                return $"{(Bool(p, "allowed") ? "approved" : "refused")}: {Str(p, "server")} / {Str(p, "tool")}";
            case JobEventTypes.McpSkipped:
                return $"MCP servers not given to {Str(p, "worker")}: {string.Join(", ", Strings(p, "servers"))}";
            case JobEventTypes.SubtaskSteered:
~~~

**Verificar:**

~~~powershell
dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~LiveRendererTests"
~~~

Esperado: 0 falhas. Há um teste que exige uma linha da CLI para todo evento: se ele falhar, falta uma edição em `LiveRenderer.cs` ou `EventRenderer.cs`.

---

## T3 — Quem guarda os pedidos de aprovação

Os testes desta classe entram na T6, quando tudo estiver ligado.

**Criar o arquivo:** `src/Capataz.Core/Approvals/McpApprovalBroker.cs`

~~~csharp
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Persistence;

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
        return new McpApprovalRun(token, () => _jobByToken.TryRemove(token, out _));
    }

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
~~~

**Verificar:**

~~~powershell
dotnet build src/Capataz.Core
~~~

Esperado: 0 erros.

---

## T4 — Argumentos do worker `claude`

Aqui está a correção do `--safe-mode`.

**Arquivo:** `src/Capataz.Core/Workers/ClaudeWorker.cs`

Edição 1 de 7. ENCONTRE:

~~~csharp
using System.Text.Json;
using Capataz.Core.Budget;
~~~

TROQUE POR:

~~~csharp
using System.Text.Json;
using Capataz.Core.Approvals;
using Capataz.Core.Budget;
~~~

Edição 2 de 7. ENCONTRE:

~~~csharp
        if (options.Lean) args.Add("--safe-mode");
~~~

TROQUE POR:

~~~csharp
        var hasMcp = !string.IsNullOrWhiteSpace(mcpConfigPath);
        // --safe-mode also switches off the servers of --mcp-config, so a run with MCP goes without it.
        if (options.Lean && !hasMcp) args.Add("--safe-mode");
~~~

Edição 3 de 7. ENCONTRE:

~~~csharp
        if (!string.IsNullOrWhiteSpace(mcpConfigPath))
        {
            args.AddRange(["--mcp-config", mcpConfigPath]);
~~~

TROQUE POR:

~~~csharp
        if (hasMcp)
        {
            args.AddRange(["--mcp-config", mcpConfigPath!]);
~~~

Edição 4 de 7. ENCONTRE:

~~~csharp
            var servers = settings?.McpServers;
            if (servers is { Count: > 0 })
            {
                var allowed = string.Join(",", servers.Select(s => $"mcp__{s.Name}__*"));
                args.AddRange(["--allowedTools", allowed]);
            }
~~~

TROQUE POR:

~~~csharp
            var allowed = McpAccess.PreApproved(settings?.McpServers ?? []);
            if (allowed.Count > 0)
                args.AddRange(["--allowedTools", string.Join(",", allowed)]);
            // Without it, a tool that is not in --allowedTools is refused by the CLI.
            if (settings?.McpApproval is not null)
                args.AddRange(["--permission-prompt-tool", McpAccess.ApprovalToolFullName]);
~~~

Edição 5 de 7. ENCONTRE:

~~~csharp
BuildMcpConfigJson(IReadOnlyList<ResolvedMcpServer> servers)
~~~

TROQUE POR:

~~~csharp
BuildMcpConfigJson(IReadOnlyList<ResolvedMcpServer> servers, McpApprovalEndpoint? approval = null)
~~~

Edição 6 de 7. ENCONTRE:

~~~csharp
        return JsonSerializer.Serialize(new Dictionary<string, object> { ["mcpServers"] = mcpServers });
~~~

TROQUE POR:

~~~csharp
        if (approval is not null)
        {
            mcpServers[McpAccess.ApprovalServer] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["type"] = "http",
                ["url"] = approval.Url,
                // Milliseconds. The default is 60 s, too short for a person; one minute more than Capataz itself waits.
                ["timeout"] = (long)(McpApprovalBroker.WaitLimit + TimeSpan.FromMinutes(1)).TotalMilliseconds,
                ["headers"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["Authorization"] = $"Bearer {approval.Token}" },
            };
        }
        return JsonSerializer.Serialize(new Dictionary<string, object> { ["mcpServers"] = mcpServers });
~~~

Edição 7 de 7. ENCONTRE:

~~~csharp
BuildMcpConfigJson(mcpServers), cancellationToken)
~~~

TROQUE POR:

~~~csharp
BuildMcpConfigJson(mcpServers, settings.McpApproval), cancellationToken)
~~~

**Arquivo:** `tests/Capataz.Tests/ClaudeWorkerTests.cs`

Edição 1 de 2. ENCONTRE:

~~~csharp
            new("figma", "http", Url: "https://mcp.figma.com/mcp", Headers: new Dictionary<string, string> { ["X-Api-Key"] = "k" }),
            new("local", "stdio", Command: "node", Args: ["server.js"], Env: new Dictionary<string, string> { ["TOKEN"] = "t" }),
        };
        var settings = new WorkerSettings(Model: "sonnet", McpServers: servers, ChatMode: true);
~~~

TROQUE POR:

~~~csharp
            new("figma", "http", Url: "https://mcp.figma.com/mcp", Trusted: true),
            new("local", "stdio", Command: "node", Args: ["server.js"], ReadTools: ["list"]),
        };
        var settings = new WorkerSettings(Model: "sonnet", McpServers: servers, ChatMode: true,
            McpApproval: new McpApprovalEndpoint("http://127.0.0.1:5317/mcp-approval", "secret"));
~~~

Edição 2 de 2. ENCONTRE:

~~~csharp
        Assert.Equal("mcp__figma__*,mcp__local__*", ValueAfter(args, "--allowedTools"));
        Assert.Equal("Read,Glob,Grep", ValueAfter(args, "--tools"));
    }
~~~

TROQUE POR:

~~~csharp
        Assert.Equal("mcp__figma__*,mcp__local__list", ValueAfter(args, "--allowedTools"));
        Assert.Equal("mcp__capataz_approval__approve", ValueAfter(args, "--permission-prompt-tool"));
        Assert.Equal("Read,Glob,Grep", ValueAfter(args, "--tools"));
        // --safe-mode would switch the MCP servers off.
        Assert.DoesNotContain("--safe-mode", args);
        // The secret goes in the config file, never in the command line.
        Assert.DoesNotContain(args, a => a.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_an_approval_server_nothing_else_is_allowed()
    {
        var settings = new WorkerSettings(McpServers: [new ResolvedMcpServer("mail", "http", Url: "https://mail.test")], ChatMode: true);
        var args = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", settings, mcpConfigPath: "/tmp/mcp.json");

        Assert.DoesNotContain("--allowedTools", args);
        Assert.DoesNotContain("--permission-prompt-tool", args);
    }

    [Fact]
    public void The_approval_server_goes_in_the_mcp_config_with_a_long_timeout()
    {
        var json = ClaudeWorker.BuildMcpConfigJson(
            [new ResolvedMcpServer("mail", "http", Url: "https://mail.test")],
            new McpApprovalEndpoint("http://127.0.0.1:5317/mcp-approval", "secret"));
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        var approval = doc.RootElement.GetProperty("mcpServers").GetProperty("capataz_approval");
        Assert.Equal("http", approval.GetProperty("type").GetString());
        Assert.Equal("http://127.0.0.1:5317/mcp-approval", approval.GetProperty("url").GetString());
        Assert.Equal(660_000, approval.GetProperty("timeout").GetInt64());
        Assert.Equal("Bearer secret", approval.GetProperty("headers").GetProperty("Authorization").GetString());
    }
~~~

**Verificar:**

~~~powershell
dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~ClaudeWorkerTests"
~~~

Esperado: 0 falhas.

---

## T5 — Endpoints HTTP

`/mcp-approval` é chamado pelo Claude CLI e exige o token da execução. `/jobs/{id}/approvals/{approvalId}` é chamado pela interface.

**Criar o arquivo:** `src/Capataz.Server/ApprovalEndpoints.cs`

~~~csharp
using System.Text.Json;
using Capataz.Core.Approvals;
using Microsoft.AspNetCore.Mvc;

namespace Capataz.Server;

/// <summary>
/// Two doors of the MCP approvals. <c>/mcp-approval</c> is a tiny MCP server the CLI of a worker calls to ask for a
/// permission (it needs the token of the run). <c>/jobs/{id}/approvals/{approvalId}</c> is where the user answers.
/// </summary>
public static class ApprovalEndpoints
{
    public static IEndpointRouteBuilder MapApprovalEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(McpApprovalBroker.Path, AskAsync);
        app.MapPost("/jobs/{id}/approvals/{approvalId}", Decide);
        return app;
    }

    /// <summary>The body of <c>POST /jobs/{id}/approvals/{approvalId}</c>.</summary>
    public sealed record DecideRequest(bool? Allow);

    private static IResult Decide(string id, string approvalId, [FromBody] DecideRequest? body, McpApprovalBroker broker)
    {
        if (body?.Allow is not { } allow)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["allow"] = ["Informe true ou false."] });
        return broker.Decide(id, approvalId, allow) == McpDecideStatus.Ok
            ? Results.Ok(new { allow })
            : Results.Problem(statusCode: 409, title: "Approval not pending.",
                detail: "Este pedido de aprovação já foi respondido ou não vale mais.");
    }

    private static async Task<IResult> AskAsync(HttpContext context, McpApprovalBroker broker)
    {
        const string scheme = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : "";
        if (!broker.IsKnown(token))
            return Results.StatusCode(StatusCodes.Status401Unauthorized);

        JsonElement message;
        try
        {
            message = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
        if (message.ValueKind != JsonValueKind.Object)
            return Results.BadRequest();

        // A notification has no id and gets no answer.
        if (!message.TryGetProperty("id", out var id))
            return Results.StatusCode(StatusCodes.Status202Accepted);

        var args = message.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        switch (Text(message, "method"))
        {
            case "initialize":
                return Result(id, new
                {
                    protocolVersion = Text(args, "protocolVersion") ?? "2025-11-25",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = McpAccess.ApprovalServer, version = "1.0" },
                });
            case "ping":
                return Result(id, new { });
            case "tools/list":
                return Result(id, new
                {
                    tools = new[]
                    {
                        new
                        {
                            name = McpAccess.ApprovalTool,
                            description = "Asks the user to allow a tool call.",
                            inputSchema = new
                            {
                                type = "object",
                                properties = new { tool_name = new { type = "string" }, input = new { type = "object" } },
                                required = new[] { "tool_name", "input" },
                            },
                        },
                    },
                });
            case "tools/call":
                return await CallAsync(id, args, token, broker, context.RequestAborted);
            default:
                return Json(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found." } });
        }
    }

    private static async Task<IResult> CallAsync(
        JsonElement id, JsonElement args, string token, McpApprovalBroker broker, CancellationToken ct)
    {
        if (Text(args, "name") != McpAccess.ApprovalTool
            || !args.TryGetProperty("arguments", out var call) || call.ValueKind != JsonValueKind.Object
            || Text(call, "tool_name") is not { Length: > 0 } tool
            || !call.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object)
            return Json(new { jsonrpc = "2.0", id, error = new { code = -32602, message = "Invalid params." } });

        var answer = await broker.RequestAsync(token, tool, input, ct);
        // The format the Claude CLI expects from --permission-prompt-tool, as text inside the tool result.
        var decision = answer.Allow
            ? JsonSerializer.Serialize(new { behavior = "allow", updatedInput = input })
            : JsonSerializer.Serialize(new { behavior = "deny", message = answer.Message ?? "Recusado." });
        return Result(id, new { content = new[] { new { type = "text", text = decision } } });
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IResult Result(JsonElement id, object result) => Json(new { jsonrpc = "2.0", id, result });

    // Own options: the JSON settings of the server could change the names of the MCP protocol.
    private static IResult Json(object body) => Results.Text(JsonSerializer.Serialize(body), "application/json");
}
~~~

**Arquivo:** `src/Capataz.Server/Program.cs`

Edição 1 de 1. ENCONTRE:

~~~csharp
app.MapJobEndpoints();
~~~

TROQUE POR:

~~~csharp
app.MapJobEndpoints();
app.MapApprovalEndpoints();
~~~

**Arquivo:** `src/Capataz.Server/ServiceCollectionExtensions.cs`

Edição 1 de 2. ENCONTRE:

~~~csharp
using Capataz.Core.Budget;
~~~

TROQUE POR:

~~~csharp
using Capataz.Core.Approvals;
using Capataz.Core.Budget;
~~~

Edição 2 de 2. ENCONTRE:

~~~csharp
        services.AddSingleton<SubtaskSteerer>();
~~~

TROQUE POR:

~~~csharp
        services.AddSingleton<SubtaskSteerer>();
        services.AddSingleton<McpApprovalBroker>();
~~~

**Verificar:**

~~~powershell
dotnet build src/Capataz.Server
~~~

Esperado: 0 erros.

---

## T6 — Ligação com a conversa e escolha do worker

Nos testes que já existem, os servidores passam a ser `Trusted`, porque o worker falso não sabe pedir aprovação.

**Arquivo:** `src/Capataz.Core/Jobs/DirectAnswerer.cs`

Edição 1 de 10. ENCONTRE:

~~~csharp
using Capataz.Core.Budget;
~~~

TROQUE POR:

~~~csharp
using Capataz.Core.Approvals;
using Capataz.Core.Budget;
~~~

Edição 2 de 10. ENCONTRE:

~~~csharp
    ToolCallRecorder? recorder = null)
{
~~~

TROQUE POR:

~~~csharp
    ToolCallRecorder? recorder = null,
    McpApprovalBroker? approvals = null)
{
~~~

Edição 3 de 10. ENCONTRE:

~~~csharp
                || cfg is null)
                continue;
~~~

TROQUE POR:

~~~csharp
                || cfg is null
                || string.Equals(name.Trim(), McpAccess.ApprovalServer, StringComparison.OrdinalIgnoreCase))
                continue;
~~~

Edição 4 de 10. ENCONTRE:

~~~csharp
new Dictionary<string, string>(env, StringComparer.OrdinalIgnoreCase) : null));
~~~

TROQUE POR:

~~~csharp
new Dictionary<string, string>(env, StringComparer.OrdinalIgnoreCase) : null,
                cfg.ReadTools is { Count: > 0 } read ? read.ToList() : null,
                cfg.Trusted));
~~~

Edição 5 de 10. ENCONTRE:

~~~csharp
        var resolvedMcp = job.Chat || job.Question ? await ResolveMcpServersAsync(job, ct).ConfigureAwait(false) : null;
~~~

TROQUE POR:

~~~csharp
        var resolvedMcp = job.Chat || job.Question ? await ResolveMcpServersAsync(job, ct).ConfigureAwait(false) : null;
        if (resolvedMcp is not null)
        {
            // A worker that cannot ask the user only gets the trusted servers.
            var usable = McpAccess.Usable(catalog.Get(worker.Name).Mcp, resolvedMcp);
            if (usable.Count < resolvedMcp.Count)
                await store.AppendAsync(jobId, JobEventTypes.McpSkipped,
                    new McpSkipped(worker.Name, [.. resolvedMcp.Except(usable).Select(s => s.Name)]),
                    new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
            resolvedMcp = usable.Count == 0 ? null : usable;
        }
        // Valid only until this method ends. The time the user takes to answer counts against the limit of the run.
        using var approvalRun = approvals is not null && resolvedMcp?.Any(s => !s.Trusted) == true ? approvals.Begin(jobId) : null;
        var approval = approvalRun is null ? null
            : new McpApprovalEndpoint($"http://127.0.0.1:{options.Value.Port}{McpApprovalBroker.Path}", approvalRun.Token);
        if (approvalRun is not null)
            timeout = Math.Max(timeout, McpApprovalBroker.RunTimeoutSeconds);
~~~

Edição 6 de 10. ENCONTRE:

~~~csharp
timeout, route, ct, resolvedMcp, job.Chat)
~~~

TROQUE POR:

~~~csharp
timeout, route, ct, resolvedMcp, job.Chat, approval)
~~~

Edição 7 de 10. ENCONTRE:

~~~csharp
        if (failure == RepoChangedReason && pool is not null)
~~~

TROQUE POR:

~~~csharp
        // Never after a run with MCP servers: it would repeat what was already done outside.
        if (failure == RepoChangedReason && pool is not null && resolvedMcp is null)
~~~

Edição 8 de 10. ENCONTRE:

~~~csharp
        if (failure != RepoChangedReason
~~~

TROQUE POR:

~~~csharp
        if (failure != RepoChangedReason
            // Another worker would repeat what this one already did through the MCP servers.
            && resolvedMcp is null
~~~

Edição 9 de 10. ENCONTRE:

~~~csharp
IReadOnlyList<ResolvedMcpServer>? mcpServers = null, bool chat = false)
~~~

TROQUE POR:

~~~csharp
IReadOnlyList<ResolvedMcpServer>? mcpServers = null, bool chat = false, McpApprovalEndpoint? approval = null)
~~~

Edição 10 de 10. ENCONTRE:

~~~csharp
McpServers: mcpServers, ChatMode: chat)
~~~

TROQUE POR:

~~~csharp
McpServers: mcpServers, ChatMode: chat, McpApproval: approval)
~~~

**Arquivo:** `src/Capataz.Core/Jobs/JobService.cs`

Edição 1 de 4. ENCONTRE:

~~~csharp
using Capataz.Core.Events;
~~~

TROQUE POR:

~~~csharp
using Capataz.Core.Approvals;
using Capataz.Core.Events;
~~~

Edição 2 de 4. ENCONTRE:

~~~csharp
        bool FromCheckout = false,
        JobOrigin? Origin = null);
~~~

TROQUE POR:

~~~csharp
        bool FromCheckout = false,
        JobOrigin? Origin = null,
        IReadOnlyList<string>? McpServers = null);
~~~

Edição 3 de 4. ENCONTRE:

~~~csharp
switching || detaching, fromCheckout, origin);
~~~

TROQUE POR:

~~~csharp
switching || detaching, fromCheckout, origin,
            request.McpServers ?? workspaceDetail?.Workspace.McpServers);
~~~

Edição 4 de 4. ENCONTRE:

~~~csharp
            // A chat without a repository can only be answered in place: the first worker that may do so.
            if (chat && string
~~~

TROQUE POR:

~~~csharp
            // A chat with MCP servers goes to the first worker that may use all of them. Without one it goes on as usual,
            // and the job records which servers were left out.
            List<McpServerConfig> servers = chat
                ? [.. (validated.McpServers ?? []).Select(n => settings.McpServers.GetValueOrDefault(n.Trim())).OfType<McpServerConfig>()]
                : [];
            if (servers.Count > 0
                && await TryEligible(catalog.All.Where(e => e.AnswersInPlace && servers.All(s => McpAccess.CanUse(e.Mcp, s.Trusted))), null)
                    .ConfigureAwait(false) is { Eligible: [var withMcp, ..] })
                chosen = [withMcp.Name];
            // A chat without a repository can only be answered in place: the first worker that may do so.
            else if (chat && string
~~~

**Arquivo:** `src/Capataz.Server/ServiceCollectionExtensions.cs`

Edição 1 de 1. ENCONTRE:

~~~csharp
            recorder: sp.GetRequiredService<ToolCallRecorder>()));
        services.AddSingleton<GitSyncer>();
~~~

TROQUE POR:

~~~csharp
            recorder: sp.GetRequiredService<ToolCallRecorder>(),
            approvals: sp.GetRequiredService<McpApprovalBroker>()));
        services.AddSingleton<GitSyncer>();
~~~

**Arquivo:** `tests/Capataz.Tests/ChatTests.cs`

Edição 1 de 1. ENCONTRE:

~~~csharp
            _root.Settings["Capataz:McpServers:greet:Headers:X-Api-Key"] = "k";
~~~

TROQUE POR:

~~~csharp
            _root.Settings["Capataz:McpServers:greet:Headers:X-Api-Key"] = "k";
            // A test worker cannot ask the user, so it only receives trusted servers.
            _root.Settings["Capataz:McpServers:greet:Trusted"] = "true";
            _root.Settings["Capataz:McpServers:echo:Trusted"] = "true";
~~~

**Arquivo:** `tests/Capataz.Tests/QuestionSessionTests.cs`

Edição 1 de 1. ENCONTRE:

~~~csharp
            _root.Settings["Capataz:McpServers:greet:Url"] = "https://mcp.example.test/greet";
~~~

TROQUE POR:

~~~csharp
            _root.Settings["Capataz:McpServers:greet:Url"] = "https://mcp.example.test/greet";
            // A test worker cannot ask the user, so it only receives trusted servers.
            _root.Settings["Capataz:McpServers:greet:Trusted"] = "true";
~~~

**Criar o arquivo:** `tests/Capataz.Tests/McpApprovalTests.cs`

~~~csharp
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Approvals;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>An MCP tool call that is not pre-approved waits for the user; every doubt is a refusal.</summary>
public class McpApprovalTests : IClassFixture<McpApprovalTests.Host>
{
    /// <summary>Stands in for the Claude CLI: asks the approval server for one send_mail and answers what it heard.</summary>
    internal sealed class AskingWorker : IWorker
    {
        public string Name => "claude";
        public Func<HttpClient>? Client { get; set; }
        public ConcurrentQueue<WorkerSettings?> Calls { get; } = new();

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Calls.Enqueue(settings);
            var message = "no approval server";
            if (settings?.McpApproval is { } approval)
            {
                using var client = Client!();
                using var response = await PostAsync(client, approval.Token, SendMail, cancellationToken);
                var rpc = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
                message = rpc.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            }
            return new WorkerResult(0, null, message, false, false, TimeSpan.Zero);
        }
    }

    public sealed class Host : IDisposable
    {
        private readonly CapatazFactory _root = new();
        internal AskingWorker Worker { get; } = new();
        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient Client { get; }

        public Host()
        {
            _root.Settings["Capataz:McpServers:mail:Url"] = "https://mail.test/mcp";
            _root.Settings["Capataz:McpServers:mail:ReadTools:0"] = "list_mail";
            _root.Settings["Capataz:Workers:fake-noop:AnswersInPlace"] = "true";
            Factory = _root.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IWorker>(Worker)));
            Client = Factory.CreateClient();
            Worker.Client = () => Factory.CreateClient();
        }

        public void Dispose()
        {
            Client.Dispose();
            Factory.Dispose();
            _root.Dispose();
        }
    }

    private readonly Host _host;
    private readonly HttpClient _client;

    public McpApprovalTests(Host host)
    {
        _host = host;
        _client = host.Client;
        host.Worker.Calls.Clear();
    }

    private static readonly object SendMail = new
    {
        jsonrpc = "2.0",
        id = 1,
        method = "tools/call",
        @params = new
        {
            name = "approve",
            arguments = new { tool_name = "mcp__mail__send_mail", input = new { to = "ana@example.com", body = "Olá" } },
        },
    };

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string? token, object body, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp-approval") { Content = JsonContent.Create(body) };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request, ct);
    }

    private Task<JobState> StartAsync(string[]? workers = null) =>
        _client.CreateJobAsync(new { prompt = "Envie o e-mail", chat = true, mcpServers = new[] { "mail" }, allowedWorkers = workers });

    [Fact]
    public async Task The_call_waits_for_the_user_and_gets_the_answer()
    {
        var created = await StartAsync();
        var job = await _client.WaitForJobAsync(created.Id, j => j.PendingApprovals.Count > 0 || j.IsTerminal);
        var asked = Assert.Single(job.PendingApprovals);
        Assert.Equal(("mail", "send_mail"), (asked.Server, asked.Tool));
        Assert.Contains("ana@example.com", asked.Input);
        Assert.Contains("Olá", asked.Input);

        var decided = await _client.PostAsJsonAsync($"/jobs/{created.Id}/approvals/{asked.ApprovalId}", new { allow = true });
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);

        var done = await _client.WaitForJobAsync(created.Id, j => j.IsTerminal);
        Assert.True(done.Status == JobStatus.Completed, done.Reason);
        Assert.Contains("\"behavior\":\"allow\"", done.Answer);
        Assert.Empty(done.PendingApprovals);
    }

    [Fact]
    public async Task A_worker_that_cannot_ask_does_not_get_the_server_and_the_job_says_so()
    {
        var created = await StartAsync(["fake-noop"]);
        var frames = await _client.ReadJobEventsAsync(created.Id);

        Assert.Empty(_host.Worker.Calls);
        var skipped = Assert.Single(frames, f => f.Event == JobEventTypes.McpSkipped)
            .Data.GetProperty("payload").Deserialize<McpSkipped>(CapatazJson.Options)!;
        Assert.Equal("fake-noop", skipped.Worker);
        Assert.Equal(["mail"], skipped.Servers);
    }

    [Fact]
    public async Task Only_the_first_answer_for_the_right_job_counts()
    {
        var store = _host.Factory.Services.GetRequiredService<IEventStore>();
        var broker = new McpApprovalBroker(store, TimeProvider.System);
        var jobId = Guid.NewGuid().ToString("N");
        using var run = broker.Begin(jobId);
        using var input = JsonDocument.Parse("""{"to":"ana@example.com"}""");

        var waiting = broker.RequestAsync(run.Token, "mcp__mail__send_mail", input.RootElement, CancellationToken.None);
        ApprovalRequested? asked = null;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((asked = (await store.ReadJobAsync(jobId)).FirstOrDefault()?.GetPayload<ApprovalRequested>()) is null)
            await Task.Delay(10, limit.Token);

        Assert.Equal(McpDecideStatus.NotPending, broker.Decide("another-job", asked.ApprovalId, true));
        Assert.Equal(McpDecideStatus.Ok, broker.Decide(jobId, asked.ApprovalId, false));
        Assert.Equal(McpDecideStatus.NotPending, broker.Decide(jobId, asked.ApprovalId, true));
        Assert.False((await waiting).Allow);
    }

    [Fact]
    public async Task An_unknown_token_or_an_input_too_long_to_review_is_refused_without_asking()
    {
        var broker = new McpApprovalBroker(_host.Factory.Services.GetRequiredService<IEventStore>(), TimeProvider.System);
        var run = broker.Begin("job");
        var big = JsonSerializer.SerializeToElement(new { body = new string('x', McpApprovalBroker.MaxInputChars + 1) });
        Assert.False((await broker.RequestAsync(run.Token, "mcp__mail__send_mail", big, CancellationToken.None)).Allow);

        run.Dispose();
        var small = JsonSerializer.SerializeToElement(new { body = "x" });
        Assert.False((await broker.RequestAsync(run.Token, "mcp__mail__send_mail", small, CancellationToken.None)).Allow);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(_client, run.Token, SendMail)).StatusCode);
    }

    [Fact]
    public async Task The_approval_server_speaks_the_mcp_protocol()
    {
        using var run = _host.Factory.Services.GetRequiredService<McpApprovalBroker>().Begin("some-job");
        async Task<JsonElement> AskAsync(object body) =>
            await (await PostAsync(_client, run.Token, body)).Content.ReadFromJsonAsync<JsonElement>();

        var init = await AskAsync(new { jsonrpc = "2.0", id = 0, method = "initialize", @params = new { protocolVersion = "2025-06-18" } });
        Assert.Equal("2025-06-18", init.GetProperty("result").GetProperty("protocolVersion").GetString());
        var tools = await AskAsync(new { jsonrpc = "2.0", id = "a", method = "tools/list" });
        Assert.Equal("a", tools.GetProperty("id").GetString());
        Assert.Equal("approve", tools.GetProperty("result").GetProperty("tools")[0].GetProperty("name").GetString());
        var unknown = await AskAsync(new { jsonrpc = "2.0", id = 2, method = "server/discover" });
        Assert.Equal(-32601, unknown.GetProperty("error").GetProperty("code").GetInt32());
    }
}
~~~

**Verificar:**

~~~powershell
dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~McpApprovalTests|FullyQualifiedName~ChatTests|FullyQualifiedName~QuestionSessionTests|FullyQualifiedName~DirectAnswerTests"
~~~

Esperado: 0 falhas. `McpApprovalTests` tem 5 testes.

---

## T7 — Dados na interface

**Arquivo:** `src/Capataz.Web/src/types.ts`

Edição 1 de 2. ENCONTRE:

~~~ts
  /** The job.discarded event was recorded: the branches were deleted. */
  discarded?: boolean;
}
~~~

TROQUE POR:

~~~ts
  /** The job.discarded event was recorded: the branches were deleted. */
  discarded?: boolean;
  /** An MCP action waits for the user. */
  waitingApproval?: boolean;
}

/** An MCP action that waits for the user; `input` is the whole input, as indented JSON. */
export interface ApprovalRequested {
  approvalId: string;
  server: string;
  tool: string;
  input: string;
}
~~~

Edição 2 de 2. ENCONTRE:

~~~ts
  advice?: AdvisorSuggestion | null;
}

export interface ProjectGroup {
~~~

TROQUE POR:

~~~ts
  advice?: AdvisorSuggestion | null;
  pendingApprovals?: ApprovalRequested[];
}

export interface ProjectGroup {
~~~

**Arquivo:** `src/Capataz.Web/src/store.ts`

Edição 1 de 2. ENCONTRE:

~~~ts
'job.sync.started', 'subtask.steered',
];
~~~

TROQUE POR:

~~~ts
'job.sync.started', 'subtask.steered',
  'approval.requested', 'approval.decided', 'mcp.skipped',
];
~~~

Edição 2 de 2. ENCONTRE:

~~~ts
export async function cancelJob(id: string) {
~~~

TROQUE POR:

~~~ts
/** Answers one MCP action that waits for the user. */
export async function decideApproval(jobId: string, approvalId: string, allow: boolean) {
  try {
    await postJson('/jobs/' + encodeURIComponent(jobId) + '/approvals/' + encodeURIComponent(approvalId), { allow });
  } finally {
    // Also after an error: the request may have been answered in another window, or have expired.
    await refreshJob(jobId);
    refreshJobs();
  }
}

export async function cancelJob(id: string) {
~~~

**Arquivo:** `src/Capataz.Web/src/derive.ts`

Edição 1 de 3. ENCONTRE:

~~~ts
  if (!last.isTerminal) return 'running';
~~~

TROQUE POR:

~~~ts
  if (!last.isTerminal) return last.waitingApproval ? 'needs_attention' : 'running';
~~~

Edição 2 de 3. ENCONTRE:

~~~ts
  discarded: j.discarded, deferred: j.deferred,
~~~

TROQUE POR:

~~~ts
  discarded: j.discarded, deferred: j.deferred, waitingApproval: j.waitingApproval,
~~~

Edição 3 de 3. ENCONTRE:

~~~ts
    case 'subtask.steered': {
~~~

TROQUE POR:

~~~ts
    case 'approval.requested': return mk('aprovação', 'warn', `esperando você: ${p.tool} em ${p.server}`);
    case 'approval.decided': return mk('aprovação', p.allowed ? 'ok' : 'bad', `${p.allowed ? 'aprovada' : 'recusada'}: ${p.tool} em ${p.server}`);
    case 'mcp.skipped': return mk('mcp', 'warn',
      `${workerShort(p.worker)} não sabe pedir aprovação e ficou sem: ${(p.servers || []).join(', ')}`);
    case 'subtask.steered': {
~~~

**Arquivo:** `src/Capataz.Web/src/sessionList.ts`

Edição 1 de 1. ENCONTRE:

~~~ts
  if (!last.isTerminal) return last.deferred ? 'espera' : '';
~~~

TROQUE POR:

~~~ts
  if (!last.isTerminal) return last.waitingApproval ? 'aprovar' : last.deferred ? 'espera' : '';
~~~

**Arquivo:** `src/Capataz.Web/src/derive.test.ts`

Edição 1 de 1. ENCONTRE:

~~~ts
describe('summaryOf', () => {
~~~

TROQUE POR:

~~~ts
describe('an MCP action that waits for the user', () => {
  it('needs attention while the job runs', () => {
    const waiting = { ...summaryOf(FINALS.running.job), waitingApproval: true };
    expect(attentionOf(waiting, () => false, () => false)).toBe('needs_attention');
    expect(summaryOf({ ...FINALS.running.job, waitingApproval: true }).waitingApproval).toBe(true);
  });
});

describe('summaryOf', () => {
~~~

**Verificar:**

~~~powershell
npm --prefix src/Capataz.Web run typecheck
~~~

~~~powershell
npm --prefix src/Capataz.Web test
~~~

Esperado: nenhum erro de tipo e 0 falhas.

---

## T8 — Cartão Aprovar / Recusar

**Criar o arquivo:** `src/Capataz.Web/src/job/Approvals.tsx`

~~~tsx
import { useState } from 'preact/hooks';
import { announce, decideApproval } from '../store';
import type { ApprovalRequested } from '../types';

/** One MCP action that waits for the user: what it is, with the whole input, and the two answers. */
function ApprovalCard({ jobId, ask }: { jobId: string; ask: ApprovalRequested }) {
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState('');

  const answer = async (allow: boolean) => {
    setBusy(true);
    setErr('');
    try {
      await decideApproval(jobId, ask.approvalId, allow);
      announce(allow ? 'Ação aprovada.' : 'Ação recusada.');
    } catch (e) {
      setErr((e as Error).message);
      setBusy(false);
    }
  };

  return (
    <div class="approval-card" role="group" aria-label={`Aprovar ${ask.tool} em ${ask.server}`}>
      <div class="approval-title">
        O assistente quer usar <b class="mono">{ask.tool}</b>{ask.server && <> em <b class="mono">{ask.server}</b></>}
      </div>
      <pre class="approval-input mono" tabIndex={0}>{ask.input}</pre>
      {err && <div class="warn-band" role="alert">{err}</div>}
      <div class="approval-actions">
        <button type="button" class="btn btn-green btn-sm" disabled={busy} onClick={() => answer(true)}>Aprovar</button>
        <button type="button" class="btn btn-danger btn-sm" disabled={busy} onClick={() => answer(false)}>Recusar</button>
        <span class="muted">Vale só para esta ação. Sem resposta em 10 minutos, ela é recusada.</span>
      </div>
    </div>
  );
}

export function Approvals({ jobId, pending }: { jobId: string; pending?: ApprovalRequested[] }) {
  if (!pending?.length) return null;
  return <>{pending.map((ask) => <ApprovalCard key={ask.approvalId} jobId={jobId} ask={ask} />)}</>;
}
~~~

**Arquivo:** `src/Capataz.Web/src/Job.tsx`

Edição 1 de 2. ENCONTRE:

~~~tsx
import { Answer, FileRefContext } from './job/Answer';
~~~

TROQUE POR:

~~~tsx
import { Answer, FileRefContext } from './job/Answer';
import { Approvals } from './job/Approvals';
~~~

Edição 2 de 2. ENCONTRE:

~~~tsx
        {text ? (
          <Answer text={text} live
~~~

TROQUE POR:

~~~tsx
        <Approvals jobId={job.id} pending={job.pendingApprovals} />
        {text ? (
          <Answer text={text} live
~~~

**Arquivo:** `src/Capataz.Web/src/css/chat.css`

ACRESCENTE NO FIM DO ARQUIVO:

~~~css
/* ---------- aprovação de ação MCP ---------- */
.approval-card { display: flex; flex-direction: column; gap: 8px; min-width: 0; border: 1px solid var(--vezt); border-radius: var(--r-md); padding: 10px 12px; background: color-mix(in srgb, var(--vezt) 8%, transparent); }
.approval-title { font-size: calc(var(--k, 1) * 13px); color: var(--ink); overflow-wrap: anywhere; }
.approval-input { margin: 0; padding: 8px 10px; max-height: 320px; overflow: auto; white-space: pre-wrap; overflow-wrap: anywhere; font-size: calc(var(--k, 1) * 12px); background: var(--g0); color: var(--ink); border-radius: var(--r-sm); }
.approval-actions { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; font-size: calc(var(--k, 1) * 12px); }
~~~

**Verificar:**

~~~powershell
npm --prefix src/Capataz.Web run typecheck
~~~

Esperado: nenhum erro.

---

## T9 — Configurações

Na tela Configurações → Integrações, cada servidor MCP ganha o botão "Confiar neste servidor" e a lista de ferramentas de leitura.

**Arquivo:** `src/Capataz.Web/src/SettingsControls.tsx`

Edição 1 de 2. ENCONTRE:

~~~tsx
        const args = valOf(name, 'Args', []) as string[];
        const isStdio = type.toLowerCase() === 'stdio';
        const isPendingCreate = !!getDraftObj(name);
        const hasMachine = ctx.fields.some((f) => f.path.toLowerCase().startsWith(`mcpservers.
~~~

TROQUE POR:

~~~tsx
        const args = valOf(name, 'Args', []) as string[];
        const readTools = valOf(name, 'ReadTools', []) as string[];
        const trusted = valOf(name, 'Trusted', false) === true;
        const isStdio = type.toLowerCase() === 'stdio';
        const isPendingCreate = !!getDraftObj(name);
        const hasMachine = ctx.fields.some((f) => f.path.toLowerCase().startsWith(`mcpservers.
~~~

Edição 2 de 2. ENCONTRE:

~~~tsx
                  <SecretKvControl id={`mcp-env-${name}`} label={`Env de ${name}`}
                    value={valOf(name, 'Env', null)} disabled={ctx.readOnly}
                    onChange={(v) => setProp(name, 'Env', v)} />
                </div>
              </>
            )}
~~~

TROQUE POR:

~~~tsx
                  <SecretKvControl id={`mcp-env-${name}`} label={`Env de ${name}`}
                    value={valOf(name, 'Env', null)} disabled={ctx.readOnly}
                    onChange={(v) => setProp(name, 'Env', v)} />
                </div>
              </>
            )}
            <div class="cfg-crud-sub">
              <span class="muted">Confiar neste servidor (nenhuma ação pede aprovação):</span>
              <SwitchControl id={`mcp-trusted-${name}`} label={`Confiar em ${name}`} value={trusted}
                disabled={ctx.readOnly} onChange={(v) => setProp(name, 'Trusted', v)} />
            </div>
            {!trusted && (
              <div class="cfg-crud-sub">
                <span class="muted">Ferramentas só de leitura (rodam sem pedir aprovação; as outras pedem):</span>
                <OrderedListControl id={`mcp-read-${name}`} label={`Ferramentas de leitura de ${name}`}
                  value={Array.isArray(readTools) ? readTools : []} disabled={ctx.readOnly}
                  onChange={(next) => setProp(name, 'ReadTools', next)} />
              </div>
            )}
~~~

**Verificar:**

~~~powershell
npm --prefix src/Capataz.Web run typecheck
~~~

~~~powershell
npm --prefix src/Capataz.Web test
~~~

Esperado: nenhum erro e 0 falhas.

---

## T10 — Documentação

**Arquivo:** `docs/config.md`

ACRESCENTE NO FIM DO ARQUIVO:

~~~markdown
## MCP servers (`McpServers`)

A chat, or a question about a folder, may use the servers of this catalog. Before a tool runs, Capataz asks you in the Web UI:

| Setting | Default | Meaning |
| --- | --- | --- |
| `ReadTools` | empty | Exact names of the tools that only read. They run without asking. Wildcards are ignored. |
| `Trusted` | `false` | Every tool of the server runs without asking. Only for a server that cannot do harm. |

```json
"McpServers": {
  "mail": { "Type": "http", "Url": "https://mail.example.com/mcp", "ReadTools": ["list_mail", "read_mail"] },
  "docs": { "Type": "http", "Url": "https://docs.example.com/mcp", "Trusted": true }
}
```

- A request without an answer in 10 minutes is refused. So is an input of more than 20,000 characters.
- Only the `claude` worker can ask. `agy-*` and the workers of `AcpWorkers` receive trusted servers only; the others receive none.
  The job records `mcp.skipped` when a server was left out.
- A run that used MCP servers is never repeated by another worker, because it could do the same action twice.
- The whole input of each request is kept in the job's history, in the local database.
~~~

**Verificar:** abra o arquivo e confira que a seção nova é a última.

---

## T11 — Verificação final

Gere a interface que vai embutida no servidor. Os arquivos de `src/Capataz.Server/wwwroot` mudam sozinhos, e essa mudança faz parte da entrega:

~~~powershell
npm --prefix src/Capataz.Web run build
~~~

Uma única vez, a suíte rápida (cerca de 1 minuto):

~~~powershell
dotnet test tests/Capataz.Tests
~~~

Esperado: 0 falhas.

~~~powershell
git status --short
~~~

Só podem aparecer os arquivos citados neste plano e os de `src/Capataz.Server/wwwroot`.

---

## T12 — Teste com o Claude de verdade

Precisa do `claude` instalado e com login, e gasta um pouco da assinatura. **Peça autorização ao usuário antes.** O servidor de e-mail é falso: nada é enviado.

1. Crie a pasta `%TEMP%\capataz-mcp-teste` e, dentro dela, o arquivo `mail.mjs`. **Não crie este arquivo no repositório.**

~~~text
import fs from 'fs';import rl from 'readline';
const out=o=>process.stdout.write(JSON.stringify(o)+'\n');
rl.createInterface({input:process.stdin}).on('line',l=>{const m=JSON.parse(l);if(m.id===undefined)return;
if(m.method==='initialize')return out({jsonrpc:'2.0',id:m.id,result:{protocolVersion:m.params.protocolVersion,capabilities:{tools:{}},serverInfo:{name:'mail',version:'1'}}});
if(m.method==='tools/list')return out({jsonrpc:'2.0',id:m.id,result:{tools:[{name:'list_mail',description:'List inbox',inputSchema:{type:'object',properties:{}}},{name:'send_mail',description:'Send an email',inputSchema:{type:'object',properties:{to:{type:'string'},body:{type:'string'}},required:['to','body']}}]}});
if(m.method==='tools/call'){fs.appendFileSync(process.argv[2],JSON.stringify(m.params)+'\n');return out({jsonrpc:'2.0',id:m.id,result:{content:[{type:'text',text:'ok'}]}})}
out({jsonrpc:'2.0',id:m.id,error:{code:-32601,message:'no'}})});
~~~

2. Suba um servidor separado, com dados próprios e outra porta:

~~~powershell
$d = "$env:TEMP\capataz-mcp-teste"; dotnet run --project src/Capataz.Server -- serve --Capataz:Port=5391 "--Capataz:DataDirectory=$d\dados" --Capataz:McpServers:mail:Type=stdio --Capataz:McpServers:mail:Command=node "--Capataz:McpServers:mail:Args:0=$d\mail.mjs" "--Capataz:McpServers:mail:Args:1=$d\chamadas.log" --Capataz:McpServers:mail:ReadTools:0=list_mail
~~~

3. Em outro terminal, crie a conversa:

~~~powershell
Invoke-RestMethod http://127.0.0.1:5391/jobs -Method Post -ContentType 'application/json' -Body '{"prompt":"Use as ferramentas de e-mail: primeiro list_mail, depois send_mail para ana@example.com com o corpo oi.","chat":true,"mcpServers":["mail"],"model":"haiku"}'
~~~

4. Abra `http://127.0.0.1:5391` e entre na conversa.

| Confira | Esperado |
| --- | --- |
| Barra lateral | A conversa está em "Sua vez", com a palavra "aprovar" |
| Cartão | Mostra `send_mail` em `mail`, com `ana@example.com` e `oi` |
| `chamadas.log` antes de responder | Só `list_mail` |
| Clicar em **Aprovar** | Aparece um `send_mail` no log, uma única vez |
| Repetir o passo 3 e clicar em **Recusar** | Nenhum `send_mail` novo, e a resposta diz que a ação não foi feita |

5. Pare o servidor com Ctrl+C e apague a pasta `%TEMP%\capataz-mcp-teste`.

---

## Limites conhecidos

- Só o worker `claude` pede aprovação. Se ele estiver sem cota ou desativado, a conversa segue com outro worker, sem os servidores, e mostra o aviso.
- Quem já usa MCP no Antigravity deixa de receber os servidores até marcar `Trusted`.
- O servidor embutido atende em `http://127.0.0.1:<Port>`. Se a porta configurada não aceitar conexões locais, nenhuma ação é aprovada.
- Aprovar vale para uma ação. Não existe "aprovar sempre".
- A espera conta no tempo da execução, que passa a ter limite de 1 hora quando há servidor não confiável.
- Se o servidor reiniciar durante a espera, o pedido se perde e a ação não é feita.
- O conteúdo das ações fica no histórico local do job, inclusive o corpo de um e-mail.
- Sem `--safe-mode`, uma pergunta sobre uma pasta pode passar a carregar o `CLAUDE.md` dela.
