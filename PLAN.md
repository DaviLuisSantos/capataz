# Plano: tipo de entrega e artefatos (Fases 0–1)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: generalista-kind-artefatos | Criado: 2026-12-22 | Limite de turnos: 30
Verificação final: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests; npm test --prefix src/Capataz.Web`
Sujos antes: `docs/superpowers/plans/2026-12-22-agente-generalista-motion.md` (não rastreado)

Regras de todas as tarefas (do CLAUDE.md): texto visível só no catálogo, nos dois idiomas; campo novo em record de evento ou de pedido entra **no fim**, opcional; nomes de evento são definitivos; teste chama a classe direto, sem servidor/git/processo quando dá, sem `Sleep`; `wwwroot/*` e `src/Capataz.Web/index.html` em LF; `kind` ausente ou `code` não muda comportamento nenhum.

## Contratos

Existentes (conferidos no fonte):
- `CreateJobRequest` — `src/Capataz.Core/Contracts/JobContracts.cs:41-74`; último parâmetro hoje: `JobOrigin? Origin = null`.
- `JobCreated` — `src/Capataz.Core/Events/JobEvents.cs:92-128`; último parâmetro hoje: `bool ReviewOff = false`.
- `JobEventTypes` — `src/Capataz.Core/Events/JobEvents.cs:7-90` (constantes `string`).
- `JobSummary` — `src/Capataz.Core/Api/ApiModels.cs:6-33`; último parâmetro hoje: `bool WaitingApproval = false`.
- `RepoConfig` — `src/Capataz.Core/Config/RepoConfig.cs:6-16`; último parâmetro hoje: `IReadOnlyList<string>? CopyDirectories = null`.
- `DataPaths` — `src/Capataz.Core/Options/DataPaths.cs` (namespace `Capataz.Core`); propriedades `=> Path.Combine(Root, "...")`.
- `Verifier.VerifyAsync(string repo, string commit, string verifyPath, string command, TimeSpan timeout, Func<OutputLine, ValueTask> onOutput, CancellationToken cancellationToken, TestOverlay? overlay = null)` — `src/Capataz.Core/Verification/Verifier.cs:88-97`, delega a `RunAsync(...)`.
- `PanelTab` e `panelTabs(i)` — `src/Capataz.Web/src/panel.ts:6,31`.

Novos (criados na Onda 0, salvo indicação):

```csharp
// src/Capataz.Core/Contracts/JobKinds.cs  (namespace Capataz.Core.Contracts)
public static class JobKinds {
    public const string Code = "code", Motion = "motion", Document = "document";
    public static bool IsKnown(string? kind);          // null/vazio = true (vale code)
    public static string Normalize(string? kind);      // null/vazio -> "code"; minúsculas
}

// CreateJobRequest: + string? Kind = null            (último)
// JobCreated:       + string? Kind = null            (último; gravado null quando code)
// JobSummary:       + string Kind = "code", int Artifacts = 0   (últimos)
// RepoConfig:       + string? Kind = null, string? Engine = null, IReadOnlyList<RepoOutput>? Outputs = null
public sealed record RepoOutput(string Glob, string? Role = null);     // em RepoConfig.cs

// src/Capataz.Core/Events/JobEvents.cs
// JobEventTypes: ArtifactStored = "artifact.stored", ArtifactPruned = "artifact.pruned"
public sealed record ArtifactStored(string Id, string Name, string Role, string Mime, long Size, string Sha256,
    int Version, string? SubtaskId = null, string? Stage = null, IReadOnlyDictionary<string,string>? Meta = null);
public sealed record ArtifactPruned(string Id, string Reason);

// src/Capataz.Core/Artifacts/ArtifactModels.cs  (namespace Capataz.Core.Artifacts)
public static class ArtifactRoles { public const string Final = "final", Preview = "preview", Intermediate = "intermediate"; }

// JobState (src/Capataz.Core/Jobs/JobState.cs): + string Kind (padrão "code");
//   + IReadOnlyList<ArtifactStored> Artifacts (todas as versões vivas, em ordem de gravação; artifact.pruned remove pelo Id)

// src/Capataz.Core/Kinds/KindDefinition.cs  (namespace Capataz.Core.Kinds)
public sealed record OutputSpec(string Glob, string Role);
public sealed record CheckStage(string Id, string Command, string When, string Parse = "exit",
    IReadOnlyList<string>? Collect = null, int? TimeoutSeconds = null, bool Blocking = true);
public sealed record KindDefinition(string Name, string? LeadRules, string? WorkerRules,
    IReadOnlyList<string> ContractFiles, IReadOnlyList<OutputSpec> Outputs, IReadOnlyList<CheckStage> Checks,
    string? VisualRubric, bool RequiresContract = false);
public interface IKindRegistry { KindDefinition Resolve(string kind, RepoConfig? repo); }

// src/Capataz.Core/Options/ArtifactOptions.cs  (namespace Capataz.Core) — CapatazOptions.Artifacts
public sealed class ArtifactOptions {
    public int MaxFileMb { get; set; } = 500;  public int MaxJobMb { get; set; } = 2048;  public int MaxTotalGb { get; set; } = 20;
    public int KeepIntermediateDays { get; set; } = 7;  public int KeepPreviewDays { get; set; } = 30;  public int KeepFinalDays { get; set; } = 0; // 0 = sempre
}
// DataPaths: + public string ArtifactsDirectory => Path.Combine(Root, "artifacts");
```

Criados nas ondas seguintes (assinatura fixa, para as tarefas que os consomem):

```csharp
// Onda 1 (T3) — src/Capataz.Core/Kinds/KindRegistry.cs
public sealed class KindRegistry : IKindRegistry   // construtor sem dependências

// Onda 1 (T4) — src/Capataz.Core/Artifacts/ArtifactStore.cs
public sealed class ArtifactStore(DataPaths paths, IEventStore store, IOptions<CapatazOptions> options) {
    public Task<ArtifactStored?> StoreAsync(string jobId, string sourcePath, string name, string role,
        string? subtaskId, string? stage, IReadOnlyDictionary<string,string>? meta, CancellationToken ct);
    public string? PathOf(string sha256);                    // null se o blob não existe
    public Task PruneAsync(string jobId, ArtifactStored artifact, string reason, CancellationToken ct);
}
// src/Capataz.Core/Artifacts/MimeSniffer.cs
public static class MimeSniffer { public static string Detect(ReadOnlySpan<byte> head, string name); }

// Onda 1 (T5) — src/Capataz.Core/Artifacts/ArtifactCollector.cs
public sealed class ArtifactCollector(ArtifactStore store) {
    public Task<IReadOnlyList<ArtifactStored>> CollectAsync(string jobId, string root, IReadOnlyList<OutputSpec> outputs,
        string? subtaskId, string? stage, CancellationToken ct);
}
// Verifier.VerifyAsync: + Func<string, CancellationToken, Task>? afterRun = null   (último; recebe o caminho da worktree)

// Onda 2 (T8) — src/Capataz.Core/Artifacts/ArtifactReaper.cs
public sealed class ArtifactReaper(ArtifactStore store, IEventStore events, DataPaths paths, IOptions<CapatazOptions> options, TimeProvider time) {
    public Task<int> SweepAsync(CancellationToken ct);       // devolve quantos artefatos removeu
}
```

HTTP (Onda 3, T7):
- `GET /jobs/{id}/artifacts` → `[{ id, name, role, mime, size, version, stage, subtaskId, meta }]` (última versão de cada nome primeiro; `?all=true` traz todas).
- `GET /artifacts/{id}` → conteúdo. Sempre `X-Content-Type-Options: nosniff` e `Content-Security-Policy: sandbox`. `inline` só para `image/png`, `image/jpeg`, `image/webp`, `video/mp4`, `video/webm`, `application/pdf`, `audio/wav`, `audio/mpeg`; o resto `attachment`. Range ligado.

Blobs: `<ArtifactsDirectory>/blobs/<2 primeiros hex>/<sha256>`, escritos em temporário e movidos.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~JobKindFold"` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~JobKind|FullyQualifiedName~KindRegistry|FullyQualifiedName~Artifact|FullyQualifiedName~VerifierWarmPool|FullyQualifiedName~JobAccept"; npm test --prefix src/Capataz.Web` | correções: 0
- [x] Onda 2: T8 ✓, T9 ✓ | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~Artifact|FullyQualifiedName~Cli|FullyQualifiedName~Mcp"` | correções: 1
- [ ] Onda 3: T7, T10 | verificação: `dotnet build Capataz.sln --nologo; dotnet test tests/Capataz.Tests` | correções: 0

## T1
- O que: criar todos os tipos e campos da seção Contratos marcados "Onda 0" e dobrar os eventos novos no estado. `JobCreated.Kind` nulo ou ausente dobra para `"code"`. `artifact.stored` acrescenta a `JobState.Artifacts`; `artifact.pruned` remove pelo `Id`. `JobSummary.Kind` e `JobSummary.Artifacts` (contagem de nomes distintos) preenchidos onde o resumo é montado. Opção `Artifacts` com entrada no schema, rótulos pt/en e linha em `docs/config.md`. Não ler `Kind` em nenhuma decisão ainda.
- Arquivos: `src/Capataz.Core/Contracts/JobKinds.cs` (novo), `src/Capataz.Core/Contracts/JobContracts.cs`, `src/Capataz.Core/Events/JobEvents.cs`, `src/Capataz.Core/Jobs/JobState.cs`, `src/Capataz.Core/Api/ApiModels.cs` e o arquivo onde `new JobSummary(` é chamado, `src/Capataz.Core/Config/RepoConfig.cs`, `src/Capataz.Core/Kinds/KindDefinition.cs` (novo), `src/Capataz.Core/Artifacts/ArtifactModels.cs` (novo), `src/Capataz.Core/Options/ArtifactOptions.cs` (novo), `src/Capataz.Core/Options/DataPaths.cs`, `src/Capataz.Core/CapatazOptions.cs`, `src/Capataz.Core/Config/ConfigSchema.cs`, `src/Capataz.Web/src/settings/meta/sistema.ts`, `src/Capataz.Web/src/settings/meta/en/sistema.ts`, `docs/config.md`, `tests/Capataz.Tests/JobKindFoldTests.cs` (novo)
- Depende de: nada
- Pronto quando: a solução compila; `JobKindFoldTests` passa com `A_job_created_without_kind_folds_to_code`, `Stored_artifacts_are_listed_and_a_pruned_one_leaves`, `Normalize_maps_empty_to_code_and_unknown_is_not_known`; `BaseConfigPolicyTests` e os testes de `ConfigSchema` existentes seguem verdes.
- Modelo: `src/Capataz.Core/Options/QualityOptions.cs` (classe de opções) e a seção `Critic` em `ConfigSchema.cs`
- modelo: sonnet | esforço: medium

## T2
- O que: validar e resolver o `kind` do pedido. Valor desconhecido é erro no campo `kind`. Precedência: pedido → job continuado (`previous.Kind`) → `.capataz.json` (`RepoConfig.Kind`) → `code`. Chat ou pergunta com `kind` diferente de `code` é erro. O valor resolvido vai no `JobCreated.Kind` (nulo quando `code`).
- Arquivos: `src/Capataz.Core/Jobs/JobService/JobRequestValidator.cs` (e o record `ValidatedRequest`, no arquivo onde estiver), `src/Capataz.Core/Jobs/JobService/JobPreparer.cs`, `tests/Capataz.Tests/JobKindRequestTests.cs` (novo)
- Depende de: T1
- Pronto quando: `Unknown_kind_is_rejected`, `Kind_comes_from_the_request_then_the_thread_then_the_repo_config`, `A_chat_or_a_question_cannot_carry_a_kind_other_than_code` passam; `JobAcceptTests` segue verde.
- Modelo: `tests/Capataz.Tests/JobAcceptTests.cs`
- modelo: sonnet | esforço: medium

## T3
- O que: `KindRegistry` e o tipo embutido `code`. `Resolve("code", ...)` devolve tudo vazio (`LeadRules`/`WorkerRules`/`VisualRubric` nulos, listas vazias). Para qualquer tipo, `RepoConfig.Outputs` presentes substituem `Outputs` (papel padrão `final`). Glob que sai da raiz (`..`, absoluto, com `:`) lança `InvalidDataException` com o glob na mensagem. `motion` e `document` devolvem por ora uma definição só com o nome e as saídas do `.capataz.json` (as fases seguintes preenchem o resto).
- Arquivos: `src/Capataz.Core/Kinds/KindRegistry.cs` (novo), `src/Capataz.Core/Kinds/CodeKind.cs` (novo), `tests/Capataz.Tests/KindRegistryTests.cs` (novo)
- Depende de: T1
- Pronto quando: `Code_kind_has_no_rules_no_outputs_and_no_checks`, `Repo_config_outputs_replace_the_kind_defaults`, `An_output_glob_that_leaves_the_root_is_rejected` passam.
- modelo: sonnet | esforço: low

## T4
- O que: `ArtifactStore` e `MimeSniffer`. `StoreAsync` calcula o SHA-256, grava o blob uma vez por conteúdo (temporário + `Move`), detecta o tipo pelos primeiros bytes (PNG, JPEG, WebP, GIF, PDF, MP4/MOV, WebM/MKV, WAV, MP3, OGG; o resto `application/octet-stream`, a extensão nunca decide), define `Version` = maior versão do mesmo `Name` no job + 1 (lendo os eventos do job) e grava `artifact.stored` no log do job. Acima de `MaxFileMb`, ou se o job passaria de `MaxJobMb`, devolve nulo e não grava nada. `PruneAsync` grava `artifact.pruned` e apaga o blob só se nenhum outro artefato vivo (de qualquer job) usa o hash. `Id` = GUID sem hífen.
- Arquivos: `src/Capataz.Core/Artifacts/ArtifactStore.cs` (novo), `src/Capataz.Core/Artifacts/MimeSniffer.cs` (novo), `tests/Capataz.Tests/ArtifactStoreTests.cs` (novo)
- Depende de: T1
- Pronto quando: `Two_files_with_the_same_bytes_share_one_blob`, `The_second_store_of_a_name_is_version_2`, `A_file_over_the_limit_is_skipped_and_nothing_is_written`, `Mime_comes_from_the_bytes_not_from_the_extension` passam.
- Modelo: `src/Capataz.Core/Jobs/JobRunner/JobEventLog.cs` (como gravar evento de job) e `src/Capataz.Core/Workspaces/WorkspaceFileStore.cs:108-163` (temporário + `Move`)
- modelo: sonnet | esforço: medium

## T5
- O que: (a) `Verifier.VerifyAsync` ganha `afterRun` e o repassa a `RunAsync`, que o chama com o caminho da worktree depois do comando (tenha passado ou não) e antes de `ResetWorktreeAsync` (pool) ou da remoção da worktree (sem pool); exceção de `afterRun` é engolida e registrada pelo `onOutput`, sem mudar o `VerificationResult`. (b) `ArtifactCollector`: enumera com `Microsoft.Extensions.FileSystemGlobbing`, confere o caminho canônico de cada arquivo contra `root`, pula `ReparsePoint` e chama `ArtifactStore.StoreAsync` com o caminho relativo (barras `/`) como `Name`.
- Arquivos: `src/Capataz.Core/Verification/Verifier.cs`, `src/Capataz.Core/Artifacts/ArtifactCollector.cs` (novo), `src/Capataz.Core/Capataz.Core.csproj` (pacote `Microsoft.Extensions.FileSystemGlobbing`, mesma versão das outras `Microsoft.Extensions.*`), `tests/Capataz.Tests/ArtifactCollectorTests.cs` (novo)
- Depende de: T1 (compila contra a assinatura de `ArtifactStore` da seção Contratos; T4 a cria na mesma onda — se o arquivo ainda não existir ao compilar localmente, não crie um substituto: reporte e siga)
- Pronto quando: `Only_files_matching_a_declared_glob_are_collected`, `A_path_that_resolves_outside_the_root_is_not_collected`, `After_run_is_called_before_the_slot_is_reset` passam; `VerifierWarmPoolTests` segue verde.
- Modelo: `tests/Capataz.Tests/VerifierWarmPoolTests.cs`
- modelo: sonnet | esforço: high

## T6
- O que: web. (a) Aba `preview` no painel lateral: `PanelTab` e `panelTabs` (novo campo `hasArtifacts`), entrada em `TABS`, componente com o final no topo (`<video controls preload="metadata">`, `<img>`, ou `<iframe sandbox>` para PDF, com `src=/artifacts/{id}`), grade dos `preview` em ordem de `meta.seconds`, botão de baixar por item, seletor de versão quando há mais de uma. (b) Estado: carregar `GET /jobs/{id}/artifacts` ao abrir o job e de novo a cada evento `artifact.stored` do `EventSource`; abrir a aba sozinha quando chega o primeiro `final` e o painel está fechado. (c) `kind` no corpo do `POST /jobs`: seletor na caixa de envio, visível só quando a sessão tem pasta, com `code` como padrão (campo omitido). Todo texto no catálogo pt/en.
- Arquivos: `src/Capataz.Web/src/panel.ts`, `src/Capataz.Web/src/panel/SidePanel.tsx`, `src/Capataz.Web/src/panel/PreviewTab.tsx` (novo), `src/Capataz.Web/src/panel/previewState.ts` (novo), `src/Capataz.Web/src/panel/previewState.test.ts` (novo), `src/Capataz.Web/src/store.ts`, `src/Capataz.Web/src/job/MessageActions.tsx`, o componente da caixa de envio (o que monta o corpo passado a `store.ts:1620`), `src/Capataz.Web/src/i18n/pt/shell.ts`, `src/Capataz.Web/src/i18n/en/shell.ts`, `src/Capataz.Web/src/i18n/pt/job.ts`, `src/Capataz.Web/src/i18n/en/job.ts`
- Depende de: T1 (só pelo formato do JSON da seção Contratos)
- Pronto quando: `npm test` passa com: `panelTabs` devolve `preview` só com artefato; `groupArtifacts` separa finais, previews e intermediários e mostra a versão mais nova de cada nome; o corpo do pedido não leva `kind` quando é `code`.
- Modelo: `src/Capataz.Web/src/panel/DocTab.tsx` e `src/Capataz.Web/src/docState.ts`
- Checagem local: `npx tsc --noEmit -p src/Capataz.Web`
- modelo: sonnet | esforço: medium

## T7
- O que: `ArtifactEndpoints` com as duas rotas da seção Contratos e o mapeamento no host. O artefato é achado pelo `Id` nos eventos (job informado na lista; para `GET /artifacts/{id}`, índice em memória `Id → (jobId, ArtifactStored)` montado sob demanda a partir dos eventos `artifact.stored`). Nenhum parâmetro vira caminho: o arquivo servido é sempre `ArtifactStore.PathOf(sha256)`. Cabeçalhos e a lista de tipos `inline` exatamente como nos Contratos; nome do anexo em `filename*=UTF-8''`. Mesma proteção de acesso remoto dos outros `GET`. Separar a decisão de cabeçalhos numa função pura para o teste. Linhas novas em `docs/api.md`.
- Arquivos: `src/Capataz.Server/ArtifactEndpoints.cs` (novo), `src/Capataz.Server/Program.cs` (só a linha de mapeamento), `tests/Capataz.Tests/ArtifactEndpointsTests.cs` (novo), `docs/api.md`
- Depende de: T4
- Pronto quando: `An_svg_is_served_as_an_attachment`, `A_png_is_served_inline`, `Every_response_carries_nosniff_and_the_sandbox_policy`, `An_unknown_id_is_not_found` passam.
- Modelo: `src/Capataz.Server/JobEndpoints.cs:221-230` (`GET /jobs/{id}/diff`)
- modelo: sonnet | esforço: high

## T8
- O que: `ArtifactReaper.SweepAsync`: remove `intermediate` mais velhos que `KeepIntermediateDays`, `preview` mais velhos que `KeepPreviewDays`, `final` mais velhos que `KeepFinalDays` (0 = nunca); todos os artefatos de job com `job.discarded`; e, acima de `MaxTotalGb`, os `preview` mais antigos primeiro, depois os `intermediate`. Cada remoção passa por `ArtifactStore.PruneAsync`. Idade vem do horário do evento `artifact.stored`; relógio pelo `TimeProvider`. Só a classe e o teste: o registro como serviço é da T10.
- Arquivos: `src/Capataz.Core/Artifacts/ArtifactReaper.cs` (novo), `tests/Capataz.Tests/ArtifactReaperTests.cs` (novo)
- Depende de: T4
- Pronto quando: `Intermediates_older_than_the_limit_are_pruned_and_finals_stay`, `A_blob_shared_by_a_live_artifact_is_not_deleted`, `Over_the_total_quota_the_oldest_previews_go_first`, `A_discarded_job_loses_its_artifacts` passam (horários com `UsageEnv.Utc(...)`).
- Modelo: `src/Capataz.Core/Git/WorktreeReaper.cs`
- modelo: sonnet | esforço: medium

## T9
- O que: CLI e MCP. (a) Parâmetro `kind` em `capataz_create_job` e em cada item de `capataz_create_batch`, repassado ao `CreateJobRequest`; `--kind` nos comandos da CLI que criam job. (b) `capataz artifacts <jobId> [--save <pasta>]`: lista nome, papel, tipo e tamanho; `--save` baixa os `final` para a pasta. (c) `CapatazClient`: `ListArtifactsAsync(jobId)` e `DownloadArtifactAsync(id, destino)`. (d) A resposta de `capataz_get_job` ganha a lista de artefatos (nome, papel, tipo, tamanho, id). Textos no catálogo pt/en. Parágrafo em `docs/jobs.md`.
- Arquivos: `src/Capataz.Cli/McpTools.cs`, `src/Capataz.Cli/McpServer.cs`, `src/Capataz.Cli/CliArgs.cs`, `src/Capataz.Cli/CliRunner.cs`, `src/Capataz.Cli/CapatazClient.cs`, `src/Capataz.Cli/Reports.cs`, `src/Capataz.Client/I18n/cli-run.pt.json`, `src/Capataz.Client/I18n/cli-run.en.json`, `src/Capataz.Client/I18n/cli-reports.pt.json`, `src/Capataz.Client/I18n/cli-reports.en.json`, `docs/jobs.md`, um arquivo de teste novo `tests/Capataz.Tests/CliKindAndArtifactsTests.cs`
- Depende de: T1
- Pronto quando: `The_kind_argument_reaches_the_request` (CLI e MCP) e `The_artifacts_report_lists_name_role_type_and_size` passam; os testes existentes de `CliArgs` e do MCP seguem verdes.
- Modelo: o comando `stats` em `src/Capataz.Cli/CliRunner.cs` (`StatsAsync`) e seu relatório em `Reports.cs`
- modelo: sonnet | esforço: medium

## T10
- O que: integração. (a) Registrar no container `IKindRegistry`/`KindRegistry`, `ArtifactStore`, `ArtifactCollector` e `ArtifactReaper`, este com um serviço hospedado que chama `SweepAsync` na partida e a cada 24 h (ao lado do `WorktreeReaper`). (b) `JobVerifier`: quando o tipo resolvido do job (`IKindRegistry.Resolve(job.Kind, RepoConfig.Load(repo))`) declara saídas, passar a `Verifier.VerifyAsync` um `afterRun` que chama `ArtifactCollector.CollectAsync(jobId, worktree, outputs, null, "verify", ct)`; sem saídas, `afterRun` nulo (caminho de hoje). (c) Fábricas em `Build.cs` para as classes novas e para o `JobVerifier` com os parâmetros novos. (d) `ArchitectureTests`: `Kinds` não depende de `Jobs`, `Workers`, `Budget`; `Artifacts` não depende de `Jobs`, `Workers`. (e) `docs/architecture.md` e o Mapa do `CLAUDE.md`: uma linha para `Kinds` e uma para `Artifacts`.
- Arquivos: `src/Capataz.Server/ServiceCollectionExtensions.cs`, `src/Capataz.Core/Jobs/JobVerifier.cs`, `tests/Capataz.Tests/Support/Build.cs`, `tests/Capataz.Tests/ArchitectureTests.cs`, `tests/Capataz.Tests/JobVerifierArtifactsTests.cs` (novo), `docs/architecture.md`, `CLAUDE.md`
- Depende de: T3, T4, T5, T8
- Pronto quando: `A_job_whose_kind_declares_outputs_collects_them_after_the_command` e `A_code_job_passes_no_callback` passam; `ConstructorDependencyTests` e `ArchitectureTests` verdes; a suíte inteira passa.
- modelo: sonnet | esforço: high

## Bloqueios
(vazio)
