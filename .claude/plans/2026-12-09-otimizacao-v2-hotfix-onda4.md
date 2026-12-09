# Plano: Otimização v2 — Hotfix pós-Onda 3 + Onda 4 (relatório v2)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: otimizacao-v2-hotfix-onda4 | Criado: 2026-12-09 | Limite de turnos: 35
Verificação final: `dotnet build Capataz.sln && dotnet test Capataz.sln && cd src/Capataz.Web && npm run build`
Sujos antes: ?? "reports/Otimização de workflow, modelos e providers (v2 - pós-Onda 3).md"; ?? "reports/Orquestrador e roteador de IAs.md"; ?? "research_notes/Orquestrador e roteador de IAs/"

Fonte: `reports/Otimização de workflow, modelos e providers (v2 - pós-Onda 3).md` (P1#n = tabela da Parte 1; §2.x = seções da Parte 2). Escopo: Parte 1 inteira + Onda 4 (§2.1, §2.2, §2.4, §2.6 só RepoMap 2.0, §2.7 só streaming). Onda 5 fora.
Regras para todo executor: strings C# com `\n` ficam como escape (nunca quebra de linha real dentro do literal); raw string interpolada com JSON precisa de `$` suficientes (`$$$`…) para as chaves; testes novos em arquivo próprio da tarefa; teste existente só se estiver na lista; membro usado por teste deve ser `public` (não há InternalsVisibleTo).

## Contratos
Criados na Onda 0 (T1), salvo indicação. Campo novo em record persistido/compartilhado entra no FIM com default.
- `src/Capataz.Core/Jobs/ILead.cs`: `LeadRequest(..., bool ReproTest = false, Func<string, ValueTask>? OnLine = null, string? Memory = null)` (OnLine recebe cada linha crua de stdout do lead; Memory = bloco de memória já formatado).
- `src/Capataz.Core/Jobs/ISubtaskRunner.cs`: `SubtaskRunRequest(..., string? Memory = null)` no fim.
- `src/Capataz.Core/CapatazOptions.cs`:
  - `LeadOptions.StablePrefix` (bool, default `true`).
  - `AntigravityProfileOptions`: `bool? CheapRepair`, `bool? AnswersInPlace`, `int? MaxContextTokens` (null = default do catálogo).
  - Seção top-level de verificação (onde estão `MaxConcurrentVerifications`/`WarmPool`): `bool FastGate = false`, `bool PrewarmOnPlan = false`.
  - `string? Mergiraf = null` em `CapatazOptions` (null/"" = desligado; "auto" = procurar `mergiraf` no PATH; outro valor = caminho do executável).
  - Nova `RepoMemoryOptions Memory` em `CapatazOptions`: `bool Enabled = false`, `int MaxItems = 5`, `int TtlDays = 60`.
- `src/Capataz.Core/Events/TaskEvent.cs`: `EventTypes.AnswerDelta = "answer.delta"` (efêmero, como `worker.output`); `public sealed record AnswerDelta(string Text, bool Reset = false)` (Reset=true: descartar o rascunho, nova tentativa).
- `src/Capataz.Core/Memory/RepoMemory.cs` (novo, T1): `public sealed record RepoMemoryItem(string RepoKey, string Polarity /* "positive" | "negative" */, string Text, IReadOnlyList<string> Files, string SourceJobId, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt)`; `public interface IRepoMemoryStore { Task AddAsync(RepoMemoryItem item, CancellationToken ct); Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now, CancellationToken ct); }`; `public static class RepoMemoryFormat { public static string? Render(IReadOnlyList<RepoMemoryItem> items); }` (null se vazio; linhas "- evite: …" / "- confirmado: …"). RepoKey = `ArmStatistics.RepoKey(repoPath)` (src/Capataz.Core/Stats/ArmStats.cs:110).
- Criados por tarefas (não por T1):
  - `src/Capataz.Core/Verification/TestImpact.cs` (T7): `public static class TestImpact { public static string? Narrow(string command, IReadOnlyList<string> changedFiles); }` → comando filtrado ou null (= rodar o completo).
  - `Verifier.PrewarmAsync(string repo, string commit, string verifyPath, string? command, CancellationToken ct)` (T7): só com `WarmPool`; nunca segura slot quando `MaxConcurrentRuns == 1`.
  - `WorktreeManager.Mergiraf { get; init; }` (string? caminho resolvido) (T8).
  - `SqliteRepoMemoryStore(IDbContextFactory<CapatazDbContext> factory) : IRepoMemoryStore` e `RepoMemoryConsolidator(IEventStore store, IRepoMemoryStore memory, IOptions<CapatazOptions> options, TimeProvider time)` com `Task ConsolidateAsync(string jobId, CancellationToken ct)` (T9), sem LLM.
  - `JobVerifier.PrewarmAsync(string jobId, string repoPath, string commit, string? command, CancellationToken ct)` (T12): repassa a `Verifier.PrewarmAsync` com `paths.VerifyWorktree($"job-{id8}")`.
  - `RepoMap.BuildAsync(..., bool symbols = true, string? focus = null)` (T10): `focus` (texto do pedido) só reordena; não entra na chave do cache.
  - `public sealed class AnswerDeltaParser { public string? Feed(string line); }` em `src/Capataz.Core/Workers/AnswerDeltaParser.cs` (T11).
  - `AntigravityLead(AntigravityLeadOptions options, AntigravityOptions? shared = null)` (T3); `DiffCritic(..., CodexAppServerClient? appServer = null)` no fim (T4); `ClaudeUsageReader(..., RateLimitTelemetry? telemetry = null)` no fim (T6); `TaskRunner(..., ProcessSlots? slots = null)` no fim (T6); `JobRunner(..., TaskEventHub? hub = null, IRepoMemoryStore? memory = null)` no fim (T12).

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln` | correções: 0
- [x] Onda 2: T7 ✓, T8 ✓, T9 ✓, T10 ✓, T11 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln` | correções: 1
- [x] Onda 3: T12 ✓, T13 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln && cd src/Capataz.Web && npm run build` | correções: 1
- [x] Onda 4: T14 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln && cd src/Capataz.Web && npm run build` | correções: 0

## T1
- O que: criar todos os Contratos marcados "T1" (LeadRequest/SubtaskRunRequest, opções, AnswerDelta, RepoMemory.cs com `RepoMemoryFormat.Render`). Defaults conservadores (nada muda de comportamento). Testes do Render e dos defaults.
- Arquivos: src/Capataz.Core/Jobs/ILead.cs, src/Capataz.Core/Jobs/ISubtaskRunner.cs, src/Capataz.Core/CapatazOptions.cs, src/Capataz.Core/Events/TaskEvent.cs, src/Capataz.Core/Memory/RepoMemory.cs (novo), tests/Capataz.Tests/ContractsV2Tests.cs (novo)
- Depende de: —
- Pronto quando: compila; defaults conferidos por teste.
- modelo: sonnet | esforço: low

## T2
- O que: P1#2 `ClaudeLead`: com `options.StablePrefix` usar `ClaudeEnvironment.Overrides(stablePrefix: true)` e as flags `--disable-slash-commands --strict-mcp-config` (como ClaudeWorker.cs); repassar cada linha de stdout a `request.OnLine` (hoje o callback devolve `ValueTask.CompletedTask`), sem quebrar o parse nem o `ReportRateLimit`.
- Arquivos: src/Capataz.Core/Jobs/ClaudeLead.cs, tests/Capataz.Tests/ClaudeLeadTests.cs, tests/Capataz.Tests/ClaudeLeadPrefixTests.cs (novo)
- Depende de: T1
- Pronto quando: argv/env com e sem StablePrefix testados; OnLine recebe as linhas do fake.
- modelo: sonnet | esforço: medium

## T3
- O que: Antigravity. P1#5 `AntigravityLead(options, shared)`: `--settings` com `shared.PermissionsJson`, prefixo `shared.Instructions`, `FailOnOutput` (mesma regex/timeout de AntigravityWorker.cs:109) e `request.OnLine`. P1#6 `WorkerDefaults.Resolve`: perfil usa `CheapRepair ?? false`, `AnswersInPlace ?? false`, `MaxContextTokens ?? null`; `AntigravityStream.ReadUsage` lê `cache_write_tokens` (ou `cache_creation_tokens`) quando presente. P1#4 `WorkerActivityParser.FromAgyStep`: emite atividade só quando `step_index` (ou, sem ele, `(tool, target)`) muda.
- Arquivos: src/Capataz.Core/Jobs/AntigravityLead.cs, src/Capataz.Core/Workers/AntigravityStream.cs, src/Capataz.Core/Workers/WorkerCatalog.cs, src/Capataz.Core/Workers/WorkerActivityParser.cs, tests/Capataz.Tests/AntigravityWorkerTests.cs, tests/Capataz.Tests/AntigravityStreamTests.cs, tests/Capataz.Tests/WorkerCatalogTests.cs, tests/Capataz.Tests/ActivityFormatsTests.cs
- Depende de: T1
- Pronto quando: 4 ACTIVE do mesmo step_index → 1 atividade; lead com FailOnOutput falha; perfil com CheapRepair=true elegível; testes passam.
- modelo: sonnet | esforço: medium

## T4
- O que: P1#9 `DiffCritic`: codex devolve `Tokens` (de `CodexRunAccumulator.Usage`) e custo; claude extrai usage/custo do envelope JSON (reusar `ClaudeWorker.Parse`); com `appServer` não nulo, o crítico codex roda via `CodexAppServerClient.RunTurnAsync(readOnly: true)`; `ClaudeEnvironment.Overrides(stablePrefix: true)`.
- Arquivos: src/Capataz.Core/Jobs/DiffCritic.cs, tests/Capataz.Tests/DiffCriticTests.cs, tests/Capataz.Tests/DiffCriticUsageTests.cs (novo)
- Depende de: T1
- Pronto quando: CriticReview com Tokens/CostUsd para codex e claude (fakes); caminho app-server testado com o fake node existente.
- modelo: sonnet | esforço: medium

## T5
- O que: P1#8 `JobSummaryCache`: depois que o Summary de um job terminal é calculado, liberar `entry.Events` (guardar Summary + lastId); evento novo depois disso recarrega o stream do `IEventStore` e redobra. Trocar `entry.Events = [.. entry.Events, e]` por lista mutável sob o lock existente. P1#10 `CodexAppServerClient`: descartar o `_idleCts` antigo (Dispose no fim de `ExpireAsync`/finally, nunca antes do uso do token).
- Arquivos: src/Capataz.Server/JobSummaryCache.cs, src/Capataz.Core/Workers/CodexAppServerClient.cs, tests/Capataz.Tests/JobListCacheTests.cs, tests/Capataz.Tests/CodexAppServerClientTests.cs
- Depende de: T1
- Pronto quando: teste: job terminal libera eventos e `job.merged` posterior atualiza o resumo; testes existentes passam.
- modelo: sonnet | esforço: high

## T6
- O que: P1#3 `ClaudeUsageReader(..., telemetry)`: `Peek()` sobrepõe a utilização de `telemetry.Latest("claude")` às janelas session/semana quando o snapshot é mais novo que o último poll (5h → sessão, 7d → semana; fração → %). P1#7 `TaskRunner(..., slots)`: cada loop adquire um `ProcessSlots` compartilhado antes de rodar a task e solta ao fim (o mesmo pool que RepairEngine/DirectAnswerer/DiffCritic usam); nada dentro da task pode pedir slot de novo (Verifier usa SlotSet próprio, OK).
- Arquivos: src/Capataz.Core/Budget/ClaudeUsage.cs, src/Capataz.Core/Orchestration/TaskQueue.cs, tests/Capataz.Tests/ClaudeUsageTests.cs, tests/Capataz.Tests/TaskRunnerSlotsTests.cs (novo)
- Depende de: T1
- Pronto quando: Peek reflete snapshot novo; com slots=1, task e auxiliar não rodam ao mesmo tempo (teste).
- modelo: sonnet | esforço: high

## T7
- O que: §2.1. `TestImpact.Narrow`: `dotnet test` → acrescenta `--filter "FullyQualifiedName~A|FullyQualifiedName~B"` com os nomes (sem extensão) dos .cs alterados (testes e fontes, `Foo.cs` → `Foo`); `vitest`/`npx vitest` → `vitest related --run <arquivos ts/js>`; `pytest` → `--testmon` só se `pytest-testmon` estiver detectável (senão null); qualquer outro → null; lista vazia → null. `TaskOrchestrator.VerifyAsync`: com `FastGate` e `ChangesCommitted.Files`, roda o comando estreitado (fallback para o completo se null). Integração e reparos continuam com o comando completo (não quebra `JobVerifier.ReuseAsync`). `Verifier.PrewarmAsync` (contrato).
- Arquivos: src/Capataz.Core/Verification/TestImpact.cs (novo), src/Capataz.Core/Orchestration/TaskOrchestrator.cs, src/Capataz.Core/Verification/Verifier.cs, tests/Capataz.Tests/TestImpactTests.cs (novo), tests/Capataz.Tests/VerifierWarmPoolTests.cs
- Depende de: T1
- Pronto quando: Narrow coberto por casos; subtarefa com FastGate usa o filtro; prewarm prepara slot no commit (teste com pool).
- modelo: sonnet | esforço: high

## T8
- O que: §2.2. `WorktreeManager.Mergiraf`: quando definido, `StartMergeAsync` e `MergeAsync` passam `-c merge.mergiraf.name=mergiraf -c "merge.mergiraf.driver=<exe> merge --git %O %A %B -s %S -x %X -y %Y -p %P" -c core.attributesFile=<arquivo>` onde `<arquivo>` é um attributes gerado no DataDirectory/pasta temporária do Capataz (`*.cs *.ts *.tsx *.js *.json *.py *.go *.rs *.yaml *.yml merge=mergiraf`). Nunca escrever em `.git/info/attributes` (é compartilhado com o repo do usuário). `ResetWorktreeAsync` preserva também `.testmondata`. `Doctor`: detectar `mergiraf` (opcional, não reprova).
- Arquivos: src/Capataz.Core/Git/WorktreeManager.cs, src/Capataz.Cli/Doctor.cs, tests/Capataz.Tests/WorktreeMergeTests.cs, tests/Capataz.Tests/MergirafTests.cs (novo)
- Depende de: T1
- Pronto quando: teste confere os `-c` (merge driver fake: script que resolve o conflito) e que `.git/info/attributes` não é criado; sem Mergiraf nada muda.
- modelo: sonnet | esforço: high

## T9
- O que: §2.4. Tabela `repo_memories` (Id, RepoKey, Polarity, Text, FilesJson, SourceJobId, CreatedAt, ExpiresAt) com índice (RepoKey, ExpiresAt) via migration EF nova (Designer + snapshot). `SqliteRepoMemoryStore`: `RelevantAsync` filtra não expirados do repo, pontua por arquivos em comum + termos do prompt presentes no Text, devolve os `max` melhores. `RepoMemoryConsolidator.ConsolidateAsync(jobId)`: só para job terminal que teve `RepairFinished` ou `CriticFinished` com achado `blocking`; gera 1–2 itens determinísticos: negativo a partir do motivo da falha reparada/achados bloqueantes (arquivo + mensagem curta), positivo quando o reparo teve sucesso ("<arquivos>: <reason> corrigido por <worker>"); TTL = `Memory.TtlDays`; idempotente por SourceJobId.
- Arquivos: src/Capataz.Core/Persistence/EventStore.cs, src/Capataz.Core/Persistence/Migrations/<timestamp>_AddRepoMemories.cs (novo), src/Capataz.Core/Persistence/Migrations/<timestamp>_AddRepoMemories.Designer.cs (novo), src/Capataz.Core/Persistence/Migrations/CapatazDbContextModelSnapshot.cs, src/Capataz.Core/Memory/SqliteRepoMemoryStore.cs (novo), src/Capataz.Core/Memory/RepoMemoryConsolidator.cs (novo), tests/Capataz.Tests/RepoMemoryTests.cs (novo)
- Depende de: T1
- Pronto quando: migration aplica em banco novo e existente; consolidação gera itens só nos casos previstos e não duplica; relevância ordena por arquivo/termo; expirados somem.
- modelo: sonnet | esforço: high

## T10
- O que: §2.6 RepoMap 2.0 + P1#10. `git ls-tree` define as linguagens presentes; `git grep` de símbolos só nelas, em paralelo (máx. 3). Ordem: `src/` (e pastas não-teste) antes de `tests/`/`test/`/`*Tests*`; dentro, rank por referências cruzadas simplificado (quantos outros arquivos citam os símbolos públicos do arquivo, via um `git grep -c -F` em lote) + boost para arquivos/símbolos cujos nomes aparecem em `focus`. Cache continua por (repo, commit, maxChars, symbols) guardando dados crus; ranking por `focus` aplicado depois.
- Arquivos: src/Capataz.Core/Jobs/RepoMap.cs, tests/Capataz.Tests/RepoMapTests.cs, tests/Capataz.Tests/RepoMapRankTests.cs (novo)
- Depende de: T1
- Pronto quando: repo só C# não roda grep de outras linguagens; src antes de tests no corte; arquivo citado no focus sobe; testes existentes passam.
- modelo: sonnet | esforço: high

## T11
- O que: §2.7 streaming (núcleo). `AnswerDeltaParser.Feed(line)` extrai texto incremental de: codex app-server `item/agentMessage/delta` e `item/completed` agentMessage final; codex exec `item.completed` agent_message; claude stream-json `assistant` blocos `text`; dsh `{"type":"text"}`; agy `step_update` agent_response `text_delta`; linha sintética do ACP `{"type":"agent_message_chunk","text":…}`. `AcpWorker.HandleUpdateAsync` passa a emitir essa linha sintética via `onProgress` para cada chunk. `DirectAnswerer`: no callback de progresso, publica `answer.delta` (Transient, jobId) com o texto; ao iniciar nova tentativa publica `AnswerDelta("", Reset: true)`.
- Arquivos: src/Capataz.Core/Workers/AnswerDeltaParser.cs (novo), src/Capataz.Core/Workers/AcpWorker.cs, src/Capataz.Core/Jobs/DirectAnswerer.cs, tests/Capataz.Tests/AnswerDeltaTests.cs (novo), tests/Capataz.Tests/DirectAnswerTests.cs
- Depende de: T1
- Pronto quando: cada fixture de tests/Capataz.Tests/Fixtures/cli com texto gera deltas; DirectAnswer publica answer.delta (SubscribeJob no teste).
- modelo: sonnet | esforço: medium

## T12
- O que: integração no JobRunner. Ctor `(..., TaskEventHub? hub = null, IRepoMemoryStore? memory = null)`. (a) Com `Memory.Enabled` e store, `RelevantAsync(RepoKey, prompt, [], MaxItems)` em paralelo com o RepoMap; `RepoMemoryFormat.Render` vai em `LeadRequest.Memory` e, via JobScheduler, em `SubtaskRunRequest.Memory`. (b) `RepoMap.BuildAsync(..., focus: job.Prompt)`. (c) `LeadRequest.OnLine` publica `worker.output` e `worker.activity` (WorkerActivityParser) com jobId e subtaskId "lead". (d) Com `WarmPool && PrewarmOnPlan`, dispara `Verifier.PrewarmAsync(repo, BaseCommit, …, BuildCommand)` sem aguardar, durante o PlanAsync (erros só logados). `LeadPrompt`/`SubtaskPrompt` renderizam `Memory` depois do cabeçalho dinâmico (LeadPrompt: após "Job-specific constraints:", antes do PreviousError; SubtaskPrompt: junto do ConversationBlock), sem mexer no prefixo estável.
- Arquivos: src/Capataz.Core/Jobs/JobVerifier.cs, src/Capataz.Core/Jobs/JobRunner.cs, src/Capataz.Core/Jobs/JobScheduler.cs, src/Capataz.Core/Jobs/LeadPrompt.cs, src/Capataz.Core/Jobs/SubtaskPrompt.cs, tests/Capataz.Tests/PromptOrderTests.cs, tests/Capataz.Tests/JobRunnerMemoryTests.cs (novo)
- Depende de: T2, T7, T9, T10
- Pronto quando: prefixo estável inalterado (PromptOrderTests); memória aparece no prompt do lead e da subtarefa; lead publica worker.output; prewarm chamado quando ligado.
- modelo: sonnet | esforço: high

## T13
- O que: §2.7 UI/CLI. Web: `answer.delta` em TYPES; store acumula rascunho por job (Reset zera; ao job terminar, a resposta final substitui); `Job.tsx` mostra o rascunho em `<Answer>` enquanto o job de pergunta roda. CLI: `LiveRenderer` escreve os deltas (texto corrido) em pergunta; sem duplicar a resposta final no rodapé quando já foi exibida inteira.
- Arquivos: src/Capataz.Web/src/store.ts, src/Capataz.Web/src/types.ts, src/Capataz.Web/src/Job.tsx, src/Capataz.Server/wwwroot/app.js, src/Capataz.Server/wwwroot/app.css, src/Capataz.Cli/LiveRenderer.cs, src/Capataz.Cli/Reports.cs, tests/Capataz.Tests/LiveRendererTests.cs
- Depende de: T11
- Pronto quando: `npm run typecheck` limpo; teste do LiveRenderer com frames answer.delta.
- modelo: sonnet | esforço: medium

## T14
- O que: integração, DI e defaults. CLI: chamadores de `Reports.WriteJobFooter` (InteractiveSession.cs ~554 e CliRunner.cs ~359) passam `answerShown: renderer.AnswerShown` (T13). P1#1 `AntigravityUsageReader`: executável = `Antigravity.Executable` quando há `Antigravity.Profiles`, senão o fallback atual. `ClaudeUsageReader` com `RateLimitTelemetry`. `TaskRunner` recebe o `ProcessSlots` compartilhado. `AntigravityLead(options.Lead.Antigravity, options.Antigravity)`. `DiffCritic` com `CodexAppServerClient`. `JobRunner` com `TaskEventHub` e `IRepoMemoryStore`. `SqliteRepoMemoryStore` + `RepoMemoryConsolidator` + hosted service `src/Capataz.Server/RepoMemoryService.cs` (novo; `SubscribeAll`, em `job.completed`/`job.failed` chama `ConsolidateAsync`, só com `Memory.Enabled`). `WorktreeManager.Mergiraf` resolvido de `options.Mergiraf` ("auto" → PATH via `ExecutableResolver`). Defaults: `FastGate = true`, `PrewarmOnPlan = true`, `Memory.Enabled = true`, `Mergiraf = "auto"`; corrigir testes que fixavam os antigos. README: documentar FastGate/PrewarmOnPlan, Mergiraf, Memory, answer.delta, StablePrefix do lead, overrides de perfil agy.
- Arquivos: src/Capataz.Cli/InteractiveSession.cs, src/Capataz.Cli/CliRunner.cs, src/Capataz.Server/ServiceCollectionExtensions.cs, src/Capataz.Server/RepoMemoryService.cs (novo), src/Capataz.Core/CapatazOptions.cs, README.md, tests/Capataz.Tests/DiConfigTests.cs, tests/Capataz.Tests/ContractsV2Tests.cs, tests/Capataz.Tests/RepoMemoryServiceTests.cs (novo)
- Depende de: T2–T13
- Pronto quando: DiConfigTests resolve tudo com perfis agy; suíte inteira verde; build da Web ok.
- modelo: sonnet | esforço: medium

## Fora do escopo (com motivo)
- Onda 5 (ONNX/kNN, NNLS, advisor MCP, primer-fork, reuso de threadId, /corrigir, reflinks): decisão do usuário.
- Persistir delta de RateLimit por chamada (base da NNLS): vai com a Onda 5.
- Fast gate em reparos: mantém o comando completo para não quebrar o reuso da verificação (`JobVerifier.ReuseAsync`).
- Pipelining de plano em streaming: Onda 5.

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 17 de 35
Correções por onda: Onda 0: 0, Onda 1: 0, Onda 2: 1, Onda 3: 1, Onda 4: 0
Tarefas que precisaram de correção: T8 (sonnet/high): char literal '\' sem escape no teste; T12 (sonnet/high): teste esperava Completed num job PlanOnly (é Planned) + bloqueio do prewarm por JobVerifier.cs fora da lista (incluído no plano e redisparado)
Tarefas bloqueadas: nenhuma
Observações: T14 não alterou CliRunner.cs (usa EventRenderer, sem AnswerShown). RaceArbiterTests falhou uma vez sob carga na Onda 3 e passou em 3 reexecuções isoladas e na suíte seguinte (instável).
