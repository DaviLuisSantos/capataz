# Plano: P0 do relatório "Orquestrador e roteador de IAs"
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: p0-orquestrador | Criado: 2026-12-09 | Limite de turnos: 25
Verificação final: `dotnet build Capataz.sln && dotnet test Capataz.sln`
Sujos antes: ?? reports/Orquestrador e roteador de IAs.md; ?? reports/Otimização de workflow, modelos e providers (v2 - pós-Onda 3).md; ?? research_notes/Orquestrador e roteador de IAs/

Contexto: o relatório apontou três lacunas P0 conferidas no código (commit 30e96c6). (1) O verificador roda os testes do próprio candidato, e um worker pode passar editando ou desligando testes. (2) Erros de cota não são separados: o teto de gasto vira rate limit de 60 s, os sinais ao vivo (`api_retry`, rate limits do Codex) não chegam ao agendador e não há reserva de cota. (3) Os processos são mortos sem interrupção graciosa, as branches de corrida sem vencedor ficam órfãs, não há prune no startup e a retomada não é idempotente.
Decisões do usuário:
- Um teste existente editado volta à versão da base na aceitação, e os testes novos ficam.
- skip/xfail adicionado ou assert removido reprova e vai ao reparo.
- A reserva de cota é por custo estimado.

## Contratos
- `src/Capataz.Core/Verification/TestGuard.cs` (T1 cria os tipos, T2 implementa a lógica):
  - `public sealed record TestOverlay(string BaseCommit, IReadOnlyList<string> RestorePaths);`. São os testes existentes modificados ou apagados a restaurar da base.
  - `public sealed record TestTamperFinding(string File, string Kind, string Line);`. Kind ∈ `skip-added`, `assert-removed`.
  - `public sealed record TestGuardReport(IReadOnlyList<string> AddedTests, IReadOnlyList<string> ModifiedTests, IReadOnlyList<string> DeletedTests, IReadOnlyList<TestTamperFinding> Findings)`, com `bool Tampered => Findings.Count > 0;`, `bool TouchesExistingTests => ModifiedTests.Count + DeletedTests.Count > 0;` e `TestOverlay? Overlay(string baseCommit)` (null se nada a restaurar).
  - `public static partial class TestGuard` com:
    - `public static TestGuardReport Analyze(string nameStatus, string unifiedDiff, Func<string,bool> isTest)` (pura);
    - `public static Task<TestGuardReport> InspectAsync(WorktreeManager worktrees, string repo, string baseCommit, string head, Func<string,bool> isTest, CancellationToken ct)`;
    - `public static string Describe(TestGuardReport r)`, o motivo legível que começa com `test tamper:`.
- `Verifier.VerifyAsync(..., CancellationToken cancellationToken, TestOverlay? overlay = null)`: com overlay, roda `git checkout <base> -- <paths existentes na base>` no workdir depois do WorktreeSetup e antes das instalações (Verifier.cs ~281). O slot pooled é resetado por ResetWorktreeAsync.
- `WorktreeManager`:
  - `public Task<string> DiffNameStatusAsync(string repo, string from, string to, CancellationToken ct = default)` (saída de `git diff --name-status -M from to`);
  - `public async Task<int> RemoveStaleLocksAsync(string repo, CancellationToken ct = default)` desbloqueia worktrees registrados cujo diretório não existe e depois faz prune.
  - `RestoreFromCommitAsync(worktreePath, commit, paths, ct)` (acréscimo da T1): faz o checkout do overlay só nos caminhos que existem na base.
- `TestGuardReport.Overlay` já está implementado (T1). A opção `TestGuard` fica em `CapatazOptions`.
- `Git/CommitTrailers.cs`:
  - `public static class CommitTrailers { const string Task = "Capataz-Task"; const string Subtask = "Capataz-Subtask"; static string Append(string message, string taskId, string? subtaskId); static (string? TaskId, string? SubtaskId) Parse(string message); }`
- Cota, em `Workers/`:
  - `FailureClass.QuotaExhausted` é um membro novo do enum.
  - `Workers/QuotaFailureSignal.cs`: `public sealed record QuotaFailureSignal(FailureClass Class, string Reason, TimeSpan? RetryAfter, DateTimeOffset? ResetsAt);`
  - `IWorkerHealth` ganha o membro default `void RecordQuotaSignal(string worker, QuotaFailureSignal signal, string? model = null) { }`.
  - `Workers/QuotaSignalParser.cs`: `public static class QuotaSignalParser { public static QuotaFailureSignal? TryParse(string line); }`. Lê o `system/api_retry` do Claude e o `account/rateLimits/updated` e os erros de cota do Codex. Tolerante a campos ausentes.
- Budget:
  - `Budget/QuotaReservations.cs`:
    - `public sealed record QuotaReservation(string Id, string Scope, string Worker, decimal EstimatedUsd);`
    - `public interface IQuotaReservations { QuotaReservation Reserve(string scope, string worker, decimal estimatedUsd); void Release(QuotaReservation r); decimal Outstanding(string scope); }`. A reconciliação acontece no Release: o custo real já está no event log (`WorkerFinished`).
  - (T5) `QuotaScopes.For(options, worker)` em QuotaReservations.cs; `JobScheduler` ganha o último parâmetro opcional `IQuotaReservations? reservations = null`; `BudgetGuard` só soma a reserva quando recebe `reservations`. DI (T11): registrar `IQuotaReservations` → `QuotaReservations` singleton e passá-lo ao BudgetGuard e ao JobScheduler.
  - `IBudgetGuard` ganha `Task<decimal> EstimateCostAsync(string worker, CancellationToken ct) => Task.FromResult(0m);` (default).
- Opções (`CapatazOptions.cs`):
  - `CircuitBreakerOptions.QuotaExhaustedMaxSeconds = 18000`;
  - `BudgetOptions.SubscriptionWindowThreshold = 0.95`;
  - `CapatazOptions.InterruptGraceSeconds = 5` (0 desliga);
  - `VerificationOptions`/equivalente `TestGuard = true` (liga a blindagem).
- `ProcessRunner.InterruptGrace` (static `TimeSpan`, default 5 s), aplicado no DI.
- `CriticRequest` ganha `IReadOnlyList<string>? ModifiedTests = null` (último parâmetro).
- `RaceCandidate` ganha `bool TouchedTests = false` (último parâmetro).
- Evento novo em `Events/TaskEvent.cs`: `TestsGuarded(IReadOnlyList<string> Restored, IReadOnlyList<string> Findings)`, com tipo `EventTypes.TestsGuarded = "tests.guarded"`.
- `RepairRequest` ganha `string? BaseCommit = null` (último parâmetro).
- (T9) `JobVerifier.ReuseAsync` não recebe overlay: o JobRunner só reaproveita a verificação anterior quando `overlay is null`. Sem `BaseCommit`, o RepairEngine usa a ponta da branch antes da tentativa. O JobRunner grava `TestsGuarded` no stream do job.
- (T8) No TaskOrchestrator, a base do Inspect e do overlay é `headCommit ?? state.BaseCommit` (para não contar como modificação as mudanças de subtarefas dependentes já mergeadas). `CommitMessage` ganhou o parâmetro opcional `subtaskId`.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln` | correções: 1
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --filter "FullyQualifiedName~TestGuard|FullyQualifiedName~Quota|FullyQualifiedName~WorkerHealth|FullyQualifiedName~FailureClassifier|FullyQualifiedName~Budget|FullyQualifiedName~ProcessRunner|FullyQualifiedName~ProcessInterrupt|FullyQualifiedName~Acp|FullyQualifiedName~JobScheduler"` | correções: 2
- [x] Onda 2: T7 ✓, T8 ✓, T9 ✓, T10 ✓, T11 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln` | correções: 1

## T1
- O que: cria todos os tipos e assinaturas da seção Contratos, com corpo mínimo e compilável. Em TestGuard, `Analyze`, `InspectAsync` e `Describe` lançam `NotImplementedException`. `QuotaSignalParser.TryParse` retorna null. Implementa de verdade o overlay em `Verifier` (parâmetro opcional e checkout da base), `DiffNameStatusAsync`, `RemoveStaleLocksAsync` e `CommitTrailers` (Append/Parse com trailers git `Chave: valor` no fim da mensagem). Acrescenta os novos parâmetros opcionais nos records. Cria testes de overlay (VerifierOverlayTests) e de trailers.
- Arquivos: src/Capataz.Core/Verification/TestGuard.cs (novo), src/Capataz.Core/Verification/Verifier.cs, src/Capataz.Core/Git/WorktreeManager.cs, src/Capataz.Core/Git/CommitTrailers.cs (novo), src/Capataz.Core/Workers/FailureClass.cs, src/Capataz.Core/Workers/QuotaFailureSignal.cs (novo), src/Capataz.Core/Workers/QuotaSignalParser.cs (novo), src/Capataz.Core/Workers/WorkerHealth.cs (só o membro default da interface), src/Capataz.Core/Budget/QuotaReservations.cs (novo; só record e interface), src/Capataz.Core/Budget/IBudgetGuard.cs, src/Capataz.Core/CapatazOptions.cs, src/Capataz.Core/Jobs/DiffCritic.cs (só o record CriticRequest), src/Capataz.Core/Jobs/RaceJudge.cs (só o record RaceCandidate), src/Capataz.Core/Jobs/RepairTypes.cs, src/Capataz.Core/Events/TaskEvent.cs, src/Capataz.Core/Processes/ProcessRunner.cs (só a propriedade InterruptGrace), tests/Capataz.Tests/VerifierOverlayTests.cs (novo), tests/Capataz.Tests/CommitTrailersTests.cs (novo)
- Depende de: nada
- Pronto quando: a solução compila; os testes de overlay (um teste existente alterado volta à versão da base no workdir de verificação) e de trailers passam.
- modelo: sonnet | esforço: medium

## T2
- O que: implementa TestGuard.
  - `Analyze` parseia o name-status (A/M/D/R) e o diff unificado, olhando só os arquivos onde `isTest` é verdadeiro.
  - Detecta skip adicionado, só em linhas `+`: `[Fact(Skip=`, `[Theory(Skip=`, `[Ignore`, `[Skip`, `Assert.Skip`, `it.skip`/`describe.skip`/`test.skip`/`xit(`/`xdescribe(`, `@pytest.mark.skip`/`skipif`/`xfail`, `pytest.skip(`, `@Disabled`, `t.Skip(`.
  - Detecta assert removido: linha `-` com `Assert.`/`assert`/`expect(`/`Should`/`.should` sem equivalente `+` no mesmo hunk.
  - Testes apagados entram em DeletedTests.
  - Renomeação de teste existente conta como modificado.
  - `InspectAsync` usa `DiffNameStatusAsync` + `DiffAsync`.
  - `Describe` lista os achados.
- Arquivos: src/Capataz.Core/Verification/TestGuard.cs, tests/Capataz.Tests/TestGuardTests.cs (novo)
- Depende de: T1
- Pronto quando: os testes cobrem cada padrão de skip (C#, JS, Python, Java, Go), assert removido contra assert movido no hunk, teste novo com skip (reprova), teste modificado sem achado (só ModifiedTests) e renomeação.
- modelo: sonnet | esforço: high

## T3
- O que: implementa a taxonomia de cota no classificador e no circuito.
  - `FailureClassifier`: `billing_error`, `account_on_hold`, `enforced_spend_limit_reached`, `spend limit`, `insufficient balance`/"sem saldo"/`worker_out_of_credit` (IWorker.OutOfCredit) passam a dar `QuotaExhausted`.
  - 401/403/auth continuam `ProviderAuthOrBilling`.
  - Um 429 sem retry-after que contenha `enforced_spend_limit` dá `QuotaExhausted`, não RateLimited.
  - `PunishesHealth(QuotaExhausted)` = false (é da conta, não do modelo).
  - `WorkerHealthTracker`:
    - Aceita `RateLimitTelemetry? telemetry = null` no ctor.
    - `QuotaExhausted` abre o circuito de cota (`q:scope`) até `ResetsAt` (do sinal, ou o reset 5h/7d mais próximo da telemetria do QuotaSource), limitado por `QuotaExhaustedMaxSeconds`, e é persistido como o fatal atual.
    - `RecordQuotaSignal`: RateLimited vai para Throttle, QuotaExhausted para a abertura acima e qualquer outra classe é ignorada.
- Arquivos: src/Capataz.Core/Workers/FailureClass.cs, src/Capataz.Core/Workers/WorkerHealth.cs, tests/Capataz.Tests/QuotaTaxonomyTests.cs (novo), tests/Capataz.Tests/FailureClassifierTests.cs
- Depende de: T1
- Pronto quando: os testes novos passam; os testes existentes de FailureClassifier, WorkerHealth e OutOfCredit continuam verdes (se um teste antigo assume que billing é ProviderAuthOrBilling, ajuste-o e reporte).
- modelo: sonnet | esforço: high

## T4
- O que: implementa os sinais ao vivo de cota.
  - `QuotaSignalParser.TryParse`, para o Claude, lê uma linha JSON com `type=="system"` e `subtype=="api_retry"`. Usa os campos `error` ou `error_type` (categoria: `rate_limit`, `billing_error`, `account_on_hold`, `authentication_failed`, `server_error`...), `error_status` e `retry_delay_ms`. Mapeia `rate_limit` para RateLimited com RetryAfter, `billing_error`/`account_on_hold` para QuotaExhausted, e o resto para null.
  - Para o Codex, lê:
    - a notificação `account/rateLimits/updated`. Se `primary`/`secondary` tiver `usedPercent >= 100`, gera QuotaExhausted com ResetsAt (`resetsAt` em epoch segundos);
    - o `error` com código ou mensagem de usage limit/quota, que gera QuotaExhausted;
    - o rate limit, que gera RateLimited.
  - `CodexAppServerClient.HandleLineAsync` repassa a `onLine` as notificações `account/*` sem threadId, que hoje são descartadas por volta da linha 437.
- Arquivos: src/Capataz.Core/Workers/QuotaSignalParser.cs, src/Capataz.Core/Workers/CodexAppServerClient.cs, tests/Capataz.Tests/QuotaSignalParserTests.cs (novo), tests/Capataz.Tests/CodexAppServerClientTests.cs
- Depende de: T1
- Pronto quando: há testes com linhas reais ou plausíveis de cada formato, inclusive linhas irrelevantes que retornam null; o CodexAppServerClientTests continua verde, com um teste novo confirmando que `account/rateLimits/updated` chega a onLine.
- modelo: sonnet | esforço: medium

## T5
- O que: implementa a reserva de cota.
  - `QuotaReservations` fica em memória, thread-safe (lock), com Id GUID.
  - `BudgetGuard`:
    - Aceita `IQuotaReservations? reservations = null` e `RateLimitTelemetry? telemetry = null` no ctor.
    - `EstimateCostAsync` é a média do `EstimatedCostUsd` dos `WorkerFinished` daquele worker nos últimos 30 dias, lida como LoadAsync já faz, com cache de 60 s e 0 sem histórico.
    - Em `CheckWorkerAsync`, para money worker, compara `spent + Outstanding(scope) + estimate >= limit`.
    - Para subscription worker com telemetria, se a utilização 5h ou 7d do QuotaSource for maior ou igual a `SubscriptionWindowThreshold`, faz Swap ou Refuse como no caminho de dinheiro (motivo "janela de assinatura").
  - `JobScheduler.StartAsync` (por volta da linha 248): antes de `runner.RunAsync`, chama `Reserve(scope, worker, await budget.EstimateCostAsync(...))`, e no `finally`, `Release`.
- Arquivos: src/Capataz.Core/Budget/QuotaReservations.cs, src/Capataz.Core/Budget/BudgetGuard.cs, src/Capataz.Core/Jobs/JobScheduler.cs, tests/Capataz.Tests/BudgetReservationTests.cs (novo)
- Depende de: T1
- Pronto quando: os testes provam que duas reservas concorrentes somam; que Release devolve; que o limite contando a reserva gera Swap; que a janela acima do limiar gera Swap; e que JobScheduler sempre libera, inclusive em exceção. Os BudgetGuardTests e JobScheduler*Tests existentes continuam verdes.
- modelo: sonnet | esforço: high

## T6
- O que: implementa a interrupção graciosa.
  - `Processes/ProcessInterrupt.cs` (novo), com `public static bool TryInterrupt(Process p)`:
    - No Unix, usa P/Invoke `kill(pid, SIGINT)`.
    - No Windows, sob um lock estático, faz `FreeConsole` → `AttachConsole(pid)` → `SetConsoleCtrlHandler(null, true)` → `GenerateConsoleCtrlEvent(CTRL_C_EVENT, 0)` → `FreeConsole` → restaura o console original do servidor se existia (`AttachConsole(ATTACH_PARENT_PROCESS)`) → `SetConsoleCtrlHandler(null, false)`.
    - Engole todas as falhas.
  - `ProcessRunner`: em cancelamento ou timeout, se `InterruptGrace > 0`, chama TryInterrupt, espera até InterruptGrace por `WaitForExitAsync`, e só então KillTree. O ProcessResult não muda de forma.
  - `AcpWorker`: expõe o sessionId da AcpSession para o caminho de cancelamento. No cancelamento ou timeout, envia a notificação `{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":...}}` com `CancellationToken.None` e espera até InterruptGrace pela resposta do `session/prompt` (stopReason `cancelled`). Se ela chega, a conexão pooled continua saudável; senão, Kill como hoje.
- Arquivos: src/Capataz.Core/Processes/ProcessInterrupt.cs (novo), src/Capataz.Core/Processes/ProcessRunner.cs, src/Capataz.Core/Workers/AcpWorker.cs, src/Capataz.Core/Workers/AcpProcessPool.cs, tests/Capataz.Tests/ProcessInterruptTests.cs (novo), tests/Capataz.Tests/AcpWorkerTests.cs
- Depende de: T1
- Pronto quando:
  - Teste: um processo filho que trata Ctrl+C/SIGINT (por exemplo, um script dotnet/pwsh ou node, se disponível, que grava um arquivo ao receber o sinal) sai sem kill dentro da graça.
  - Teste: com `InterruptGrace = 0`, o comportamento é o atual.
  - Teste: o fake ACP recebe `session/cancel`.
  - Os ProcessRunnerTests e AcpProcessPoolTests existentes continuam verdes.
  - Se o teste de Ctrl+C real for instável no CI, marque-o como condicional à plataforma e reporte.
- modelo: opus | esforço: high

## T7
- O que: implementa a corrida e o crítico.
  - `RaceArbiter`: para cada candidato, calcula `TouchedTests` via `DiffNameStatusAsync(base, branch)` + `TestFilePatterns.Matcher` dos padrões do RepoConfig (carregue como JobRunner faz por volta das linhas 700–704/791–795): verdadeiro se modificou ou apagou um teste existente.
  - Quando nenhum candidato passa, apaga as branches de todos e as lista em `DiscardedBranches`.
  - `RaceJudge.Rank`: `TouchedTests` vira o primeiro critério (quem não tocou testes vem antes), depois o que existe.
  - `DiffCritic.BuildPrompt`: com `ModifiedTests` não vazio, acrescenta uma seção avisando que testes existentes foram alterados e pedindo que isso seja tratado como achado `blocking` se não houver justificativa no pedido.
  - Atualize os RaceArbiterTests e RaceFlowTests que exigem branches mantidas sem vencedor, e acrescente testes.
- Arquivos: src/Capataz.Core/Jobs/RaceArbiter.cs, src/Capataz.Core/Jobs/RaceJudge.cs, src/Capataz.Core/Jobs/DiffCritic.cs, tests/Capataz.Tests/RaceJudgeTests.cs, tests/Capataz.Tests/RaceArbiterTests.cs, tests/Capataz.Tests/RaceFlowTests.cs, tests/Capataz.Tests/DiffCriticTests.cs
- Depende de: T1
- Pronto quando: os testes de ranking com TouchedTests, de deleção sem vencedor e do prompt do crítico com ModifiedTests passam.
- modelo: sonnet | esforço: medium

## T8
- O que: integra a blindagem e os sinais na tarefa (`TaskOrchestrator`).
  - Depois do commit (por volta da linha 218/245), se a opção TestGuard estiver ligada, roda `TestGuard.InspectAsync(state.BaseCommit..commit, matcher do RepoConfig)`. Para isso, eleve o repoConfig que hoje está escopado por volta da linha 114.
  - Se for `Tampered`, a tarefa falha com o motivo `TestGuard.Describe(report)` (sem rodar testes), para cair no reparo.
  - Senão, passa `report.Overlay(state.BaseCommit)` ao VerifyAsync e grava o evento `TestsGuarded`.
  - Fast gate: chama `TestImpact.Narrow` com `commit.Files` sem os testes existentes modificados (mantém os testes novos e os não-teste).
  - No callback `onProgress` (por volta das linhas 150–165), `QuotaSignalParser.TryParse(line.Text)`, e se não nulo, chama `health.RecordQuotaSignal(worker, signal, model)`.
  - A mensagem de commit leva `CommitTrailers.Append(msg, taskId, subtaskId)`.
  - Por volta da linha 190, chama `health.RecordFailure` também quando a classe for `QuotaExhausted`, mesmo com PunishesHealth=false, para abrir o circuito de cota (pendência da T3).
- Arquivos: src/Capataz.Core/Orchestration/TaskOrchestrator.cs, tests/Capataz.Tests/TaskTestGuardTests.cs (novo), tests/Capataz.Tests/TaskFlowTests.cs
- Depende de: T2, T3, T4
- Pronto quando:
  - Teste: worker que adiciona skip → tarefa falha com "test tamper:".
  - Teste: worker que edita um teste existente para passar → a verificação roda a versão da base e falha.
  - Teste: worker que só adiciona teste novo → passa.
  - Teste: linha api_retry rate_limit no output → RecordQuotaSignal chamado.
  - TaskFlowTests continua verde.
- modelo: sonnet | esforço: high

## T9
- O que: integra a blindagem no reparo e no job.
  - `RepairEngine`: antes da verificação do reparo (por volta das linhas 344–374), roda `TestGuard.InspectAsync(request.BaseCommit ?? <merge-base resolvido>, branch)`. Achado → a tentativa de reparo falha com Describe. Senão, verifica com o overlay.
  - `JobScheduler`: passa `BaseCommit` ao montar o RepairRequest (por volta da linha 359).
  - `JobScheduler.ShouldFailover` (~186): inclui `FailureClass.QuotaExhausted` na lista de classes que fazem failover (pendência da T3).
  - `JobVerifier.VerifyAsync`/`VerifyQuietAsync` ganham `TestOverlay? overlay = null` repassado ao Verifier. `ReuseAsync` não reaproveita resultado quando há overlay.
  - `JobRunner`, na integração (por volta das linhas 668–700), roda Inspect `job.BaseCommit..final`. Achado → vai ao reparo de integração com Describe no FailureOutputTail. Senão, verifica com o overlay.
  - `JobRunner`, ao montar o CriticRequest, passa ModifiedTests.
- Arquivos: src/Capataz.Core/Jobs/RepairEngine.cs, src/Capataz.Core/Jobs/JobVerifier.cs, src/Capataz.Core/Jobs/JobRunner.cs, src/Capataz.Core/Jobs/JobScheduler.cs, tests/Capataz.Tests/RepairTestGuardTests.cs (novo)
- Depende de: T2, T5
- Pronto quando: os testes de reparo que tenta skip (falha), de integração com teste editado (verifica a base) e de CriticRequest com ModifiedTests passam; RepairEngineTests, IntegrationTests e JobRunnerTests continuam verdes.
- modelo: sonnet | esforço: high

## T10
- O que: implementa a idempotência e a limpeza de startup.
  - `JobService.ResumeAsync` (por volta das linhas 795–842) mantém também a subtarefa cuja branch tem no tip um commit com o trailer `Capataz-Subtask` igual ao id e cujo TaskId tem verificação aprovada registrada (TaskCompleted com sucesso), mesmo sem a projeção Succeeded. Quando nenhuma das duas condições vale, segue apagando como hoje.
  - `CapatazInitializer.InitializeAsync` (TaskService.cs): para cada repositório conhecido (dos jobs e tarefas no store), chama `RemoveStaleLocksAsync`. Só registra aviso em caso de falha.
  - `GitSync` (push, por volta da linha 187): antes do push, `git ls-remote <remote> <ref>`. Se o remoto já está no commit, pula e registra que já estava enviado.
- Arquivos: src/Capataz.Core/Jobs/JobService.cs, src/Capataz.Core/Orchestration/TaskService.cs, src/Capataz.Core/Jobs/GitSync.cs, tests/Capataz.Tests/ResumeIdempotencyTests.cs (novo), tests/Capataz.Tests/StartupCleanupTests.cs (novo)
- Depende de: T1
- Pronto quando:
  - Teste: crash simulado entre o commit e a projeção → a retomada não refaz a subtarefa.
  - Teste: worktree registrado com diretório apagado → some depois do startup.
  - Teste: push repetido → não faz push duas vezes.
  - ResumeWideTests continua verde.
- modelo: sonnet | esforço: medium

## T11
- O que: integra o DI e as opções.
  - `ServiceCollectionExtensions`:
    - Registra `IQuotaReservations` → `QuotaReservations` como singleton.
    - Passa `RateLimitTelemetry` ao WorkerHealthTracker e ao BudgetGuard, e `IQuotaReservations` ao BudgetGuard e ao JobScheduler, se este os recebe pelo BudgetGuard.
    - Aplica `ProcessRunner.InterruptGrace = TimeSpan.FromSeconds(options.InterruptGraceSeconds)` no startup.
    - Registra o CodexUsageReader com telemetria, se trivial.
  - `DirectAnswerer` (~179): registra também a falha `QuotaExhausted` no health (RecordFailure), mesmo com PunishesHealth=false (pendência da T3).
  - DiConfigTests ganha um teste de resolução.
  - O README documenta as opções novas: TestGuard, InterruptGraceSeconds, QuotaExhaustedMaxSeconds e SubscriptionWindowThreshold.
- Arquivos: src/Capataz.Server/ServiceCollectionExtensions.cs, tests/Capataz.Tests/DiConfigTests.cs, README.md, src/Capataz.Core/Jobs/DirectAnswerer.cs
- Depende de: T3, T5, T6
- Pronto quando: DiConfigTests resolve tudo com as novas dependências presentes.
- modelo: sonnet | esforço: low

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 15 de 25
Correções por onda: Onda 0: 1, Onda 1: 2, Onda 2: 1
Tarefas que precisaram de correção:
- T1 (sonnet/medium): colisão de nome com `Jobs.QuotaSignal` (renomeado para QuotaFailureSignal).
- T4 (sonnet/medium): teste estrito demais com as notificações reais da fixture.
- T5 (sonnet/high): corrida no teste de reserva concorrente.
- T8 (sonnet/high): a expectativa do TaskFlowTests não previa os trailers no commit.
Tarefas bloqueadas: nenhuma
