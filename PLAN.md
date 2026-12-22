# Plano: planejamento por tipo (Fase 4)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: generalista-planejamento-por-tipo | Criado: 2026-12-22 | Limite de turnos: 30
Verificação final: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests; npm test --prefix src/Capataz.Web`
Sujos antes: nenhum

Regras de todas as tarefas (do CLAUDE.md): texto visível só no catálogo, nos dois idiomas; campo novo em record entra **no fim**, opcional; nomes de evento são definitivos; teste chama a classe direto, com falsos, sem servidor/processo/rede (git real só onde o modelo citado já usa); sem `Sleep`; `kind` ausente ou `code`: prompts e chave de plano byte a byte iguais aos de hoje e nenhum evento `contract.*`; compare o tipo sempre com `JobKinds.Normalize(job.Kind)`, nunca com nulo; `LeadPrompt.StablePrefix`, `BuildQuestion`, `BuildChat`, `BuildResumed` e `WorkerPrompts` não mudam. `Contracts` e `Events` não dependem de `Jobs` nem de `Kinds` (campos novos em eventos são primitivos); `Media` não depende de `Jobs`, `Workers` nem `Kinds`; `Kinds` não depende de `Jobs`.

## Contratos

Existentes (conferidos no fonte):
- `LeadPrompt.Build(LeadRequest) => StablePrefix(request) + JobPart(request)`; `JobPart` — `src/Capataz.Core/Jobs/LeadPrompt.cs:22,85`; o pedido entra em `:166-167` ("Job:" + `request.Prompt`), o erro anterior depois, em `:169`.
- `LeadRequest(...)`, último campo `string? ReferencedFiles = null` — `Jobs/ILead.cs:24-47`; montado em `Jobs/JobRunner/LeadCaller.cs:59-70`.
- `SubtaskPrompt.Build(SubtaskRunRequest)`; fim do ramo de mudança: `sb.AppendLine(WorkerStatus.Instruction); sb.Append(WorkerPrompts.EditOnly);` — `Jobs/SubtaskPrompt.cs:102-103`.
- `SubtaskRunRequest(...)`, último campo `string? ContextPacket = null` — `Jobs/ISubtaskRunner.cs:11-35`; montado em `Jobs/JobScheduler.cs:191-205` e `:294-306`.
- `PlanCache.Key(string prompt, string baseCommit, IEnumerable<string> allowedWorkers, string lead, string? leadModel, string? buildCommand = null, string? priorFailure = null, bool reproTest = false, bool question = false, string? repo = null, bool executesPlan = false)`; parte opcional só quando ligada (`:47`) — `Jobs/PlanCache.cs:23-49`; chamada em `Jobs/JobRunner/JobPlanner.cs:60-63`.
- `PlanValidator.Validate(Plan? plan, IReadOnlyCollection<string> allowedWorkers, string? jobPrompt = null, Func<string, bool>? fileExists = null)` → `PlanValidationResult(bool IsValid, Plan? Plan, IReadOnlyList<string> Errors, IReadOnlyList<AddedDependency> AddedDependencies)` — `Jobs/PlanValidator.cs:42`; regra do atômico `:74-75`; dependência por arquivo compartilhado `:103-118`; chamadores `JobPlanner.cs:143` e `PlanReuser.cs:32`. `Subtask(Id, Title, Description, Files, DependsOn, Acceptance, Worker, VerifyAlone = true, Decisions = null, ContextFiles = null)`, `Plan(Subtasks, Summary = null, Atomic = false)` — `Contracts/JobContracts.cs:15-33`.
- `JobPlanner`: corrida `:44-45`, `skipPlan` `:47-52`, `streamPlan` `:95`.
- `TaskCreated(..., string? CheckCommand = null)` — `Events/TaskEvent.cs:65-78`; gravado em `Jobs/QueuedSubtaskRunner.cs:39-54`; `TestsGuarded(Restored, Findings)` e `EventTypes.TestsGuarded` — `TaskEvent.cs:40,150`.
- `TaskOrchestrator.DeliverAsync(TaskState state, WorkerRun round, string worktreePath, string guardBase, ...)` — `Orchestration/TaskOrchestrator.cs:447`; commit do worker `:485`; saída sem comando `:516-520`; guarda de testes `:522-552`. `TestGuard.InspectAsync(worktrees, repo, baseCommit, head, isTest, ct, protect)` — `Verification/TestGuard.cs:144`. `WorktreeManager`: `DiffNameStatusAsync`, `RestoreFromCommitAsync(worktree, commit, paths, ct)`, `CommitAllAsync(worktree, message, ct)` → `CommitInfo?`, `CreateWorktreeOnBranchAsync(repo, path, branch, ct)`, `RemoveWorktreeAsync(repo, path, ct)`, `ResolveCommitAsync`.
- `JobScheduler` (construtor primário, `Jobs/JobScheduler.cs:27-46`); revisão de onda depois do sucesso `:502-508` (`WaveReviewAsync` troca o `Commit` do resultado em `:911`); dependentes fazem merge da branch pelo nome ao começar.
- `TimelineFile.Parse(string json)` → `Timeline(double Fps, int Width, int Height, IReadOnlyList<TimelineScene> Scenes)`, `TimelineScene(string Id, double Start, double Duration, string? Anchor = null)` — `Media/Timeline.cs:8-45`, `Media/MediaModels.cs:3-8`. Uso em `Kinds/KindStageSource.cs:34-45`.
- `IMotionEngine { string Name; Stages(MotionProject, IReadOnlyList<FrameSample>, double scale) }`, `EngineDetector.Detect(string? packageJson, RepoConfig? repo)` — `Kinds/Engines/`. `ICommandRunner.RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken ct)` → `CommandResult(ExitCode, TimedOut, Cancelled, Duration, StdOut, StdErr)` — `Processes/CommandRunner.cs:5-11`. `IStageRunner.ReadFileAsync(repo, commit, path, ct)`.
- `KindDefinition(Name, LeadRules, WorkerRules, ContractFiles, Outputs, Checks, VisualRubric, RequiresContract = false)`, `IKindRegistry.Resolve(string kind, RepoConfig? repo)`; `MotionKind.Definition` tem `ContractFiles` e regras nulas — `Kinds/`.
- `RepoConfig(..., string? Kind = null, string? Engine = null, IReadOnlyList<RepoOutput>? Outputs = null)` — `Config/RepoConfig.cs:9-22`.

Novos, criados na Onda 0:

```csharp
// Jobs/ILead.cs — LeadRequest:            + string? KindRules = null                       (último)
// Jobs/ISubtaskRunner.cs — SubtaskRunRequest: + string? WorkerRules = null, IReadOnlyList<string>? ContractFiles = null, bool ContractOwner = false   (no fim)
// Events/TaskEvent.cs — TaskCreated:      + IReadOnlyList<string>? ContractFiles = null, bool ContractOwner = false   (no fim)
//   EventTypes.ContractGuarded = "contract.guarded";  public sealed record ContractGuarded(IReadOnlyList<string> Restored);
// Events/JobEvents.cs — JobEventTypes.ContractPrepared = "contract.prepared";
//   public sealed record ContractPrepared(double DurationSeconds, int Scenes, string Commit);
// Jobs/PlanCache.cs — Key(..., bool executesPlan = false, string? kind = null): parte "kind:<nome>" só quando Normalize(kind) != code
// Jobs/PlanValidator.cs — Validate(..., Func<string,bool>? fileExists = null, KindDefinition? kind = null)   (na Onda 0 o parâmetro ainda não muda nada)
// Config/RepoConfig.cs — + RepoNarration? Narration = null (último);  public sealed record RepoNarration(string? Voice = null, string? Language = null);

// Jobs/ContractPlan.cs
public static class ContractPlan {
    public static bool Matches(string path, IReadOnlyList<string> globs);          // caminho normalizado, sem diferenciar caixa; lista vazia = falso
    // A subtarefa dona: a única cujo Files casa com algum glob; plano de uma subtarefa só = ela; nenhuma ou mais de uma = nulo.
    public static string? Owner(Plan plan, IReadOnlyList<string> globs);
}
```

Onde os campos são preenchidos (Onda 0): `LeadCaller` põe `KindRules = kinds.Resolve(kind, null).LeadRules`; `JobScheduler` (nos dois pontos) põe `WorkerRules`, `ContractFiles` (só com `RequiresContract`) e `ContractOwner = ContractPlan.Owner(plan, globs) == subtask.Id`. Para `code` os três ficam nulos/falsos.

Formatos:
- `narration/script.md`: uma frase por linha, `[âncora] Texto.`; linhas vazias e que começam com `#` são ignoradas.
- `timeline.json` em rascunho: cada cena tem `id` e `anchors: ["s1", "s2"]`, sem `start` nem `duration`. Depois de amarrado: `start` e `duration` preenchidos, `anchors` mantido.
- Saída da narração, commitada na branch da subtarefa de contrato: `narration/voice.wav`, `narration/words.json`, `timeline.json`.

Criados nas ondas seguintes (assinatura fixa):

```csharp
// Onda 1 (T2) — Kinds/MotionTemplates.cs
public static class MotionTemplates { public const string Design; public const string Timeline; public const string SceneAssertions; }
// Onda 1 (T4) — Verification/ContractGuard.cs
public sealed record ContractGuardReport(IReadOnlyList<string> Modified, IReadOnlyList<string> Deleted);   // renomear = apagar o antigo
public static class ContractGuard {
    public static ContractGuardReport Analyze(string nameStatus, Func<string, bool> isContract);
    public static Task<ContractGuardReport> InspectAsync(WorktreeManager worktrees, string repo, string baseCommit, string head, Func<string, bool> isContract, CancellationToken ct);
}
// Onda 1 (T5) — Media
// TimelineScene: + IReadOnlyList<string>? Anchors = null (último);  TimelineFile.ParseDraft(string json) → Timeline? (nulo quando não é rascunho)
public sealed record SpokenWord(string Text, double Start, double End);
public sealed record ScriptLine(string Anchor, string Text);
public static class NarrationTimeline {
    public static IReadOnlyList<ScriptLine> ParseScript(string markdown);
    public static IReadOnlyList<SpokenWord> ParseWords(string json);
    public static Timeline Bind(Timeline draft, IReadOnlyList<ScriptLine> script, IReadOnlyList<SpokenWord> words);   // InvalidDataException com a frase
    public static string Write(string timelineJson, Timeline bound);   // preenche start/duration preservando os outros campos
}
// IMotionEngine: + IReadOnlyList<NarrationCommand> NarrationCommands(string voice, string language);
public sealed record NarrationCommand(string FileName, IReadOnlyList<string> Arguments, int TimeoutSeconds);
// Onda 2 (T6) — Jobs/ContractPreparer.cs
public sealed record ContractPreparation(string? Commit, string? Failure);   // os dois nulos = nada a fazer
public sealed class ContractPreparer(WorktreeManager worktrees, ICommandRunner commands, IStageRunner reader, IEventStore store, DataPaths paths, IOptions<CapatazOptions> options) {
    public Task<ContractPreparation> RunAsync(string jobId, JobCreated job, string branch, CancellationToken ct);
}
```

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~ContractPlan|FullyQualifiedName~LeadPlanning|FullyQualifiedName~PlanExecution|FullyQualifiedName~PlanValidator|FullyQualifiedName~LiveRenderer|FullyQualifiedName~Architecture|FullyQualifiedName~ConstructorDependency|FullyQualifiedName~RepoConfig|FullyQualifiedName~DiConfig"` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓ | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~KindPrompt|FullyQualifiedName~QuestionPrompt|FullyQualifiedName~PromptOrder|FullyQualifiedName~KindRegistry|FullyQualifiedName~ContractPlan|FullyQualifiedName~PlanValidator|FullyQualifiedName~ContractGuard|FullyQualifiedName~TaskTestGuard|FullyQualifiedName~NarrationTimeline|FullyQualifiedName~Timeline|FullyQualifiedName~MotionEngine|FullyQualifiedName~KindStageSource|FullyQualifiedName~Architecture"` | correções: 1
- [x] Onda 2: T6 ✓ | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~ContractPreparer|FullyQualifiedName~NarrationTimeline"` | correções: 0
- [ ] Onda 3: T7 | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests` | correções: 0

## T1
- O que: criar tudo o que a seção Contratos marca "Onda 0" e o encanamento. (a) Campos novos dos records e os dois eventos, com decisão em `LiveRenderer` (`contract.prepared` em `Milestones`, `contract.guarded` como o `tests.guarded`) e linha em `EventRenderer.Describe`, textos no catálogo pt/en. (b) `ContractPlan`. (c) `PlanCache.Key` com `kind`; `JobPlanner` passa `job.Kind` à chave e a `KindDefinition` resolvida a `PlanValidator.Validate`; `PlanReuser` idem (recebe o que precisar do `JobPlanner`); `streamPlan` falso quando o tipo tem `RequiresContract`. (d) `LeadCaller` preenche `KindRules`; `JobScheduler` recebe `IKindRegistry` e preenche os três campos do `SubtaskRunRequest` nos dois pontos. (e) `IKindRegistry` chega a `JobPlanner`/`LeadCaller` pelo `JobRunner`, que já o recebe; `JobScheduler` ganha o parâmetro no construtor, no container e em `Build.cs` (padrão para os testes existentes). (f) `RepoConfig.Narration` lido de `.capataz.json` (`narration: { voice, language }`) e a linha em `docs/config.md`.
- Arquivos: `src/Capataz.Core/Jobs/ILead.cs`, `src/Capataz.Core/Jobs/ISubtaskRunner.cs`, `src/Capataz.Core/Events/TaskEvent.cs`, `src/Capataz.Core/Events/JobEvents.cs`, `src/Capataz.Core/Jobs/PlanCache.cs`, `src/Capataz.Core/Jobs/PlanValidator.cs` (só a assinatura), `src/Capataz.Core/Jobs/ContractPlan.cs` (novo), `src/Capataz.Core/Jobs/JobRunner/JobPlanner.cs`, `src/Capataz.Core/Jobs/JobRunner/PlanReuser.cs`, `src/Capataz.Core/Jobs/JobRunner/LeadCaller.cs`, `src/Capataz.Core/Jobs/JobRunner.cs`, `src/Capataz.Core/Jobs/JobScheduler.cs`, `src/Capataz.Core/Config/RepoConfig.cs`, `src/Capataz.Core/Config/ConfigSchema.cs` (só se as chaves do `.capataz.json` forem validadas ali), `src/Capataz.Server/ServiceCollectionExtensions.Jobs.cs`, `src/Capataz.Cli/EventRenderer.cs`, `src/Capataz.Cli/LiveRenderer.cs`, `src/Capataz.Client/I18n/cli-events.pt.json`, `src/Capataz.Client/I18n/cli-events.en.json`, `tests/Capataz.Tests/Support/Build.cs`, `tests/Capataz.Tests/ContractPlanTests.cs` (novo), `tests/Capataz.Tests/LeadPlanningTests.cs`, `docs/config.md`
- Depende de: nada
- Pronto quando: compila; `ContractPlanTests` passa com `The_owner_is_the_only_subtask_that_lists_a_contract_file`, `A_glob_with_folders_matches_a_nested_file`, `An_empty_list_of_globs_matches_nothing`; em `LeadPlanningTests`, `Plans_of_different_kinds_are_never_reused_for_each_other` e `The_key_of_a_code_job_is_the_same_as_before` (chave sem `kind` igual à chave com `kind: "code"` e com `kind: null`); `LiveRendererTests`, `ArchitectureTests`, `ConstructorDependencyTests` e `DiConfigTests` verdes.
- Modelo: `executesPlan` em `PlanCache.cs:46-47` e em `tests/Capataz.Tests/PlanExecutionTests.cs:89-94`; `JobVerifier.cs:36-37` para resolver o tipo
- modelo: sonnet | esforço: high

## T2
- O que: regras do tipo nos prompts. `LeadPrompt.JobPart`: com `KindRules`, um bloco logo depois do pedido (`:166-167`) e antes do erro anterior; sem ele, texto igual ao de hoje. `SubtaskPrompt.Build`: com `WorkerRules`, as regras entram depois de `WorkerStatus.Instruction` e antes de `WorkerPrompts.EditOnly` (que continua sendo o fim do prompt); com `ContractOwner` falso e `ContractFiles` não vazio, uma linha dizendo que esses arquivos são do contrato e não se editam. `MotionKind.Definition`: `RequiresContract = true`, `LeadRules` e `WorkerRules`. `LeadRules`: a primeira subtarefa é o contrato e só ela lista os arquivos de contrato (`DESIGN.md`, `timeline.json`, `**/*.motion.json`, `narration/**`); uma subtarefa por cena, cada uma dona de um arquivo; nenhuma cena define cor, fonte, margem ou duração fora do contrato; o `acceptance` de cada cena cita as asserções que ela cumpre; a montagem (composição raiz, transições) é a última e depende de todas as cenas; com narração, o contrato escreve `narration/script.md` (formato dos Contratos) e o `timeline.json` sai em rascunho (cenas com `anchors`, sem tempos); nunca plano atômico; os três modelos de `MotionTemplates` vão no texto. `WorkerRules`: ler `DESIGN.md` e `timeline.json` antes de escrever; usar os tokens do contrato, nunca valor solto; posição no tempo pela âncora da cena; no Remotion a duração chega por `calculateMetadata` lendo `timeline.json`; não renderizar nem rodar o projeto (as checagens voltam como achados). `MotionTemplates.Design`: tokens em YAML no topo (cores com papel, famílias e pesos, escala tipográfica com piso de 28 px a 1080p, margem segura em % do quadro, fps, tamanho, curva e duração padrão de entrada e saída, transições permitidas) e a justificativa em prosa; `SceneAssertions`: `appearsBy`, `before`, `staysInFrame`, `keepsMoving`.
- Arquivos: `src/Capataz.Core/Jobs/LeadPrompt.cs`, `src/Capataz.Core/Jobs/SubtaskPrompt.cs`, `src/Capataz.Core/Kinds/MotionKind.cs`, `src/Capataz.Core/Kinds/MotionTemplates.cs` (novo), `tests/Capataz.Tests/KindPromptTests.cs` (novo), `tests/Capataz.Tests/KindRegistryTests.cs`
- Depende de: T1
- Pronto quando: `The_stable_prefix_is_identical_for_every_kind`, `A_request_without_kind_rules_builds_the_prompt_of_today` (lead e subtarefa: o prompt com os campos novos nulos é igual, por `Assert.Equal`, ao montado sem eles, e termina em `WorkerPrompts.EditOnly`), `A_motion_subtask_carries_the_kind_rules_before_edit_only`, `The_kind_rules_come_after_the_request_and_before_the_previous_error` passam; `QuestionPromptTests` e `PromptOrderTests` verdes.
- Modelo: `tests/Capataz.Tests/PlanExecutionTests.cs:60-94`
- modelo: sonnet | esforço: high

## T3
- O que: contrato primeiro no validador. Com `kind` nulo ou sem `RequiresContract`, nada muda. Com ele, depois dos erros por subtarefa: plano `Atomic` é rejeitado ("a plan of this kind is never atomic: one contract subtask, then one subtask per scene"); `ContractPlan.Owner` nulo é rejeitado dizendo se nenhuma ou mais de uma subtarefa lista arquivos de contrato (com os ids e os arquivos); a dona com `DependsOn` não vazio é rejeitada; `ContextFiles` podem citar contrato. Plano de uma subtarefa só é aceito (ela é a dona). Válido: toda outra subtarefa passa a depender da dona, registrado em `AddedDependencies` como já se faz com arquivo compartilhado (arquivo = o primeiro de contrato da dona), sem duplicar dependência que já existe.
- Arquivos: `src/Capataz.Core/Jobs/PlanValidator.cs`, `tests/Capataz.Tests/ContractPlanValidationTests.cs` (novo)
- Depende de: T1
- Pronto quando: `A_motion_plan_without_a_contract_subtask_is_rejected`, `Two_subtasks_that_list_contract_files_are_rejected`, `Every_scene_depends_on_the_contract_after_validation`, `An_atomic_motion_plan_is_rejected`, `A_code_plan_is_validated_as_today` passam; `PlanValidatorTests` verde.
- Modelo: `tests/Capataz.Tests/PlanValidatorTests.cs:9-13,44-54`
- modelo: sonnet | esforço: medium

## T4
- O que: proteção do contrato. `ContractGuard` (ver Contratos; `Analyze` lê a saída de `git diff --name-status`: `M`/`A` em caminho de contrato → `Modified`, `D` → `Deleted`, `R` → o caminho antigo em `Deleted` e o novo em `Modified`). `QueuedSubtaskRunner` copia `ContractFiles` e `ContractOwner` para o `TaskCreated`; `TaskState` os projeta. Em `TaskOrchestrator.DeliverAsync`, logo depois do commit do worker (`:485`) e antes da sincronização de dependências, só quando `ContractFiles` não é vazio e a tarefa não é a dona: `InspectAsync(worktrees, repo, guardBase, commit, p => ContractPlan.Matches(p, globs), ct)`; com `Deleted` não vazio a tarefa falha ("contract tamper: deleted <arquivos>") pelo mesmo caminho da adulteração de teste; com `Modified`, `RestoreFromCommitAsync(worktreePath, guardBase, Modified)` (arquivo que não existia na base é apagado), novo `CommitAllAsync` ("restore contract files"), o commit da entrega passa a ser esse, e grava `contract.guarded` com os caminhos; se a restauração zerar a mudança, a tarefa segue o caminho de "sem mudanças". Tarefa dona, ou sem `ContractFiles`: nenhuma chamada a mais.
- Arquivos: `src/Capataz.Core/Verification/ContractGuard.cs` (novo), `src/Capataz.Core/Orchestration/TaskOrchestrator.cs`, `src/Capataz.Core/Jobs/QueuedSubtaskRunner.cs`, `src/Capataz.Core/Tasks/TaskState.cs`, `tests/Capataz.Tests/ContractGuardTests.cs` (novo)
- Depende de: T1
- Pronto quando: `A_renamed_contract_file_counts_as_deleted` (puro), `A_scene_that_edits_the_timeline_has_it_restored_in_its_commit`, `A_scene_that_deletes_an_assertion_file_fails`, `The_contract_subtask_may_write_the_contract` passam; `TaskTestGuardTests` verde.
- Modelo: `src/Capataz.Core/Verification/TestGuard.cs` e `tests/Capataz.Tests/TaskTestGuardTests.cs` (git real, `EditWorker` em `:18-31`)
- modelo: sonnet | esforço: high

## T5
- O que: narração, parte pura. `TimelineFile.ParseDraft`: mesmo exame de `fps`, tamanho e ids; é rascunho quando toda cena tem `anchors` e nenhuma tem `duration` positivo (devolve o `Timeline` com `Anchors`); devolve nulo quando não é rascunho; mistura de cenas com e sem tempo é `InvalidDataException`. `Parse` segue como está (só aceita o `anchors` a mais). `KindStageSource`: quando `Parse` falha e `ParseDraft` devolve rascunho, a lista de estágios é vazia (nada a checar antes de os tempos existirem), no lugar do erro de configuração. `NarrationTimeline`: `ParseScript` (formato dos Contratos; âncora repetida ou linha sem âncora é erro); `ParseWords` (aceita lista direta ou dentro de `words`/`segments[].words`, chaves `word` ou `text`, `start`/`end` em segundos); `Bind`: percorre as frases na ordem do roteiro casando as palavras de cada uma com as medidas em sequência (comparação sem caixa, pontuação nem acentos), cada cena vai do começo da primeira palavra da sua primeira âncora ao fim da última da sua última âncora, a primeira cena começa em 0, cada cena termina onde a seguinte começa, tudo arredondado para frame (`1/fps`), a última termina no fim do áudio; frase que não casa, âncora de cena que não existe no roteiro e âncora coberta por nenhuma cena são `InvalidDataException` com a frase ou a âncora na mensagem; `Write` devolve o JSON com `start` e `duration` de cada cena preenchidos e o resto preservado (`JsonNode`). `IMotionEngine.NarrationCommands(voice, language)` nos dois motores: síntese (`npx hyperframes tts`, lendo `narration/script.md`, gravando `narration/voice.wav`) e alinhamento (`npx hyperframes transcribe`, gravando `narration/words.json`); no Remotion, `npx --yes hyperframes@<versão fixada numa constante>`.
- Arquivos: `src/Capataz.Core/Media/NarrationTimeline.cs` (novo), `src/Capataz.Core/Media/Timeline.cs`, `src/Capataz.Core/Media/MediaModels.cs`, `src/Capataz.Core/Kinds/KindStageSource.cs`, `src/Capataz.Core/Kinds/Engines/IMotionEngine.cs`, `src/Capataz.Core/Kinds/Engines/HyperFramesEngine.cs`, `src/Capataz.Core/Kinds/Engines/RemotionEngine.cs`, `tests/Capataz.Tests/NarrationTimelineTests.cs` (novo), `tests/Capataz.Tests/MotionEngineTests.cs`, o arquivo de teste do `KindStageSource` (se existir; senão o caso entra em `NarrationTimelineTests`)
- Depende de: T1
- Pronto quando: `Scene_times_come_from_the_measured_words`, `A_sentence_missing_from_the_audio_is_an_error_that_names_it`, `Scenes_are_contiguous_after_rounding_to_frames`, `A_draft_timeline_has_anchors_and_no_times`, `A_draft_timeline_gives_no_stage_to_check`, `The_bound_timeline_parses_as_a_final_one` passam; `MotionEngineTests` e os testes de `Timeline` verdes.
- modelo: sonnet | esforço: high

## T6
- O que: `ContractPreparer.RunAsync`. Tipo sem `RequiresContract` (inclui `code`): nada. Lê `narration/script.md` e `timeline.json` da ponta da branch (`ResolveCommitAsync` + `IStageRunner.ReadFileAsync`); sem roteiro, ou com timeline que não é rascunho, ou com `contract.prepared` já no log do job: `ContractPreparation(null, null)`, nenhum comando. Senão: worktree nova na branch (`CreateWorktreeOnBranchAsync`, pasta própria por job dentro da pasta de dados), motor por `EngineDetector` (`package.json` lido do commit e `.capataz.json`), roda os `NarrationCommands` em ordem com voz e idioma de `RepoConfig.Narration` (padrões: voz do motor, idioma `pt-br`), lê `narration/words.json`, `NarrationTimeline.Bind` e `Write`, grava `timeline.json`, `CommitAllAsync` ("bind the timeline to the narration"), grava `contract.prepared` (duração total, nº de cenas, commit) e devolve o commit. Comando com saída diferente de zero, tempo esgotado, arquivo de palavras ausente ou erro do `Bind`: `Failure` = "narration: <motivo>", sem commit e sem evento. Cancelado: propaga, sem commit. A worktree é sempre removida.
- Arquivos: `src/Capataz.Core/Jobs/ContractPreparer.cs` (novo), `tests/Capataz.Tests/ContractPreparerTests.cs` (novo)
- Depende de: T5
- Pronto quando: `Without_a_script_no_command_runs`, `The_bound_timeline_is_committed_on_the_contract_branch`, `A_failed_command_is_a_failure_with_no_commit`, `A_job_already_prepared_is_not_prepared_again` passam, com `ICommandRunner` falso (que grava o `words.json` na worktree) e git real.
- Modelo: `src/Capataz.Core/Jobs/VerifierStageRunner.cs` (leitura por commit e worktree de um commit) e `tests/Capataz.Tests/JobFinisherVisualTests.cs` (git real + falsos)
- modelo: sonnet | esforço: high

## T7
- O que: integração. (a) Container: `ContractPreparer`. (b) `JobScheduler` recebe `ContractPreparer`; em `StartAsync`, depois da revisão de onda aceitar (`:502-508`) e só para a subtarefa dona do contrato de job não cancelado: `RunAsync(jobId, job, branch, ct)`; com `Commit`, o resultado da subtarefa passa a levar esse commit (como `WaveReviewAsync` faz); com `Failure`, a subtarefa falha com esse motivo (as dependentes são puladas pelo caminho normal, sem reparo). As dependentes só começam depois, porque o sucesso só é registrado quando `StartAsync` devolve. (c) `Build.cs`: fábrica do `ContractPreparer` e padrão no `JobScheduler` para os testes existentes. (d) `docs/jobs.md` (regras por tipo, contrato primeiro, proteção do contrato, narração primeiro, `skipPlan`), `docs/architecture.md` (onde as regras viajam), `docs/config.md` se faltar algo.
- Arquivos: `src/Capataz.Core/Jobs/JobScheduler.cs`, `src/Capataz.Server/ServiceCollectionExtensions.Jobs.cs`, `tests/Capataz.Tests/Support/Build.cs`, `tests/Capataz.Tests/JobSchedulerContractTests.cs` (novo), `docs/jobs.md`, `docs/architecture.md`, `docs/config.md`
- Depende de: T6
- Pronto quando: `The_scenes_start_from_the_commit_that_holds_the_bound_timeline` e `A_code_job_runs_no_contract_step` passam; `ConstructorDependencyTests`, `DiConfigTests` e `ArchitectureTests` verdes; a suíte inteira passa.
- Modelo: `tests/Capataz.Tests/JobSchedulerTests.cs:26-36` (`SchedulerWith`, `WaveVerifierFor`)
- modelo: sonnet | esforço: high

## Bloqueios
(vazio)
