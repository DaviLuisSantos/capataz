# Plano: --race, roteamento por contexto e teste de reprodução
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: race-contexto-repro | Criado: 2026-12-08 | Limite de turnos: 35
Verificação final: `dotnet build Capataz.sln -c Release && dotnet test Capataz.sln && dotnet publish src/Capataz.Server -c Release -r win-x64`
Sujos antes: nenhum

## Contexto
Continuação do relatório `reports/Assertividade e troca de modelos e providers.md` (Fases 0–2 já estão na main). Entram três itens:
- **A.** `capataz run --race N` (2 ou 3), só a pedido: N famílias de modelo em paralelo; passam as que verificam; o crítico desempata; só o vencedor é integrado.
- **B.** Roteamento por tamanho de contexto.
- **C.** Em correção de bug, exigir um teste que falha no commit base. Liga sozinho; se não confirmar, avisa e segura o auto-merge (nunca reprova o job).
- Fora: escalonamento por EV, kNN, Web UI.

**Aviso sobre o B:** com as janelas oficiais atuais ele quase nunca vai agir nos três workers padrão. O prompt montado hoje chega a uns 80 mil tokens com folga incluída, e a menor janela padrão é 272 mil. Ele passa a valer para workers de janela menor configurados por você (ACP, comando, modelo local) ou para pedidos enormes colados no prompt.

Decisões já fechadas:
- O claude entra no elenco automático da corrida.
- `compile_error` na reprodução só avisa.
- Corrida sem vencedor mantém as branches para inspeção. Com vencedor, as dos perdedores são apagadas.
- Só `--workers` explícito limita o elenco da corrida (o `workers` do `.capataz.json` não limita).

Janelas padrão (`MaxContextTokens`):
- `dsh` 1_000_000: api-docs.deepseek.com/quick_start/pricing.
- `claude` 1_000_000: support.claude.com/en/articles/8606394 (Claude Code, Sonnet e Opus 5.5).
- `codex` 272_000: o menor valor para Codex em learn.chatgpt.com/docs/models (lido por resumo da página, menos confiável).
- Demais workers: `null` (desconhecido, sempre aceito).

## Contratos
Criados na Onda 0 (T1). Parâmetros e campos novos vão no FIM e são opcionais.

**`src/Capataz.Core/Events/JobEvents.cs`**
- Tipos de evento: `RaceStarted = "race.started"`, `RaceFinished = "race.finished"`, `JobRepro = "job.repro"`.
- `JobCreated` ganha: `int? Race = null, int? PromptTokens = null, bool ReproTest = false`.
```csharp
public sealed record RaceContestant(string SubtaskId, string Worker, string Family);
public sealed record RaceStarted(IReadOnlyList<RaceContestant> Contestants);
public sealed record RaceEntry(string SubtaskId, string Worker, string Branch, string Status, string? Detail,
    CriticReview? Review = null, IReadOnlyList<string>? OutputTail = null);
public sealed record RaceFinished(string? Winner, string Reason, IReadOnlyList<RaceEntry> Entries, IReadOnlyList<string> DiscardedBranches);
public static class RaceStatuses  // const string
{ Passed="passed", FailedBuild="failed_build", FailedTests="failed_tests", NoChanges="no_changes", NotRun="not_run", NoWinner="race_no_winner" }
public static class ReproOutcomes // const string
{ Reproduced="reproduced", CompileError="compile_error", NotReproduced="not_reproduced", NoTests="no_tests", Error="error" }
public sealed record ReproChecked(string Outcome, IReadOnlyList<string> TestFiles, string? SyntheticCommit,
    IReadOnlyList<string> OutputTail, string Message);
```
**Outros**
- `Jobs/JobModels.cs`: `CreateJobRequest` ganha `int? Race = null, bool? ReproTest = null`.
- `Jobs/ISubtaskRunner.cs`: `SubtaskRunRequest` ganha `bool ReproTest = false`.
- `Jobs/ILead.cs`: `LeadRequest` ganha `bool ReproTest = false`.
- `Workers/WorkerCatalog.cs`:
  - `WorkerExclusions.ContextTooSmall = "context_too_small"`.
  - `EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct, int? promptTokens = null)` na interface e na implementação (o filtro é da T2).
  - Defaults de `MaxContextTokens` da seção Contexto.
- `CapatazOptions.cs`: propriedades `Race`, `ContextRouting`, `Repro`:
  - `RaceOptions { int MaxContestants = 3; bool UseCritic = true; }`
  - `ContextRoutingOptions { bool Enabled = true; double CharsPerToken = 3.5; double SafetyFactor = 1.25; int ReserveTokens = 24000; int PromptOverheadChars = 4000; }`
  - `ReproOptions { string Mode = "auto" /* auto|off */; bool HoldOnCompileError = false; }`
- `Config/RepoConfig.cs`: `IReadOnlyList<string>? TestFilePatterns = null`.
- `Jobs/JobVerifier.cs` (criado na T1; o plano dizia que já existia): `Task<VerificationResult> VerifyQuietAsync(string jobId, string repoPath, string commit, string command, string slot, CancellationToken ct)`: worktree `job-{id8}-{slot}`, timeout `Repair.JobVerifyTimeoutSeconds`, saída cortada como no `VerifyAsync`, nenhum evento.

**APIs criadas na Onda 1** (consumidas depois):
```csharp
// Jobs/TokenEstimator.cs
public static int Estimate(string? text, double charsPerToken);
public static int ForJob(string prompt, string? conversation, string? issues, int repoMapChars, ContextRoutingOptions o); // soma tudo + PromptOverheadChars
// Jobs/ContextFit.cs
public static int Required(int promptTokens, ContextRoutingOptions o);   // ceil(tokens*SafetyFactor)+ReserveTokens
public static bool Fits(WorkerEntry e, int? promptTokens, ContextRoutingOptions o); // true se desligado, tokens null ou janela null
public static (IReadOnlyList<WorkerEntry> Fit, IReadOnlyList<WorkerExclusion> Excluded) Filter(IReadOnlyList<WorkerEntry> entries, int? promptTokens, ContextRoutingOptions o); // nunca vazio; sem nenhum que caiba, fica o de maior janela
// Jobs/BugFixDetector.cs
public static bool IsBugFix(string prompt, string? issues);
// Jobs/TestFilePatterns.cs
public static readonly IReadOnlyList<string> Defaults;
public static Func<string,bool> Matcher(IReadOnlyList<string>? patterns);
// Jobs/ReproChecker.cs
public sealed class ReproChecker(WorktreeManager worktrees, JobVerifier verifier, DataPaths paths, ILogger? logger = null)
{ Task<ReproChecked> CheckAsync(string jobId, string repo, string baseCommit, string finalCommit, string testCommand, string? buildCommand, Func<string,bool> isTestFile, CancellationToken ct); }
// Jobs/RaceRoster.cs
public static IReadOnlyList<WorkerEntry>? Pick(IReadOnlyList<WorkerEntry> eligible, int n); // 1 por ModelFamilies.Of(e,null), menor CostRank e depois nome; null se famílias < n
public static Plan Plan(string prompt, IReadOnlyList<string> workers); // ids race-1..N, sem dependências, Files vazio, título como o SyntheticPlan
public static string SubtaskId(int i);
// Jobs/RaceArbiter.cs
public sealed record RaceOutcome(string? WinnerId, RaceFinished Finished, CriticReview? WinnerReview);
public sealed class RaceArbiter(JobVerifier verifier, WorktreeManager worktrees, IEventStore store, IOptions<CapatazOptions> options, IDiffCritic? critic, ILogger logger)
{ Task<RaceOutcome> JudgeAsync(string jobId, JobCreated job, Plan plan, ScheduleResult result, string originalPrompt, CancellationToken ct); }
```

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --no-build` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --no-build` | correções: 1
- [x] Onda 2: T7 ✓, T8 ✓, T9 ✓, T10 ✓, T11 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --no-build` | correções: 0
- [x] Onda 3: T12 ✓, T13 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --no-build` | correções: 0
- [x] Onda 4: T14 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --no-build` | correções: 0

## T1
- O que: criar os Contratos da Onda 0. Sem mudar comportamento, exceto os defaults de `MaxContextTokens`. Testes: `JobCreated` antigo (sem os campos novos) desserializa; `VerifyQuietAsync` com dois slots em paralelo.
- Arquivos (em `src/Capataz.Core/`): `Events/JobEvents.cs`, `Jobs/JobModels.cs`, `Jobs/ISubtaskRunner.cs`, `Jobs/ILead.cs`, `Jobs/JobVerifier.cs`, `Workers/WorkerCatalog.cs`, `CapatazOptions.cs`, `Config/RepoConfig.cs`; `tests/Capataz.Tests/ContractsTests.cs`; mais testes existentes que quebrarem por esses contratos.
- Depende de: nada
- Pronto quando: compila e a suíte inteira passa.
- modelo: sonnet | esforço: medium

## T2
- O que: `TokenEstimator` e `ContextFit`; `WorkerCatalog.EligibleAsync` aplica `ContextFit.Filter` na lista final (também no caminho em que só sobram os limitados) e registra as exclusões `ContextTooSmall`.
- Arquivos: `src/Capataz.Core/Jobs/TokenEstimator.cs`, `src/Capataz.Core/Jobs/ContextFit.cs`, `src/Capataz.Core/Workers/WorkerCatalog.cs`, `tests/Capataz.Tests/TokenEstimatorTests.cs`, `tests/Capataz.Tests/ContextFitTests.cs`, `tests/Capataz.Tests/WorkerCatalogTests.cs`
- Depende de: T1
- Pronto quando: testes cobrem nenhum cabendo (fica o maior), janela null aceita, desligado ignorado e conjunto nunca vazio.
- modelo: sonnet | esforço: medium

## T3
- O que:
  - `BugFixDetector` sobre `PlainText.Fold`. É bug: `fix|fixes|fixed|hotfix|corrig*|consert*`, ou palavra de defeito (`bug|crash|regress*|quebr(a|ou|ado)|falha|erro|exception|excecao|nao funciona|broken|not working`) junto de verbo de mudança, ou issues com linha `Labels:` contendo `bug`. Não é bug: `typo|ortografia|lint|format*|warning|readme|doc*`. `arrum*` sozinho não conta.
  - `TestFilePatterns`: `Defaults = ["**/*Tests.cs","**/*Test.cs","**/*.Tests/**","**/tests/**","**/test/**","**/__tests__/**","**/*.test.*","**/*.spec.*","**/test_*.py","**/*_test.py","**/*_test.go","**/spec/**"]`; glob próprio (`**`, `*`, `?`), sem diferenciar maiúsculas, caminhos com `/`; null ou vazio usa `Defaults`.
  - `IssueReader`: pedir `labels` no `--json` e escrever `Labels: a, b` só quando houver.
- Arquivos: `src/Capataz.Core/Jobs/BugFixDetector.cs`, `src/Capataz.Core/Jobs/TestFilePatterns.cs`, `src/Capataz.Core/Git/IssueReader.cs`, `tests/Capataz.Tests/BugFixDetectorTests.cs`, `tests/Capataz.Tests/TestFilePatternsTests.cs`, `tests/Capataz.Tests/IssueReaderTests.cs`
- Depende de: T1
- Pronto quando: ~20 frases PT/EN classificadas certo (incluindo "corrigir typo" e "arrumar imports" como não bug) e o formato sem labels continua idêntico.
- modelo: sonnet | esforço: medium

## T4
- O que: `ReproChecker.CheckAsync`:
  1. `git diff --name-status --no-renames base final`, filtrado por `isTestFile`; vazio → `NoTests`.
  2. Worktree destacada no base (`repro-{id8}`), `git checkout final -- <A/M>`, `git rm --ignore-unmatch -- <D>`, commit com `WorktreeManager.CommitAllAsync`; remover a worktree no `finally`.
  3. Com build: `VerifyQuietAsync(slot "repro-build")`; falhou → `CompileError`.
  4. Teste com slot `"repro"`: passou → `NotReproduced`; falhou → `Reproduced`, ou `CompileError` se não havia build e o fim da saída casa `error CS\d+|error TS\d+|SyntaxError|cannot find symbol|ModuleNotFoundError|ImportError|Build FAILED`.
  5. Timeout ou exceção → `Error`; cancelamento propaga.
- Arquivos: `src/Capataz.Core/Jobs/ReproChecker.cs`, `tests/Capataz.Tests/ReproCheckerTests.cs` (usar `TempGitRepo`; comando de teste portátil como em `VerifierGateTests`)
- Depende de: T1
- Pronto quando: os 5 resultados têm teste.
- modelo: sonnet | esforço: high

## T5
- O que: `RaceRoster`, `RaceJudge` e `RaceArbiter`.
  - `RaceJudge`: `record RaceCandidate(string SubtaskId, string Worker, string Branch, CriticReview? Review, int ChangedLines, decimal CostUsd, int Order)` e `static IReadOnlyList<RaceCandidate> Rank(...)`: aprovado, depois sem revisão, depois reprovado; menos `blocking`, `warning`, `note`; menos linhas; menor custo; `Order`.
  - `JudgeAsync`: estado via `JobProjection.Fold` (concluída sem mudança → `no_changes`; falha ou pulada → `not_run`); com comando de teste, `VerifyQuietAsync(slot = subtaskId)` em paralelo na ponta de cada branch (sem comando, vale o build já feito); com 2+ aprovadas, `Race.UseCritic` e crítico presente, revisar cada diff em paralelo com `ExecutedWorker: "race"`; `Rank`; gravar `race.finished`.
  - Com vencedor, apagar as branches dos perdedores (`BranchExistsAsync` antes). Sem vencedor, não apagar nada.
- Arquivos: `src/Capataz.Core/Jobs/RaceRoster.cs`, `src/Capataz.Core/Jobs/RaceJudge.cs`, `src/Capataz.Core/Jobs/RaceArbiter.cs`, `tests/Capataz.Tests/RaceRosterTests.cs`, `tests/Capataz.Tests/RaceJudgeTests.cs`, `tests/Capataz.Tests/RaceArbiterTests.cs` (`CoreHarness` + `IDiffCritic` fake)
- Depende de: T1
- Pronto quando: testes de sem vencedor, um vencedor, desempate pelo crítico e remoção das branches perdedoras.
- modelo: sonnet | esforço: high

## T6
- O que: CLI.
  - Opção `--race <2|3>` e flags `--repro` e `--no-repro`, só em `run`; atualizar o texto de uso.
  - Erro (código 2): `--race` com `--plan-only`, `--plan`, `--question`, `--worker` ou `--model`; `--repro` com `--no-repro` ou com `--question`.
  - Na corrida, só repassar workers quando houver `--workers` explícito (como nas perguntas). Repassar `Race` e `ReproTest` no `CreateJobRequest`.
  - `EventRenderer`: uma linha para `race.started`, `race.finished` e `job.repro`.
- Arquivos: `src/Capataz.Cli/CliArgs.cs`, `src/Capataz.Cli/CliRunner.cs`, `src/Capataz.Cli/EventRenderer.cs`, `tests/Capataz.Tests/CliRaceReproArgsTests.cs`
- Depende de: T1
- Pronto quando: cada conflito é recusado e o pedido leva os campos certos.
- modelo: sonnet | esforço: medium

## T7
- O que: `JobService.CreateAsync`.
  - Corrida: validar 2 ≤ Race ≤ `Race.MaxContestants`; recusar com PlanOnly, Question, `SkipPlan == false` ou Model (erro no campo `race`). Elenco: `EligibleAsync(given ?? catalog.All, forceClaude, ct, promptTokens)` + `RaceRoster.Pick` (claude entra). Faltando família: erro "--race N precisa de N workers de famílias diferentes; elegíveis: ...". Sem roteador nem bandit (`decision = null`); `skipPlan = true`, `escalateOnFailure = false`, `question = false`, `allowed = elenco`.
  - Contexto: `promptTokens = TokenEstimator.ForJob(prompt, conversation?.Text, issues, request.Question == true ? Lead.RepoMapMaxChars : 0, o)`. Aplicar `ContextFit.Filter` aos candidatos do roteador/advisor e aos `DefaultWorkers` só quando o pedido não nomeou workers. Passar `promptTokens` ao `EligibleAsync` do bandit. Gravar `PromptTokens`.
  - Repro: `ReproTest = !planOnly && !question && testCommand != null && (request.ReproTest ?? (Repro.Mode == "auto" && BugFixDetector.IsBugFix(prompt, issues)))`.
  - `CapatazFactory` (TestSupport): `UseSetting("Capataz:Repro:Mode","off")` antes do laço de `Settings`, para os testes de fluxo existentes não mudarem.
- Arquivos: `src/Capataz.Core/Jobs/JobService.cs`, `tests/Capataz.Tests/Support/TestSupport.cs`, `tests/Capataz.Tests/RaceCreateTests.cs`, `tests/Capataz.Tests/ContextRoutingCreateTests.cs`, `tests/Capataz.Tests/ReproDetectionTests.cs`
- Depende de: T2, T3, T5
- Pronto quando: testes novos escritos para os três casos e os antigos inalterados.
- modelo: sonnet | esforço: high

## T8
- O que: `JobScheduler`.
  - `job.Race > 1`: sem pré-troca, sem failover e sem reparo por subtarefa.
  - Contexto: `tokens = max(job.PromptTokens ?? 0, TokenEstimator.Estimate(SubtaskPrompt.Build(request), ...))`; passar ao `EligibleAsync` do fallback. Pré-trocar também quando o worker é pequeno demais, só se `Decision.AutoWorkers`. Testar o tamanho ANTES de `IsCircuitOpen` (ela reserva a sonda do circuito meio aberto); exigir janela maior que a atual.
  - `ReproTest: job.ReproTest` no `SubtaskRunRequest`.
- Arquivos: `src/Capataz.Core/Jobs/JobScheduler.cs`, `tests/Capataz.Tests/JobSchedulerRaceContextTests.cs`
- Depende de: T2
- Pronto quando: testes de corrida sem failover/reparo e de pré-troca por tamanho.
- modelo: sonnet | esforço: high

## T9
- O que: `DirectAnswerer.CanAnswerAsync` recebe `int? promptTokens` e devolve false se `!ContextFit.Fits`; `HasFailoverCandidateAsync` passa `job.PromptTokens`. `ModelPolicy.PickCrossModelAsync` lê `PromptTokens` do `JobCreated` (mesmo evento que `JobDecisionAsync` lê) e passa ao `EligibleAsync`. Se `CanAnswerAsync` for chamado fora desses arquivos, reporte.
- Arquivos: `src/Capataz.Core/Jobs/DirectAnswerer.cs`, `src/Capataz.Core/Jobs/ModelPolicy.cs`, `tests/Capataz.Tests/ContextRoutingPolicyTests.cs`
- Depende de: T2
- Pronto quando: worker pequeno demais não responde nem é escolhido no reparo.
- modelo: sonnet | esforço: medium

## T10
- O que: prompts. Com `ReproTest`, `SubtaskPrompt` ganha a seção "## Bug fix: reproduce first": escrever ou alterar um teste automatizado nos arquivos de teste do projeto que falha no código atual e passa com a correção, sem enfraquecer testes existentes, sem rodar os testes (o Capataz valida). `LeadPrompt`: o teste de reprodução fica na mesma subtarefa da correção. Sem a flag, o texto não muda.
- Arquivos: `src/Capataz.Core/Jobs/SubtaskPrompt.cs`, `src/Capataz.Core/Jobs/LeadPrompt.cs`, `tests/Capataz.Tests/ReproPromptTests.cs`
- Depende de: T1
- Pronto quando: testes com e sem a flag.
- modelo: sonnet | esforço: low

## T11
- O que: projeção. `JobState` ganha `RaceFinished? Race`, `int? RaceSize`, `ReproChecked? Repro`, `int? PromptTokens`, `bool ReproTest`. Com `Race.Winner`, `Partial` e `NoChanges` consideram só a subtarefa vencedora.
- Arquivos: `src/Capataz.Core/Jobs/JobState.cs`, `tests/Capataz.Tests/RaceReproProjectionTests.cs`
- Depende de: T1
- Pronto quando: testes de projeção passam.
- modelo: sonnet | esforço: medium

## T12
- O que: `JobRunner`, corrida.
  - `PlanAsync`: com `job.Race > 1`, `RaceRoster.Plan(job.Prompt, job.AllowedWorkers)`, gravar `plan.created` e `race.started`.
  - Depois do scheduler (sem cancelamento): se nenhuma concluída mudou nada, caminho atual de "sem mudanças"; senão `new RaceArbiter(...).JudgeAsync`. Sem vencedor: `job.failed` "race: nenhum competidor passou: <resumo>" com `RaceStatuses.NoWinner`, sem escalonar. Com vencedor: `IntegrateAndFinishAsync` com `plan` e `result` reduzidos ao vencedor (`Succeeded = true`) e `priorReview: outcome.WinnerReview`.
  - `IntegrateAndFinishAsync`/`RunCriticAsync` ganham `CriticReview? priorReview = null`: reaproveita a revisão (grava `critic.finished`, mantém o reparo de bloqueantes).
  - `AutoMergeAsync` filtra subtarefas por `result.Completed`. `EligibleWorkersAsync` passa `job.PromptTokens`.
  - Testes com `CoreHarness.CreateJobRunner(critic: fake)` (nunca o crítico real) e `fake-a/b/c` com `ModelFamily` distinta: vencedor integrado, perdedores apagados, nenhum aprovado, um com falha de build, retomada.
- Arquivos: `src/Capataz.Core/Jobs/JobRunner.cs`, `tests/Capataz.Tests/RaceFlowTests.cs`, `tests/Capataz.Tests/Support/CoreHarness.cs`
- Depende de: T5, T7, T8, T11
- Pronto quando: os testes de fluxo da corrida passam.
- modelo: opus | esforço: high

## T13
- O que: documentar `--race`, `--repro`/`--no-repro`, `ContextRouting`, `Repro`, `testFilePatterns` e os `MaxContextTokens` padrão.
- Arquivos: `README.md`, `docs/PLANO.md`
- Depende de: T7
- Pronto quando: os nomes batem com o código.
- modelo: sonnet | esforço: low

## T14
- O que: `JobRunner`, reprodução. Passar `ReproTest: job.ReproTest` no `LeadRequest`. Em `IntegrateAndFinishAsync`, depois da verificação de integração e se `job.ReproTest`: `ReproChecker.CheckAsync(..., TestFilePatterns.Matcher(RepoConfig.Load(repo)?.TestFilePatterns))` (exceção → `Error`), gravar `job.repro`. Motivo para segurar o auto-merge: `NotReproduced` "os testes novos passam sem a correção"; `NoTests` "nenhum teste de reprodução foi escrito"; `Error` "a checagem de reprodução não rodou"; `CompileError` só com `Repro.HoldOnCompileError`; `Reproduced` nenhum. Juntar com o motivo do crítico por "; ". Nunca reprova o job. Teste: um worker escreve o teste e a correção, outro só a correção; auto-merge segurado e liberado.
- Arquivos: `src/Capataz.Core/Jobs/JobRunner.cs`, `tests/Capataz.Tests/ReproFlowTests.cs`
- Depende de: T3, T4, T10, T12
- Pronto quando: a suíte inteira passa.
- modelo: sonnet | esforço: high

## Riscos
- Uma corrida custa de 2 a 3 vezes o tempo e o gasto de um job normal (N verificações, N revisões e a verificação do vencedor).
- O crítico é um provedor fixo, que pode ser da família de um competidor (fica registrado no evento).
- O repro ligado por padrão muda o prompt e acrescenta uma execução de testes em todo pedido de correção.
- Testes que dependem de helpers fora dos padrões podem aparecer como `compile_error`.
- A Web UI não distingue vencedor de perdedores (nada quebra).

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 18 de 35
Correções por onda: Onda 0: 0, Onda 1: 1, Onda 2: 0, Onda 3: 0, Onda 4: 0
Tarefas que precisaram de correção: T3 (sonnet/medium): literais C# sem escape ('\' e quebra de linha real em string) e teste com caminho que casa `**/*Test.cs`; T5 (sonnet/high): falha "sem alteração" classificada como not_run e teste sem plan.created; T6 (sonnet/medium): teste lia `allowedWorkers` omitido quando null
Tarefas bloqueadas: nenhuma
Observações: `JobVerifier.VerifyQuietAsync` não existia (o plano dizia que sim) e foi criado na T1. `**/*Test.cs` sem diferenciar maiúsculas também casa `latest.cs`/`contest.cs` (falso positivo possível na reprodução).
