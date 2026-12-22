# Plano: crítico visual (Fase 3)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: generalista-critico-visual | Criado: 2026-12-22 | Limite de turnos: 30
Verificação final: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests; npm test --prefix src/Capataz.Web`
Sujos antes: docs/B3-velocidade/linha-de-base-v3.md, docs/B3-velocidade/rodada-v3.md

Regras de todas as tarefas (do CLAUDE.md): texto visível só no catálogo, nos dois idiomas; campo novo em record entra **no fim**, opcional; nomes de evento são definitivos; não mude a assinatura de membro existente de interface (`ITextCompletion`, `IGeminiClient`, `IOpenRouterClient` têm falsos nos testes): membro novo de interface leva implementação padrão; teste chama a classe direto, com falsos, sem servidor/git/processo/rede; sem `Sleep`; horários com `UsageEnv.Utc(...)`; `kind` ausente ou `code` não grava evento `visual.*`; pedido sem imagens monta exatamente o mesmo corpo e os mesmos argumentos de hoje. `Completions` não depende de `Jobs`, `Events` nem `Budget`; `Media` não depende de `Jobs`, `Workers` nem `Kinds`.

## Contratos

Existentes (conferidos no fonte):
- `ITextCompletion { string Name; bool IsAvailable; bool UsesProcess => true; Task<TextCompletionResult> CompleteAsync(TextCompletionRequest, CancellationToken) }`, `TextCompletionRequest(string Prompt, string JsonSchema, TimeSpan Timeout, string? Model = null, string? WorkingDirectory = null, string? Executable = null, string? Effort = null, bool? Think = null, bool OwnProcess = false, bool StablePrefix = false)`, `TextCompletionResult(..., bool NotRun = false)`, `TextCompletionRegistry.Find(string name)` — `src/Capataz.Core/Completions/ITextCompletion.cs:7-79`.
- `ClaudeCompletion.Arguments(string schema, string? model)` — `ClaudeCompletion.cs:15-21`; `CodexCompletion.Arguments(string schemaPath, string outputPath, string folder, string? model)` e a escolha `TurnAsync`/`ExecAsync` — `CodexCompletion.cs:17-32`.
- `IGeminiClient.GenerateAsync(string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null, bool googleSearch = false, string? thinkingLevel = null, IReadOnlyList<string>? failover = null, Func<string, ValueTask>? onDelta = null)` — `src/Capataz.Core/Workers/GeminiClient.cs:40-49` (partes montadas em `:233-243`).
- `IOpenRouterClient.ChatAsync(string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null, Func<string, ValueTask>? onDelta = null)` — `OpenRouterClient.cs:33-35`; `OpenAiCompatibleClient.ChatAsync` — `OpenAiCompatibleClient.cs:25-26`; `ChatCompletionsProtocol.Body(string model, string prompt, string? jsonSchema, string schemaMode)` — `ChatCompletionsProtocol.cs:20` (`content = prompt` em `:25`).
- `CheckStage(string Id, string Command, string When, string Parse = "exit", IReadOnlyList<string>? Collect = null, int? TimeoutSeconds = null, bool Blocking = true)`, `KindDefinition(..., string? VisualRubric, bool RequiresContract = false)` — `src/Capataz.Core/Kinds/KindDefinition.cs:7-12`.
- `CheckPipeline.RunAsync/StagesAsync` e a coleta `collector.CollectAsync(jobId, worktree, outputs, null, stage.Id, token)` — `CheckPipeline.cs:19,62,87-99`; `ArtifactCollector.CollectAsync(..., Func<string, IReadOnlyDictionary<string,string>?>? meta = null)`.
- `CheckStep(CheckPipeline, Func<RepairRequest, CancellationToken, Task<RepairOutcome>> repair, IOptions<CapatazOptions>)`, `RunAsync(JobDelivery delivery, string branch, string commit, CancellationToken ct)` → `CheckStepResult(string? Commit, bool Cancelled, string? FailureDetail, IReadOnlyList<string> LastOutput)` — `CheckStep.cs:6-12`, `CheckContracts.cs:23`.
- `CheckFinished(string Stage, bool Passed, ..., IReadOnlyList<CheckFinding> Findings, IReadOnlyList<string> OutputTail, IReadOnlyList<string>? Artifacts = null)`, `ArtifactStored(string Id, string Name, string Role, string Mime, long Size, string Sha256, int Version, string? SubtaskId = null, string? Stage = null, IReadOnlyDictionary<string,string>? Meta = null)`, `CriticFinding(string Severity, string File, string Message)`, `CriticReview(bool Approved, string Summary, IReadOnlyList<CriticFinding> Findings, string Provider, long DurationMs, TokenUsage? Tokens, decimal? CostUsd)` — `src/Capataz.Core/Events/JobEvents.cs:143-156,302-311`.
- Como achar o arquivo de um artefato coletado: ler `artifact.stored` do log pelos ids do `check.finished` e `ArtifactStore.PathOf(sha256)` — `FinalRender.cs:81-96`. `ArtifactStore.StoreAsync(jobId, sourcePath, name, role, subtaskId, stage, meta, ct)` — `ArtifactStore.cs:20`.
- `ContactSheet.BuildAsync(IReadOnlyList<(string Path, string Label)> images, string output, int columns, int maxPx, CancellationToken ct)` → `bool` — `src/Capataz.Core/Media/ContactSheet.cs:15`; `FramePlan.Sheet(IReadOnlyList<FrameSample> samples, int count)`; `FrameSample(int Frame, double Seconds, string SceneId, string Reason)`; `IStageRunner.ReadFileAsync(repo, commit, path, ct)`.
- `JobFinisher.IntegrateAndFinishAsync` — `JobFinisher.cs:19-70`: `checks.RunAsync` em `:40`, revisão em `:48`, render final em `:59`. `JobState.Unverified` — `JobState.cs:54`.
- Gatilhos de reparo por `RepairKind`: `RepairEngine.cs:66-75`, `ModelPolicy.TriggerOf` (`ModelPolicy.cs:678-687`), título em `RepairPrompt.cs`.
- Padrões: `CriticOptions` (`Options/QualityOptions.cs:21-38`), `ConfigSchema.CriticProviderChoices` (`:51`, `ChoicesFor` `:579-581`), `MachineCapabilities.CriticProviders` (`:213-214,238-246`), rótulos em `settings/meta/orquestracao.ts` (+ `en/`), `JobTiming.Paired` (`Stats/JobTiming.cs:29-37`), `LiveRenderer.Milestones`/`StatusOnly`, `EventRenderer.Describe`.

Novos, criados na Onda 0:

```csharp
// src/Capataz.Core/Completions/ITextCompletion.cs
public sealed record CompletionImage(string Path, string Mime);
// TextCompletionRequest: + IReadOnlyList<CompletionImage>? Images = null   (último)
// ITextCompletion:       + bool AcceptsImages => false;                     (padrão)

// src/Capataz.Core/Media/MediaModels.cs
public sealed record StageFrames(IReadOnlyList<FrameSample> Samples, int Width, int Height);   // tamanho da composição
// src/Capataz.Core/Kinds/KindDefinition.cs — CheckStage: + StageFrames? Frames = null   (último)
// src/Capataz.Core/Jobs/CheckContracts.cs — CheckStepResult: + IReadOnlyList<CheckFinished>? Stages = null   (último)

// src/Capataz.Core/Events/JobEvents.cs   (JobEventTypes: VisualStarted = "visual.started", VisualFinished = "visual.finished")
// CriticFinding: + double? TimeSeconds = null, string? Scene = null   (no fim)
public sealed record VisualStarted(string Provider, string? Model, string Commit);
public sealed record VisualFinished(CriticReview? Review, string? Skipped = null, bool Unverified = false, string? Sheet = null /* id do artefato */);
// src/Capataz.Core/Jobs/RepairTypes.cs: RepairKind ganha VisualFeedback (no fim); gatilho "visual_feedback"
// src/Capataz.Core/Jobs/JobState.cs: + VisualFinished? Visual (o último); Unverified passa a ser
//   !Question && !NoChanges && Status == Completed && (string.IsNullOrWhiteSpace(TestCommand) || Visual?.Unverified == true)

// src/Capataz.Core/Jobs/VisualContracts.cs
public sealed record VisualFrame(string Path, FrameSample Sample);
public sealed record VisualRequest(string Prompt, string? Contract /* DESIGN.md */, string Rubric, string SheetPath, IReadOnlyList<FrameSample> Frames);
public sealed record VisualVerdict(CriticReview? Review, string? Provider, string? Model, string? Skipped);   // Review nulo = não houve revisão
public interface IVisualCritic {
    (string Provider, string? Model)? Choose();                                   // nulo = nenhum provider disponível que aceite imagem
    Task<VisualVerdict> ReviewAsync(VisualRequest request, CancellationToken ct);
}

// src/Capataz.Core/Options/VisualCriticOptions.cs — CapatazOptions.VisualCritic
public sealed class VisualCriticOptions { Enabled = true; Provider = "gemini"; FallbackProvider = "claude"; Model = ""; MaxImagePx = 1568; TimeoutSeconds = 120; }
// src/Capataz.Core/Options/ProviderOptions.cs — OpenRouterOptions e OpenAiCompatibleOptions: + List<string> VisionModels (vazio)
```

`meta` de um still (chaves e formato, ponto decimal invariante): `frame` ("42"), `seconds` ("1.4"), `scene` (id da cena), `reason` (`start|middle|end|cut|first|last`), `width` e `height` (da composição).

Criados nas ondas seguintes (assinatura fixa):

```csharp
// Onda 1 (T4) — src/Capataz.Core/Media/FrameNames.cs
public static class FrameNames {
    // nome → amostra. Primeiro pelo número no nome do arquivo igual a um Frame do plano; senão pela ordem (natural), só se a
    // contagem bater; senão vazio.
    public static IReadOnlyDictionary<string, FrameSample> Map(IReadOnlyList<string> names, IReadOnlyList<FrameSample> samples);
}
// Onda 1 (T5) — src/Capataz.Core/Jobs/VisualCritic.cs
public sealed class VisualCritic(TextCompletionRegistry completions, IOptions<CapatazOptions> options, ILogger<VisualCritic> logger) : IVisualCritic {
    public static string BuildPrompt(VisualRequest request);
    public static CriticReview? ParseReview(string json, string provider, long durationMs, TokenUsage? tokens, decimal? cost);
}
// Onda 2 (T7) — src/Capataz.Core/Jobs/JobRunner/VisualStep.cs
public sealed class VisualStep(IVisualCritic critic, CheckStep checks, IKindRegistry kinds, ContactSheet sheet, ArtifactStore artifacts,
    IStageRunner runner, IEventStore store, Func<RepairRequest, CancellationToken, Task<RepairOutcome>> repair, IOptions<CapatazOptions> options) {
    public Task<CheckStepResult> RunAsync(JobDelivery delivery, string branch, CheckStepResult accepted, CancellationToken ct);
}
```

Schema da resposta do crítico: `{"approved": bool, "summary": string, "findings": [{"severity": "blocking|warning|note", "criterion": string, "scene": string, "timeSeconds": number, "message": string}]}`. `criterion` vai para `CriticFinding.File`.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~VisualFold|FullyQualifiedName~LiveRenderer|FullyQualifiedName~JobTiming|FullyQualifiedName~Architecture|FullyQualifiedName~BaseConfigPolicy|FullyQualifiedName~ConfigSchema|FullyQualifiedName~MachineCapabilities|FullyQualifiedName~CheckFold|FullyQualifiedName~TextCompletion"; npm test --prefix src/Capataz.Web` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~CompletionImages|FullyQualifiedName~TextCompletion|FullyQualifiedName~OpenAiCompatibleClient|FullyQualifiedName~OpenRouterClient|FullyQualifiedName~Gemini|FullyQualifiedName~FrameNames|FullyQualifiedName~CheckPipeline|FullyQualifiedName~CheckStep|FullyQualifiedName~MotionEngine|FullyQualifiedName~VisualCritic|FullyQualifiedName~Architecture"; npm test --prefix src/Capataz.Web` | correções: 1
- [x] Onda 2: T7 ✓ | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~VisualStep|FullyQualifiedName~CheckStep"` | correções: 0
- [ ] Onda 3: T8 | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests` | correções: 0

## T1
- O que: criar tudo o que a seção Contratos marca "Onda 0". Dobrar `visual.finished` em `JobState.Visual` e mudar `Unverified` como descrito. `RepairKind.VisualFeedback` com braço explícito `"visual_feedback"` em `RepairEngine` (`:66-75`) e `ModelPolicy.TriggerOf`, e título próprio em `RepairPrompt` ("Visual review findings to fix"), nunca o texto de "sem mudanças". `JobTiming`: `Paired("visual", VisualStarted, VisualFinished)`. CLI: `visual.started` em `LiveRenderer.StatusOnly`, `visual.finished` em `Milestones`, linha em `EventRenderer.Describe` (aprovado/reprovado/pulado com o motivo, nº de achados bloqueantes) e textos no catálogo. Opções `VisualCritic` e `VisionModels` com rótulos pt/en e linhas em `docs/config.md`. `ConfigSchema.VisualCriticProviderChoices` (`gemini`, `openrouter`, `codex`, `claude` e os compatíveis, como `CriticProviderChoices`) ligado em `ChoicesFor`; `MachineCapabilities` troca o provider do crítico visual para um disponível, como faz com `Critic`.
- Arquivos: `src/Capataz.Core/Completions/ITextCompletion.cs`, `src/Capataz.Core/Media/MediaModels.cs`, `src/Capataz.Core/Kinds/KindDefinition.cs`, `src/Capataz.Core/Jobs/CheckContracts.cs`, `src/Capataz.Core/Jobs/VisualContracts.cs` (novo), `src/Capataz.Core/Events/JobEvents.cs`, `src/Capataz.Core/Jobs/RepairTypes.cs`, `src/Capataz.Core/Jobs/RepairPrompt.cs`, `src/Capataz.Core/Jobs/RepairEngine.cs`, `src/Capataz.Core/Jobs/ModelPolicy.cs`, `src/Capataz.Core/Jobs/JobState.cs`, `src/Capataz.Core/Options/VisualCriticOptions.cs` (novo), `src/Capataz.Core/Options/ProviderOptions.cs`, `src/Capataz.Core/CapatazOptions.cs`, `src/Capataz.Core/Config/ConfigSchema.cs`, `src/Capataz.Core/Config/MachineCapabilities.cs`, `src/Capataz.Core/Stats/JobTiming.cs`, `src/Capataz.Cli/EventRenderer.cs`, `src/Capataz.Cli/LiveRenderer.cs`, `src/Capataz.Client/I18n/cli-events.pt.json`, `src/Capataz.Client/I18n/cli-events.en.json`, `src/Capataz.Web/src/settings/meta/orquestracao.ts`, `src/Capataz.Web/src/settings/meta/en/orquestracao.ts`, `src/Capataz.Web/src/settings/meta/provedores.ts`, `src/Capataz.Web/src/settings/meta/en/provedores.ts`, `src/Capataz.Web/src/settings/meta/index.ts` (só se o grupo novo exigir), `src/Capataz.Web/src/test/config-fields.json` (só se o teste de cobertura exigir), `docs/config.md`, `tests/Capataz.Tests/VisualFoldTests.cs` (novo)
- Depende de: nada
- Pronto quando: compila; `VisualFoldTests` passa com `A_visual_review_that_could_not_verify_makes_the_job_unverified`, `A_code_job_with_a_test_command_is_still_verified`, `A_visual_feedback_repair_has_its_own_trigger_and_title`; `LiveRendererTests`, `JobTimingTests`, `ArchitectureTests` e os testes de configuração seguem verdes; `npm test` verde.
- Modelo: `src/Capataz.Core/Options/CheckOptions.cs`; como `check.finished` foi dobrado em `JobState.cs:339-345`; `CriticOptions` e suas entradas em `ConfigSchema`/`MachineCapabilities`
- modelo: sonnet | esforço: high

## T2
- O que: imagens nos três providers HTTP. `GeminiCompletion`: `AcceptsImages` verdadeiro; cada imagem vira uma parte `inlineData { mimeType, data (base64) }` depois da parte de texto; modelos `gemma-*` saem da rotação quando há imagem. `OpenRouterCompletion` e `OpenAiCompatibleCompletion`: `AcceptsImages` verdadeiro só com `VisionModels` não vazio; com imagem, o modelo é `request.Model` se estiver em `VisionModels`, senão o primeiro da lista, e só modelos da lista são tentados; `content` vira lista de partes (`{type:"text"}` + `{type:"image_url", image_url:{url:"data:<mime>;base64,..."}}`). Pedido com imagem a provider que não aceita devolve resultado com `NotRun` verdadeiro, sem chamada. As imagens chegam aos clientes por membro novo (com implementação padrão nas interfaces) ou sobrecarga; as assinaturas de `GenerateAsync` e `ChatAsync` não mudam. Sem imagem, o corpo é byte a byte o de hoje.
- Arquivos: `src/Capataz.Core/Completions/HttpCompletions.cs`, `src/Capataz.Core/Workers/GeminiClient.cs`, `src/Capataz.Core/Workers/ChatCompletionsProtocol.cs`, `src/Capataz.Core/Workers/OpenRouterClient.cs`, `src/Capataz.Core/Workers/OpenAiCompatibleClient.cs`, `tests/Capataz.Tests/CompletionImagesHttpTests.cs` (novo)
- Depende de: T1
- Pronto quando: `Gemini_sends_each_image_as_inline_data`, `An_openai_compatible_model_gets_the_image_as_a_data_uri`, `A_provider_without_vision_models_is_skipped_not_called`, `A_request_without_images_builds_the_same_body_as_before` passam, com `HttpMessageHandler` falso.
- Modelo: `tests/Capataz.Tests/OpenAiCompatibleClientTests.cs` (`StubHandler`, `:13-45`) e `Build.GeminiClient` (`tests/Capataz.Tests/Support/Build.cs:475-486`)
- modelo: sonnet | esforço: high

## T3
- O que: imagens nas duas CLIs. `ClaudeCompletion`: `AcceptsImages` verdadeiro; `Arguments` ganha as imagens (parâmetro opcional no fim): com imagem, `--tools Read` no lugar de `--tools ""` e um `--add-dir` com a pasta de cada imagem (sem repetir), e o prompt recebe no fim a lista dos caminhos absolutos com a instrução de lê-los; sem imagem, a lista de argumentos é a de hoje. `CodexCompletion`: `AcceptsImages` verdadeiro; com imagem a chamada vai sempre por `ExecAsync` (nunca o app-server) e `Arguments` ganha `-i <caminho>` por imagem logo depois de `exec` (antes das outras opções, para o `-` final não ser lido como arquivo). Caminho de imagem que não existe: resultado com `NotRun`, sem processo.
- Arquivos: `src/Capataz.Core/Completions/ClaudeCompletion.cs`, `src/Capataz.Core/Completions/CodexCompletion.cs`, `tests/Capataz.Tests/CompletionImagesCliTests.cs` (novo)
- Depende de: T1
- Pronto quando: `Claude_gets_the_folder_and_the_read_tool`, `Claude_without_images_keeps_no_tools`, `Codex_gets_one_image_argument_each_before_the_options`, `Codex_without_images_keeps_its_arguments` passam (testes de argumentos, sem processo); `TextCompletionTests` verde.
- Modelo: `tests/Capataz.Tests/TextCompletionTests.cs:33-48`
- modelo: sonnet | esforço: medium

## T4
- O que: tempo e cena nos stills. Os motores põem `Frames` (`StageFrames` com as amostras e o tamanho da composição) no estágio `stills`; `IMotionEngine.Stages` recebe o que precisar para isso (tamanho da composição) e `KindStageSource` passa do `Timeline`. `FrameNames.Map` (ver Contratos). `CheckPipeline.Collection`: quando o estágio tem `Frames`, lista os arquivos que os globs casam (exponha no `ArtifactCollector` o que for preciso para listar sem guardar), monta o mapa e passa `meta` ao `CollectAsync` com as chaves dos Contratos; sem `Frames`, `meta` nulo como hoje. `CheckStep` devolve os `Stages` da rodada aceita no `CheckStepResult`.
- Arquivos: `src/Capataz.Core/Media/FrameNames.cs` (novo), `src/Capataz.Core/Kinds/Engines/IMotionEngine.cs`, `src/Capataz.Core/Kinds/Engines/HyperFramesEngine.cs`, `src/Capataz.Core/Kinds/Engines/RemotionEngine.cs`, `src/Capataz.Core/Kinds/KindStageSource.cs`, `src/Capataz.Core/Jobs/CheckPipeline.cs`, `src/Capataz.Core/Jobs/JobRunner/CheckStep.cs`, `src/Capataz.Core/Artifacts/ArtifactCollector.cs`, `tests/Capataz.Tests/FrameNamesTests.cs` (novo), `tests/Capataz.Tests/CheckPipelineTests.cs`, `tests/Capataz.Tests/CheckStepTests.cs`, `tests/Capataz.Tests/MotionEngineTests.cs`
- Depende de: T1
- Pronto quando: `A_file_named_with_its_frame_number_gets_that_sample`, `Files_without_frame_numbers_are_matched_in_order_only_when_the_count_agrees`, `The_stills_stage_stores_seconds_and_scene_in_the_meta`, `The_accepted_round_comes_back_with_its_stages` passam; `CheckPipelineTests`, `CheckStepTests` e `MotionEngineTests` verdes.
- modelo: sonnet | esforço: high

## T5
- O que: `VisualCritic` e a rubrica. `Choose()`: desligado (`VisualCritic:Enabled`) ou nenhum provider → nulo; tenta `Provider` e depois `FallbackProvider`, ficando com o primeiro registrado, `IsAvailable` e `AcceptsImages`; o modelo é `VisualCritic:Model` ou nulo. `ReviewAsync`: uma chamada com `Images = [folha]`, o schema dos Contratos e `VisualCritic:TimeoutSeconds`; resposta que falha, não é JSON válido ou não tem `approved` → `VisualVerdict` sem `Review` e com o motivo em `Skipped` (nunca aprovação). `BuildPrompt`: o pedido, o `DESIGN.md` (quando há), a rubrica e a lista dos frames da folha na ordem (cena, tempo, motivo), pedindo veredito binário por critério com cena e tempo de evidência. `MotionKind.Definition.VisualRubric`: os seis critérios do plano completo (hierarquia; paleta e tipografia do contrato; composição e respiro; legibilidade contra o fundo real; continuidade entre cenas vizinhas; o conteúdo da cena é o pedido), dizendo que estouro, sobreposição, contraste numérico, tamanho mínimo e tempo ficam com as checagens.
- Arquivos: `src/Capataz.Core/Jobs/VisualCritic.cs` (novo), `src/Capataz.Core/Kinds/MotionKind.cs`, `tests/Capataz.Tests/VisualCriticTests.cs` (novo)
- Depende de: T1
- Pronto quando: `The_first_available_provider_that_takes_images_is_chosen`, `A_provider_without_vision_is_never_chosen`, `The_review_carries_scene_and_time_of_each_finding`, `An_answer_that_is_not_a_review_is_a_skip_not_an_approval` passam, com `ITextCompletion` falso.
- Modelo: `src/Capataz.Core/Jobs/DiffCritic.cs` (`ChooseProvider` `:302-350`, `ParseReview` `:649`) e o `FakeCompletion` de `tests/Capataz.Tests/HedgeTests.cs:176`
- modelo: sonnet | esforço: high

## T6
- O que: achados sobre os keyframes na aba Preview. Tipos `CheckFinding`, `CheckFinished`, `CriticFinding` (com `scene`, `timeSeconds`) e `VisualFinished` em `types.ts`, e `checks?`/`visual?` no estado do job (o servidor já devolve `checks` em `GET /jobs/{id}`; `visual` passa a vir pelo mesmo caminho); `visual.finished` e `check.finished` na lista de eventos que disparam a atualização do job em `store.ts`. Em `previewState.ts`, funções puras: `findingsFor(frame, checks, visual)` junta os achados de checagem e do crítico do mesmo tempo (±0,15 s) e, quando o achado tem cena, da mesma cena, com a origem (`check` | `critic`); `boxOf(finding, meta)` devolve a caixa em fração (0–1) usando `meta.width`/`meta.height`, ou nulo sem caixa ou sem tamanho; `countBySeverity`. Em `PreviewTab.tsx`: selo no keyframe com a contagem por severidade; ao abrir, a caixa desenhada sobre a imagem e a lista ao lado (regra ou critério, mensagem, origem); filtro "só com achado". Textos em `job.previewTab.*`, pt e en.
- Arquivos: `src/Capataz.Web/src/types.ts`, `src/Capataz.Web/src/store.ts`, `src/Capataz.Web/src/panel/previewState.ts`, `src/Capataz.Web/src/panel/PreviewTab.tsx`, `src/Capataz.Web/src/panel/previewState.test.ts`, `src/Capataz.Web/src/i18n/pt/job.ts`, `src/Capataz.Web/src/i18n/en/job.ts`, um arquivo de estilo do painel se a caixa precisar
- Depende de: T1 (só do formato JSON dos Contratos: nomes em camelCase)
- Pronto quando: `findings of the same time and scene are joined with their origin`, `a finding outside the time window is left out`, `a box is a fraction of the composition size` passam em `previewState.test.ts`; `npm test` verde.
- Modelo: `src/Capataz.Web/src/panel/previewState.test.ts:1-31`
- Checagem local: `npx vitest run src/panel/previewState.test.ts` (em `src/Capataz.Web`)
- modelo: sonnet | esforço: medium | skills: frontend-design:frontend-design

## T7
- O que: `VisualStep.RunAsync`. Tipo sem `VisualRubric` (inclui `code`): devolve `accepted` sem gravar nada. Com rubrica: acha os stills da rodada aceita (ids em `accepted.Stages` do estágio `stills` → `artifact.stored` do log → `ArtifactStore.PathOf`, com a amostra lida do `meta`); escolhe `FramePlan.Sheet`-like até `Checks:ContactSheetFrames` (uma por cena enquanto couber) e monta a folha com `ContactSheet.BuildAsync` (rótulo "cena · tempo", lado maior `VisualCritic:MaxImagePx`) numa pasta temporária, guardada como artefato `preview` de estágio `visual` e apagada no fim. Grava `visual.started` e sempre um `visual.finished` depois dele. Sem provider (`Choose()` nulo), sem stills, folha que falhou ou crítica sem revisão: `visual.finished` com o motivo em `Skipped` e `Unverified = true`, commit aceito. Revisão feita: `Unverified = true` também quando a rodada aceita não tem estágio `geometry` aprovado (aprovação só do modelo não verifica). Achado `blocking`: um reparo `RepairKind.VisualFeedback` (`FailureOutputTail` = achados formatados "[critério] cena @ tempo: mensagem", `VerifyCommand` = `job.TestCommand ?? ""`), depois `checks.RunAsync` no commit reparado e o resultado dele é o do passo; sem segunda crítica. Reparo que falha: `CheckStepResult(null, false, "visual review findings could not be repaired", achados)`. Cancelado: `visual.finished` com `Skipped = "cancelled"` e `Cancelled = true`; nada é gravado depois de o método devolver.
- Arquivos: `src/Capataz.Core/Jobs/JobRunner/VisualStep.cs` (novo), `tests/Capataz.Tests/VisualStepTests.cs` (novo)
- Depende de: T4, T5
- Pronto quando: `A_code_job_writes_no_visual_event`, `A_blocking_finding_goes_to_one_repair_and_the_critic_is_not_asked_again`, `With_no_provider_that_takes_images_the_job_ends_unverified`, `Without_a_geometry_stage_an_approval_still_ends_unverified`, `A_cancelled_review_ends_with_its_finished_event_and_nothing_after` passam, com `IVisualCritic`, `ICommandRunner`, `IStageRunner` e `IStageSource` falsos e o reparo por delegate.
- Modelo: `src/Capataz.Core/Jobs/JobRunner/FinalRender.cs` (leitura dos artefatos `:78-100`, reparo e cancelamento) e `tests/Capataz.Tests/FinalRenderTests.cs`
- modelo: sonnet | esforço: high

## T8
- O que: integração. (a) Container: `IVisualCritic`/`VisualCritic`. (b) `JobRunner` recebe `IVisualCritic`, `IKindRegistry` e `ContactSheet` (o que ainda não recebe) e constrói `VisualStep` com o mesmo `CheckStep` e o mesmo delegate de reparo; passa ao `JobFinisher`. (c) `JobFinisher`: depois de `checks.RunAsync` aceitar (`:40-47`) chama `visual.RunAsync(delivery, branch, checkedCommit, ct)`; rejeitado ou cancelado tem o mesmo tratamento do `CheckStep` (descarta o especulativo, `EndAsync`); o commit devolvido segue para a revisão. (d) Fábricas em `Build.cs` (`VisualCritic`, `VisualStep`, construtores alterados, com padrões para os testes existentes). (e) Avisos de "não verificado" seguem funcionando para o caso novo: confira os consumidores de `Unverified` (`McpJobView`, `Reports`, `CliRunner`) e ajuste só se o texto falar apenas de `testCommand`. (f) `docs/jobs.md` (crítico visual, ordem dos passos, quando o job sai não verificado), `docs/architecture.md` (imagens nas completions) e `docs/config.md` se faltar algo.
- Arquivos: `src/Capataz.Server/ServiceCollectionExtensions.Jobs.cs`, `src/Capataz.Server/ServiceCollectionExtensions.cs` (só se preciso), `src/Capataz.Core/Jobs/JobRunner.cs`, `src/Capataz.Core/Jobs/JobRunner/JobFinisher.cs`, `src/Capataz.Core/Jobs/JobRunner/RaceFinisher.cs` (só se o construtor do `JobFinisher` exigir), `src/Capataz.Server/McpJobView.cs`, `src/Capataz.Core/Stats/Reports.cs`, `src/Capataz.Cli/CliRunner.cs`, `src/Capataz.Client/I18n/*.{pt,en}.json` (só para o texto de não verificado), `tests/Capataz.Tests/Support/Build.cs`, `tests/Capataz.Tests/JobFinisherVisualTests.cs` (novo), `docs/jobs.md`, `docs/architecture.md`, `docs/config.md`
- Depende de: T7
- Pronto quando: `A_code_job_finishes_with_no_visual_event` e `The_visual_step_runs_after_the_checks_and_before_the_review` passam; `ConstructorDependencyTests` e `ArchitectureTests` verdes; a suíte inteira passa.
- Modelo: `tests/Capataz.Tests/JobFinisherChecksTests.cs`
- modelo: sonnet | esforço: high

## Bloqueios
(vazio)
