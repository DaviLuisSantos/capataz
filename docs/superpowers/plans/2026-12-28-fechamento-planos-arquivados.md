# Plano de Execução via Capataz — Fechamento das Lacunas dos Planos Arquivados

Data: 2026-12-28
Status: concluído

## Escopo

- **Incluído:** Todas as lacunas de código confirmadas na auditoria (Paridade `dsh-agent-teams`, Agente Generalista/Motion, Interface Prumo Etapa 8 + ajustes da Parte 1, Projetos CLI/testes, Velocidade v3 teste faltante, Visualizador de Agentes com `tooMany` e remoção de `FlowGraph`/`Orbit` órfãos, e higiene dos documentos de planos).
- **Fora de escopo:** RAG Fase 4 (embeddings/reranker/PT→EN), medições/benchmarks empíricos (B5 6.3, `#89`–`#92`, B3/B4/Motion T0+T25), experimentos rejeitados por medição (T14c `RuleAdvisor < 600` e T15 `TaskWorktreePool`), e persistência de `TaskQueue` em SQLite.

## Ondas e Jobs

| Onda | Job | Escopo | Status | Job ID | Merge |
|---|---|---|---|---|---|
| 1 | W1-A | Paridade `dsh-agent-teams` (`MemberPool.Woken`, `MemberMaxDepth`, `JobMcp`, `source` em `PATCH /jobs/{id}/plan`) | Concluído e mergeado | `01a2bd2074947d1293c8de36e4f44660` | `9867de85` |
| 1 | W1-B | Generalista & Motion (T11 `remotion-geometry.mjs`, `JobVerifier` coleta, `WorktreeAssets.SyncAdopted`, revisão pós-`FinalRender`) | Concluído e mergeado (47/47 testes verdes) | `01a2bd20775172d1b17f5d930930b2b5` | `03feb930` |
| 1 | W1-C | `ClaudeWorker` allowlist `CommandPolicy` (T20) + Prumo Etapa 8 backend (`WebSearch`) | Concluído e mergeado (41/41 testes próprios verdes) | `01a2bd2077d67cc2885f772714481680` | `00cfc8d7` |
| 1 | W1-D | Projetos CLI (`--workspace` por nome + aliases `show`/`refresh`), `NewProject --install-skills`, `WorkspaceJobFlowTests` e `WebResearcherTests` | Concluído e mergeado | `01a2bd20785e7890a3e2254b6bbf59ed` | `93c7298c` |
| 2 | W2-A | MCP: `source: "mcp"` em `capataz_amend_task` e `repoPath` opcional com `continuesFrom` | Concluído e mergeado | `01a2bd2dd89778b29168fb1f404d7ecc` | `06335e18` |
| 2 | W2-B | Web: `PreviewTab` (T14 comparar/lightbox), Visualizador (`tooMany` + remover `FlowGraph`/`Orbit`) e limpeza de `Pipeline` | Concluído e mergeado (ajuste do `PreviewTab.test.ts` feito na T1) | `01a2bd2dd9677d3c87c6ce0961773542` | `ddc946eb` |
| 2 | W2-C | Web: metadados `Team.*`/`AllowWebSearch`, `ProviderMark` em `SessionRow`, e botão `WebSearch` no `Composer` | Concluído e mergeado | `01a2bd2dda0f7cf898e8e372f3f7ca98` | `17c06c1b` |
| 3 | T1 a T4 | Correções da análise de 28/12/2026 e higiene documental (abaixo) | Concluído, sem commit | - | - |
| 4 | Local | `wwwroot` e verificação final (abaixo) | Concluído, sem commit | - | - |

## O que as Ondas 1 e 2 entregaram

### O que já foi entregue e validado
- **Onda 1 (100% mergeada):**
  - `W1-D` (`93c7298c`), `W1-C` (`00cfc8d7`), `W1-A` (`9867de85`) e `W1-B` (`03feb930`) integrados na `main` sem conflitos.
  - `dotnet build Capataz.sln --nologo` passou com 0 erros.
  - Testes específicos do `W1-B` (`MotionEngineTests`, `FinalRenderTests`, `JobVerifierArtifactTests`, `CheckPipelineTests`): **47/47** verdes.
  - Testes próprios do `W1-C` (`ClaudeWorkerPolicyTests`, `ClaudeWorkerTests`, `ConfigSchemaTests`): **41/41** verdes. Falha reportada na verificação do Capataz, pré-existente, em `ArchitectureTests` (`Workers` referenciando `Capataz.Core.Budget.FreeCallScope` vindo do commit `de8bdb1f`).
- **Onda 2 (100% mergeada):**
  - `W2-A` (`06335e18`), `W2-B` (`ddc946eb`) e `W2-C` (`17c06c1b`) integrados na `main` sem conflitos.
  - `npm --prefix src/Capataz.Web test`: **46/47** suites e **708/708** testes passando. Única falha: erro de coleta em `src/Capataz.Web/src/panel/PreviewTab.test.ts`.

## Análise de 28/12/2026

Rodar a suíte inteira mostrou 4 falhas .NET, e não só a do `ArchitectureTests`; o CI da `main` está vermelho desde `de8bdb1f`.

| Falha | Origem | Correção |
|---|---|---|
| `CommandPolicyTests.Claude_arguments_do_not_change_with_a_policy` | W1-C | T1: o Claude volta a ficar sem `Bash` |
| `TaskFlowTests` (1 caso rápido e 4 lentos, que o release roda) | `de8bdb1f` | T1: `Build.TaskOrchestrator` passa opções padrão |
| `BaseConfigPolicyTests.Base_holds_no_value_equal_to_the_code_default` | `de8bdb1f` | T1: tirar do `base.json` os valores repetidos |
| `ArchitectureTests` (`Workers` usa `Budget`) | `de8bdb1f` | T2 |

**T20 no Claude, revertida.** O plano de motion mandava deixar o Claude sem comandos se um comando fora da lista não fosse negado, e o teste
de 22/12/2026 mostrou que não era. O W1-C ligou o `Bash` sem repetir esse teste. Só religar depois de um `claude -p` real negar `whoami`
com `ffprobe` na lista. A pesquisa na web (`AllowWebSearch`) fica.

## Contratos

`src/Capataz.Core/Contracts/FreeCallContext.cs` (o que os workers enxergam; `FreeCallScope`, em `Budget`, herda e implementa):

```csharp
internal abstract class FreeCallContext
{
    internal static FreeCallContext? Current { get; }        // o AsyncLocal passa a morar aqui
    internal sealed class Refused(CancellationToken token) : OperationCanceledException(token);
    internal abstract bool Enforcing { get; }
    internal abstract bool Paused { get; }
    internal abstract CancellationToken Token { get; }
    internal abstract void Stop(string reason, DateTimeOffset? resumeAt = null);
    internal IDisposable Enter();
    // Sem contexto ou com free = false, envia direto; senão chama SendReservedAsync do contexto.
    internal static Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, HttpCompletionOption completion,
        CancellationToken token, string provider, string model, IFreeQuotaTracker? quota, bool free = true, Action? onSend = null);
    protected abstract Task<HttpResponseMessage> SendReservedAsync(...); // os mesmos parâmetros, sem free
}
```

`RequestFingerprint` muda de `Budget` para `Contracts`, sem alteração. Outro membro que um worker use de `FreeCallScope` entra como abstrato.

## Regras do executor

- Nada de `git add`, commit, stash ou checkout: há mudanças do usuário em `src/Capataz.Web/src/settings/team.ts` e `team.test.ts`; não tocar nelas.
- Só a T2 roda `dotnet build` ou `dotnet test`: as tarefas dividem a mesma pasta e a compilação de uma travaria a da outra.
- Manter o fim de linha que cada arquivo já tem.

## T1: Falhas pequenas e a volta atrás da T20
- Arquivos: `src/Capataz.Core/Workers/ClaudeWorker.cs`, `src/Capataz.Core/Workers/IWorker.cs`, `tests/Capataz.Tests/ClaudeWorkerPolicyTests.cs`, `tests/Capataz.Tests/Support/Build.cs`, `config/base.json`, `src/Capataz.Web/src/panel/PreviewTab.test.ts`, `docs/config.md`, `docs/kinds.md`
- Fazer:
  - `ClaudeWorker.BuildArguments`: tirar tudo o que `7be91834` acrescentou por causa de `Commands` (`bashAllowed`, `allowBash`, `DeniedToolsWithoutBash`, `ForbiddenPrefixChars`, `SanitizeCommandPrefix`) e manter o de `AllowWebSearch`. Um comentário curto diz por que `Commands` não muda os argumentos.
  - `IWorker.cs`: o comentário de `Commands` volta a citar só o gemini como quem impõe a lista.
  - `ClaudeWorkerPolicyTests`: apagar o teste do `Bash` por prefixo (`CommandPolicyTests` já cobre a regra); os de WebSearch ficam.
  - `Build.TaskOrchestrator`: `options ?? Options.Create(new CapatazOptions())`.
  - `base.json`: tirar `ReservePercent` e `UnknownLimit` de `FreeCalls`.
  - `PreviewTab.test.ts`: `vi.mock('dompurify', ...)` com `addHook` e `sanitize`.
  - `docs/config.md`: `Capataz:ClaudeWorker:AllowWebSearch` (padrão `false`; só conversa ou pergunta, só com o pedido na mensagem; `WebFetch` segue negado) e, em `Kinds:<tipo>:Commands`, que o Claude não roda comandos. `docs/kinds.md`: `--install-skills` em `capataz new motion`.
- Pronto quando: `npx vitest run src/panel/PreviewTab.test.ts` passa; `grep -n "Bash(" src/Capataz.Core/Workers/ClaudeWorker.cs` não acha nada.
- Depende de: - | modelo: sonnet | esforço: medium

## T2: `Workers` sem `Budget`
- Arquivos: `src/Capataz.Core/Contracts/FreeCallContext.cs` (novo), `src/Capataz.Core/Contracts/RequestFingerprint.cs` (movido de `Budget/`), `src/Capataz.Core/Budget/FreeCallScope.cs`, `src/Capataz.Core/Workers/{GeminiClient,GeminiWorker,OpenCodeWorker,OpenRouterClient,OpenRouterGateway}.cs`, `tests/Capataz.Tests/RequestFingerprintTests.cs`, `tests/Capataz.Tests/FreeCallScopeTests.cs`, `tests/Capataz.Tests/FreeQuotaClientIntegrationTests.cs`
- Fazer: seguir Contratos. É só mudança de lugar: a mesma ordem de reserva, trava, tratamento do 429 e liberação. `FreeCallScope.Current` continua existindo, tipado como `FreeCallScope?`, para `Jobs` e `Orchestration`, que não mudam.
- Pronto quando: `dotnet build Capataz.sln --nologo` sem erros e `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~ArchitectureTests|FullyQualifiedName~FreeCall|FullyQualifiedName~FreeQuota|FullyQualifiedName~RequestFingerprint|FullyQualifiedName~Gemini|FullyQualifiedName~OpenRouter|FullyQualifiedName~OpenCode"` passa.
- Depende de: - | modelo: sonnet | esforço: high (contexto assíncrono e reserva concorrente de cota)

## T3: Situação dos planos de motion e velocidade
- Arquivos: `docs/superpowers/plans/2026-12-22-agente-generalista-motion.md`, `docs/superpowers/plans/2026-12-22-agente-generalista-motion-estado.md`, `docs/superpowers/plans/2026-12-22-velocidade-v3.md`
- Fazer: conferir cada tarefa no código e nos testes. No alto de cada plano, uma tabela "Situação em 28/12/2026" (tarefa, situação, evidência: arquivo, teste ou commit). Marcar `[x]` só nos passos de tarefa confirmada. Medições (T0 e T25 de motion, B3) e experimentos rejeitados (T14c e T15 de velocidade) ficam `[ ]`, como "fora de escopo" na tabela. T20 de motion: "parcial: só gemini". No arquivo de estado, corrigir o que mudou (ex.: `capataz new --install-skills`) e manter a decisão sobre o Claude.
- Pronto quando: toda tarefa dos dois planos está na tabela com evidência, e nenhuma medição nem experimento rejeitado aparece como feito.
- Depende de: - | modelo: sonnet | esforço: medium

## T4: Situação dos demais planos
- Arquivos: `docs/PLANO.md`, `docs/superpowers/plans/2026-12-13-projetos-sessoes.md`, `docs/superpowers/plans/2026-12-14-projetos-v2.md`, `docs/superpowers/plans/2026-12-25-dsh-agent-teams-parity.md`, `docs/interface-prumo-implementation-plan.md`, `docs/superpowers/specs/2026-12-25-visualizador-de-agentes-design.md`
- Fazer: o mesmo critério da T3. Em `PLANO.md`, só mudar item com evidência no código; as medições (issues #89 a #92) ficam abertas. Prumo: trocar "Nada foi implementado" pela situação de cada etapa. Visualizador: conferir em `TeamGraph.tsx` e `BigOrbit.tsx` o que a aba Equipe desenha hoje e corrigir o texto da órbita (C), removida. `.claude/plans/2026-11-26-lacunas-telemetria.md` saiu do escopo: não existe nesta máquina e a pasta é ignorada pelo git.
- Pronto quando: cada arquivo diz a situação atual com evidência, sem item marcado por suposição.
- Depende de: - | modelo: sonnet | esforço: medium

## Ondas

| Onda | Tarefas | Verificação | Status |
|---|---|---|---|
| 3 | T1, T2, T3, T4 | build; as 4 classes que falhavam, com os casos lentos de `TaskFlowTests`; `npm test` | concluída |
| 4 | Local: `npm run build` e LF do `wwwroot` | `dotnet build`, `dotnet test tests/Capataz.Tests` e `npm test` com **zero** falhas | concluída |

O `wwwroot` sai do código com as mudanças locais de `team.ts`: os dois precisam ir no mesmo commit.

## Resultado

Em 28/12/2026: build com 0 erros; .NET com 4.612 testes passando, 0 falhas e 12 ignorados; `TaskFlowTests` com os casos lentos, 11 de 11; web, 715 de 715.

Ficou aberto: teste de Range/206 dos artefatos (motion T5), geometria do Remotion num projeto real (motion T11) e a conferência do Prumo no app aberto (Anexo A).
