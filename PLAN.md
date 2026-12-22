# Plano: verificação em estágios (Fase 2)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: generalista-checagens | Criado: 2026-12-22 | Limite de turnos: 30
Verificação final: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests; npm test --prefix src/Capataz.Web`
Sujos antes: nenhum

Regras de todas as tarefas (do CLAUDE.md): texto visível só no catálogo, nos dois idiomas; campo novo em record de evento entra **no fim**, opcional; nomes de evento são definitivos; teste chama a classe direto, com os falsos das costuras, sem servidor/git/processo; o que precisa de processo real leva `[Trait("Category", "Slow")]`; sem `Sleep`; horários com `UsageEnv.Utc(...)`; `kind` ausente ou `code` não roda estágio nem grava evento `check.*`. Classe `internal` só se o projeto de testes já enxerga internos (`InternalsVisibleTo`); senão `public`.

## Contratos

Existentes (conferidos no fonte):
- `CheckStage(string Id, string Command, string When, string Parse = "exit", IReadOnlyList<string>? Collect = null, int? TimeoutSeconds = null, bool Blocking = true)`, `KindDefinition`, `IKindRegistry.Resolve(string kind, RepoConfig? repo)` — `src/Capataz.Core/Kinds/KindDefinition.cs:5-17`. `When`: `subtask` | `integration` | `final`. `Parse`: `exit` | `findings-json`.
- `KindRegistry.Resolve` — `src/Capataz.Core/Kinds/KindRegistry.cs:10-20` (`motion`/`document` hoje devolvem definição vazia).
- `ArtifactCollector.CollectAsync(string jobId, string root, IReadOnlyList<OutputSpec> outputs, string? subtaskId, string? stage, CancellationToken ct)` — `src/Capataz.Core/Artifacts/ArtifactCollector.cs:16-17`; `ArtifactStore.PathOf(string sha256)` — `ArtifactStore.cs:91`.
- `Verifier.VerifyAsync(string repo, string commit, string verifyPath, string command, TimeSpan timeout, Func<OutputLine, ValueTask> onOutput, CancellationToken cancellationToken, TestOverlay? overlay = null, Func<string, CancellationToken, Task>? afterRun = null)` → `VerificationResult(bool Passed, int ExitCode, bool TimedOut, bool Cancelled, TimeSpan Duration, IReadOnlyList<string> OutputTail, bool InstallFailed = false)` — `src/Capataz.Core/Verification/Verifier.cs:13-20,93-103`.
- `ProcessRunner.RunAsync(ProcessSpec spec, Func<OutputLine, ValueTask>? onOutput, TimeSpan? timeout, CancellationToken)`, `OutputLine(OutputStream Stream, string Text)`, `Shell.Command(string command, string workingDirectory, ...)` — `src/Capataz.Core/Processes/ProcessRunner.cs:12,39-43,247`.
- `GitClient.RunCheckedAsync(string workingDirectory, IEnumerable<string> args, CancellationToken)` — `src/Capataz.Core/Git/GitClient.cs:84` (arquivo de um commit: `show <commit>:<caminho>`).
- `RepairKind { SubtaskBuild, SubtaskNoChanges, IntegrationConflict, IntegrationTest, SubtaskMaxSteps, CriticFeedback }`, `RepairRequest(string JobId, string? SubtaskId, RepairKind Kind, string RepoPath, string Branch, string OriginalPrompt, string RepairedWorkerName, string VerifyCommand, IReadOnlyList<string> ChangedFiles, IReadOnlyList<string> FailureOutputTail, IReadOnlyList<string> ConflictFiles, string? MergeBranch, ..., string? BaseCommit = null)`, `RepairOutcome(bool Succeeded, string? Commit, ..., IReadOnlyList<string> LastOutput, ...)` — `src/Capataz.Core/Jobs/RepairTypes.cs:7-44`.
- `IntegrationRepair.RepairAsync(RepairRequest request, CancellationToken ct)` e `IntegrationRepair.Succeeded(outcome)` — `src/Capataz.Core/Jobs/JobRunner/IntegrationRepair.cs:13`.
- `JobDelivery(string JobId, JobCreated Job, IReadOnlyList<string> Completed, string OriginalPrompt, string DefaultWorker)` — `src/Capataz.Core/Jobs/JobRunner/JobDelivery.cs:10`.
- `JobFinisher.IntegrateAndFinishAsync` — `src/Capataz.Core/Jobs/JobRunner/JobFinisher.cs:17-53`: verificação em `:34-37`, revisão em `:38`, auto-merge em `:49`, terminal em `:51`. Construído em `JobRunner.cs:124-132`.
- `JobEnder.AppendCancelledAsync(jobId, repo, completed, shutdown)` e `FailNeedsHumanAsync(jobId, job, completed, detail, lastOutput)` — `JobEnder.cs:19,46`.
- `QueuedSubtaskRunner(IEventStore store, TaskQueue queue, TaskService tasks, TaskEventHub hub)` e `CheckCommandAsync(SubtaskRunRequest request)` — `src/Capataz.Core/Jobs/QueuedSubtaskRunner.cs:14,66-74`.
- `JobTiming.Paired(string phase, string startType, string endType)` — `src/Capataz.Core/Stats/JobTiming.cs:81`.
- `EventRenderer.Silent` (`src/Capataz.Cli/EventRenderer.cs:17`), `LiveRenderer.Milestones`/`StatusOnly` (`src/Capataz.Cli/LiveRenderer.cs:19,42`): todo tipo de evento precisa estar em exatamente um (`LiveRendererTests`).

Novos, criados na Onda 0:

```csharp
// src/Capataz.Core/Events/JobEvents.cs  (JobEventTypes: CheckStarted = "check.started", CheckFinished = "check.finished")
public sealed record CheckFinding(string Severity /* blocking|warning|note */, string Rule, string Message,
    string? File = null, string? Selector = null, double? TimeSeconds = null,
    int? X = null, int? Y = null, int? Width = null, int? Height = null);
public sealed record CheckStarted(string Stage, string Command, string Commit);
public sealed record CheckFinished(string Stage, bool Passed, int ExitCode, bool TimedOut, long ElapsedMs,
    IReadOnlyList<CheckFinding> Findings, IReadOnlyList<string> OutputTail, IReadOnlyList<string>? Artifacts = null);

// src/Capataz.Core/Jobs/RepairTypes.cs: RepairKind ganha CheckFindings (no fim)
// src/Capataz.Core/Jobs/JobState.cs: + IReadOnlyList<CheckFinished> Checks (o último de cada Stage, em ordem de chegada)

// src/Capataz.Core/Processes/CommandRunner.cs
public sealed record CommandResult(int ExitCode, bool TimedOut, bool Cancelled, TimeSpan Duration, string StdOut, string StdErr);
public interface ICommandRunner {
    Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken ct);
}
public sealed class ProcessCommandRunner : ICommandRunner   // por cima de ProcessRunner.RunAsync

// src/Capataz.Core/Media/MediaModels.cs  (namespace Capataz.Core.Media; Media não depende de Jobs, Workers nem Kinds)
public sealed record TimelineScene(string Id, double Start, double Duration, string? Anchor = null);
public sealed record Timeline(double Fps, int Width, int Height, IReadOnlyList<TimelineScene> Scenes) { public double DurationSeconds { get; } }
public sealed record FrameSample(int Frame, double Seconds, string SceneId, string Reason /* start|middle|end|cut|first|last */);
public sealed record MediaExpectation(double DurationSeconds, int Width, int Height, double Fps, bool HasNarration);

// src/Capataz.Core/Kinds/StageSource.cs
public interface IStageSource {
    Task<IReadOnlyList<CheckStage>> StagesAsync(KindDefinition kind, RepoConfig? repo,
        Func<string, CancellationToken, Task<string?>> readFile /* caminho relativo no commit; null se não existe */, CancellationToken ct);
}

// src/Capataz.Core/Jobs/CheckContracts.cs
public sealed record StageRun(bool Passed, int ExitCode, bool TimedOut, bool Cancelled, TimeSpan Duration, string StdOut, IReadOnlyList<string> OutputTail);
public interface IStageRunner {
    Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
        Func<string, CancellationToken, Task>? afterRun /* recebe a worktree, antes da limpeza */, CancellationToken ct);
    Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct);
}
public sealed record CheckRun(bool Passed, bool Cancelled, IReadOnlyList<CheckFinished> Stages);   // Passed = nenhum estágio bloqueante falhou
public sealed record CheckStepResult(string? Commit, bool Cancelled, string? FailureDetail, IReadOnlyList<string> LastOutput);  // Commit != null = aceito

// src/Capataz.Core/Options/CheckOptions.cs — CapatazOptions.Checks
public sealed class CheckOptions { MaxRepairRounds = 3; StageTimeoutSeconds = 300; RenderTimeoutSeconds = 1800; StillScale = 0.5; MaxStills = 40; ContactSheetFrames = 9; }
// src/Capataz.Core/Options/MediaOptions.cs — CapatazOptions.Media
public sealed class MediaOptions { FfmpegPath = "ffmpeg"; FfprobePath = "ffprobe"; MaxFreezeSeconds = 3; MaxBlackSeconds = 1; LoudnessTargetLufs = -16; }
```

Criados nas ondas seguintes (assinatura fixa):

```csharp
// Onda 1 (T2) — src/Capataz.Core/Jobs/CheckFindings.cs
public static class CheckFindings {
    public static IReadOnlyList<CheckFinding> Parse(string stdout);                  // 3 formatos; não-JSON = 1 achado blocking com a cauda
    public static IReadOnlyList<string> Format(IEnumerable<CheckFinding> findings);  // "[regra] seletor @ 3,2s: mensagem" (ponto decimal invariante)
}
// Onda 1 (T3) — src/Capataz.Core/Media/Timeline.cs (partial do record ou classe estática TimelineFile) e FramePlan.cs
public static class TimelineFile { public static Timeline Parse(string json); }      // InvalidDataException se inválido
public static class FramePlan {
    public static IReadOnlyList<FrameSample> For(Timeline timeline, int maxStills);
    public static IReadOnlyList<FrameSample> Sheet(IReadOnlyList<FrameSample> samples, int count);
}
// Onda 1 (T4) — src/Capataz.Core/Media/MediaProbe.cs, ContactSheet.cs
public sealed class MediaProbe(ICommandRunner runner, IOptions<CapatazOptions> options) {
    public Task<IReadOnlyList<CheckFinding>> InspectAsync(string file, MediaExpectation expected, CancellationToken ct);
}
public sealed class ContactSheet(ICommandRunner runner, IOptions<CapatazOptions> options) {
    public Task<bool> BuildAsync(IReadOnlyList<(string Path, string Label)> images, string output, int columns, int maxPx, CancellationToken ct);
}
// Onda 1 (T5) — src/Capataz.Core/Kinds/Engines/*, MotionKind.cs, KindStageSource.cs
public sealed record MotionProject(string Composition, string Entry);
public interface IMotionEngine { string Name { get; }
    IReadOnlyList<CheckStage> Stages(MotionProject project, IReadOnlyList<FrameSample> samples, double scale); }
public static class EngineDetector { public static string? Detect(string? packageJson, RepoConfig? repo); }   // hyperframes | remotion | null
public sealed class KindStageSource(IOptions<CapatazOptions> options) : IStageSource
// Onda 1 (T6) — src/Capataz.Core/Jobs/VerifierStageRunner.cs
public sealed class VerifierStageRunner(Verifier verifier, WorktreeManager worktrees, DataPaths paths) : IStageRunner
// ArtifactCollector.CollectAsync: + Func<string, IReadOnlyDictionary<string,string>?>? meta = null  (último; recebe o nome relativo)

// Onda 2 (T7) — src/Capataz.Core/Jobs/CheckPipeline.cs, src/Capataz.Core/Jobs/JobRunner/CheckStep.cs
public sealed class CheckPipeline(IKindRegistry kinds, IStageSource source, IStageRunner runner, ArtifactCollector collector,
    IEventStore store, IOptions<CapatazOptions> options) {
    public Task<CheckRun> RunAsync(string jobId, JobCreated job, string when, string commit, CancellationToken ct);
    public Task<IReadOnlyList<CheckStage>> StagesAsync(JobCreated job, string when, string commit, CancellationToken ct);
}
public sealed class CheckStep(CheckPipeline pipeline, Func<RepairRequest, CancellationToken, Task<RepairOutcome>> repair, IOptions<CapatazOptions> options) {
    public Task<CheckStepResult> RunAsync(JobDelivery delivery, string branch, string commit, CancellationToken ct);
}
// Onda 2 (T8) — src/Capataz.Core/Jobs/JobRunner/FinalRender.cs
public sealed class FinalRender(CheckPipeline pipeline, MediaProbe probe, ArtifactStore artifacts, IStageRunner runner, IEventStore store,
    Func<RepairRequest, CancellationToken, Task<RepairOutcome>> repair, IOptions<CapatazOptions> options) {
    public Task<CheckStepResult> RunAsync(JobDelivery delivery, string branch, string commit, CancellationToken ct);
}
```

Estágios do motor (T5). Os `{...}` são preenchidos pelo motor ao montar o comando:

| Estágio (`Id`, `When`, `Parse`) | HyperFrames | Remotion |
| :--- | :--- | :--- |
| `lint`, `subtask`, `exit` | `npx hyperframes lint --json` | `npx tsc --noEmit` |
| `geometry`, `integration`, `findings-json` | `npx hyperframes check --json --strict --at-transitions` | (sem estágio nesta fase) |
| `stills`, `integration`, `exit`, coleta `out/.capataz/frames/**` | `npx hyperframes snapshot --at {tempos} --out out/.capataz/frames` | `npx remotion render {comp} out/.capataz/frames --sequence --frames={lista} --scale={escala} --image-format=jpeg` |
| `render`, `final`, `exit`, coleta `out/**/*.mp4`, `out/**/*.webm` | `npx hyperframes render --format mp4 --output out/video.mp4` | `npx remotion render {comp} out/video.mp4` |

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~CheckFold|FullyQualifiedName~LiveRenderer|FullyQualifiedName~JobTiming|FullyQualifiedName~Architecture|FullyQualifiedName~BaseConfigPolicy|FullyQualifiedName~ConfigSchema"; npm test --prefix src/Capataz.Web` | correções: 1
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~CheckFindings|FullyQualifiedName~FramePlan|FullyQualifiedName~MediaProbe|FullyQualifiedName~ContactSheet|FullyQualifiedName~MotionEngine|FullyQualifiedName~KindRegistry|FullyQualifiedName~StageRunner|FullyQualifiedName~Artifact|FullyQualifiedName~Architecture"` | correções: 0
- [x] Onda 2: T7 ✓, T8 ✓, T9 ✓ | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~CheckPipeline|FullyQualifiedName~CheckStep|FullyQualifiedName~FinalRender|FullyQualifiedName~SubtaskCheckCommand|FullyQualifiedName~QueuedSubtask"` | correções: 1
- [ ] Onda 3: T10 | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests` | correções: 0

## T1
- O que: criar tudo o que a seção Contratos marca "Onda 0". Dobrar `check.finished` em `JobState.Checks` (substitui o do mesmo `Stage`). `RepairPrompt`: título próprio para `CheckFindings` ("Check findings to fix") e nunca o texto de "sem mudanças". `JobTiming`: fase `check` com `Paired("check", CheckStarted, CheckFinished)`. CLI: `check.started` em `LiveRenderer.StatusOnly`, `check.finished` em `Milestones`, com linha em `EventRenderer.Describe` (estágio, passou/falhou, nº de achados bloqueantes) e textos no catálogo. `ProcessCommandRunner` por cima de `ProcessRunner`. Opções `Checks` e `Media` com rótulos pt/en, linhas em `docs/config.md` e a fixture de campos, se o teste de cobertura exigir. `ArchitectureTests`: `Media` não depende de `Jobs`, `Workers`, `Kinds`; `Processes` segue sem regra.
- Arquivos: `src/Capataz.Core/Events/JobEvents.cs`, `src/Capataz.Core/Jobs/RepairTypes.cs`, `src/Capataz.Core/Jobs/RepairPrompt.cs`, `src/Capataz.Core/Jobs/JobState.cs`, `src/Capataz.Core/Jobs/CheckContracts.cs` (novo), `src/Capataz.Core/Kinds/StageSource.cs` (novo), `src/Capataz.Core/Media/MediaModels.cs` (novo), `src/Capataz.Core/Processes/CommandRunner.cs` (novo), `src/Capataz.Core/Options/CheckOptions.cs` (novo), `src/Capataz.Core/Options/MediaOptions.cs` (novo), `src/Capataz.Core/CapatazOptions.cs`, `src/Capataz.Core/Stats/JobTiming.cs`, `src/Capataz.Cli/EventRenderer.cs`, `src/Capataz.Cli/LiveRenderer.cs`, `src/Capataz.Client/I18n/cli-events.pt.json`, `src/Capataz.Client/I18n/cli-events.en.json`, `src/Capataz.Web/src/settings/meta/sistema.ts`, `src/Capataz.Web/src/settings/meta/en/sistema.ts`, `src/Capataz.Web/src/test/config-fields.json`, `docs/config.md`, `tests/Capataz.Tests/ArchitectureTests.cs`, `tests/Capataz.Tests/CheckFoldTests.cs` (novo)
- Depende de: nada
- Pronto quando: compila; `CheckFoldTests` passa com `The_last_check_of_each_stage_is_kept`, `The_check_phase_is_timed_between_its_two_events`, `A_check_findings_repair_never_says_nothing_changed`; `LiveRendererTests`, `ArchitectureTests` e os testes de configuração seguem verdes; `npm test` verde.
- Modelo: `src/Capataz.Core/Options/ArtifactOptions.cs` e como `artifact.stored` foi dobrado em `JobState.cs:322-333`
- modelo: sonnet | esforço: medium

## T2
- O que: `CheckFindings.Parse` e `Format`. `Parse` aceita `{"findings":[...]}`, uma lista na raiz, ou uma linha JSON por achado (linhas que não são JSON são ignoradas se houver ao menos um achado); campo desconhecido é ignorado; nomes de campo sem diferenciar maiúsculas; severidade fora do conjunto vira `note`; saída sem nenhum JSON vira um achado `blocking` de regra `output` com as últimas 20 linhas; saída vazia = lista vazia.
- Arquivos: `src/Capataz.Core/Jobs/CheckFindings.cs` (novo), `tests/Capataz.Tests/CheckFindingsTests.cs` (novo)
- Depende de: T1
- Pronto quando: `Findings_json_is_parsed_from_three_shapes`, `An_unknown_severity_becomes_a_note`, `Output_that_is_not_json_is_one_blocking_finding`, `A_finding_is_formatted_with_rule_selector_and_time` passam.
- modelo: sonnet | esforço: low

## T3
- O que: `TimelineFile.Parse` (valida: fps e tamanho positivos, ao menos uma cena, ids únicos, cenas em ordem sem buraco nem sobreposição, com tolerância de meio frame) e `FramePlan`. `For`: por cena, início + 0,3 s, meio e último frame; em cada corte, −0,2 s e +0,2 s; mais o frame 0 e o último do vídeo; duplicados caem; acima de `maxStills` saem primeiro os de corte, depois os de meio; resultado em ordem de tempo. `Sheet`: `count` amostras, uma por cena enquanto couber (a do meio), depois as de corte.
- Arquivos: `src/Capataz.Core/Media/Timeline.cs` (novo), `src/Capataz.Core/Media/FramePlan.cs` (novo), `tests/Capataz.Tests/FramePlanTests.cs` (novo)
- Depende de: T1
- Pronto quando: `Each_scene_gets_start_middle_and_end`, `Each_cut_gets_a_frame_on_both_sides`, `Over_the_limit_cut_frames_go_first`, `A_timeline_with_overlapping_scenes_is_rejected` passam.
- modelo: sonnet | esforço: medium

## T4
- O que: `MediaProbe` e `ContactSheet`, com o processo pelo `ICommandRunner`. `MediaProbe.InspectAsync`: `ffprobe -v error -of json -show_streams -show_format <arquivo>` e uma passada de `ffmpeg -i <arquivo> -vf blackdetect,freezedetect -af silencedetect,ebur128 -f null -` (lida do stderr). Bloqueante: sem faixa de vídeo; duração fora de ±1 frame; resolução ou fps diferentes; narração esperada e sem faixa de áudio; preto contínuo acima de `MaxBlackSeconds`; preto começando em 0. Aviso: congelado acima de `MaxFreezeSeconds`; silêncio acima de 2 s com narração; loudness integrado a mais de 3 LU do alvo. ffprobe/ffmpeg ausente ou com erro = um achado `warning` de regra `probe_unavailable` (não bloqueia). Separe os parsers (JSON do ffprobe, linhas do stderr) em funções puras. `ContactSheet.BuildAsync`: `ffmpeg` com `scale`, `drawtext` do rótulo e `tile`; devolve falso se o ffmpeg falhar.
- Arquivos: `src/Capataz.Core/Media/MediaProbe.cs` (novo), `src/Capataz.Core/Media/ContactSheet.cs` (novo), `tests/Capataz.Tests/MediaProbeTests.cs` (novo), `tests/Capataz.Tests/ContactSheetTests.cs` (novo), `tests/Capataz.Tests/Fixtures/media/` (saídas gravadas, novos)
- Depende de: T1
- Pronto quando: `A_video_one_second_short_is_blocking`, `Black_and_freeze_lines_of_ffmpeg_become_findings`, `A_missing_ffprobe_is_a_warning_not_a_failure`, `The_sheet_command_tiles_the_images_in_columns` passam, todos com `ICommandRunner` falso.
- modelo: sonnet | esforço: high

## T5
- O que: motores e o tipo `motion`. `HyperFramesEngine` e `RemotionEngine` montam os estágios da tabela dos Contratos (`TimeoutSeconds` do `render` = `Checks:RenderTimeoutSeconds`; os tempos em segundos com ponto decimal invariante; a lista de frames do Remotion numa só chamada; props do Remotion sempre por arquivo, nunca JSON inline). `EngineDetector.Detect`: `RepoConfig.Engine` vence; senão `hyperframes` ou `remotion` em `dependencies`/`devDependencies` do `package.json`; senão nulo. `MotionKind.Definition`: `Outputs` (`out/**/*.mp4` e `out/**/*.webm` como `final`; `out/.capataz/frames/**` como `preview`), `ContractFiles` (`DESIGN.md`, `timeline.json`, `**/*.motion.json`, `narration/**`), `Checks` vazio (dinâmicos). `KindRegistry`: `motion` passa a devolver `MotionKind.Definition` (saídas do `.capataz.json` continuam substituindo). `KindStageSource.StagesAsync`: para `motion`, lê `package.json` e `timeline.json` pelo `readFile`, detecta o motor, monta `FramePlan.For(timeline, MaxStills)` e devolve `engine.Stages(...)`; sem motor ou sem `timeline.json` válido devolve um único estágio `integration` bloqueante de `Id` `setup` cujo comando falha com a mensagem do que falta (`node -e` imprimindo o motivo e saindo com 1); para os outros tipos devolve `kind.Checks`.
- Arquivos: `src/Capataz.Core/Kinds/Engines/IMotionEngine.cs` (novo), `src/Capataz.Core/Kinds/Engines/HyperFramesEngine.cs` (novo), `src/Capataz.Core/Kinds/Engines/RemotionEngine.cs` (novo), `src/Capataz.Core/Kinds/Engines/EngineDetector.cs` (novo), `src/Capataz.Core/Kinds/MotionKind.cs` (novo), `src/Capataz.Core/Kinds/KindStageSource.cs` (novo), `src/Capataz.Core/Kinds/KindRegistry.cs`, `tests/Capataz.Tests/MotionEngineTests.cs` (novo), `tests/Capataz.Tests/KindRegistryTests.cs`
- Depende de: T1 (compila contra `TimelineFile.Parse` e `FramePlan.For` dos Contratos; T3 os cria na mesma onda — não crie substitutos)
- Pronto quando: `A_package_with_hyperframes_is_detected_as_hyperframes`, `The_repo_config_engine_wins_over_detection`, `Remotion_stills_are_one_render_with_a_frame_list`, `A_motion_commit_without_an_engine_gets_one_failing_setup_stage`, `A_code_kind_has_no_stages` passam; `KindRegistryTests` verde.
- Modelo: `src/Capataz.Core/Kinds/CodeKind.cs`
- modelo: sonnet | esforço: high

## T6
- O que: `VerifierStageRunner`: `RunAsync` chama `Verifier.VerifyAsync` com o comando do estágio num diretório de verificação próprio do estágio, juntando as linhas de stdout em `StageRun.StdOut` e repassando o `afterRun`; `ReadFileAsync` usa `git show <commit>:<caminho>` e devolve nulo quando o arquivo não existe no commit; caminho que sai da raiz (`..`, absoluto, com `:`) devolve nulo sem chamar o git. E o parâmetro `meta` em `ArtifactCollector.CollectAsync`, repassado ao `StoreAsync` (nulo = como hoje).
- Arquivos: `src/Capataz.Core/Jobs/VerifierStageRunner.cs` (novo), `src/Capataz.Core/Artifacts/ArtifactCollector.cs`, `tests/Capataz.Tests/StageRunnerTests.cs` (novo), `tests/Capataz.Tests/ArtifactCollectorTests.cs`
- Depende de: T1
- Pronto quando: `A_path_that_leaves_the_root_is_not_read`, `The_collector_passes_the_meta_of_each_file` passam; (Slow) `A_stage_runs_in_a_worktree_of_the_commit_and_returns_its_stdout`; `ArtifactCollectorTests` verde.
- Modelo: `src/Capataz.Core/Jobs/JobVerifier.cs:89-130,178-187` (como o diretório de verificação e o `onOutput` são montados) e `tests/Capataz.Tests/VerifierWarmPoolTests.cs`
- modelo: sonnet | esforço: medium

## T7
- O que: `CheckPipeline` e `CheckStep`. `StagesAsync`: resolve o tipo (`kinds.Resolve(job.Kind, RepoConfig.Load(job.RepoPath))`, tolerando `.capataz.json` inválido como nulo) e devolve os estágios de `when` vindos do `IStageSource` (lendo arquivos por `runner.ReadFileAsync`). `RunAsync`: para cada estágio em ordem grava `check.started`, roda pelo `IStageRunner` (tempo limite do estágio ou `Checks:StageTimeoutSeconds`), coleta os globs de `Collect` no `afterRun` (papel `preview`; `final` quando `when == "final"`; `stage` = `Id`), calcula os achados (`findings-json`: `CheckFindings.Parse`; `exit`: nenhum se passou, um `blocking` de regra `exit` com a cauda se falhou), grava `check.finished` com os ids dos artefatos; o estágio passa quando o processo saiu com 0 e não há achado `blocking`; para no primeiro estágio `Blocking` que falha; cancelado para sem gravar mais nada. Sem estágios: `CheckRun(true, false, [])` e nenhum evento. `CheckStep.RunAsync`: roda `integration`; passou → commit aceito; falhou → `RepairRequest` com `RepairKind.CheckFindings`, `FailureOutputTail = CheckFindings.Format(bloqueantes)` e `VerifyCommand` = comando do estágio que falhou → com o commit do reparo, roda de novo; até `Checks:MaxRepairRounds` reparos; estourou ou reparo falhou → `CheckStepResult(null, false, "checks failed and could not be repaired", últimos achados)`; cancelado → `Cancelled = true`.
- Arquivos: `src/Capataz.Core/Jobs/CheckPipeline.cs` (novo), `src/Capataz.Core/Jobs/JobRunner/CheckStep.cs` (novo), `tests/Capataz.Tests/CheckPipelineTests.cs` (novo), `tests/Capataz.Tests/CheckStepTests.cs` (novo)
- Depende de: T2, T5, T6
- Pronto quando: `Stages_run_in_order_and_stop_at_the_first_blocking_failure`, `A_warning_does_not_fail_the_stage`, `A_code_job_runs_no_stage_and_writes_no_check_event`, `Blocking_findings_go_to_a_repair_and_the_stages_run_again`, `After_the_round_limit_the_step_fails_with_the_last_findings` passam, com `IStageRunner` e `IStageSource` falsos e o reparo por delegate.
- Modelo: `src/Capataz.Core/Jobs/JobRunner/IntegrationVerifier.cs:89-101` (como o pedido de reparo é montado) e `tests/Capataz.Tests/JobVerifierArtifactsTests.cs` (registro de tipo falso)
- modelo: sonnet | esforço: high

## T8
- O que: `FinalRender.RunAsync`: sem estágio `final` (`pipeline.StagesAsync`) devolve o commit aceito sem gravar nada. Com estágio: roda `pipeline.RunAsync(..., "final", commit, ct)`; para cada artefato `final` de vídeo coletado (`video/mp4`, `video/webm`), acha o arquivo por `ArtifactStore.PathOf` e roda `MediaProbe.InspectAsync` com a expectativa lida do `timeline.json` do commit (`HasNarration` = existe `narration/` declarado no timeline? por ora `false`); grava os achados num `check.finished` de estágio `media`. Estágio falhou ou há achado bloqueante → um reparo (`RepairKind.CheckFindings`) e roda o final de novo no commit reparado, **uma vez só**; falhou de novo → `CheckStepResult(null, ...)`. Guarda o último commit renderizado: o mesmo commit não é renderizado duas vezes. Cancelado → `Cancelled = true`, nada gravado depois.
- Arquivos: `src/Capataz.Core/Jobs/JobRunner/FinalRender.cs` (novo), `tests/Capataz.Tests/FinalRenderTests.cs` (novo)
- Depende de: T4, T6 (compila contra `CheckPipeline` dos Contratos; T7 o cria na mesma onda — não crie substituto)
- Pronto quando: `A_job_without_a_final_stage_renders_nothing`, `The_final_stage_runs_once_for_the_same_commit`, `A_blocking_media_finding_is_repaired_and_rendered_once_more`, `A_cancelled_render_writes_nothing_more` passam, com falsos.
- modelo: sonnet | esforço: high

## T9
- O que: estágios `subtask` como gate de subtarefa. `QueuedSubtaskRunner` recebe `CheckPipeline` no construtor; em `CheckCommandAsync`, quando o job tem tipo diferente de `code` e a subtarefa não tem `BuildCommand`, o comando é a junção por ` && ` dos comandos dos estágios `subtask` (`pipeline.StagesAsync(job, "subtask", request.BaseCommit, ct)`); sem estágios, ou job `code`, o caminho de hoje (`CompileCheck.CommandFor`), intacto. Questão continua devolvendo nulo.
- Arquivos: `src/Capataz.Core/Jobs/QueuedSubtaskRunner.cs`, `tests/Capataz.Tests/SubtaskCheckCommandTests.cs` (novo)
- Depende de: T5 (compila contra `CheckPipeline` dos Contratos; T7 o cria na mesma onda — não crie substituto; não toque em `ServiceCollectionExtensions*.cs` nem em `Build.cs`: o registro é da T10)
- Pronto quando: `A_motion_subtask_gets_the_subtask_stages_as_its_check_command`, `A_code_subtask_keeps_the_compile_check` passam.
- modelo: sonnet | esforço: medium

## T10
- O que: integração. (a) Container: `ICommandRunner`/`ProcessCommandRunner`, `IStageSource`/`KindStageSource`, `IStageRunner`/`VerifierStageRunner`, `MediaProbe`, `ContactSheet`, `CheckPipeline`; `QueuedSubtaskRunner` com o parâmetro novo. (b) `JobRunner`: recebe `CheckPipeline`, `MediaProbe`, `ArtifactStore` e `IStageRunner` e constrói `CheckStep` e `FinalRender` com `repairs.RepairAsync` como delegate; passa os dois ao `JobFinisher`. (c) `JobFinisher`: depois da verificação aceita o commit (`:34-37`) chama `CheckStep` (o commit devolvido segue para a revisão; rejeitado ou cancelado chama `speculative.DiscardAsync` antes, e encerra por `JobEnder.FailNeedsHumanAsync` ou `AppendCancelledAsync`); depois da revisão e antes do auto-merge chama `FinalRender` no commit revisado, com o mesmo tratamento; o `JobCompleted` leva o commit final. (d) `JobRunner.CommandNotFoundReason`: job `motion` confere também `Media:FfprobePath` e `Media:FfmpegPath` e `npx`, com o mesmo formato de mensagem. (e) Fábricas em `Build.cs` para as classes novas e os construtores alterados. (f) `docs/architecture.md` (pasta `Media`, costuras `IStageRunner`/`ICommandRunner`), `docs/jobs.md` (estágios, reparo por achados, render final) e o Mapa do `CLAUDE.md`.
- Arquivos: `src/Capataz.Server/ServiceCollectionExtensions.cs`, `src/Capataz.Server/ServiceCollectionExtensions.Jobs.cs`, `src/Capataz.Core/Jobs/JobRunner.cs`, `src/Capataz.Core/Jobs/JobRunner/JobFinisher.cs`, `src/Capataz.Core/Jobs/JobRunner/RaceFinisher.cs` (só se o construtor do `JobFinisher` exigir), `tests/Capataz.Tests/Support/Build.cs`, `tests/Capataz.Tests/JobFinisherChecksTests.cs` (novo), `docs/architecture.md`, `docs/jobs.md`, `CLAUDE.md`
- Depende de: T7, T8, T9
- Pronto quando: `A_code_job_finishes_with_the_same_events_as_before` (nenhum `check.*` na sequência) e `A_job_whose_checks_cannot_be_repaired_fails_before_the_review` passam; `ConstructorDependencyTests` e `ArchitectureTests` verdes; a suíte inteira passa.
- modelo: sonnet | esforço: high

## Bloqueios
(vazio)
