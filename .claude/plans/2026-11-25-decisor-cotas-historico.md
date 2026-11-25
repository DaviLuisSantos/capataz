# Plano: cotas e histórico no decisor
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: decisor-cotas-historico | Criado: 2026-11-25 | Limite de turnos: 25
Verificação final: `dotnet build Capataz.sln && dotnet test Capataz.sln --blame-hang-timeout 90s --blame-hang-dump-type none && (cd src/Capataz.Web && npm run build) && dotnet build Capataz.sln`
Sujos antes: nenhum

## Contexto
O decisor escolhe o executor lendo só o texto do pedido. Passa a receber o uso das cotas e o histórico de cada executor.
Leitura testada hoje, sem chamar modelo: `codex app-server` devolveu plano Go com 77% da janela de 30 dias.

Aprovado o plano: executo direto (sem `/goal` nem `/clear`), verifico, faço commit e push na `main`, reinicio o servidor
(se não houver job rodando) e confiro a leitura real da cota.

## Comportamento
- Cota: Claude = maior % entre as janelas sem `Scope`; Codex = maior % entre `primary` e `secondary`. DSH não tem cota.
- `>= 90%` (`AvoidAtPercent`): o executor sai dos candidatos antes da escolha. `>= 75%` (`WarnAtPercent`): continua, e o
  Haiku é instruído a preferir outro. Vale só quando o pedido não fixou executor; se a remoção esvaziar a lista, nada é removido.
- Cota nunca atrasa o pedido: usa o último valor lido e atualiza em segundo plano; leitura na subida do servidor.
  Sem dado ou erro, segue como hoje.
- Histórico: últimos 30 dias, por executor e por leitura x alteração, neste repositório e no geral. Só entra com 3 ou
  mais execuções. O Haiku recebe "ok/total" e duração mediana e usa isso para escolher (sem troca automática no código).
- Sucesso: `task.completed` aprovado. Falha: reprovado; `task.failed` por timeout, limite de passos ou sem alteração;
  ou job de uma subtarefa cujo primeiro teste do job falhou. Fora da conta: cancelada, `interrupted`, `Unexpected error`,
  `merge conflict with`, alteração concluída com `NoChanges`.
- Falha ao ler cota ou histórico não descarta a decisão do Haiku.

## Contratos
`Core/Jobs/Routing.cs`:
```csharp
public sealed record QuotaSignal(string Worker, double UsedPercent, string Window, DateTimeOffset? ResetsAt);
public sealed record HistorySignal(string Worker, bool Question, bool ThisRepo, int Runs, int Succeeded, long MedianDurationMs);
public sealed record RouteSignals(IReadOnlyList<QuotaSignal> Quotas, IReadOnlyList<HistorySignal> History)
{ public static readonly RouteSignals Empty = new([], []); }
public interface IRouteSignals { Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct); }
public interface IWorkerHistory { Task<IReadOnlyList<HistorySignal>> GetAsync(string repoPath, CancellationToken ct); }
// RouteRequest ganha no fim: bool AutoWorkers = true
```
`Core/Budget/ClaudeUsage.cs`: `public interface IUsageSource { ClaudeUsageStatus? Peek(); }` — devolve o último valor
(ou null) sem esperar e dispara atualização em segundo plano se vencido. `ClaudeUsageReader` e `CodexUsageReader`
implementam. Codex reusa `ClaudeUsageStatus`/`ClaudeUsageWindow` (`Kind` = "primary"|"secondary", `ResetsText` = duração da janela, ex. "30 dias").

`RouterOptions` ganha: `double AvoidAtPercent = 90; double WarnAtPercent = 75; int HistoryDays = 30; int HistoryMinRuns = 3;`
`ClaudeRouter(RouterOptions options, IBudgetGuard? budget = null, IRouteSignals? signals = null)`.
`GET /codex/usage`: mesmo formato de `/claude/usage`.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓ | verificação: `dotnet test Capataz.sln --blame-hang-timeout 90s --blame-hang-dump-type none` | correções: 0
- [x] Onda 2: T5 ✓, T6 ✓ | verificação: verificação final | correções: 0

## T1
- O que: criar os contratos (tipos, interfaces, opções, parâmetro opcional no construtor do router), sem mudar comportamento; `ClaudeUsageReader.Peek` pode lançar `NotImplementedException` até a T2.
- Arquivos: Core/Jobs/{Routing,ClaudeRouter}.cs, Core/Budget/ClaudeUsage.cs, Core/CapatazOptions.cs
- Depende de: nada
- Pronto quando: compila.
- modelo: sonnet | esforço: low

## T2
- O que: `Peek` no `ClaudeUsageReader` e novo `CodexUsageReader` (mesmo padrão de cache). Protocolo por stdin/stdout do `codex app-server`, uma linha JSON por mensagem: enviar `{"id":1,"method":"initialize","params":{"clientInfo":{"name":"capataz","version":"1.0"}}}`, esperar a resposta id 1, enviar `{"method":"initialized"}` e `{"id":2,"method":"account/rateLimits/read"}`, esperar id 2, matar a árvore de processos. Stdin precisa ficar aberto até a resposta. Timeout 30 s. Resolver o executável com `ExecutableResolver` (`codex.cmd` no Windows). Resposta: `result.rateLimits.{primary,secondary}.{usedPercent,windowDurationMins,resetsAt(unix s)}`, `secondary` pode ser null.
- Arquivos: Core/Budget/{ClaudeUsage.cs, CodexUsage.cs (novo)}, tests/{ClaudeUsageTests.cs, CodexUsageTests.cs (novo)}
- Depende de: T1
- Pronto quando: parse, cache, Peek sem bloquear e erro/timeout testados sem CLI real; teste real (`CAPATAZ_REAL=1`) lê a cota.
- modelo: sonnet | esforço: high

## T3
- O que: `WorkerHistory(IEventStore store, IOptions<CapatazOptions> options, TimeProvider time) : IWorkerHistory` conforme "Comportamento", via `ReadByTypesAsync`, cache de 1 min. Worker = último `worker.started` da tarefa (senão `task.created`); leitura = `WorkerPrompts.IsReadOnly(prompt)`; repositório comparado normalizado (barra, caixa, barra final); duração de `worker.finished`.
- Arquivos: Core/Stats/WorkerHistory.cs (novo), tests/WorkerHistoryTests.cs (novo)
- Depende de: T1
- Pronto quando: testes de cada regra de sucesso, falha e exclusão, janela de dias, mínimo de execuções e repositório.
- modelo: sonnet | esforço: high

## T4
- O que: `ClaudeRouter` consulta `signals` (try/catch próprio, vira `Empty`), filtra candidatos por cota antes de montar schema, prompt e fallback, e acrescenta ao prompt cotas (%, janela, reset) e histórico; pede que `reason` cite o sinal que pesou.
- Arquivos: Core/Jobs/ClaudeRouter.cs, tests/RouterTests.cs
- Depende de: T1
- Pronto quando: testes de filtro (90%, lista vazia, AutoWorkers=false), texto do prompt e falha dos sinais.
- modelo: sonnet | esforço: medium

## T5
- O que: `RouteSignalsProvider : IRouteSignals` (junta os dois `IUsageSource.Peek` e `IWorkerHistory`); DI; aquecer as duas cotas na subida sem bloquear (nunca em teste: a factory troca os leitores por falsos); `JobService` passa `AutoWorkers: given is null`; `GET /codex/usage`.
- Arquivos: Core/Jobs/{RouteSignalsProvider.cs (novo), JobService.cs}, Server/{ServiceCollectionExtensions,StatsEndpoints}.cs, tests/{Support/TestSupport.cs, RoutingFlowTests.cs, UiAndApiTests.cs, RouteSignalsTests.cs (novo)}
- Depende de: T2, T3, T4
- Pronto quando: testes do provider, do AutoWorkers e do endpoint, sem chamar CLI real.
- modelo: sonnet | esforço: medium

## T6
- O que: barra lateral mostra a cota do Codex ao lado da do Claude (mesmo componente, alerta a partir de 75%), via `/codex/usage`; `npm run build`; README: cotas, histórico e novas opções.
- Arquivos: src/Capataz.Web/src/{store.ts,types.ts,Sidebar.tsx,styles.css}, src/Capataz.Server/wwwroot/*, README.md
- Depende de: contratos
- Pronto quando: `npm run build` passa.
- modelo: sonnet | esforço: medium

## Depois das ondas
- Real: `CAPATAZ_REAL=1 dotnet test --filter "CodexUsageTests|RouterTests"`; reiniciar o servidor e conferir `/codex/usage`.
- Limite conhecido: há poucos jobs no histórico, então ele pesa pouco nas primeiras semanas.

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 6 de 25
Correções por onda: Onda 0: 0, Onda 1: 0, Onda 2: 0
Tarefas que precisaram de correção: nenhuma rodada de verificação falhou; ajustes de revisão em T3 (falha do teste do job só com 1 subtarefa), T4 (troca para dsh) e T6 (proxy do vite)
Tarefas bloqueadas: nenhuma
Verificação final: 570 passam, 5 pulados; reais de CodexUsageTests e RouterTests passaram (54/54)
