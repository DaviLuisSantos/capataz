# Plano: worker sem cota não pode ser candidato
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: agy-sem-cota | Criado: 2026-12-11 | Limite de turnos: 30
Verificação final: `dotnet build Capataz.sln -v q --nologo && dotnet test Capataz.sln --no-build --nologo -v q`
Sujos antes: nenhum (só este plano). Linha de base: 1 falha prévia, `BaseConfigTests.Embedded_base_binds_to_the_options` (esperava 88, a base diz 90 desde 20fc8e3).

## Diagnóstico

O `agy-gemini` não vence a escolha: ele é o único que sobra (`eligibleArms: ["agy-gemini"]` em todos os jobs
desde 2026-12-12T00:55Z).

| # | Causa | Evidência |
|---|---|---|
| 1 (raiz) | `%LOCALAPPDATA%\Capataz\config.json` tem `QuotaScope: "agy-gemini"`, que sobrepõe o `"gemini"` do `base.json`. O `agy usage` chama a janela de `"Gemini"`. `"Gemini".Contains("agy-gemini")` é falso, nenhuma janela casa e o worker fica **sem sinal de cota**. Sem sinal, `WorkerCatalog.Limit` o trata como livre. | Reprodução: escopo `agy-gemini` → sinal NONE, elegível; escopo `gemini` → 98,5%, excluído por `quota`. |
| 2 | O 429 da API do Gemini por limite de tokens **por minuto** casa com `exceeded your current quota` (`IWorker.cs:86`) e vira conta sem crédito: 6 h fora. | `health.json`: `q:gemini` aberto de 00:42Z até 06:42Z. Reprodução: `QuotaExhausted`, 06:00:00. |
| 3 | Quando todos estão limitados, o catálogo devolve os sem cota à lista (`WorkerCatalog.cs`, "Nothing would be left"; igual em `JobService.NarrowAsync`). Só corrigir a causa 1 ainda deixaria o agy voltar. | Reprodução, caso E: `eligible=[claude, agy-gemini, agy-claude]`. |
| 4 | A chave do circuito é só o escopo: `agy-claude` (escopo `claude`) divide `q:claude` com o `claude` nativo. Com a causa 1 corrigida, `agy-gemini` passa a dividir `q:gemini` com a API. São contas diferentes. | Reprodução: falha de cota no `agy-gemini` bloqueia também o `gemini`. |
| 5 | A execução e o reparo não têm segunda trava: `BudgetGuard` usa `RateLimitTelemetry`, que não recebe dados do `antigravity`, e o degrau 1 do reparo mantém o worker que falhou sem olhar a cota. | Leitura de `BudgetGuard.CheckSubscriptionWindowAsync` e `ModelPolicy.CheckAndGoAsync`; os eventos mostram reparos com `agy-gemini`. |

Os demais estavam fora por motivo legítimo: `dsh` sem saldo, `agy-claude` em 100%, `claude` em 100% da sessão
(renovou às 23:10) e `codex` desligado na config.

Os jobs `56229df2` e `b2f973c2` tentaram resolver e terminaram em `needs_human`; não entraram na main e não tocam no
escopo da config da máquina. Não fazer merge deles. O `56229df2` serve de referência para T3 e T4.

## Passo 0 (feito)
`PUT /config/machine`: `QuotaScope` removido de `agy-gemini` (herda `gemini` da base) e corrigido para `claude` em `agy-sonnet` (desligado). Servidor reiniciado.

## Regras gerais
- Parâmetro novo de construtor ou record: opcional, no FIM. Comentários e nomes de código em inglês; mensagens ao usuário em português.
- Não mudar os limites numéricos (90/10/75/0.95). Teste existente só muda se a tarefa o citar ou se afirmar o comportamento antigo que a tarefa troca; nunca afrouxar asserção por outro motivo.

## Contratos
### C1: `src/Capataz.Core/Workers/WorkerCatalog.cs`, `WorkerExclusions`
```csharp
public const string QuotaExhausted = "quota_exhausted", QuotaUnknown = "quota_unknown"; // além dos atuais
/// Any quota reason.
public static bool IsQuota(string reason) => reason is Quota or QuotaExhausted or QuotaUnknown;
/// May return to an automatic choice that would otherwise be empty.
public static bool CanComeBack(string reason) => reason is Quota or QuotaUnknown or Budget;
```
`QuotaExhausted`: uso REAL >= 100 - Router.MinRemainingPercent (com MinRemainingPercent > 0). `Quota`: só o uso com ritmo >= AvoidAtPercent. `QuotaUnknown`: worker em `RouteSignals.UnknownQuota`. Ordem de teste: exhausted, quota, unknown.

### C2: `src/Capataz.Core/Jobs/Routing.cs`
```csharp
public sealed record RouteSignals(IReadOnlyList<QuotaSignal> Quotas, IReadOnlyList<HistorySignal> History,
    IReadOnlyList<string>? UnknownQuota = null); // workers with a QuotaScope whose source failed to give a reading
/// A worker left out of an automatic choice, and why (a WorkerExclusions reason).
public sealed record ExcludedWorker(string Worker, string Reason, double? UsedPercent = null, DateTimeOffset? ResetsAt = null);
// RouteDecision ganha no FIM: IReadOnlyList<ExcludedWorker>? Excluded = null
```
JSON (camelCase): `decision.excluded: [{worker, reason, usedPercent, resetsAt}]`.

### C3: chaves por conta
`WorkerHealth.Keys` e `QuotaScopes.For`: com QuotaScope e QuotaSource, `q:{source}/{scope}` e `sub:{source}/{scope}`; só escopo, só fonte ou nenhum: igual a hoje (`scope ?? source ?? worker`). Montagem num único helper `QuotaScopes.AccountKey(WorkerEntry entry, string worker)`.

### C4: `IUsageSource.GetAsync(CancellationToken)` (Budget/ClaudeUsage.cs)
Criado na Onda 1, com implementação padrão; espera a leitura quando não há uma fresca.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln -v q --nologo && dotnet test tests/Capataz.Tests --no-build --nologo -v q --filter "FullyQualifiedName~BaseConfigTests"` | correções: 1
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓ | verificação: `dotnet build Capataz.sln -v q --nologo && dotnet test Capataz.sln --no-build --nologo -v q` | correções: 1
- [x] Onda 2: T5 ✓ | verificação: idem Onda 1 | correções: 1
- [x] Onda 3: T6 ✓, T7 ✓ | verificação: idem Onda 1, mais `npm run build` em src/Capataz.Web | correções: 1

## T1
- O que: criar os tipos de C1 e C2 (só declarações, sem uso). Em BaseConfigTests, trocar a expectativa 88 de AvoidAtPercent por 90.
- Arquivos: src/Capataz.Core/Workers/WorkerCatalog.cs, src/Capataz.Core/Jobs/Routing.cs, tests/Capataz.Tests/BaseConfigTests.cs
- Depende de: nada
- Pronto quando: os tipos existem como em C1/C2 e nada mais muda de comportamento.
- modelo: sonnet | esforço: low

## T2
- O que: escopo que não casa nunca significa "livre", e a primeira leitura é esperada.
  - Em `Add`: com QuotaScope, leitura com janelas, nenhuma casando e nenhuma sem escopo, usar a mais pressionada de TODAS as janelas da fonte e registrar um aviso (uma vez por worker) com o escopo pedido e os disponíveis (`ILogger<RouteSignalsProvider>? logger = null` no fim do construtor, passado na DI).
  - Em `GetAsync`: para fonte usada por worker habilitado com QuotaScope, se `Peek()` é null, esperar `GetAsync` até 15 s (cancelamento do chamador continua propagando). Sem leitura, ou com 0 janelas e `Error` não nulo: os workers com escopo dessa fonte entram em `UnknownQuota`. 0 janelas sem erro = não configurada, não entra. As outras fontes seguem sem espera.
- Arquivos: src/Capataz.Core/Jobs/RouteSignalsProvider.cs, src/Capataz.Server/ServiceCollectionExtensions.cs, tests/Capataz.Tests/RouteSignalsProviderTests.cs
- Depende de: T1
- Pronto quando: testes cobrem escopo "agy-gemini" com janelas "Gemini" 98.5 e "Claude and GPT" 100 (há sinal, >= 98.5); escopo "gemini" dá 98.5; Peek null com GetAsync que responde dá sinal na 1ª chamada; fonte que falha entra em UnknownQuota; fonte sem escopo não é esperada.
- modelo: sonnet | esforço: medium

## T3
- O que: C3.
- Arquivos: src/Capataz.Core/Workers/WorkerHealth.cs, src/Capataz.Core/Budget/QuotaReservations.cs, tests/Capataz.Tests/WorkerHealthTests.cs, tests/Capataz.Tests/QuotaWeightsTests.cs
- Depende de: T1
- Pronto quando: testes cobrem falha de cota em agy-gemini (antigravity/gemini) sem bloquear `gemini`, e o inverso; o mesmo para agy-claude e `claude`; dois workers de mesma fonte e escopo continuam juntos; chaves sem escopo não mudam.
- modelo: sonnet | esforço: medium

## T4
- O que: 429 por minuto é limite curto. `WorkerFailures.SaysOutOfCredit` não vale para texto de limite por minuto/segundo ("per minute", "PerMinute", "per second"), salvo se disser saldo vazio (insufficient balance/credits, credit balance is too low). `FailureClassifier`: esse texto com 429 dá RateLimited antes da lista `Quota`. Ler também "retry in 21s" / "retry in 21.5s" em ParseRetryAfter. Limite por dia e saldo vazio continuam QuotaExhausted.
- Arquivos: src/Capataz.Core/Workers/IWorker.cs, src/Capataz.Core/Workers/FailureClass.cs, tests/Capataz.Tests/FailureClassifierTests.cs, tests/Capataz.Tests/OutOfCreditTests.cs
- Depende de: T1
- Pronto quando: `worker_denied: Gemini API HTTP 429 (TooManyRequests): ... You exceeded your current quota, please check your plan and billing details ... Quota exceeded for metric: ...paid_tier_input_token_count, limit: 2000000 ... input tokens per minute limit exceeded. Please retry in 21s.` dá RateLimited com 21 s; sem o "retry in", RateLimited sem espera; "You exceeded your current quota, please check your plan" sozinho segue sem crédito.
- modelo: sonnet | esforço: medium

## T5
- O que: piso rígido de cota na escolha automática.
  - `WorkerCatalog.Limit` devolve os motivos de C1 (UnknownQuota vem dos mesmos sinais lidos); só volta à lista quem tem `CanComeBack`. Usos de `WorkerExclusions.Quota` em UnifiedRouteSelector e ModelPolicy passam a `IsQuota` (em ModelPolicy só essa linha, ~192; atenção à precedência de `is ... or`).
  - `JobService.NarrowAsync`: QuotaExhausted nunca volta; CircuitOpen continua como hoje.
  - `JobService`: sem worker nomeado (`given is null`), fora de race e de planOnly, se nenhum worker do catálogo é utilizável por causa de ao menos um `quota_exhausted`, falhar com JobValidationException (chave "workers") listando cada worker, o motivo em português, o % usado e a renovação, e a próxima renovação. Os workers padrão de um job planejado saem dos elegíveis, não de `DefaultWorkers` cru; `AdvisedRoute` e `route?.Worker ?? DefaultWorkers[0]` nunca caem num exausto.
  - `JobService` grava `RouteDecision.Excluded` (C2) com os de fora na escolha automática, menos not_registered e disabled.
  - `ClaudeRouter` com 0 candidatos, `RuleRouter.DecideAsync` e `JobRunner.EligibleWorkersAsync` (auto): o retorno não inclui CannotRun nem QuotaExhausted, salvo se não sobrar nome nenhum.
  - `DirectAnswerer.HasFailoverCandidateAsync`: QuotaExhausted não conta como candidato.
  - Worker nomeado no pedido continua valendo mesmo exausto.
  - Mudam de propósito: `RouterTests.No_candidate_is_removed_when_none_would_be_left`, `RouterTests.A_worker_without_quota_is_not_a_candidate` (só se afirmar o antigo), `WorkerCatalogTests.LimitedWorkersComeBackWhenNoneWouldBeLeft`, `RoutingHardeningTests.OpenCircuitDoesNotComeBackWhenEveryoneElseIsQuotaOrBudgetLimited`.
- Arquivos: src/Capataz.Core/Workers/WorkerCatalog.cs, src/Capataz.Core/Routing/UnifiedRouteSelector.cs, src/Capataz.Core/Jobs/ModelPolicy.cs, src/Capataz.Core/Jobs/JobService.cs, src/Capataz.Core/Jobs/ClaudeRouter.cs, src/Capataz.Core/Jobs/RuleRouter.cs, src/Capataz.Core/Jobs/JobRunner.cs, src/Capataz.Core/Jobs/DirectAnswerer.cs, tests/Capataz.Tests/RouterTests.cs, tests/Capataz.Tests/WorkerCatalogTests.cs, tests/Capataz.Tests/RoutingHardeningTests.cs, tests/Capataz.Tests/RoutingSelectorTests.cs, tests/Capataz.Tests/QuotaFloorTests.cs (novo)
- Depende de: T2, T3
- Pronto quando: em QuotaFloorTests, todos exaustos dá Eligible vazio; job automático com todos exaustos falha com a mensagem e sem rodar worker; um exausto e um livre escolhe o livre e grava Excluded; worker nomeado exausto ainda roda; QuotaUnknown só entra quando não há outro; continuação de conversa do worker exausto troca de worker.
- modelo: opus | esforço: high

## T6
- O que: a mesma trava na execução e no reparo. Em `ModelPolicy` (`SubtaskAsync` e `CheckAndGoAsync`), com catálogo e decisão do job `AutoWorkers == true`, consultar `catalog.EligibleAsync([worker], ...)`; se excluído por QuotaExhausted: subtask passa ao primeiro elegível de ProviderRanking no catálogo (não direto, que caiba no prompt), reparo usa `PickCrossModelAsync`; sem ninguém, `Stop` com motivo claro que cite cota. Workers nomeados no pedido não mudam. Razão de rota nova em RouteReasons: `quota_swap`.
- Arquivos: src/Capataz.Core/Jobs/ModelPolicy.cs, src/Capataz.Core/Events/RouteResolution.cs (ou o arquivo onde vive RouteReasons), tests/Capataz.Tests/ModelPolicyTests.cs
- Depende de: T5
- Pronto quando: testes cobrem subtask e reparo com worker que ficou exausto (troca), sem alternativa (Stop) e worker nomeado (mantém).
- modelo: sonnet | esforço: high

## T7
- O que: mostrar no chat por que cada worker ficou fora. Junto da decisão de rota já exibida no job, uma lista discreta dos `decision.excluded`: nome, motivo em português (sem cota, perto do limite, cota desconhecida, sem saldo, em pausa por falha, orçamento, sem executável, contexto pequeno), % usado e renovação quando houver. Seguir os componentes e estilos existentes; jobs antigos sem o campo não mostram nada. Não rodar build: o bundle em wwwroot é gerado na verificação.
- Arquivos: src/Capataz.Web/src/types.ts, src/Capataz.Web/src/fmt.ts, src/Capataz.Web/src/Job.tsx, src/Capataz.Web/src/styles.css, src/Capataz.Server/wwwroot/* (gerado)
- Depende de: T5
- Pronto quando: tipos batem com o JSON de C2, e a lista aparece só quando há excluídos.
- modelo: sonnet | esforço: medium

## Bloqueios
(vazio)

## Resultado
Status: concluído (não publicado na pasta instalada; sem commit)
Turnos: 8 de 30
Correções por onda: Onda 0: 1, Onda 1: 1, Onda 2: 1, Onda 3: 1
Tarefas que precisaram de correção: T1 (expectativas antigas em BaseConfigTests); T2 (sonnet/high: espera por reflexão e limite de 15 s sem efeito no agy); T5 (opus/high: semana esgotada escondida pela janela de sessão, em RouteSignalsProvider); verificação web (erro anterior ao plano: `onDoubleClick` em App.tsx)
Tarefas bloqueadas: nenhuma
Verificação final: build 0 erros; 2656 testes ok, 0 falhas, 11 pulados; `npm run build` ok
Aceite (instância isolada, config e cota reais): agy-gemini e agy-claude fora por `quota_exhausted`; job foi para `gemini`
