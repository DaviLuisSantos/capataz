# Velocidade v3 (pós-B3) — Plano de implementação

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Tirar do caminho crítico de um job as esperas seriais e os três custos estruturais (dupla exploração, reparo frio, filas) que deixam o Capataz ~2× mais lento que o Claude Code sozinho.

**Architecture:** Dezesseis tarefas em quatro fases, cada uma entregável e mensurável sozinha. A Fase 0 cria a régua (`capataz stats --timing`); a Fase 1 corta esperas sem mudar arquitetura; a Fase 2 leva contexto pronto ao worker e conserta erro de compilação na worktree ainda viva; a Fase 3 reduz I/O de worktree, cauda de latência e tempo do lead. Comportamento novo com risco de regressão entra atrás de uma opção.

**Tech Stack:** .NET (C#), xUnit, git ≥ 2.38 (a máquina tem 2.51), SQLite (event log), Node só para `src/Capataz.Web`.

**Spec:** [reports/Otimização de workflow e velocidade (v3 - pós-B3).md](../../../reports/Otimiza%C3%A7%C3%A3o%20de%20workflow%20e%20velocidade%20(v3%20-%20p%C3%B3s-B3).md)

## Situação em 28/12/2026

Conferido por leitura do código, dos testes e do `git log`; nenhum build ou teste foi rodado nesta conferência.

| Tarefa | Situação | Evidência |
| :--- | :--- | :--- |
| T0 `stats --timing` | feito | `src/Capataz.Core/Stats/JobTiming.cs`, `JobTimingTests`, `docs/B3-velocidade/linha-de-base-v3.md`; `ff315c2c` |
| T1 pesquisa web sob pedido | feito | `WebResearcher.cs`, `GeminiIntegrationTests.Research_is_needed_only_when_asked`; `93c7298c` |
| T2 primer sem bloquear | feito | `LeadPrimers.cs`, `ClaudeLead.cs`, `LeadPrimerTests` |
| T3 `RemoteChecker` fora do caminho | feito | `RemoteBehindNotifier.cs`, `RemoteBehindNotifierTests`, `docs/api.md` |
| T4 `dotnet format` só quando pedido | feito | `FixCommands.LogAsksForFormat`, `DeterministicFixTests` |
| T5 partes do crítico em paralelo | feito | `DiffCritic.cs` (`MaxParallelParts`), `DiffCriticTests` |
| T6 repro só com os testes novos | feito | `ReproChecker.cs` (`focusFiles`), `ReproCheckerTests`, `FastGateTests` |
| T7 crítico e repro em paralelo | feito | `SpeculativeReviewTests` |
| T8 Context Packet | feito | `ContextPacketTests`, `PlanValidatorTests`, `BriefPromptTests` |
| T9 reparo quente | feito; a medição do passo 7 não respondeu (fora de escopo) | `WarmRepairTests`, `CompileCheckTests`; `docs/B3-velocidade/rodada-v3.md` |
| T10 sessão no reparo quente | feito | `IResumableWorker` (`IWorker.cs`); testes em `ClaudeWorkerTests`, `CodexWorkerArgsTests`, `AcpWorkerTests`, `GeminiWorkerTests` |
| T11 remoção de worktree em O(1) | feito | `src/Capataz.Core/Git/WorktreeReaper.cs`, `WorktreeReaperTests` |
| T12 integração sem worktree | feito | `WorktreeManager.MergeInMemoryAsync`, `JobIntegrator.cs`, `IntegrationTests` |
| T13 primeiro token, hedge, troca de lead | feito | `Completions/Hedge.cs`, `HedgeTests`, `OpenRouterClientTests`, `JobRunnerTests.A_lead_whose_plan_is_invalid_...` |
| T14a pré-busca lexical | feito (`LexicalSingleShot` segue desligado) | `LexicalPrefetch.cs`, `LexicalPrefetchTests` |
| T14b stream em lead REST | feito | `GeminiLead.cs`, `OpenRouterLead.cs` (`PlanStreamParser.DeltaLine`), `PlanSchema.cs` |
| T14c confiança do advisor (`< 600`) | fora de escopo (rejeitado por medição) | `RuleAdvisor.cs` mantém o corte de 250, anterior ao plano (`367ccdb4`) |
| T15 `TaskWorktreePool` | fora de escopo (rejeitado por medição) | mediana de 0,88 s em `docs/B3-velocidade/linha-de-base-v3.md`; não há `TaskWorktreePool.cs` |
| T16 modo executor no MCP | feito | `McpTools.cs`, `McpServerTests`, `SKILL.md`, `plugins/capataz/evals/` |
| Fechos das fases (B3 de novo) | fora de escopo (medição) | só há a rodada parcial `docs/B3-velocidade/rodada-v3.md` |

## O que a conferência do código mudou em relação ao report

Todas as citações de arquivo/linha do report batem com o fonte. Seis pontos que o report não diz e que decidem o desenho:

1. `IntegrationReviewer` **já** roda `Repro` e `DiffCritic` em paralelo entre si (quando `Critic:AutoRepairBlocking` está desligado). O que falta é só rodar os dois em paralelo com o `IntegrationVerifier` (T7).
2. Passar `baseCommit` ao `ReproChecker`, como o report sugere, **quebraria** a checagem: `JobVerifier.ResolveCommandAsync` trocaria `dotnet test` por `npm run build` num commit sintético só de testes web, e o repro "passaria". T6 usa um parâmetro próprio (`focusFiles`).
3. Com `VerifyOnlyAtEnd = true` (padrão) a subtarefa recebe `BuildCommand = null` (`JobScheduler.cs:196,294`): hoje **nada** compila antes da integração. O "compile-check" de 2.2 é uma etapa nova, não um ajuste da existente (T9).
4. `JobRunner.MaxPlanAttempts = 2`. "Trocar de lead após rejeição repetida" não cabe: a troca tem de ser na **primeira** rejeição estrutural (T13).
5. `WorkerSettings` já tem `KeepSession`/`ResumeSession`, e o `ClaudeWorker` já os aceita fora do chat (só `LiveSessions` exige `ChatMode`). O `CodexWorker` já continua a thread quando job e pasta são os mesmos. A sessão quente de worker é barata para esses dois (T10).
6. `capataz_create_job` já tem `skipPlan` e `review` (padrão `false`). O item 2.6 é texto da skill mais duas ferramentas novas, não um modo novo (T16).

## Global Constraints

- Texto visível vai no catálogo, nos dois idiomas: CLI/desktop em `src/Capataz.Client/I18n/<área>.{pt,en}.json`; web em `src/Capataz.Web/src/i18n/{pt,en}/`.
- Chaves de configuração, nomes em eventos e tipos gravados no log **não se renomeiam**. Campo novo em record de evento entra no fim, opcional.
- Opção nova: propriedade em `src/Capataz.Core/Options/` (ou `CapatazOptions.cs`), entrada em `Config/ConfigSchema.cs`, rótulo pt em `settings/meta/<arquivo>.ts` e en em `settings/meta/en/<arquivo>.ts`, linha em `docs/config.md`.
- Serviço registrado no container é parâmetro obrigatório de construtor (`ConstructorDependencyTests`); testes constroem por `tests/Capataz.Tests/Support/Build.cs`.
- Direção de dependências do Core (`ArchitectureTests`): `Contracts`, `Events`, `Workers`, `Completions` não dependem de `Jobs`.
- Testes: 1 a 3 por comportamento, chamando a classe direto; sem `Sleep`/`Delay` fixo (espere a condição com `TaskCompletionSource`); passou de 1 s, `[Trait("Category", "Slow")]`; data/hora com `UsageEnv.Utc(...)`.
- Durante a tarefa: `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~<Classe>"`. No fim de cada fase, uma vez: `dotnet build Capataz.sln --nologo` e `dotnet test tests/Capataz.Tests`. Nunca `-p:AllTests=true`.
- `src/Capataz.Server/wwwroot/*` e `src/Capataz.Web/index.html` usam LF.
- Commit direto na `main`, um por tarefa; toda tarefa termina com o sistema recompilado.
- Política de modelos: gratuitos planejam e executam. Nenhuma tarefa deste plano faz um caminho gratuito cair para Claude/Codex por velocidade.

## Opções novas (todas as tarefas)

| Chave (`Capataz:`) | Padrão | Tarefa |
| :--- | :--- | :--- |
| `Critic:MaxParallelParts` | `3` | T5 |
| `SpeculativeReview` | `true` | T7 |
| `ContextPacket:Enabled` / `MaxChars` / `MaxFileChars` | `true` / `32000` / `12000` | T8 |
| `Repair:WarmAttempts` | `1` | T9 |
| `Repair:WarmCompileCheck` | `true` | T9 |
| `OpenRouter:FirstTokenTimeoutSeconds`, `Gemini:FirstTokenTimeoutSeconds` | `15` | T13 |
| `Hedge:Enabled` / `AfterSeconds` | `true` / `7` | T13 |
| `Lead:LexicalSingleShot` | `false` | T14 |

## Review Focus

Entradas que o report não cobre e que mais provavelmente mordem; cada uma tem teste na tarefa dona.

1. **Evento depois do terminal.** Revisão especulativa (T7) ou aviso de remoto (T3) terminando depois de `job.failed`/`job.completed`: a revisão descartada nunca escreve depois do terminal; o aviso de remoto não é gravado em job terminado e, se escapar, não muda o status. Testes em T3 e T7.
2. **Caminho de arquivo vindo do lead.** `contextFiles` com `../`, caminho absoluto, binário ou arquivo de 2 MB (T8): nada fora do repositório é lido, binário é pulado, o pacote nunca passa de `MaxChars`. Teste em T8.
3. **Reparo quente que "passa" mexendo nos testes.** A segunda rodada do worker (T9) edita um teste existente para o build passar: o `TestGuard` tem de rodar de novo sobre o commit novo. Teste em T9.
4. **Pasta travada no Windows.** Renomear a worktree falha porque um processo ainda segura um arquivo (T11): a remoção cai para o delete síncrono de hoje e nunca deixa a worktree registrada no git. Teste em T11.
5. **Provedor fora do ar com revisão em partes paralelas.** Com o provedor do crítico caído (T5), o Capataz faz **uma** chamada que falha, não oito. Teste em T5.

---

# Fase 0 — Régua

### Task 0: `capataz stats --timing <jobId>`

**Files:**
- Create: `src/Capataz.Core/Stats/JobTiming.cs`
- Modify: `src/Capataz.Server` (endpoint ao lado do `GET` de stats existente), `src/Capataz.Cli/CapatazClient.cs`, `src/Capataz.Cli/CliArgs.cs` (flag `timing` em `["stats"]`), `src/Capataz.Cli/CliRunner.cs:1083` (`StatsAsync`), `src/Capataz.Cli/Reports.cs`, `src/Capataz.Client/I18n/cli-reports.{pt,en}.json`, `docs/api.md`
- Test: `tests/Capataz.Tests/JobTimingTests.cs`

**Interfaces:**
- Produces: `public static TimingReport JobTiming.Compute(IReadOnlyList<TaskEvent> events)`; `public sealed record TimingReport(long TotalMs, IReadOnlyList<PhaseTiming> Phases)`; `public sealed record PhaseTiming(string Phase, long Ms, int Count)`; `GET /jobs/{id}/timing` → `TimingReport`.

Fases (nome fixo → intervalo, somando quando o par se repete):

| Fase | De → até |
| :--- | :--- |
| `prepare` | `job.accepted` (ou `job.created`) → primeiro `plan.requested` (ou `plan.created` em job sem lead) |
| `plan` | primeiro `plan.requested` → `plan.created` |
| `workers` | `plan.created` → `integration.started` |
| `merge` | `integration.started` → `integration.merged` |
| `verify` | cada `job.verify.started` → `job.verify.finished` |
| `repair` | cada `repair.started` → `repair.finished` |
| `critic` | cada `critic.started` → `critic.finished` |
| `repro` | `ElapsedMs` de `job.repro` |
| `tail` | último evento não terminal → terminal |

`TotalMs` é do primeiro evento ao terminal. `verify`, `critic` e `repro` podem se sobrepor depois de T7: as fases **não** somam o total, e o relatório diz isso numa linha.

- [x] **Step 1: Teste que falha.** `Phases_are_measured_between_their_marker_events`: lista de `TaskEvent` com horários UTC fixos (`job.created` 0 s, `plan.requested` 2 s, `plan.created` 40 s, `integration.started` 100 s, `integration.merged` 101 s, `job.verify.started` 101 s, `job.verify.finished` 131 s, `job.completed` 133 s); assert `prepare=2000`, `plan=38000`, `workers=60000`, `merge=1000`, `verify=30000`, `TotalMs=133000`. Segundo teste `Two_verify_runs_are_summed_and_counted` (`Count == 2`). Terceiro `A_job_without_terminal_event_reports_what_it_has` (sem exceção, sem fase `tail`).
- [x] **Step 2:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~JobTimingTests"` → falha (`JobTiming` não existe).
- [x] **Step 3:** Acrescentar `long? ElapsedMs = null` no fim de `ReproChecked` (`Events/JobEvents.cs:312`) e preenchê-lo em `ReproStep.ReproAsync` com um `Stopwatch` em volta de `CheckReproAsync`.
- [x] **Step 4:** Implementar `JobTiming.Compute`.
- [x] **Step 5:** Endpoint, cliente e `StatsAsync`: `capataz stats --timing <jobId>` imprime uma linha por fase (`fase  mm:ss  ×N`) e o total; `--json` imprime o `TimingReport`. Textos nas chaves `cli-reports.timing.*`, pt e en.
- [x] **Step 6:** Rodar o filtro → passa. Rodar `capataz stats --timing` num job real e conferir que as fases fazem sentido.
- [x] **Step 7: Linha de base.** Rodar o comando nos jobs do B3 (`docs/B3-velocidade/relatorio.md`) e gravar a tabela em `docs/B3-velocidade/linha-de-base-v3.md`. É contra ela que cada fase é medida.
- [x] **Step 8:** Commit `feat(stats): capataz stats --timing mostra o tempo por fase de um job`.

---

# Fase 1 — Cortes no caminho crítico

### Task 1: Pesquisa web só quando pedida e só com busca ligada

**Files:**
- Modify: `src/Capataz.Core/Jobs/WebResearcher.cs`, `docs/config.md` (descrição de `Lead:WebResearch` e `Lead:GeminiGoogleSearch`)
- Test: `tests/Capataz.Tests/WebResearcherTests.cs` (existente, se houver; senão criar)

**Interfaces:**
- Produces: `GeminiWebResearcher.NeedsExternalResearch(string? prompt)` passa a significar "o pedido pede pesquisa". Assinatura igual.

Decisões:
- `ResearchAsync` devolve `null` quando `!o.Lead.GeminiGoogleSearch` (a chamada usa `googleSearch: true` fixo; sem busca não há pesquisa). `config/base.json` já tem `GeminiGoogleSearch: false`, então o perfil base deixa de pagar essa espera sem mexer em `WebResearch`.
- `ExternalCueRegex` perde os nomes de tecnologia e as palavras genéricas (`api`, `docs`, `version`, `package`, `library`, `sqlite`, `react`, …). Fica só o pedido explícito:
  `\b(pesquis\w*|busque|procure\s+na\s+(web|internet)|search\s+(the\s+)?(web|online|internet)|look\s+up|consult\w*\s+(a\s+|the\s+)?doc\w*|vers[aã]o\s+mais\s+recente|latest\s+version|release\s+notes|changelog|breaking\s+change|cve-\d{4})\b`
- URL no pedido continua disparando.

- [x] **Step 1: Testes que falham.**

```csharp
[Theory]
[InlineData("Adicione um endpoint na API do ASP.NET que lê do SQLite", false)]
[InlineData("Atualize o pacote react para a versão nova", false)]
[InlineData("Pesquise como o SDK novo do Stripe faz webhooks e implemente", true)]
[InlineData("Siga https://example.com/guia para configurar", true)]
public void Research_is_needed_only_when_asked(string prompt, bool expected) =>
    Assert.Equal(expected, GeminiWebResearcher.NeedsExternalResearch(prompt));
```

  Mais `Research_is_skipped_when_google_search_is_off`: `IGeminiClient` falso que falha se chamado; `Lead.WebResearch = true`, `Lead.GeminiGoogleSearch = false`, prompt com "pesquise"; assert `null` e zero chamadas.
- [x] **Step 2:** Rodar o filtro `WebResearcherTests` → falha.
- [x] **Step 3:** Implementar as duas decisões.
- [x] **Step 4:** Rodar → passa.
- [x] **Step 5:** Commit `perf(lead): pesquisa web só quando o pedido pede e a busca do Gemini está ligada`.

### Task 2: Primer do lead nunca bloqueia um plano

**Files:**
- Modify: `src/Capataz.Core/Jobs/LeadPrimers.cs`, `src/Capataz.Core/Jobs/ClaudeLead.cs:34-50,83-94`
- Test: `tests/Capataz.Tests/ClaudeLeadPrefixTests.cs` (ou o arquivo que já testa `LeadPrimers`)

**Interfaces:**
- Produces:
  - `public Entry? LeadPrimers.TryGet(string key, TimeSpan ttl)`: o primer vivo, sem esperar e sem criar.
  - `public void LeadPrimers.WarmInBackground(string key, Func<Task<Entry?>> create, TimeSpan ttl)`: começa a criação se não há primer vivo nem criação em curso; nunca lança; quem chama não espera.
  - `public bool LeadPrimers.TakeCharge(Entry entry)`: `true` só na primeira chamada para aquele primer.
  - `GetOrCreateAsync` sai (único uso é o `ClaudeLead`).

Decisões:
- Em `ClaudeLead.PlanAsync`: `TryGet` acertou → `--resume <id> --fork-session` e `stdin = LeadPrompt.JobPart(request)`, como hoje. Errou → o plano roda inteiro (`stdin = LeadPrompt.Build(request)`) e `WarmInBackground` é chamado com `CancellationToken.None` (o `CreatePrimerAsync` já tem o timeout das opções).
- Custo: o primeiro job que bifurca o primer fica com o custo dele (`TakeCharge` devolve `true` → não subtrai `primer.CostUsd`); os seguintes subtraem. Substitui a variável `createdPrimer`.

- [x] **Step 1: Testes que falham** em `LeadPrimers`:
  - `TryGet_returns_null_while_the_primer_is_being_created`: `create` preso num `TaskCompletionSource`; `WarmInBackground`; `TryGet` → `null` na hora. Completar o TCS com uma `Entry`; esperar a tarefa de criação (exponha-a como `internal Task? Warming(string key)` para o teste); `TryGet` → a entrada.
  - `Warm_in_background_creates_once`: duas chamadas seguidas → `create` chamado 1 vez.
  - `Only_the_first_fork_takes_the_charge`: `TakeCharge` → `true`, depois `false`.
- [x] **Step 2:** Rodar → falha.
- [x] **Step 3:** Implementar em `LeadPrimers` e trocar o uso no `ClaudeLead`.
- [x] **Step 4:** Rodar `ClaudeLead` → passa (os testes existentes do primer que dependiam do bloqueio são ajustados para aquecer antes).
- [x] **Step 5:** Commit `perf(lead): o primer aquece em segundo plano e não atrasa o primeiro plano do commit`.

### Task 3: `RemoteChecker` fora do caminho crítico

**Files:**
- Create: `src/Capataz.Core/Jobs/JobRunner/RemoteBehindNotifier.cs`
- Modify: `src/Capataz.Core/Git/RemoteChecker.cs` (extrair `IRemoteChecker`), `src/Capataz.Core/Jobs/JobService/JobPreparer.cs:101-106`, `src/Capataz.Core/Events/JobEvents.cs` (tipo novo), a projeção de job que hoje copia `JobCreated.Behind` para o estado, `src/Capataz.Core/Jobs/JobRunner.cs` (chamada no início do job), `src/Capataz.Server/ServiceCollectionExtensions*.cs`, `docs/api.md`
- Test: `tests/Capataz.Tests/RemoteBehindNotifierTests.cs`

**Interfaces:**
- Produces:
  - `public interface IRemoteChecker { Task<RemoteBehind?> CheckAsync(string repo, CancellationToken ct); }` (implementado por `RemoteChecker`).
  - `JobEventTypes.JobRemoteBehind = "job.remote_behind"`, payload `RemoteBehind`.
  - `internal sealed class RemoteBehindNotifier(IRemoteChecker remote, JobEventLog eventLog, IEventStore store, ILogger logger)` com `internal Task StartAsync(string jobId, JobCreated job)` (a tarefa devolvida serve só aos testes; o `JobRunner` não a espera).

Decisões:
- `JobPreparer` deixa de chamar `remote.CheckAsync`; `JobCreated.Behind` fica `null` em job novo (o campo continua, para os logs antigos).
- `JobRunner` chama `notifier.StartAsync` logo no início de um job que não é chat e segue sem esperar.
- Antes de gravar, o notifier lê o log do job: se já há evento terminal, **não grava** (os eventos terminais são escritos em muitos lugares; esperar a checagem em cada um não compensa). A janela que sobra entre a leitura e a gravação é inofensiva: a projeção só usa `job.remote_behind` para preencher `Behind` e nunca muda o status por causa dele, em qualquer posição do log.
- A projeção preenche `Behind` com `JobCreated.Behind` ou com o payload de `job.remote_behind`, o que vier.
- Falha da checagem: log de aviso, nenhum evento.

- [x] **Step 1: Testes que falham.**
  - `Behind_is_recorded_as_an_event_of_the_job`: `IRemoteChecker` falso devolvendo `new RemoteBehind("origin/main", "abc123")` → o log do job ganha `job.remote_behind` com esse payload.
  - `Nothing_is_recorded_when_the_checkout_is_not_behind` (`null` → nenhum evento).
  - `The_projection_reads_behind_from_the_event`: eventos `job.created` (Behind nulo) + `job.remote_behind` → estado do job com `Behind` preenchido.
  - `A_finished_job_gets_no_late_event_and_keeps_its_status`: log que já tem `job.completed` → o notifier não grava nada; e a projeção de `job.completed` seguido de `job.remote_behind` continua `Completed`.
- [x] **Step 2:** Rodar → falha.
- [x] **Step 3:** Implementar; registrar `IRemoteChecker` e o notifier no container.
- [x] **Step 4:** Rodar o filtro e `ConstructorDependencyTests` → passa.
- [x] **Step 5:** Commit `perf(jobs): o aviso de remoto à frente vira evento e não atrasa o roteamento`.

### Task 4: `dotnet format` só quando o log pede

**Files:**
- Modify: `src/Capataz.Core/Jobs/FixCommands.cs`, `src/Capataz.Core/Jobs/RepairEngine.cs:303-320`
- Test: `tests/Capataz.Tests/DeterministicFixTests.cs`

**Interfaces:**
- Produces: `public static bool FixCommands.LogAsksForFormat(IReadOnlyList<string> failureTail)`; `FixCommands.Resolve(...)` ganha `out bool autoDetected`.

Decisões:
- O filtro vale **só** para o comando autodetectado (`dotnet format`). O `fixCommand` do `.capataz.json` continua rodando sempre: foi o dono do repositório que pediu, e o Capataz não sabe o que ele conserta. (Desvio consciente do report, que lista `eslint`/`prettier`: esses só chegam por `fixCommand`.)
- Assinatura: `\b(IDE|SA|CA)\d{4}\b|\bwhitespace\b|\bformatting\b|dotnet\s+format`, sem diferenciar maiúsculas.
- Em `DeterministicFixAsync`: `if (autoDetected && !FixCommands.LogAsksForFormat(<linhas da falha do RepairRequest>)) return null;` antes de criar worktree e de escrever `repair.started`.

- [x] **Step 1: Testes que falham.**

```csharp
[Theory]
[InlineData("Foo.cs(12,5): error CS0246: The type or namespace name 'Bar' could not be found", false)]
[InlineData("Assert.Equal() Failure: Expected 3, Actual 4", false)]
[InlineData("Foo.cs(3,1): error IDE0005: Using directive is unnecessary", true)]
[InlineData("Foo.cs(9,1): error SA1028: Code should not contain trailing whitespace", true)]
public void Format_runs_only_for_style_diagnostics(string line, bool expected) =>
    Assert.Equal(expected, FixCommands.LogAsksForFormat([line]));
```

  Mais um no padrão dos testes existentes do arquivo: falha `error CS0246` num repositório .NET com `AutoDetectFix` → nenhum `repair.started` de rung 0.
- [x] **Step 2:** Rodar `DeterministicFixTests` → falha.
- [x] **Step 3:** Implementar.
- [x] **Step 4:** Rodar → passa.
- [x] **Step 5:** Commit `perf(repair): dotnet format só roda quando a falha é de estilo`.

### Task 5: Partes do `DiffCritic` em paralelo

**Files:**
- Modify: `src/Capataz.Core/Jobs/DiffCritic.cs:96-108`, `src/Capataz.Core/Options/QualityOptions.cs` (`CriticOptions.MaxParallelParts = 3`), schema/rótulos/`docs/config.md`
- Test: `tests/Capataz.Tests/DiffCriticTests.cs` (o arquivo que já testa o crítico)

Decisões:
- A **primeira** parte roda sozinha, como sonda: se devolver `null`, o provedor está fora e o método devolve `null` (comportamento de hoje, uma chamada só).
- As demais rodam com no máximo `MaxParallelParts` em voo (`SemaphoreSlim`). O resultado é montado **pelo índice** da parte: a ordem passada a `Merge` não muda. Parte que devolve `null` soma seus arquivos a `unreviewed`.
- `MaxParallelParts <= 1` = o laço serial de hoje.

- [x] **Step 1: Testes que falham.**
  - `Later_parts_are_reviewed_at_the_same_time`: diff que gera 4 partes (use `MaxDiffChars` pequeno); `ITextCompletion` falso que conta chamadas em voo e segura cada uma num `TaskCompletionSource`, liberando a sonda primeiro; assert pico em voo `== 3` e revisão final com os achados das 4 partes na ordem das partes.
  - `A_provider_that_is_out_costs_one_call`: completion que devolve vazio → resultado `null`, 1 chamada.
- [x] **Step 2:** Rodar → falha.
- [x] **Step 3:** Implementar.
- [x] **Step 4:** Rodar → passa.
- [x] **Step 5:** Commit `perf(critic): as partes de um diff grande são revisadas em paralelo`.

### Task 6: `ReproChecker` roda só os testes que o conserto trouxe

**Files:**
- Modify: `src/Capataz.Core/Jobs/JobVerifier.cs:126-241`, `src/Capataz.Core/Jobs/ReproChecker.cs:58`
- Test: o arquivo que já testa `ReproChecker`

**Interfaces:**
- Produces: `JobVerifier.VerifyQuietAsync(..., TestOverlay? overlay = null, string? baseCommit = null, IReadOnlyList<string>? focusFiles = null)`.

Decisões:
- Com `focusFiles` não vazio e `FocusedIntegration` ligado: `narrowed = TestImpact.Narrow(command, focusFiles)`, **sem** passar por `ResolveCommandAsync` (nada de regra docs-only/web-only).
- Num run com `focusFiles`, um filtro que passa sem mostrar teste executado **sempre** cai para o comando completo, qualquer que seja `FocusedIntegrationFallbackToFull`: "compilou e nenhum teste rodou" não pode virar `NotReproduced`. `RunFocusedAsync` ganha `bool alwaysFallBack = false`.
- `ReproChecker` passa `focusFiles: testFiles` só na chamada do **teste** (linha 58); a do build fica como está.

- [x] **Step 1: Teste que falha.** `The_repro_runs_only_the_tests_the_fix_brought`: commit final que acrescenta `tests/X/FooTests.cs`; assert que o comando executado é `TestImpact.Narrow(testCommand, ["tests/X/FooTests.cs"])` (capture pelo mesmo meio que os testes existentes do arquivo usam para ver o comando). Segundo: `A_filter_that_runs_no_test_falls_back_to_the_whole_command`.
- [x] **Step 2:** Rodar → falha.
- [x] **Step 3:** Implementar.
- [x] **Step 4:** Rodar → passa.
- [x] **Step 5:** Commit `perf(repro): a checagem de reprodução roda só os testes novos`.

### Task 7: Crítico e repro em paralelo com a verificação

**Files:**
- Modify: `src/Capataz.Core/Jobs/JobRunner/JobFinisher.cs:25-31`, `IntegrationReviewer.cs`, `IntegrationVerifier.cs`, `CriticStep.cs:46-47`, `src/Capataz.Core/CapatazOptions.cs` (`SpeculativeReview = true`), schema/rótulos/`docs/config.md`, `docs/jobs.md`
- Test: `tests/Capataz.Tests/SpeculativeReviewTests.cs`

**Interfaces:**
- Produces:
  - `internal SpeculativeReview? IntegrationReviewer.StartSpeculative(JobDelivery delivery, IntegratedCommit integrated, CriticReview? priorReview, CancellationToken ct)`
  - `internal sealed class SpeculativeReview { string Commit; Task<CriticPass?> Critic; Task<string?> Repro; Task DiscardAsync(); }` — `DiscardAsync` cancela (CTS próprio, ligado ao `ct`) e espera as duas tarefas, engolindo o cancelamento.
  - `IntegrationReviewer.ReviewAsync(..., SpeculativeReview? speculative = null)`
  - `IntegrationVerifier.VerifyAsync(..., Func<Task>? onRejected = null)`
  - `CriticStep.ReviewAsync(..., string? at = null)`: revisão de onde o diff e `ModifiedTestsAsync` leem (`at ?? branch`).

Decisões:
- `StartSpeculative` devolve `null` quando: `SpeculativeReview` desligado, `priorReview` presente (vencedor de corrida, nada a adiantar), job sem `TestCommand` (não há verificação para paralelizar). O crítico entra se `critic.Enabled && (job.Review || o.Critic.Enabled)`; o repro entra se `job.ReproTest` **e** `MaxConcurrentVerifications >= 2`.
- O crítico especulativo lê o **commit** integrado (`at: integrated.Commit`), não o nome do branch: um reparo move o branch.
- `IntegrationVerifier` chama e espera `onRejected` **antes** de qualquer `ender.*` e antes de `repairs.RepairAsync`: nos pontos em que a verificação não passou, houve adulteração de teste, cancelamento, ou os testes próprios falharam. `JobFinisher` passa `speculative.DiscardAsync`.
- Em `ReviewAsync`: `speculative.Commit == commit` → usa as tarefas dela no lugar de começar as suas; diferente → `DiscardAsync` e segue como hoje. O reparo do crítico (`AutoRepairBlocking`) continua acontecendo só aqui, depois da verificação.
- Um crítico descartado deixa `critic.finished` com `Skipped = "cancelled"` no log (o `CriticStep` já faz isso). Nenhum texto novo.

- [x] **Step 1: Testes que falham** (job completo pelo harness dos testes de integração de job; procure um teste existente que injete `IDiffCritic`):
  - `The_critic_starts_before_the_verification_ends`: `IDiffCritic` falso que marca um `TaskCompletionSource` ao ser chamado; o comando de teste do job só termina depois dessa marca. O job completa. (Se passar de 1 s, `[Trait("Category", "Slow")]`.)
  - `A_failed_verification_discards_the_early_review`: verificação falha e o reparo falha → o último evento do log é `job.failed`; nenhum evento vem depois dele; há um `critic.finished` com `Skipped` antes.
  - `With_the_option_off_the_critic_waits_for_the_verification`.
- [x] **Step 2:** Rodar → falha.
- [x] **Step 3:** Implementar.
- [x] **Step 4:** Rodar o filtro e os testes existentes de `JobFinisher`/crítico/repro → passam.
- [x] **Step 5:** Commit `perf(jobs): o crítico e o repro rodam junto com a verificação da integração`.

### Fecho da Fase 1

- [ ] `dotnet build Capataz.sln --nologo` e `dotnet test tests/Capataz.Tests`.
- [ ] Repetir as tarefas do B3 e comparar `capataz stats --timing` com a linha de base: esperado −1 a −3 min por job. Gravar em `docs/B3-velocidade/`.

---

# Fase 2 — Estrutural 1

### Task 8: Context Packet nas subtarefas

**Files:**
- Create: `src/Capataz.Core/Jobs/ContextPacket.cs`, `src/Capataz.Core/Options/ContextPacketOptions.cs`
- Modify: `src/Capataz.Core/Contracts/JobContracts.cs:15` (`Subtask`), `src/Capataz.Core/Jobs/PlanSchema.cs` (`contextFiles`, `Version = 3`), o parser que monta `Subtask` do JSON do lead e `PlanStreamParser`, `LeadPrompt` (regra do campo), `PlanValidator`, `src/Capataz.Core/Jobs/ISubtaskRunner.cs:11` (`SubtaskRunRequest`), `src/Capataz.Core/Jobs/SubtaskPrompt.cs:44-51`, `src/Capataz.Core/Jobs/JobScheduler.cs:196,294,428,883,904`, `src/Capataz.Core/Jobs/JobRunner.cs:220`, schema/rótulos/`docs/config.md`, `docs/jobs.md`
- Test: `tests/Capataz.Tests/ContextPacketTests.cs`, mais um caso em `SubtaskPrompt` e um em `PlanValidator`

**Interfaces:**
- Produces:
  - `Subtask(..., IReadOnlyList<string>? Decisions = null, IReadOnlyList<string>? ContextFiles = null)`
  - `PlanSchema.MaxContextFiles = 12`
  - `public static Task<string?> ContextPacket.BuildAsync(Subtask subtask, Func<string, CancellationToken, Task<string?>> read, IReadOnlySet<string> staleFiles, string? repoMap, ContextPacketOptions options, CancellationToken ct)` — `read` devolve o conteúdo do caminho no commit base, ou `null` se não existe.
  - `public static Func<string, CancellationToken, Task<string?>> ContextPacket.GitReader(string repoPath, string commit)` (`git show <commit>:<path>`).
  - `SubtaskRunRequest(..., string? ContextPacket = null)`

Decisões:
- Regra no prompt do lead: "`contextFiles`: até 12 arquivos existentes que o worker precisa **ler** e não editar — os que você leu para decidir. Nunca repita um caminho de `files`."
- `PlanValidator` tira de `contextFiles`, sem erro, o que não existe e o que já está em `files`.
- Ordem e orçamento do pacote (`MaxChars` total, `MaxFileChars` por arquivo): primeiro os arquivos de `Files` que existem, inteiros, com número de linha; depois os de `ContextFiles`; por último, até 4 000 caracteres das linhas do `RepoMap` que citam as pastas desses arquivos. Arquivo que estoura `MaxFileChars` entra cortado com `...[truncated: N lines]`. Quando o total estoura, os arquivos seguintes entram só como nome numa lista "not included".
- Caminho rooteado, com `..` ou com byte NUL nos primeiros 8 KB (binário) é pulado.
- `staleFiles` = arquivos que alguma subtarefa de `DependsOn` (transitivo) declara em `Files`: o conteúdo do commit base estaria velho. Entram só como nome, com "changed by a subtask yours depends on: read it from your working copy".
- Seção no `SubtaskPrompt`, logo depois de "Files to create or edit": `## Files already read for you` + "Contents at the commit you start from, with line numbers. Do not read these files again: start editing."
- `JobRunner.cs:220`: o mapa passa a ser carregado também para job de mudança quando `ContextPacket.Enabled`.
- Janela de contexto: se a estimativa de tokens do prompt **com** pacote não cabe no worker da subtarefa (mesma conta de `JobScheduler.cs:428`), o prompt é montado **sem** pacote; o worker não é trocado por causa dele.
- Plano sintético (`skipPlan`) tem `Files` vazio: sem pacote por aqui. T14 dá a ele os arquivos da pré-busca.
- O `ToolCallRecorder` não é usado: o lead que explorou já sabe o que leu e declara em `contextFiles`.

- [x] **Step 1: Testes que falham** em `ContextPacketTests` (com `read` em memória, sem git):
  - `Files_come_first_with_line_numbers_then_context_files`.
  - `The_packet_never_exceeds_the_budget`: três arquivos de 20 000 caracteres, `MaxChars = 32000`, `MaxFileChars = 12000` → `packet.Length <= 32000`, o terceiro aparece em "not included".
  - `Unsafe_and_binary_paths_are_skipped`: `../secret.txt`, `C:\x.txt`, um conteúdo com `\0` → `read` nunca é chamado para os dois primeiros e nenhum dos três aparece no pacote.
  - `A_file_a_dependency_changes_is_named_not_copied`.
  - `Nothing_to_show_gives_null`.
- [x] **Step 2:** Rodar → falha.
- [x] **Step 3:** `ContextPacket` e opções.
- [x] **Step 4:** Campo `ContextFiles` de ponta a ponta: contrato, schema (`required` inclui `contextFiles`; `Version = 3`), parser, validador, regra no prompt do lead. Teste em `PlanValidator`: `Context_files_that_do_not_exist_or_repeat_files_are_dropped`.
- [x] **Step 5:** `SubtaskRunRequest.ContextPacket`, seção no `SubtaskPrompt` (teste: `The_packet_is_placed_after_the_file_list`), montagem no `JobScheduler` e a regra da janela de contexto.
- [x] **Step 6:** Rodar os filtros `ContextPacket`, `SubtaskPrompt`, `PlanValidator`, `PlanSchema`, `ContractsTests` → passam.
- [x] **Step 7:** Commit `feat(jobs): a subtarefa recebe o conteúdo dos arquivos que o lead escolheu`.

### Task 9: Reparo quente na worktree viva (com checagem de compilação)

**Files:**
- Create: `src/Capataz.Core/Verification/CompileCheck.cs`, `src/Capataz.Core/Orchestration/WarmRepairPrompt.cs`
- Modify: `src/Capataz.Core/Orchestration/TaskOrchestrator.cs:122-437` (extrair o trecho "commit → sync → guard → verify" e o laço), `src/Capataz.Core/Events/` (`EventTypes.WarmRepairStarted = "task.warm_repair"`), `TaskProjection`, o lugar que cria a task de subtarefa (para levar o comando de checagem), `src/Capataz.Core/Options/QualityOptions.cs` (`RepairOptions.WarmAttempts = 1`, `WarmCompileCheck = true`), schema/rótulos/`docs/config.md`, `docs/jobs.md`, `docs/architecture.md`
- Test: `tests/Capataz.Tests/WarmRepairTests.cs`, `tests/Capataz.Tests/CompileCheckTests.cs`

**Interfaces:**
- Produces:
  - `public static string? CompileCheck.CommandFor(string repoPath, string? buildCommand, string? testCommand)`
  - `public static string WarmRepairPrompt.Build(string originalPrompt, IReadOnlyList<string> failureTail, bool resumed)` — termina com `WorkerPrompts.EditOnly`.
  - `public sealed record WarmRepairStarted(int Attempt, string Command, IReadOnlyList<string> FailureTail)`
  - `TaskState.CheckCommand` (string?, opcional): o comando da checagem de compilação da subtarefa.
- Consumes (T10): `WorkerResult.SessionId` e `WorkerSettings.ResumeSession`, quando o worker os tiver.

Decisões:
- `CompileCheck.CommandFor`: `buildCommand` se houver; senão, do `testCommand`: `dotnet test <alvo>` → `dotnet build <alvo> --no-restore`; `cargo test` → `cargo check`; `npm`/`pnpm`/`yarn` com script `typecheck` no `package.json` da raiz → `<gerenciador> run typecheck`; qualquer outro → `null` (sem checagem).
- A subtarefa passa a ter dois comandos: `TestCommand` (o de hoje, `null` com `VerifyOnlyAtEnd`) e `CheckCommand` (preenchido quando `Repair:WarmCompileCheck` e `VerifyAlone`).
- Laço no `TaskOrchestrator`, depois do commit do worker e do `TestGuard`:
  1. Há `TestCommand` → verifica como hoje. Não há e há `CheckCommand` → roda o `CheckCommand` pelo `Verifier` (worktree de verificação do `WarmPool`).
  2. Passou → segue como hoje.
  3. Falhou, restam tentativas (`WarmAttempts`), o worker não bateu no limite de passos e sobra pelo menos `MinRestartLimit` do tempo da task → evento `task.warm_repair`, o **mesmo worker** roda de novo **na mesma worktree** com `WarmRepairPrompt`, novo commit, **`TestGuard` de novo sobre o commit novo**, volta ao passo 1.
  4. Falhou e não há mais tentativa: com `TestCommand`, `TaskCompleted(passed: false)` como hoje (o `RepairEngine` assume, a frio). Só com `CheckCommand`, a task é entregue como hoje (sem verificação) e a integração decide: a checagem nunca reprova sozinha uma subtarefa.
- `resumed` é `false` nesta tarefa (a rodada nova é uma execução nova do worker, com o pedido original no prompt). T10 liga `true` por worker.
- `WarmRepairPrompt` com `resumed: false`: pedido original + "Your previous changes are in the working copy. This check failed:" + até 60 linhas da cauda + "Fix only what the output shows." Com `resumed: true`: só a segunda metade.
- Tokens, custo e duração das rodadas somam com `Accumulate` (já existe). `WorkerStarted`/`WorkerFinished` saem uma vez por rodada.
- **Risco medido:** com `VerifyOnlyAtEnd`, a checagem é tempo novo em toda subtarefa, e disputa as `MaxConcurrentVerifications = 2` vagas. Depois desta tarefa, comparar `workers` e `repair` no `--timing` em planos de 1, 2 e 4 subtarefas. Se a mediana de `workers + repair` **subir**, o padrão de `WarmCompileCheck` vira `false` e fica só o laço sobre `TestCommand`.

- [x] **Step 1: Testes que falham.**

```csharp
[Theory]
[InlineData("dotnet build App.sln", "dotnet test App.sln", "dotnet build App.sln")]
[InlineData(null, "dotnet test tests/App.Tests", "dotnet build tests/App.Tests --no-restore")]
[InlineData(null, "cargo test", "cargo check")]
[InlineData(null, "pytest", null)]
public void The_check_command_comes_from_the_build_or_the_test_command(string? build, string? test, string? expected) =>
    Assert.Equal(expected, CompileCheck.CommandFor(Path.GetTempPath(), build, test));
```

  Em `WarmRepairTests`, com `SessionRecordingWorker`/worker falso e `Build.cs`:
  - `A_failed_check_sends_the_same_worker_back_to_the_same_worktree`: worker falso que na 1ª rodada escreve um arquivo que faz o comando falhar e na 2ª conserta; assert 2 execuções com o **mesmo** diretório, um `task.warm_repair`, `TaskCompleted(passed: true)`, nenhuma worktree nova criada.
  - `The_second_run_is_guarded_too`: na 2ª rodada o worker altera um teste existente → a task falha com o texto do `TestGuard`.
  - `After_the_last_warm_attempt_the_task_ends_as_before`: sempre falha → `TaskCompleted(passed: false)`, 1 + `WarmAttempts` execuções.
- [x] **Step 2:** Rodar → falha.
- [x] **Step 3:** `CompileCheck` e `WarmRepairPrompt`.
- [x] **Step 4:** Refatorar `ExecuteAsync`: função local `CheckAsync(WorkerResult) → (Terminal? terminal, IReadOnlyList<string>? failureTail)`; `VerifyAsync` privado passa a devolver também a cauda. Sem mudança de comportamento: os testes existentes de `TaskOrchestrator` passam.
- [x] **Step 5:** O laço, o evento, `TaskState.CheckCommand` e a projeção.
- [x] **Step 6:** Rodar `WarmRepair`, `CompileCheck`, `TaskOrchestrator`, `TestGuard` → passam.
- [ ] **Step 7:** Medir (decisão acima) e ajustar o padrão de `WarmCompileCheck`.
- [x] **Step 8:** Commit `feat(repair): erro de compilação volta ao mesmo worker na mesma worktree`.

### Task 10: A rodada de reparo quente continua a sessão do worker

Uma subtarefa por worker; cada uma é um commit e pode parar aí.

**Files:**
- Modify: `src/Capataz.Core/Workers/IWorker.cs` (interface nova), `src/Capataz.Core/Orchestration/TaskOrchestrator.cs` (`SettingsFor` e o laço de T9), `ClaudeWorker.cs`, `CodexWorker.cs`, `AcpWorker.cs`, `GeminiWorker.cs`
- Test: `ClaudeWorkerTests`, `CodexWorkerArgsTests`, `AcpWorkerTests`, um teste novo por worker

**Interfaces:**
- Produces: `public interface IResumableWorker { bool CanResume(WorkerSettings? settings); }`. O laço de T9 usa `resumed: true` quando o worker a implementa, `CanResume` devolve `true` e a 1ª rodada devolveu sessão.

- [x] **10a — Claude.** 1ª rodada com `KeepSession: true`; 2ª com `ResumeSession` = sessão da 1ª (o `ClaudeWorker` já monta `--resume <id> --fork-session`, linhas 65-68). `LiveSessions` continua só no chat. Teste: os argumentos da 2ª rodada têm `--resume` com o id da 1ª, e o prompt é o curto.
- [x] **10b — Codex.** `SettingsFor` já manda o job como `Session`, e a worktree é a mesma: conferir com teste que a 2ª rodada continua a thread (sem `thread/start` novo) e marcar `CanResume`.
- [x] **10c — ACP.** A 2ª rodada manda `session/prompt` na `AcpSession` da 1ª, mantida viva entre as rodadas pelo `AcpProcessPool` (chave: task id). Se o processo morreu, cai para rodada nova (`resumed: false`).
- [x] **10d — Gemini.** O `GeminiWorker` guarda o `contents` da 1ª rodada (em memória, por task id, solto no fim da task) e a 2ª acrescenta o turno de erro.
- [x] Commits `feat(workers): <worker> continua a sessão no reparo quente`.

### Fecho da Fase 2

- [ ] Build e suíte completos; B3 de novo. Esperado: −30% a −50% na fase `workers`, e `repair` perto de zero nos jobs que antes caíam em reparo por erro de compilação.

---

# Fase 3 — Estrutural 2

### Task 11: Remoção de worktree em O(1) (rename-and-reap)

**Files:**
- Create: `src/Capataz.Core/Git/WorktreeReaper.cs`
- Modify: `src/Capataz.Core/Git/WorktreeManager.cs:288-301`, registro no container, o que lista a pasta de worktrees (limpeza de órfãs, uso de disco) para ignorar `.trash`
- Test: `tests/Capataz.Tests/WorktreeReaperTests.cs`

**Interfaces:**
- Produces: `public sealed class WorktreeReaper(ILogger<WorktreeReaper> logger, Func<string, Task>? delete = null)` com `bool TryDiscard(string path)` (renomeia para `<pasta-mãe>/.trash/<nome>-<guid>` e enfileira; `false` se o rename falhou), `Task DrainAsync()` (para teste e desligamento) e `void SweepLeftovers(string worktreesDirectory)` (na subida do servidor).

Decisões:
- `RemoveWorktreeAsync`: acha o diretório de administração (`FindAdminDirectory`) **antes**; `reaper.TryDiscard(path)`; se `false`, `DeleteDirectoryAsync(path)` como hoje; depois `TryDeleteAdminDirectory`. O `prune` continua igual.
- Um consumidor só (`Channel<string>`), fora do `ProcessSlots`.
- Vale para todo chamador de `RemoveWorktreeAsync` (task, reparo, verificação, integração).

- [x] **Step 1: Testes que falham.**
  - `A_removed_worktree_is_gone_at_once_and_deleted_later`: `delete` falso preso num `TaskCompletionSource`; `RemoveWorktreeAsync` volta com `Directory.Exists(path) == false`; soltar; `DrainAsync`; `.trash` vazio.
  - `A_folder_that_cannot_be_renamed_is_deleted_in_place`: manter um arquivo da pasta aberto com `FileShare.None` (no Windows o rename falha) → a pasta some pelo caminho síncrono depois de fechar o arquivo, e a worktree não está mais registrada. Em sistema que permite o rename, o teste verifica só o resultado final.
  - `Leftovers_are_swept_at_startup`.
- [x] **Step 2–4:** Rodar (falha), implementar, rodar (passa), incluindo `ConstructorDependencyTests` e os testes de `WorktreeManager`.
- [x] **Step 5:** Commit `perf(git): a worktree descartada é renomeada na hora e apagada em segundo plano`.

### Task 12: Integração sem worktree (`git merge-tree --write-tree`)

**Files:**
- Modify: `src/Capataz.Core/Jobs/JobIntegrator.cs:54-86`, `src/Capataz.Core/Git/WorktreeManager.cs` (método novo)
- Test: o arquivo que já testa `JobIntegrator`

**Interfaces:**
- Produces: `public Task<string?> WorktreeManager.MergeInMemoryAsync(string repo, string head, string branch, string message, CancellationToken ct)` — o commit de merge, ou `null` se o `merge-tree` acusou conflito (saída 1).

Decisões:
- `MergeInMemoryAsync`: `git merge-tree --write-tree <head> <branch>` → árvore; `git commit-tree <árvore> -p <head> -p <commit do branch> -m <message>` com a mesma identidade de commit que `CommitMergeAsync` usa (`CommitConfigAsync`). Leia `StartMergeAsync`/`CommitMergeAsync` e reproduza a forma do commit (com ou sem fast-forward) que eles produzem.
- `JobIntegrator`, com 2+ branches: tenta todos em memória, em ordem. Tudo limpo → `git branch <integração> <head final>`, `integration.merged`, **nenhuma** worktree. Qualquer `null` → abandona o resultado em memória e executa o caminho de hoje, do começo (é ele que passa pelos drivers de merge — Mergiraf — e produz o relato de conflito). Conflito continua exatamente como é.
- Sem opção nova: o caminho rápido só existe quando o resultado é o mesmo.

- [x] **Step 1: Testes que falham.**
  - `Clean_branches_are_integrated_without_a_worktree`: dois branches em arquivos diferentes → `Merged`; o branch de integração contém os dois arquivos; a pasta `integ-*` nunca existiu (observe pelo `WorktreeManager` de teste ou pela ausência da pasta).
  - `A_conflict_is_reported_as_before`: mesmo `IntegrationOutcome` (status, branch em conflito, arquivos) que o teste existente espera.
- [x] **Step 2–4:** Rodar, implementar, rodar (com os testes existentes do integrador e os de Mergiraf).
- [x] **Step 5:** Commit `perf(integration): merge limpo de vários branches sem criar worktree`.

### Task 13: Cauda de latência — primeiro token, hedge e troca de lead

**Files:**
- Create: `src/Capataz.Core/Completions/Hedge.cs`, `src/Capataz.Core/Options/HedgeOptions.cs`
- Modify: `src/Capataz.Core/Workers/OpenRouterClient.cs:52-137` e `SendAsync`, `src/Capataz.Core/Workers/GeminiClient.cs`, `src/Capataz.Core/Options/ProviderOptions.cs`, `src/Capataz.Core/Jobs/DiffCritic.cs` (`ReviewPartAsync`), `ClaudeRouter`, `src/Capataz.Core/Jobs/JobRunner/JobPlanner.cs:98-150`, `LeadSelector`, schema/rótulos/`docs/config.md`
- Test: `tests/Capataz.Tests/HedgeTests.cs`, casos novos nos testes de `OpenRouterClient`, `GeminiClient` e `JobPlanner`

**Interfaces:**
- Produces:
  - `public static Task<T> Hedge.RunAsync<T>(IReadOnlyList<Func<CancellationToken, Task<T>>> attempts, TimeSpan after, Func<T, bool> isGood, TimeProvider time, CancellationToken ct)` — começa a 1ª; se ela não deu resultado bom em `after` (ou deu resultado ruim antes), começa a próxima; o primeiro resultado bom vence e cancela as outras; se nenhum for bom, devolve o último.
  - `OpenRouterOptions.FirstTokenTimeoutSeconds`, `GeminiOptions.FirstTokenTimeoutSeconds` (15; 0 = sem limite).

Decisões:
- **13a — Primeiro token.** `OpenRouterClient.SendAsync` e a chamada do `GeminiClient` passam a pedir resposta em stream (SSE) e montam o texto dos deltas. Sem o primeiro delta de conteúdo em `FirstTokenTimeoutSeconds` → tentativa encerrada com `TryNext: true` e erro `no first token in {n}s`. Linhas de comentário/keep-alive do SSE não contam como primeiro token. O limite por tentativa de hoje (`perAttempt`) continua valendo para a resposta inteira. Antes de escrever, leia na documentação de cada provedor o formato do stream e como vêm os tokens de uso.
- **13b — Hedge.** Só em chamada de um turno: `ClaudeRouter` e `DiffCritic.ReviewPartAsync`. Candidatos: os provedores que o consumidor **já** aceita como reserva, na ordem dele. Um provedor pago (`claude`, `codex`) só entra no hedge se o primeiro também é pago. O perdedor cancelado não conta falha no `IWorkerHealth`.
- **13c — Troca de lead.** Em `JobPlanner`, quando o plano de um lead falha na **validação** e existe outro lead disponível que ainda não tentou, o lead rejeitado entra num conjunto `rejected` que o `LeadSelector.ChooseAsync` exclui junto com `failedLeads`. Não conta como falha de saúde do provedor. `previousError` segue para o lead seguinte. Com um lead só, nada muda (ele tenta de novo com o erro, como hoje).

- [x] **Step 1: Testes que falham.**
  - `HedgeTests` (com `TaskCompletionSource` e `TimeProvider` de teste): `The_second_attempt_starts_after_the_delay`, `The_first_good_result_wins_and_the_other_is_cancelled`, `A_bad_first_result_starts_the_second_at_once`, `With_no_good_result_the_last_one_is_returned`.
  - Cliente: `A_model_that_sends_no_token_gives_way_to_the_next` (handler HTTP falso cujo stream só manda keep-alive; `TimeProvider` de teste avança 15 s) → a 2ª candidata responde.
  - `JobPlanner`: `A_lead_whose_plan_is_invalid_hands_over_to_the_next_lead` — dois `ILead` falsos, o 1º devolve plano com subtarefa só-leitura, o 2º válido → dois `plan.requested`, leads diferentes, `plan.created` do 2º.
- [x] **Step 2–4:** Rodar, implementar 13a, 13b, 13c nesta ordem (um commit cada), rodar.
- [x] **Step 5:** Commits `perf(providers): limite de tempo até o primeiro token`, `perf(completions): hedge entre provedores de reserva`, `perf(lead): plano inválido passa para o próximo lead`.

### Task 14: Tempo do lead — pré-busca lexical, stream em lead REST, confiança do advisor

**Files:**
- Create: `src/Capataz.Core/Jobs/LexicalPrefetch.cs`
- Modify: `src/Capataz.Core/Jobs/JobRunner/JobPlanner.cs:85-88`, `LeadCaller.cs:53`, `src/Capataz.Core/Options/LeadOptions.cs`, `GeminiLead.cs`, o lead do OpenRouter, `PlanStreamParser`, `PlanSchema.cs` (ordem das propriedades; `Version` sobe), `LeadPrompt`, `src/Capataz.Core/Jobs/RuleAdvisor.cs:61-62`, schema/rótulos/`docs/config.md`
- Test: `tests/Capataz.Tests/LexicalPrefetchTests.cs`, casos em `AdvisorTests` e nos testes de `PlanStreamParser`

**Interfaces:**
- Produces: `public static Task<IReadOnlyList<string>> LexicalPrefetch.RankAsync(string repoDir, string prompt, int max, CancellationToken ct)` e `internal static IReadOnlyList<string> LexicalPrefetch.Terms(string prompt)`.

Decisões:
- **14a — Pré-busca.** `Terms`: identificadores do pedido com 4+ caracteres, CamelCase e snake_case também partidos, sem stopwords pt/en, no máximo 12, os mais longos primeiro. `RankAsync`: um `git grep -c -i -F -e <termo>` por termo, em paralelo; pontuação do arquivo = soma, por termo, de `min(ocorrências, 5) / log2(2 + arquivos que têm o termo)`; ×3 se o termo está no nome do arquivo; lockfiles e gerados ficam fora; devolve os `max` (8) melhores. Os arquivos entram nos `referencedFiles` do lead (dentro do orçamento que `ReferencedFilesReader` já tem) e, em job com plano sintético, viram `ContextFiles` da subtarefa única (T8).
- `Lead:LexicalSingleShot` (padrão `false`): com ele ligado, a 1ª tentativa do lead é sem ferramentas (`SingleShot`) quando a pré-busca achou pelo menos 1 arquivo; a 2ª tentativa volta a ter ferramentas, como já acontece com o `ExplorerSingleShot`. **O padrão só vira `true`** depois de uma rodada de `capataz paired` mostrar que a taxa de plano válido na 1ª tentativa e a taxa de job aprovado não caem.
- **14b — Stream em lead REST.** Depende de 13a (cliente em stream). Os leads REST repassam os deltas de texto ao `PlanStreamParser` (acrescente uma entrada para fragmento de JSON cru, se ele só entende as linhas `stream-json` do Claude). `PlanSchema`: `atomic` passa a ser a primeira propriedade; regra no `LeadPrompt`: "Write `atomic` first. Write the subtasks with no `dependsOn` before the others." `StreamPlan` continua `false` por padrão; ligar é decisão de medição.
- **14c — Advisor.** Em `RuleAdvisor.Suggest`: saída `direct` com regra `DirectSingle` e pedido com menos de 600 caracteres → `confidence = "high"`, qualquer que seja a regra de worker. **Antes de mudar**, rodar `capataz stats --advisor`: se a concordância da regra `DirectSingle` com o roteador for menor que 90%, não mudar e registrar o número no commit.

- [x] **Step 1: Testes que falham.** `Terms_split_identifiers_and_drop_stopwords` (`"Corrija o JobPlanner quando o lead_timeout estoura"` → contém `JobPlanner`, `Planner`, `lead_timeout`, `timeout`; não contém `quando`). `Files_that_match_rare_terms_rank_first` (repositório pequeno em `InProcessGit`). Em `AdvisorTests`: `A_short_single_change_is_high_confidence`. (só 14a e 14b; 14c fora de escopo)
- [x] **Step 2–4:** Rodar, implementar 14a, 14b, 14c (um commit cada), rodar. (só 14a e 14b; 14c fora de escopo)
- [x] **Step 5:** Commits `feat(lead): pré-busca lexical dos arquivos prováveis`, `feat(lead): plano em stream nos leads REST`, `perf(router): mudança única e curta dispensa o roteador`. (só 14a e 14b; 14c fora de escopo)

### Task 15: `TaskWorktreePool` — só se a medição pedir

- [ ] **Step 1: Decisão.** Depois de T11, olhar no `--timing` o tempo entre `subtask.scheduled` e `worktree.created` (acrescente essa fase, `worktree`, a `JobTiming`). Mediana abaixo de 3 s → esta tarefa **não é feita**; registrar o número em `docs/B3-velocidade/` e fechar.
- [ ] **Step 2 (se ≥ 3 s):** `src/Capataz.Core/Git/TaskWorktreePool.cs`, no molde do `WarmPool` do `Verifier` (`Verification/Verifier.cs:190-280`): vagas por repositório, reaproveitadas com `git checkout -B <branch> <baseCommit>` + `git clean -fdxq`, respeitando os diretórios que o `WorktreeSetup` instala (não limpá-los). `TaskOrchestrator.cs:138` pede a vaga; a devolução substitui o `RemoveWorktreeAsync` das linhas 68-79. Testes: `A_returned_slot_is_reused_for_the_next_task` e `A_reused_slot_has_no_file_of_the_previous_task`.

### Task 16: Modo executor no MCP

**Files:**
- Modify: `plugins/capataz/skills/delegate-to-capataz/SKILL.md`, `src/Capataz.Cli/McpTools.cs` (instruções e ferramentas), `src/Capataz.Cli/McpServer.cs:21,200-207`, `src/Capataz.Cli/McpJobView.cs`, a suíte `claude plugin eval` do plugin, versão do plugin (0.1.2), `docs/api.md`
- Test: os testes existentes do servidor MCP, com casos novos

**Interfaces:**
- Produces:
  - `capataz_create_batch`: `{ jobs: [<os argumentos de capataz_create_job>] }`, de 1 a 8 → `{ jobs: [{ jobId, status, duplicate }] }`.
  - `capataz_wait_all`: `{ jobIds: string[], timeoutSeconds?: number, any?: boolean }` → por job: `status`, `isTerminal`, `branch`, `unverified`, `stat` (o `git diff --stat`, até 2 000 caracteres), `nextStep`. `any: true` volta quando o primeiro termina.
  - `capataz_diff_job` ganha `stat?: boolean` (só o `--stat`) e `files?: string[]` (diff só desses caminhos).

Decisões:
- Texto da skill e das instruções do servidor: quem chama já leu o código e escreveu a especificação com os arquivos → `skipPlan: true` e sem `review` (já é o padrão); para várias mudanças independentes, `capataz_create_batch` + `capataz_wait_all`; ler primeiro o `stat`, e o diff inteiro só dos arquivos que o `stat` não explica.
- O lote cria os jobs um a um pelo mesmo caminho de `capataz_create_job` (mesma validação, mesma detecção de duplicado); um item inválido falha só ele.

- [x] **Step 1: Testes que falham.** `A_batch_creates_one_job_per_item`, `Wait_all_returns_the_stat_and_not_the_diff` (a resposta não contém `diff --git`), `Wait_any_returns_when_the_first_job_ends`, `Diff_with_stat_returns_only_the_summary`.
- [x] **Step 2–4:** Rodar, implementar, rodar; atualizar a suíte `claude plugin eval` e a versão do plugin.
- [x] **Step 5:** Commit `feat(plugin): lote de jobs, espera conjunta e diff resumido no MCP`.

### Fecho da Fase 3

- [ ] Build e suíte completos; B3 completo de novo, com os três braços (Claude sozinho, Capataz, Claude + Capataz). Relatório final em `docs/B3-velocidade/` com p50 e p95 por fase contra a linha de base de T0.

---

## Ordem e dependências

- T0 primeiro: sem ela nenhum ganho é medido.
- T1–T6 são independentes entre si (arquivos diferentes) e podem ir em paralelo. T7 vem depois de T5 e T6 (mesmos arquivos de crítico e repro).
- T8 e T9 são independentes entre si; T10 depende de T9.
- T11 e T12 são independentes; T15 depende de T11. T13a vem antes de T14b. T14a usa `ContextFiles` de T8. T16 é independente de tudo.

## Cobertura do report

| Item do report | Tarefa |
| :--- | :--- |
| 1.1 crítico/repro ∥ verify · chunks ∥ · repro filtrado | T7 · T5 · T6 |
| 1.2 WebResearch · Primer · RemoteChecker · DeterministicFix | T1 · T2 · T3 · T4 |
| 2.1 Context Packet | T8 |
| 2.2 compile-check in-session · rung 1 quente | T9 · T10 |
| 2.3 merge-tree · pool de worktrees · teardown assíncrono | T12 · T15 · T11 |
| 2.4 hedge · TTFT · troca de lead | T13b · T13a · T13c |
| 2.5 pré-busca lexical · StreamPlan REST · confiança do advisor | T14a · T14b · T14c |
| 2.6 executor puro · batch/wait_all | T16 |
| Parte 3, Passo 0 | T0 |

Ficou de fora, de propósito: a ferramenta MCP `capataz_check_compile` (2.2, alternativa "ou"). O laço no orquestrador (T9) dá o mesmo resultado para todo worker sem configurar MCP em cada um e sem relaxar o `EditOnly`.
