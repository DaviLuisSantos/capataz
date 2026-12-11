# Plano: concorrência recalculada durante a execução
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: concorrencia-dinamica | Criado: 2026-12-11 | Limite de turnos: 20
Verificação final: `dotnet build && dotnet test tests/Capataz.Tests`
Sujos antes: .claude/worktrees/ (não rastreado)

## Contexto
Hoje `ServiceCollectionExtensions.cs:50` calcula `StartupConcurrency` uma vez (RAM livre na partida) e fixa tanto os loops do `TaskRunner` quanto o `SemaphoreSlim` do `ProcessSlots`. Uma partida com a máquina carregada prende o Capataz em 1 worker até reiniciar. Objetivo: os loops ficam no teto (`MaxConcurrency`) e o limite real vive no `ProcessSlots`, que um monitor recalcula a cada N segundos. Baixar o limite nunca cancela trabalho: só segura novas aquisições.

## Contratos
- `src/Capataz.Core/Orchestration/ProcessSlots.cs` (mesma classe, mesmo construtor `ProcessSlots(int max)`, mesmo `Task<IDisposable> AcquireAsync(CancellationToken ct)`):
  - `public int Limit { get; }` — limite atual; `0` = sem limite.
  - `public int InUse { get; }` — leases ativos.
  - `public void SetLimit(int limit)` — `limit <= 0` = sem limite. Subir libera quem espera (FIFO); baixar não afeta leases ativos, só novas aquisições esperam até `InUse < Limit`.
  - Lease continua idempotente; cancelamento de quem espera remove o waiter.
- `src/Capataz.Core/Orchestration/ConcurrencyPlanner.cs` (novo método, `Decide` intacto):
  - `public static int DecideRunning(int configured, bool auto, long? availableBytes, long reserveMb, long perWorkerMb, int inUse)` — igual a `Decide`, mas soma à RAM disponível o que os workers ativos já ocupam (`inUse * perWorkerMb`), para o limite não cair por causa deles mesmos. Resultado em `[1, max(1, configured)]`.
- `src/Capataz.Core/Orchestration/ConcurrencyMonitor.cs` (novo):
  - `public sealed class ConcurrencyMonitor(ProcessSlots slots, IOptions<CapatazOptions> options, ILogger<ConcurrencyMonitor> logger, TimeProvider? time = null, Func<long?>? availableMemory = null) : BackgroundService`
  - `public int Recheck()` — lê a RAM (`availableMemory ?? ConcurrencyPlanner.AvailableMemoryBytes`), chama `DecideRunning(..., slots.InUse)`, faz `slots.SetLimit` e loga só quando muda ("Concurrency: {Old} -> {New} (free RAM {FreeMb} MB, in use {InUse})"); devolve o novo limite.
  - `ExecuteAsync`: com `AutoConcurrency` e `ConcurrencyRecheckSeconds > 0`, `PeriodicTimer(TimeSpan.FromSeconds(s), time)` chamando `Recheck()`; senão retorna na hora. Exceção em `Recheck` é logada e o loop segue.
- `src/Capataz.Core/CapatazOptions.cs`: `public int ConcurrencyRecheckSeconds { get; set; } = 30;` (0 = só na partida, comportamento antigo).

## Ondas
- [x] Onda 0: T1 ✓, T2 ✓ | verificação: `dotnet build src/Capataz.Core && dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~ProcessSlots|FullyQualifiedName~ConcurrencyPlanner|FullyQualifiedName~TaskRunnerSlots|FullyQualifiedName~ContractsWave0|FullyQualifiedName~RepairSlots"` | correções: 0
- [x] Onda 1: T3 ✓, T4 ✓ | verificação: `dotnet build && dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~Concurrency|FullyQualifiedName~DiConfig|FullyQualifiedName~TaskRunnerSlots"` | correções: 1

## T1
- O que: tornar o limite do `ProcessSlots` mutável conforme os Contratos (trocar o `SemaphoreSlim` fixo por contador + lock + fila de waiters `TaskCompletionSource` com `RunContinuationsAsynchronously`). Preservar `max <= 0` = sem limite e o lease idempotente. Testes novos em `ProcessSlotsTests.cs`: subir libera waiters; baixar com leases ativos não cancela nada e bloqueia novas aquisições até liberar; cancelamento de quem espera; `SetLimit(0)` libera todos; `InUse` correto.
- Arquivos: src/Capataz.Core/Orchestration/ProcessSlots.cs, tests/Capataz.Tests/ProcessSlotsTests.cs (novo)
- Depende de: nenhuma
- Pronto quando: testes novos passam e `TaskRunnerSlotsTests`, `ContractsWave0Tests`, `RepairSlotsFlowTests` continuam passando sem alteração.
- modelo: sonnet | esforço: high

## T2
- O que: adicionar `ConcurrencyPlanner.DecideRunning` conforme os Contratos, sem mudar `Decide`, e a opção `ConcurrencyRecheckSeconds` em `CapatazOptions` (junto de `AutoConcurrency`, doc: 0 = só na partida). Testes em `ConcurrencyPlannerTests.cs`: com `inUse = 0` dá o mesmo que `Decide`; com workers ativos o limite não cai pela RAM que eles ocupam; nunca passa de `configured` nem fica abaixo de 1; `auto = false` ou RAM nula devolvem `configured`.
- Arquivos: src/Capataz.Core/Orchestration/ConcurrencyPlanner.cs, src/Capataz.Core/CapatazOptions.cs, tests/Capataz.Tests/ConcurrencyPlannerTests.cs
- Depende de: nenhuma
- Pronto quando: testes do planner passam.
- modelo: sonnet | esforço: low

## T3
- O que: criar `ConcurrencyMonitor` conforme os Contratos, seguindo o padrão de `TaskRunnerHostedService` (`ServiceCollectionExtensions.cs:502`). Testes em `ConcurrencyMonitorTests.cs` chamando `Recheck()` com `availableMemory` falso: sobe quando a RAM volta, desce quando falta (sem cancelar leases ativos), loga só quando muda, `AutoConcurrency = false` mantém `MaxConcurrency`.
- Arquivos: src/Capataz.Core/Orchestration/ConcurrencyMonitor.cs (novo), tests/Capataz.Tests/ConcurrencyMonitorTests.cs (novo), src/Capataz.Core/Capataz.Core.csproj (referência a Hosting.Abstractions, incluída após bloqueio)
- Depende de: T1, T2
- Pronto quando: testes do monitor passam.
- modelo: sonnet | esforço: medium

## T4
- O que: integração. No DI: `TaskRunner` recebe `Math.Max(1, o.MaxConcurrency)` loops (teto); `ProcessSlots` começa com o valor de `StartupConcurrency` (que continua existindo para o log e o valor inicial); registrar `ConcurrencyMonitor` como singleton + `AddHostedService(sp => sp.GetRequiredService<ConcurrencyMonitor>())`. README: na seção que documenta `AutoConcurrency`/`MaxConcurrency`, dizer que o limite é recalculado a cada `ConcurrencyRecheckSeconds` (padrão 30), descontando a RAM dos workers ativos, e que baixar o limite não interrompe tarefas.
- Arquivos: src/Capataz.Server/ServiceCollectionExtensions.cs, README.md
- Depende de: T1, T2 (usa os nomes dos Contratos para o `ConcurrencyMonitor` de T3, da mesma onda)
- Pronto quando: `dotnet build` passa e `DiConfigTests` continua passando; o servidor resolve `ConcurrencyMonitor`.
- modelo: sonnet | esforço: medium

## Bloqueios
(resolvido em 2026-12-11: os 5 testes passaram a esperar `gemini` na lista de workers, a pedido; verificação final com 2367 passaram, 0 falharam, 11 pulados.)
- Verificação final: `dotnet build` passa; `dotnet test tests/Capataz.Tests` dá 2361 passaram, 5 falharam, 11 pulados.
  - Falham 5 testes de `RoutingFlowTests`: esperam os candidatos sem `gemini` (`["dsh","codex",...]`) e recebem `gemini` junto.
  - Não vem deste plano: os mesmos 5 falham numa cópia limpa do HEAD 60cbb8f e passam (14/14) no commit anterior, 9d14db2. O 60cbb8f adicionou `gemini` ao catálogo (`WorkerCatalog.cs:63`).
  - Tentado: rodar sem `GEMINI_API_KEY` no processo (mesmas 5 falhas). Não alterei testes nem catálogo: fora do escopo do plano.

## Correção fora do plano (feita a pedido, após o encerramento)
- Prioridade da fila: o `TaskRunner` agora só escolhe o id depois de obter o slot (`TaskQueue.cs`), com teste em `TaskRunnerSlotsTests.cs`. Suíte: 2362 passaram, 5 falharam (as mesmas do bloqueio), 11 pulados.

## Resultado
Status: concluído
Turnos: 7 de 20
Correções por onda: Onda 0: 0, Onda 1: 1
Tarefas que precisaram de correção: T3 (sonnet/medium): referência a Hosting.Abstractions fora da lista de arquivos do plano
Tarefas bloqueadas: nenhuma
