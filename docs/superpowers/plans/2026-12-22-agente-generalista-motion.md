# Capataz generalista e vídeo motion — Plano de implementação

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Fazer o Capataz entregar o que não é código (primeiro vídeo motion em HyperFrames e Remotion, depois documentos) com qualidade visual conferida, sem reescrever o motor: tipo de entrega no job, artefatos binários guardados e visíveis, verificação em estágios com checagem determinística antes do crítico visual, contrato de direção de arte antes das cenas, e pasta comum sem git.

**Architecture:** Vinte e seis tarefas em oito fases, cada fase entregável sozinha. O motor (lead, ondas, worktrees, verificação, reparo, crítico, integração) fica como está; o que muda entra por um ponto novo, a **definição do tipo de entrega** (`KindDefinition`), que diz ao motor: que regras o lead recebe, que arquivos formam o contrato, que saídas o job declara, que estágios de checagem rodam e com que rubrica o crítico visual julga. `kind = code` (padrão) reproduz o comportamento de hoje byte a byte.

**Tech Stack:** .NET (C#), xUnit, SQLite (log de eventos), git ≥ 2.38 (a máquina tem 2.51), Node 22 (a máquina tem 22.20), ffmpeg/ffprobe 8.1 (já instalados), HyperFrames 0.10.x (Apache-2.0), Remotion 4.0.x, Preact em `src/Capataz.Web`.

**Spec:** [reports/Capataz como agente generalista e geração de vídeos motion.md](../../../reports/Capataz%20como%20agente%20generalista%20e%20gera%C3%A7%C3%A3o%20de%20v%C3%ADdeos%20motion.md)

## Situação em 28/12/2026

Conferido por leitura do código, dos testes e do `git log`; nenhum build ou teste foi rodado nesta conferência.

| Tarefa | Situação | Evidência |
| :--- | :--- | :--- |
| T0 linha de base | fora de escopo (medição) | não há `docs/M-motion/linha-de-base.md` nem `casos/` |
| T1 `kind` no pedido | feito | `src/Capataz.Core/Contracts/JobKinds.cs`, `src/Capataz.Web/src/Composer.tsx`, `JobKindRequestTests`, `JobKindFoldTests`; `8ba7c40b`, `4c829175` |
| T2 `KindDefinition` e registro | feito | `src/Capataz.Core/Kinds/KindRegistry.cs`, `KindRegistryTests`, regra em `ArchitectureTests` |
| T3 `ArtifactStore` | feito | `src/Capataz.Core/Artifacts/ArtifactStore.cs`, `ArtifactStoreTests`; `4c829175` |
| T4 coleta antes da limpeza | feito | `ArtifactCollector.cs`, `ArtifactCollectorTests`, `JobVerifierArtifactTests`; `03feb930` |
| T5 endpoints de artefato | feito (sem teste de `Range`/206) | `src/Capataz.Server/ArtifactEndpoints.cs`, `ArtifactEndpointsTests`; `634eb5a7` |
| T6 aba Preview | feito | `src/Capataz.Web/src/panel/PreviewTab.tsx`, `previewState.ts`, abertura automática em `store.ts` |
| T7 retenção e cota | feito | `ArtifactReaper.cs`, `ArtifactReaperTests`; `71a047db` |
| T8 `CheckPipeline` | feito | `src/Capataz.Core/Jobs/CheckPipeline.cs`, `CheckPipelineTests`, `CheckStepTests`; `d99956b5` |
| T9 frames e contact sheet | feito | `src/Capataz.Core/Media/FramePlan.cs`, `ContactSheet.cs`, `FramePlanTests`, `ContactSheetTests` |
| T10 render final e mídia | feito | `FinalRender.cs`, `MediaProbe.cs`, `FinalRenderTests`, `MediaProbeTests`; `09377dc0` |
| T11 motores | parcial: código feito; geometria do Remotion não confirmada em projeto real | `Kinds/Engines/`, `remotion-geometry.mjs`, `MotionEngineTests`, `docs/M-motion/remotion-geometria.md`; `27711078`, `03feb930` |
| T12 imagens nas completions | feito | `CompletionImagesHttpTests`, `CompletionImagesCliTests`; `78cdd7f6`, `d90eb347` |
| T13 `VisualCritic` | feito (o crítico passou a olhar de novo depois do reparo) | `VisualCritic.cs`, `VisualStep.cs`, `VisualStepTests`; `055a2da2`, `405ec4df` |
| T14 achados nos keyframes | feito | `previewState.ts` (`findingsFor`, `boxOf`), `previewState.test.ts`, `PreviewTab.tsx`; `d90eb347`, `ddc946eb` |
| T15 regras do tipo nos prompts | feito (as regras entram antes do `EditOnly`, sem substituí-lo) | `LeadPrompt.cs`, `KindPromptTests`; `7005fd4b` |
| T16 contrato primeiro | feito | `src/Capataz.Core/Verification/ContractGuard.cs`, `MotionTemplates.cs`, `ContractPlanValidationTests`, `ContractGuardTests` |
| T17 narração primeiro | feito | `ContractPreparer`, `NarrationTimeline.cs`, `NarrationTimelineTests`, `ContractPreparerTests`; vídeo narrado completo na rodada 3 de `docs/M-generalista/relatorio.md` |
| T18 adotar pasta comum | feito | `src/Capataz.Core/Git/FolderAdoption.cs`, `FolderAdoptionTests`; `96a68613` |
| T19 entrega e arquivos grandes | feito | `WorktreeAssets.cs`, `ArtifactExporter.cs`, `WorktreeAssetsTests`, `ArtifactExporterTests`; `fa0e868a`, `03feb930` |
| T20 comandos por tipo | parcial: só gemini | `CommandPolicy.cs`, `CommandPolicyTests` (`Gemini_refuses_...`, `Claude_arguments_do_not_change_with_a_policy`); o `claude` segue sem comandos (`ClaudeWorker.cs`) |
| T21 MCP em job de mudança | feito | `src/Capataz.Core/Jobs/JobMcp.cs`, `JobMcpTests`, prazo em `McpApprovalBroker.WaitLimit`; `57608539`, `9867de85` |
| T22 anexos binários | feito | `WorkspaceBinaryFilesTests`, `WorkspaceEndpoints.cs` (multipart); `17baa163` |
| T23 tipo `document` | feito | `DocumentKind.cs`, `Engines/DocumentEngines.cs`, `DocumentKindTests`; Marp e Typst em jobs reais (`docs/M-generalista/relatorio.md`) |
| T24 criar projeto, skill, docs | feito | `src/Capataz.Cli/NewProject.cs`, `NewProjectCommandTests`, `docs/kinds.md`, `plugins/capataz/skills/delegate-to-capataz/SKILL.md`; `d0e3dfa2`, `93c7298c` |
| T25 medição final | fora de escopo (medição); existe relatório parcial | `docs/M-motion/relatorio.md`: sem linha de base e um caso só |

## O que a conferência do código mudou em relação ao report

As citações de arquivo do report batem com o fonte. Nove pontos que ele não diz e que decidem o desenho:

1. **"Perfil" já é outra coisa.** `Capataz:Profile` (`Profiles.cs`, `CapatazOptions.cs:10`) vale `auto | multi | claude-only` e escolhe workers. O conceito novo se chama **tipo de entrega** (`kind`): `code`, `motion`, `document`.
2. **Não existe tipo de job.** O "tipo" é dois booleanos (`Question`, `Chat`) e um marcador no texto do prompt: `WorkerPrompts.IsReadOnly` (`IWorker.cs:172`) é lido em `TaskOrchestrator.cs:190, 205, 482`. O `kind` entra como campo de verdade em `CreateJobRequest` → `JobCreated` → `JobState` → `JobSummary`; nada novo é detectado por texto.
3. **Quatro workers já têm shell.** `dsh`, `gemini`, `opencode` e `copilot` estão no catálogo com `Shell: true` (`WorkerCatalog.cs:84-102`). O `run_command` do `GeminiWorker` roda qualquer `pwsh -Command` sem lista de permitidos (`GeminiWorker.cs:708-750`). `EditOnly` é imposto de fato só no `claude` (`--disallowedTools Bash,...`, `ClaudeWorker.cs:42`) e no `codex` (sandbox sem rede). O gap 2 do report é real para o caminho caro e é um **buraco** no barato: a T20 fecha os dois lados com a mesma lista.
4. **Não há tabela de jobs.** O estado é o fold dos eventos (`JobProjection.Fold`); a tabela `events` bloqueia `UPDATE` e `DELETE` por trigger. Artefato vira **evento** (`artifact.stored`) mais blob em disco, sem tabela nova.
5. **O plano não tem "Onda 0".** `PlanSchema` (versão 4) não tem `waves`; os níveis saem de `dependsOn` (`WaveVerifier.Levels`). O contrato de direção de arte é uma **subtarefa da qual todas as outras dependem**, garantido pelo `PlanValidator`, que já acrescenta dependências sozinho.
6. **O `Verifier` reseta o slot depois do comando** (`Verifier.cs:258-274`, ou remove a worktree, `206-214`). A coleta de artefatos é um callback chamado **entre** o comando e o reset (T4), não um passo depois.
7. **`ITextCompletion` é texto puro** (`TextCompletionRequest`, `ITextCompletion.cs:31-41`). O crítico visual precisa de um campo de imagens, opcional e no fim do record (T12).
8. **A verificação e o crítico já correm juntos** (`JobFinisher.cs:30-45`, revisão especulativa descartável). O crítico visual **não** entra nesse paralelo: ele depende dos stills que só existem depois das checagens passarem.
9. **`.capataz.json` já existe** (`RepoConfig.cs`) com `testCommand`, `setupCommand`, `copyFiles` etc. As declarações do projeto (tipo, motor, saídas) entram ali, como campos novos e opcionais.

## O que a pesquisa mudou em relação ao report

| Decisão | Evidência | Efeito no plano |
| :--- | :--- | :--- |
| **Checagem determinística antes do crítico visual** | EcoVid (arXiv 2611.40472, Remotion/HyperFrames/Manim): geometria determinística (sobreposição, oclusão, estouro, contraste) antes de renderizar corta 84% dos tokens e leva defeitos de layout a 2,8%. MotionGraphicsBench (arXiv 2611.10592): programas de verificação concordam com humanos em 93,3%, 4,4 a 12,8 pontos acima de juízes VLM de ponta. "VLMs are blind" (arXiv 2407.06581): 58% de acerto em sobreposição simples. | Três estágios, do mais barato ao mais caro: lint → geometria → **uma** passada de VLM. O VLM nunca é o único portão. |
| **Uma rodada de crítica visual, até três de reparo determinístico** | EcoVid: tirar o teto de uma revisão do contact sheet só aumenta custo. Self-Refine (arXiv 2303.17651): ganho cai a cada rodada. MoVer (arXiv 2502.13372): casos simples convergem em 1 a 2 rodadas; os relativos no espaço levam ~6, sinal de replanejar. | `VisualCritic:MaxRounds = 1`, `Checks:MaxRepairRounds = 3`; estourou, falha com os achados em vez de insistir. |
| **Asserções de movimento escritas por quem não anima** | MoVer: quando o verificador gerado está errado (4,9% dos casos), o laço declara sucesso falso em 75% deles. MotionGraphicsBench: juízes VLM lenientes (recall de rejeição de 61% a 81%). | As asserções (`*.motion.json`) e o contrato são da subtarefa de contrato e ficam protegidos das subtarefas de cena (T16). |
| **Contrato antes do paralelo** | Cognition ("Don't build multi-agents"): subagentes paralelos produziram estilos visuais divergentes. MAST (arXiv 2503.13657): ~44% das falhas multiagente são de especificação. Code2Video (arXiv 2510.01174): tirar o planner é a pior ablação; cenas em paralelo dão 5,6×. | Subtarefa de contrato obrigatória em `motion`; o modelo forte fica no plano, os baratos nas cenas. |
| **Narração primeiro** | EcoVid ("Symbolic TTS Timing Binding"): âncoras de frase ligadas à duração medida eliminam a deriva de áudio. | T17: TTS → tempos por palavra → `timeline.json`; worker nunca calcula frame à mão. |
| **HyperFrames como motor de primeira classe; Remotion suportado** | HyperFrames (Apache-2.0, 0.10.62, Node ≥ 22.19): `lint --json`, `check --json --strict` (estouro, corte, sobreposição, contraste WCAG AA, texto < 28 px, trecho morto > 3 s), `snapshot --review`, sidecar `*.motion.json`, `tts` (Kokoro local, vozes pt-br), `transcribe`. Remotion 4.0.551: `render --frames=0,30,90` (lista de frames num processo só, desde 4.0.502), sem auditoria de layout pronta; licença grátis até 3 pessoas. | Adaptador por motor (T11). No Remotion a geometria é um script próprio (T11, passo marcado como exploração). HyperFrames é pré-1.0: versão fixada e comandos isolados no adaptador. |
| **Amostragem de frames** | `hyperframes snapshot --review`: cada cena em início + 0,3 s e meio, mais ±0,2 s em torno de cada corte. EcoVid: contact sheet de nove frames. Gemini vídeo nativo amostra 1 FPS e perde transição. | `FramePlan` (T9) gera a lista; o crítico recebe imagens, não o vídeo. |
| **Saídas declaradas, não coletadas às cegas** | Google ADK (artefato nomeado, versionado, com MIME), CrewAI (`output_file`), OpenHands (download explícito). Nenhum publica a pasta inteira. OWASP File Upload: nome gerado no servidor, fora do webroot, caminho canônico conferido. | `outputs` por globs no tipo e no `.capataz.json`; blob por SHA-256 (T3); servir só por id (T5). |
| **Lista de comandos é guarda-corpo, não contenção** | Docs do Claude Code: regra `Bash(...)` "isn't a security boundary"; sandbox de Bash não existe no Windows nativo. Meta "Rule of Two": no máximo dois entre entrada não confiável, dado sensível e ação externa. | O padrão do `motion` é **o Capataz rodar as checagens e devolver os achados** ao worker; comando no worker é opcional (T20). MCP em job de mudança exige aprovação do que não é `trusted` (T21). |
| **Pasta sem git por repositório separado** | `git init --separate-git-dir` deixa só um arquivo `.git` na pasta. Windows 10/NTFS não tem cópia por referência (só ReFS 24H2). Cline e Codex relatam lentidão de snapshot com binário grande. | T18: histórico em `<DataDirectory>/folders/`, binário grande fora dos commits. Todo o fluxo de worktree continua igual. |
| **TTS** | OpenAI `tts-1`/`gpt-4o-mini-tts` desligam em 06/01/2027 e `whisper-1` em 26/02/2027. Kokoro-82M é Apache-2.0 e local. | Padrão local (`hyperframes tts` + `transcribe`); nada novo sobre a API da OpenAI. |

Não verificado na pesquisa e tratado como exploração no plano: comportamento exato de `--tools` com `Bash(prefixo:*)` no `claude -p` desta máquina (T20), consentimento de skill do Gemini CLI em modo não interativo (fora do escopo), alvo de loudness de −16 LUFS (convenção; vira aviso, nunca bloqueio).

## Global Constraints

- Texto visível vai no catálogo, nos dois idiomas: CLI/desktop em `src/Capataz.Client/I18n/<área>.{pt,en}.json`; web em `src/Capataz.Web/src/i18n/{pt,en}/`.
- Chaves de configuração, nomes em eventos e tipos gravados no log **não se renomeiam**. Campo novo em record de evento entra no fim, opcional. Os nomes novos deste plano são definitivos: `artifact.stored`, `artifact.pruned`, `check.started`, `check.finished`, `visual.started`, `visual.finished`, `contract.prepared`, `folder.adopted`; `RepairKind.CheckFindings` e `RepairKind.VisualFeedback` (no fim do enum).
- `kind` ausente ou `code` não muda nada: mesmos prompts (inclusive o prefixo estável do lead), mesmos argumentos de worker, mesmos eventos. Cada fase tem um teste que prova isso.
- Opção nova: propriedade em `src/Capataz.Core/Options/`, propriedade em `CapatazOptions`, entrada em `Config/ConfigSchema.cs`, rótulo pt em `settings/meta/<arquivo>.ts` e en em `settings/meta/en/<arquivo>.ts`, linha em `docs/config.md`. Nada em `base.json` com valor igual ao padrão do código (`BaseConfigPolicyTests`).
- Serviço registrado no container é parâmetro obrigatório de construtor (`ConstructorDependencyTests`); testes constroem por `tests/Capataz.Tests/Support/Build.cs`.
- Direção de dependências do Core: `Contracts`, `Events`, `Workers`, `Completions` não dependem de `Jobs`. A pasta nova `Kinds` também não (regra nova em `ArchitectureTests`, T2); `Artifacts` e `Media` não dependem de `Jobs` nem de `Workers`.
- Testes: 1 a 3 por comportamento, chamando a classe direto. Nada de subir Chrome, ffmpeg ou git quando a lógica se testa sem isso: o que chama processo recebe o executor por parâmetro e o teste passa um falso. O que precisa do processo real leva `[Trait("Category", "Slow")]`. Sem `Sleep`/`Delay` fixo; data/hora com `UsageEnv.Utc(...)`.
- Durante a tarefa: `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~<Classe>"`. No fim de cada fase, uma vez: `dotnet build Capataz.sln --nologo` e `dotnet test tests/Capataz.Tests`. Mudou a web: `npm test` em `src/Capataz.Web`. Nunca `-p:AllTests=true`.
- `src/Capataz.Server/wwwroot/*` e `src/Capataz.Web/index.html` usam LF.
- Commit direto na `main`, um por tarefa; toda tarefa termina com o sistema recompilado.
- Política de modelos: gratuitos planejam e executam. O crítico visual usa por padrão o Gemini (camada gratuita); Claude é reserva, nunca o primeiro.
- Caminho que vem do lead, do worker ou do `.capataz.json` é sempre resolvido contra a raiz e recusado se sair dela (`..`, absoluto, link simbólico para fora, `:` no nome).

## Opções novas (todas as tarefas)

| Chave (`Capataz:`) | Padrão | Tarefa |
| :--- | :--- | :--- |
| `Artifacts:MaxFileMb` / `MaxJobMb` / `MaxTotalGb` | `500` / `2048` / `20` | T3, T7 |
| `Artifacts:KeepIntermediateDays` / `KeepPreviewDays` / `KeepFinalDays` | `7` / `30` / `0` (sempre) | T7 |
| `Checks:MaxRepairRounds` | `3` | T8 |
| `Checks:StageTimeoutSeconds` / `RenderTimeoutSeconds` | `300` / `1800` | T8, T10 |
| `Checks:StillScale` / `MaxStills` / `ContactSheetFrames` | `0.5` / `40` / `9` | T9 |
| `Media:FfmpegPath` / `FfprobePath` | `ffmpeg` / `ffprobe` | T9, T10 |
| `Media:MaxFreezeSeconds` / `MaxBlackSeconds` / `LoudnessTargetLufs` | `3` / `1` / `-16` | T10 |
| `VisualCritic:Enabled` / `Provider` / `FallbackProvider` / `Model` | `true` / `gemini` / `claude` / (vazio) | T13 |
| `VisualCritic:MaxRounds` / `MaxImagePx` / `TimeoutSeconds` | `1` / `1568` / `120` | T13 |
| `Kinds:<tipo>:Commands` | lista vazia (o Capataz roda as checagens) | T20 |
| `Kinds:<tipo>:McpServers` | lista vazia | T21 |
| `Workers:CommandPolicy` | `open` (como hoje em `code`); `allowlist` em `motion`/`document` | T20 |
| `PlainFolders:Enabled` / `MaxTrackedFileMb` / `MaxFiles` | `true` / `25` / `20000` | T18 |
| `Workspaces:MaxUploadedBinaryBytes` / `MaxWorkspaceBinaryBytes` | `26214400` / `262144000` | T22 |

## Review Focus

Entradas que mais provavelmente mordem; cada uma tem teste na tarefa dona.

1. **Artefato que executa no navegador.** Um `.svg` ou `.html` produzido pelo worker servido na origem do Capataz roda script com o token da sessão. Só PNG, JPEG, WebP, MP4, WebM, PDF, WAV e MP3 saem `inline`; o resto sai como anexo; toda resposta leva `nosniff` e `Content-Security-Policy: sandbox`. Teste em T5.
2. **Glob de saída que escapa da worktree.** `outputs: ["../../**"]`, caminho absoluto, link simbólico para `C:\Users`: nada fora da worktree é lido, e o que passa do limite de tamanho é pulado com aviso no evento. Teste em T4.
3. **Worker que passa editando o contrato.** Uma subtarefa de cena muda `DESIGN.md`, `timeline.json` ou um `*.motion.json` para a checagem passar: os arquivos de contrato são restaurados da base antes da checagem, como o `TestGuard` faz com testes. Teste em T16.
4. **Crítico visual leniente como único portão.** Com as checagens determinísticas desligadas ou indisponíveis (motor sem auditoria), o job termina `unverified: true`, nunca "aprovado" só pelo VLM. Teste em T13.
5. **Evento depois do terminal.** Crítico visual ou render final terminando depois de `job.failed`/`job.cancelled`: nada é gravado depois do terminal e o processo do render é morto com a árvore. Testes em T10 e T13.
6. **Pasta gigante adotada sem querer.** `repoPath` apontando para `C:\Users\<nome>`, raiz de unidade ou pasta com 300 mil arquivos: recusado antes de qualquer `git add`. Teste em T18.
7. **Render final caro repetido.** O estágio final roda uma vez por commit aceito; reparo depois dele invalida e roda de novo no máximo uma vez. Teste em T10.
8. **MCP com efeito colateral em job sem ninguém olhando.** Ferramenta não `trusted` pede aprovação e, sem resposta no prazo, é negada; o job não fica pendurado. Teste em T21.
9. **Windows.** `sharp` bloqueado pelo Smart App Control (contact sheet do HyperFrames some): o Capataz monta o seu com `ffmpeg tile`. Caminho de worktree acima de 260 caracteres: o coletor usa caminho estendido. `--props` inline do Remotion quebra no shell: sempre arquivo. Testes em T9 e T11.

---

# Fase 0 — Régua e esqueleto

### Task 0: Linha de base de vídeo motion

Sem medida, "melhorou" é opinião. Mede-se o Capataz **como está hoje**.

**Files:**
- Create: `docs/M-motion/linha-de-base.md`, `docs/M-motion/casos/` (três pedidos fixos: `01-titulo-10s.md`, `02-explicativo-30s-narrado.md`, `03-dados-20s.md`, cada um com o texto exato do pedido)

- [ ] **Step 1:** Criar dois projetos de teste fora do repositório (`npx hyperframes init` e um projeto Remotion em branco), cada um com `git init` e `.capataz.json` com `testCommand` de hoje (`npx hyperframes lint` e `npx tsc --noEmit`).
- [ ] **Step 2:** Rodar os três casos em cada motor pelo `capataz_create_job`, com o lead e os workers do roteamento padrão.
- [ ] **Step 3:** Para cada resultado, registrar: tempo total e por fase (`capataz stats --timing`), tokens e custo, e os defeitos contados **à mão sobre o vídeo renderizado** em seis classes: texto fora do quadro, sobreposição, contraste, texto pequeno, trecho parado, áudio fora de sincronia. No HyperFrames, registrar também a saída de `npx hyperframes check --json`.
- [ ] **Step 4:** Escrever a tabela em `linha-de-base.md` com data, commit e versões dos motores. A T25 repete a mesma tabela.

### Task 1: `kind` no pedido, ponta a ponta, sem comportamento

**Files:**
- Modify: `src/Capataz.Core/Contracts/JobContracts.cs` (`CreateJobRequest`), `src/Capataz.Core/Events/JobEvents.cs` (`JobCreated`, fim), `src/Capataz.Core/Jobs/JobState.cs` (estado e fold), `src/Capataz.Core/Api/ApiModels.cs` (`JobSummary`), `src/Capataz.Core/Jobs/JobService/JobRequestValidator.cs`, `src/Capataz.Core/Jobs/JobService/JobPreparer.cs`, `src/Capataz.Core/Config/RepoConfig.cs`, `src/Capataz.Cli/McpTools.cs`, `src/Capataz.Cli/McpServer.cs:273`, `src/Capataz.Cli/CliArgs.cs`, `src/Capataz.Cli/CliRunner.cs`, `src/Capataz.Web/src/store.ts:1620`, `src/Capataz.Web/src/job/MessageActions.tsx:77`, `docs/api.md`, `docs/jobs.md`
- Create: `src/Capataz.Core/Contracts/JobKinds.cs`
- Test: `tests/Capataz.Tests/JobKindRequestTests.cs`

**Interfaces:**
- Produces: `public static class JobKinds { public const string Code = "code", Motion = "motion", Document = "document"; public static bool IsKnown(string? kind); public static string Normalize(string? kind); }`; `CreateJobRequest.Kind` (`string?`); `JobCreated.Kind` (`string?`, último parâmetro); `JobState.Kind`; `JobSummary.Kind`; `RepoConfig.Kind`.
- Precedência: pedido → job continuado (`continuesFrom`) → `.capataz.json` → `code`.

- [x] **Step 1: Teste que falha.** `Unknown_kind_is_rejected` (erro no campo `kind`); `Kind_comes_from_the_request_then_the_thread_then_the_repo_config`; `A_chat_or_a_question_cannot_carry_a_kind_other_than_code`; `A_job_created_without_kind_folds_to_code` (evento antigo, sem o campo).
- [x] **Step 2:** Implementar `JobKinds` e os campos. `JobCreated.Kind` nulo é gravado para `code` (o JSON de jobs `code` não muda).
- [x] **Step 3:** Entradas: parâmetro `kind` em `capataz_create_job` e em cada item de `capataz_create_batch`; `--kind` na CLI; campo no corpo do `POST /jobs`; seletor na caixa de envio da web só quando o workspace tem pasta (rótulos em `i18n/{pt,en}/job.ts`).
- [x] **Step 4:** Rodar os testes da classe e `npm test`. Commit.

### Task 2: `KindDefinition` e o registro de tipos

**Files:**
- Create: `src/Capataz.Core/Kinds/KindDefinition.cs`, `src/Capataz.Core/Kinds/KindRegistry.cs`, `src/Capataz.Core/Kinds/CodeKind.cs`, `src/Capataz.Core/Options/KindOptions.cs`
- Modify: `src/Capataz.Core/CapatazOptions.cs` (`Kinds`), `src/Capataz.Core/Config/RepoConfig.cs` (`Engine`, `Outputs`, `Contract`, `Checks`), `src/Capataz.Server/ServiceCollectionExtensions.cs`, `tests/Capataz.Tests/ArchitectureTests.cs`, `tests/Capataz.Tests/Support/Build.cs`
- Test: `tests/Capataz.Tests/KindRegistryTests.cs`

**Interfaces:**

```csharp
public sealed record KindDefinition(
    string Name,
    string? LeadRules,                         // texto acrescentado ao JobPart do lead; null em code
    string? WorkerRules,                       // substitui WorkerPrompts.EditOnly no prompt da subtarefa; null = EditOnly
    IReadOnlyList<string> ContractFiles,       // globs; vazio = sem subtarefa de contrato
    IReadOnlyList<OutputSpec> Outputs,         // o que o job entrega
    IReadOnlyList<CheckStage> Checks,          // estágios em ordem
    string? VisualRubric,                      // null = sem crítico visual
    bool RequiresContract = false);

public sealed record OutputSpec(string Glob, string Role);            // Role: final | preview | intermediate
public sealed record CheckStage(
    string Id, string Command, string When,                            // When: subtask | integration | final
    string Parse = "exit",                                             // exit | findings-json
    IReadOnlyList<string>? Collect = null, int? TimeoutSeconds = null, bool Blocking = true);

public interface IKindRegistry { KindDefinition Resolve(string kind, RepoConfig? repo, string repoRoot); }
```

`Resolve` junta, nesta ordem: o tipo embutido, o motor detectado (T11) e o que o `.capataz.json` declara (`outputs`, `contract`, `checks` substituem os do tipo quando presentes).

- [x] **Step 1: Teste que falha.** `Code_kind_has_no_rules_no_outputs_and_no_checks`; `Repo_config_outputs_replace_the_kind_defaults`; `An_output_glob_that_leaves_the_root_is_rejected` (`../x`, `C:\x`, `/x`).
- [x] **Step 2:** Implementar os records, `CodeKind` (tudo vazio) e o registro. Regra em `ArchitectureTests`: `Kinds` não depende de `Jobs`, `Workers`, `Budget`.
- [x] **Step 3:** `Build.KindRegistry()` no suporte de testes. Rodar a classe e `ArchitectureTests`. Commit.

---

# Fase 1 — Artefatos

### Task 3: `ArtifactStore`

**Files:**
- Create: `src/Capataz.Core/Artifacts/ArtifactStore.cs`, `src/Capataz.Core/Artifacts/ArtifactModels.cs`, `src/Capataz.Core/Artifacts/MimeSniffer.cs`, `src/Capataz.Core/Options/ArtifactOptions.cs`
- Modify: `src/Capataz.Core/Options/DataPaths.cs` (`ArtifactsDirectory`), `src/Capataz.Core/Events/JobEvents.cs` (`artifact.stored`, `artifact.pruned`), `src/Capataz.Core/Jobs/JobState.cs` (lista no estado), `src/Capataz.Core/CapatazOptions.cs`, `ConfigSchema.cs`, `settings/meta/sistema.ts` + `en/`, `docs/config.md`
- Test: `tests/Capataz.Tests/ArtifactStoreTests.cs`

**Interfaces:**
- `<DataDirectory>/artifacts/blobs/<aa>/<sha256>`: um arquivo por conteúdo, escrito em temporário e movido.
- `public sealed record ArtifactStored(string Id, string Name, string Role, string Mime, long Size, string Sha256, int Version, string? SubtaskId = null, string? Stage = null, IReadOnlyDictionary<string,string>? Meta = null);` — `Id` é gerado no servidor (GUID sem hífen); `Name` é o caminho relativo declarado; `Version` cresce por `(job, Name)`.
- `Task<ArtifactStored?> StoreAsync(string jobId, string sourcePath, string name, string role, string? subtaskId, string? stage, IReadOnlyDictionary<string,string>? meta, CancellationToken ct)` — devolve nulo (com aviso) quando passa de `MaxFileMb` ou de `MaxJobMb`.
- `Stream? Open(ArtifactStored artifact)`; `string? PathOf(ArtifactStored artifact)`.
- `MimeSniffer.Detect(Stream head, string name)`: pelos primeiros bytes (PNG, JPEG, WebP, GIF, PDF, MP4/MOV `ftyp`, WebM/MKV, WAV, MP3, OGG); o que não reconhece é `application/octet-stream`. A extensão nunca decide sozinha.

- [x] **Step 1: Teste que falha.** `Two_files_with_the_same_bytes_share_one_blob`; `The_second_store_of_a_name_is_version_2`; `A_file_over_the_limit_is_skipped_and_nothing_is_written`; `Mime_comes_from_the_bytes_not_from_the_extension` (um `.png` com conteúdo HTML vira `octet-stream`).
- [x] **Step 2:** Implementar. O fold de `artifact.stored` mantém `JobState.Artifacts` (última versão por nome, mais o histórico); `artifact.pruned` marca a entrada como removida.
- [x] **Step 3:** Rodar a classe. Commit.

### Task 4: Coleta entre o comando e a limpeza

**Files:**
- Create: `src/Capataz.Core/Artifacts/ArtifactCollector.cs`
- Modify: `src/Capataz.Core/Verification/Verifier.cs` (`VerifyAsync`), `src/Capataz.Core/Jobs/JobVerifier.cs`
- Test: `tests/Capataz.Tests/ArtifactCollectorTests.cs`

**Interfaces:**
- `Verifier.VerifyAsync(..., Func<string, CancellationToken, Task>? afterRun = null)`: chamado com o caminho da worktree depois do comando (passe ou não) e **antes** de `ResetWorktreeAsync` ou da remoção; exceção dele é registrada e não muda o resultado da verificação.
- `ArtifactCollector.CollectAsync(string jobId, string root, IReadOnlyList<OutputSpec> outputs, string? subtaskId, string? stage, CancellationToken ct) → IReadOnlyList<ArtifactStored>`.

- [x] **Step 1: Teste que falha.** `Only_files_matching_a_declared_glob_are_collected`; `A_link_that_points_outside_the_root_is_not_followed`; `After_run_is_called_before_the_slot_is_reset` (executor falso que grava a ordem das chamadas).
- [x] **Step 2:** Implementar o coletor: enumeração com `Microsoft.Extensions.FileSystemGlobbing` (pacote novo em `Capataz.Core.csproj`; o projeto ainda não o referencia), caminho canônico conferido contra a raiz, `ReparsePoint` pulado, prefixo `\\?\` para caminhos longos no Windows.
- [x] **Step 3:** Passar o callback pelo `JobVerifier` quando o tipo declara saídas. Com `kind = code` o parâmetro é nulo. Rodar a classe e `VerifierWarmPoolTests`. Commit.

### Task 5: Endpoints de artefato

**Files:**
- Create: `src/Capataz.Server/ArtifactEndpoints.cs`
- Modify: `src/Capataz.Server/Program.cs` (mapear), `src/Capataz.Cli/CapatazClient.cs`, `src/Capataz.Cli/CliArgs.cs`, `src/Capataz.Cli/CliRunner.cs` (`capataz artifacts <jobId> [--save <pasta>]`), `src/Capataz.Cli/McpTools.cs` (lista em `capataz_get_job`), `src/Capataz.Client/I18n/cli-reports.{pt,en}.json`, `docs/api.md`
- Test: `tests/Capataz.Tests/ArtifactEndpointsTests.cs`

**Interfaces:**
- `GET /jobs/{id}/artifacts` → `[{ id, name, role, mime, size, version, stage, subtaskId, meta }]`.
- `GET /artifacts/{id}` → o conteúdo. Cabeçalhos sempre: `X-Content-Type-Options: nosniff`, `Content-Security-Policy: sandbox`, `Cache-Control: private, max-age=31536000, immutable`. `Content-Disposition: inline` só para `image/png`, `image/jpeg`, `image/webp`, `video/mp4`, `video/webm`, `application/pdf`, `audio/wav`, `audio/mpeg`; o resto `attachment; filename*=UTF-8''<nome>`. Vídeo e áudio com `enableRangeProcessing: true`.
- O id é a única chave: nenhum parâmetro vira caminho. A mesma proteção de acesso remoto dos outros `GET`.

- [ ] **Step 1: Teste que falha.** `An_svg_is_served_as_an_attachment`; `A_video_answers_a_range_request_with_206`; `An_unknown_id_is_404`; `Every_response_carries_nosniff_and_the_sandbox_policy`. (falta só o teste de Range/206; os outros existem)
- [x] **Step 2:** Implementar endpoints, cliente e o comando da CLI (`--save` copia os finais para a pasta dada).
- [x] **Step 3:** Rodar a classe. Commit.

### Task 6: Aba Preview na web

**Files:**
- Create: `src/Capataz.Web/src/panel/PreviewTab.tsx`, `src/Capataz.Web/src/panel/previewState.ts`, `src/Capataz.Web/src/panel/PreviewTab.test.ts`
- Modify: `src/Capataz.Web/src/panel.ts` (`PanelTab`, `panelTabs` com `hasArtifacts`), `src/Capataz.Web/src/panel/SidePanel.tsx` (`TABS`), `src/Capataz.Web/src/store.ts` (carregar `/jobs/{id}/artifacts`; recarregar em `artifact.stored` do `EventSource`), `src/Capataz.Web/src/i18n/{pt,en}/shell.ts`

- [x] **Step 1: Teste que falha** (`npm test`): `panelTabs` devolve `preview` só com artefato; `groupArtifacts` separa finais, keyframes (por cena, em ordem de tempo) e intermediários; a versão mais nova de um nome é a mostrada.
- [x] **Step 2:** Implementar: no topo, o final (`<video controls preload="metadata">`, `<img>`, ou `<iframe sandbox>` para PDF); abaixo, a grade de keyframes com rótulo de cena e tempo; clique abre em tamanho cheio; botão de baixar em cada item; seletor de versão quando há mais de uma rodada.
- [x] **Step 3:** A aba abre sozinha quando o primeiro artefato final de um job chega e o painel está fechado. Rodar `npm test`. Commit.

### Task 7: Retenção e cota

**Files:**
- Create: `src/Capataz.Core/Artifacts/ArtifactReaper.cs`
- Modify: `src/Capataz.Server/ServiceCollectionExtensions.cs` (serviço hospedado, ao lado do `WorktreeReaper`), `src/Capataz.Core/Jobs/JobService.cs` (descartar job libera seus artefatos)
- Test: `tests/Capataz.Tests/ArtifactReaperTests.cs`

- [x] **Step 1: Teste que falha.** `Intermediates_older_than_the_limit_are_pruned_and_finals_stay`; `A_blob_shared_by_a_live_artifact_is_not_deleted`; `Over_the_total_quota_the_oldest_previews_go_first`; `A_discarded_job_loses_its_artifacts`.
- [x] **Step 2:** Implementar: uma varredura na partida e uma por dia; cada remoção grava `artifact.pruned`; o blob só sai quando nenhum artefato vivo aponta para o hash.
- [x] **Step 3:** Rodar a classe. Fim da Fase 1: build e suíte completa. Commit.

---

# Fase 2 — Verificação em estágios

### Task 8: `CheckPipeline`

**Files:**
- Create: `src/Capataz.Core/Jobs/CheckPipeline.cs`, `src/Capataz.Core/Jobs/CheckFindings.cs`, `src/Capataz.Core/Options/CheckOptions.cs`
- Modify: `src/Capataz.Core/Events/JobEvents.cs` (`check.started`, `check.finished`), `src/Capataz.Core/Jobs/RepairTypes.cs` (`CheckFindings` no fim), `src/Capataz.Core/Jobs/RepairPrompt.cs`, `src/Capataz.Core/Jobs/JobRunner/IntegrationVerifier.cs`, `src/Capataz.Core/Orchestration/TaskOrchestrator.cs` (estágios `subtask` no lugar do `checkCommand`), `src/Capataz.Core/Jobs/JobState.cs`, `src/Capataz.Core/Stats/JobTiming.cs` (fase `check`)
- Test: `tests/Capataz.Tests/CheckPipelineTests.cs`, `tests/Capataz.Tests/CheckFindingsTests.cs`

**Interfaces:**

```csharp
public sealed record CheckFinding(
    string Severity,          // blocking | warning | note
    string Rule,              // ex.: overflow, contrast, text_below_floor
    string Message,
    string? File = null, string? Selector = null, double? TimeSeconds = null,
    int? X = null, int? Y = null, int? Width = null, int? Height = null);

public sealed record CheckStarted(string Stage, string Command, string Commit);
public sealed record CheckFinished(string Stage, bool Passed, int ExitCode, bool TimedOut, long ElapsedMs,
    IReadOnlyList<CheckFinding> Findings, IReadOnlyList<string> OutputTail, IReadOnlyList<string>? Artifacts = null);
```

- `CheckFindings.Parse(string stdout)`: aceita `{"findings":[...]}`, uma lista na raiz, ou uma linha JSON por achado; campo desconhecido é ignorado; severidade fora do conjunto vira `note`; saída que não é JSON vira um achado `blocking` com a cauda do texto.
- `CheckPipeline.RunAsync(job, kind, when, commit, ct)`: roda os estágios de `when` em ordem, para no primeiro bloqueante que falha, grava os dois eventos por estágio e coleta `Collect` pelo callback da T4.
- Laço em `IntegrationVerifier`: estágios `integration` → se há achado `blocking`, `RepairKind.CheckFindings` com os achados formatados (`[regra] seletor @ 3,2s: mensagem`) → de novo, até `Checks:MaxRepairRounds`. Estourou: `job.failed` com os achados da última rodada. O `testCommand` do job, quando existe, continua rodando antes, como hoje.

- [x] **Step 1: Teste que falha.** `Stages_run_in_order_and_stop_at_the_first_blocking_failure`; `A_warning_does_not_fail_the_stage`; `Findings_json_is_parsed_from_three_shapes`; `After_the_round_limit_the_job_fails_with_the_last_findings`; `A_code_job_runs_no_stage_and_writes_no_check_event`.
- [x] **Step 2:** Implementar o parser e o pipeline com o executor de comando injetado.
- [x] **Step 3:** Ligar em `IntegrationVerifier` e, para `When = subtask`, em `TaskOrchestrator.DeliverAsync` no lugar do `checkCommand` (a falha volta ao worker pelo reparo quente já existente, `task.warm_repair`).
- [x] **Step 4:** Rodar as duas classes e `JobTimingTests`. Commit.

### Task 9: Plano de frames, stills e contact sheet

**Files:**
- Create: `src/Capataz.Core/Media/Timeline.cs`, `src/Capataz.Core/Media/FramePlan.cs`, `src/Capataz.Core/Media/ContactSheet.cs`, `src/Capataz.Core/Options/MediaOptions.cs`
- Test: `tests/Capataz.Tests/FramePlanTests.cs`, `tests/Capataz.Tests/ContactSheetTests.cs` (Slow)

**Interfaces:**
- `timeline.json` (arquivo de contrato): `{ "fps": 30, "width": 1920, "height": 1080, "scenes": [{ "id": "intro", "start": 0.0, "duration": 4.2, "anchor": "s1" }] }`. `Timeline.Load(path)` valida: cenas em ordem, sem buraco nem sobreposição, fps e tamanho positivos.
- `FramePlan.For(Timeline t, int maxStills) → IReadOnlyList<FrameSample>` com `FrameSample(int Frame, double Seconds, string SceneId, string Reason)`. Por cena: início + 0,3 s, meio, último frame; em cada corte: −0,2 s e +0,2 s; mais o frame 0 e o último do vídeo. Duplicados caem; acima de `maxStills`, saem primeiro os de corte, depois os de meio.
- `FramePlan.Sheet(samples, n)`: `n` frames espalhados (um por cena enquanto couber, depois os cortes).
- `ContactSheet.BuildAsync(IReadOnlyList<string> images, string output, int columns, int maxPx, ct)`: `ffmpeg` com `scale` e `tile`, e o rótulo (cena e tempo) queimado com `drawtext`. Sem `sharp`.

- [x] **Step 1: Teste que falha.** `Each_scene_gets_start_middle_and_end`; `Each_cut_gets_a_frame_on_both_sides`; `Over_the_limit_cut_frames_go_first`; `A_timeline_with_overlapping_scenes_is_rejected`; (Slow) `A_sheet_of_nine_images_is_one_image_three_by_three`.
- [x] **Step 2:** Implementar. Os stills e a folha são coletados como `preview`, com `Meta` `scene`, `seconds`, `frame`, `reason`.
- [x] **Step 3:** Rodar as classes. Commit.

### Task 10: Render final e checagem da mídia

**Files:**
- Create: `src/Capataz.Core/Media/MediaProbe.cs`, `src/Capataz.Core/Jobs/JobRunner/FinalRender.cs`
- Modify: `src/Capataz.Core/Jobs/JobRunner/JobFinisher.cs`, `src/Capataz.Core/Jobs/JobRunner.cs` (`ValidateCommands` também confere `ffmpeg`/`ffprobe` quando o tipo os usa)
- Test: `tests/Capataz.Tests/MediaProbeTests.cs`, `tests/Capataz.Tests/FinalRenderTests.cs`

**Interfaces:**
- `MediaProbe.InspectAsync(string file, MediaExpectation expected, ct) → IReadOnlyList<CheckFinding>`. Lê `ffprobe -of json -show_streams -show_format` e roda `ffmpeg` com `blackdetect`, `freezedetect`, `silencedetect` e `ebur128`.
- Bloqueante: sem faixa de vídeo; duração fora de ±1 frame do `timeline.json`; resolução ou fps diferentes do contrato; narração declarada e sem faixa de áudio; preto contínuo acima de `MaxBlackSeconds`; primeiro frame preto.
- Aviso: congelado acima de `MaxFreezeSeconds`; silêncio acima de 2 s com narração; loudness a mais de 3 LU do alvo.
- `FinalRender`: roda os estágios `final` **depois** das checagens e do crítico visual aprovarem, uma vez por commit; coleta o resultado como `final`; achado bloqueante do `MediaProbe` manda a um reparo e o final roda de novo no máximo uma vez.

- [x] **Step 1: Teste que falha.** `A_video_one_second_short_is_blocking` (parser sobre JSON do ffprobe gravado em arquivo de teste); `Black_and_freeze_lines_of_ffmpeg_become_findings` (stderr gravado); `The_final_stage_does_not_run_while_a_check_is_failing`; `The_final_stage_runs_once_for_the_same_commit`; `A_cancelled_job_kills_the_render_and_writes_nothing_after_the_terminal`.
- [x] **Step 2:** Implementar com o executor injetado; o tempo limite é `Checks:RenderTimeoutSeconds`.
- [x] **Step 3:** Rodar as classes. Commit.

### Task 11: Adaptadores de motor

**Files:**
- Create: `src/Capataz.Core/Kinds/MotionKind.cs`, `src/Capataz.Core/Kinds/Engines/IMotionEngine.cs`, `HyperFramesEngine.cs`, `RemotionEngine.cs`, `EngineDetector.cs`; `src/Capataz.Core/Kinds/Engines/remotion-geometry.mjs` (recurso embutido)
- Test: `tests/Capataz.Tests/MotionEngineTests.cs`

**Interfaces:**

```csharp
public interface IMotionEngine
{
    string Name { get; }                                                   // hyperframes | remotion
    IReadOnlyList<CheckStage> Stages(MotionProject project, IReadOnlyList<FrameSample> samples, double scale);
    string RenderCommand(MotionProject project, string output);
}
public sealed record MotionProject(string Root, string Composition, string Entry);
```

| Estágio | HyperFrames | Remotion |
| :--- | :--- | :--- |
| `lint` (subtask) | `npx hyperframes lint --json` | `npx tsc --noEmit` |
| `geometry` (integration, `findings-json`) | `npx hyperframes check --json --strict --at-transitions` | `node .capataz/remotion-geometry.mjs <comp> <frames.json>` |
| `stills` (integration, coleta `preview`) | `npx hyperframes snapshot --at <tempos>` | `npx remotion render <comp> out/.capataz/frames --frames=<lista> --scale=<escala> --image-format=jpeg` |
| `render` (final, coleta `final`) | `npx hyperframes render --format mp4` | `npx remotion render <comp> out/<nome>.mp4` |

- `EngineDetector.Detect(root)`: `hyperframes` ou `remotion` nas dependências do `package.json`; o campo `engine` do `.capataz.json` vence; nenhum dos dois em job `motion` é erro de validação com a instrução de criar o projeto (T24).
- No Remotion, as props vão sempre em arquivo (`--props=<arquivo>`), nunca JSON inline.
- `remotion-geometry.mjs`: copiado para `.capataz/` na worktree de verificação (fora dos commits). Usa `@remotion/renderer` (`openBrowser`, `selectComposition`) para abrir a composição, vai a cada frame da lista e mede no DOM: caixa de cada elemento com texto contra o quadro (estouro), contra o ancestral com `overflow: hidden` (corte), contra as demais caixas de texto (sobreposição), tamanho de fonte efetivo (piso de 28 px a 1080p) e contraste WCAG AA entre a cor do texto e o fundo amostrado. Saída no formato de `CheckFindings`.

- [x] **Step 1: Teste que falha.** `A_package_with_hyperframes_is_detected_as_hyperframes`; `The_repo_config_engine_wins_over_detection`; `Remotion_stills_are_one_render_with_a_frame_list`; `Remotion_props_never_go_inline`; `A_motion_job_without_an_engine_is_rejected_with_the_way_out`.
- [x] **Step 2:** Implementar os dois motores e o detector. Fixar no texto do adaptador a versão testada de cada CLI; versão maior diferente da testada gera `note` no primeiro `check.finished`.
- [ ] **Step 3 (exploração, com prazo de meio dia):** escrever e rodar `remotion-geometry.mjs` contra o projeto Remotion da T0. Se `@remotion/renderer` não der acesso à página para medir o DOM, cair para Puppeteer sobre `npx remotion bundle` servido localmente. Registrar em `docs/M-motion/remotion-geometria.md` o que funcionou. Se nenhum dos dois funcionar em meio dia, o Remotion fica sem estágio `geometry`, os jobs nele terminam `unverified: true` quando o crítico visual aprova (Review Focus 4), e isso entra no relatório da T25.
- [x] **Step 4:** `MotionKind` monta a `KindDefinition`: `Outputs` (`out/**/*.mp4`, `out/**/*.webm` como `final`; `out/.capataz/frames/**` como `preview`), `ContractFiles` (`DESIGN.md`, `timeline.json`, `**/*.motion.json`, `narration/**`), `Checks` do motor. Rodar a classe. Fim da Fase 2: build e suíte completa. Commit.

---

# Fase 3 — Crítico visual

### Task 12: Imagens nas completions

**Files:**
- Modify: `src/Capataz.Core/Completions/ITextCompletion.cs`, `HttpCompletions.cs`, `ClaudeCompletion.cs`, `CodexCompletion.cs`, `src/Capataz.Core/Workers/GeminiClient.cs` (`GenerateAsync`), o cliente OpenRouter e `OpenAiCompatibleClient`
- Test: `tests/Capataz.Tests/CompletionImagesTests.cs`

**Interfaces:**
- `public sealed record CompletionImage(string Path, string Mime);`
- `TextCompletionRequest(..., IReadOnlyList<CompletionImage>? Images = null)` (último parâmetro).
- `ITextCompletion.AcceptsImages => false` (padrão). Verdadeiro em: `gemini` (partes `inlineData` em base64), `openrouter` e compatíveis com OpenAI (`image_url` com data URI, só quando o modelo configurado está na lista `VisionModels` do provider), `claude` (os caminhos entram no prompt e a chamada leva `--add-dir <pasta das imagens>` com a ferramenta `Read`, que devolve imagem como conteúdo visual), `codex` (`--image a,b`).
- Pedido com imagens a um provider que não as aceita devolve `TextCompletionResult.Skipped`, sem chamada.

- [x] **Step 1: Teste que falha.** `Gemini_sends_each_image_as_inline_data` (corpo capturado por `HttpMessageHandler` falso); `Codex_gets_one_image_argument`; `Claude_gets_the_folder_and_the_paths_in_the_prompt`; `A_provider_without_vision_is_skipped_not_called`; `A_request_without_images_builds_the_same_body_as_before`.
- [x] **Step 2:** Implementar. Imagem acima de `VisualCritic:MaxImagePx` no lado maior é reduzida antes (ffmpeg, T9).
- [x] **Step 3:** Rodar a classe e os testes de completions existentes. Commit.

### Task 13: `VisualCritic`

**Files:**
- Create: `src/Capataz.Core/Jobs/VisualCritic.cs`, `src/Capataz.Core/Jobs/VisualRubrics.cs`, `src/Capataz.Core/Jobs/JobRunner/VisualStep.cs`, `src/Capataz.Core/Options/VisualCriticOptions.cs`
- Modify: `src/Capataz.Core/Events/JobEvents.cs` (`visual.started`, `visual.finished`; `CriticFinding` ganha `double? TimeSeconds = null, string? Scene = null` no fim), `src/Capataz.Core/Jobs/RepairTypes.cs` (`VisualFeedback`), `src/Capataz.Core/Jobs/JobRunner/JobFinisher.cs`, `src/Capataz.Core/Config/ConfigSchema.cs` (`VisualCriticProviderChoices`), `src/Capataz.Core/Config/MachineCapabilities.cs`, `settings/meta/orquestracao.ts` + `en/`, `docs/config.md`
- Test: `tests/Capataz.Tests/VisualCriticTests.cs`

**Interfaces:**
- `IVisualCritic.ReviewAsync(VisualRequest, ct) → CriticReview?`; `VisualRequest(string Prompt, string Contract, string SheetPath, IReadOnlyList<FrameSample> Frames, IReadOnlyList<string> References, string ExecutedWorker)`.
- Entrada do modelo: o pedido do usuário, o `DESIGN.md`, a folha de nove frames com rótulo de cena e tempo, e as imagens de referência do workspace (T22).
- Rubrica (`VisualRubrics.Motion`), cada critério com veredito **binário** e evidência (cena e tempo):
  1. hierarquia: o texto principal de cada cena é o elemento mais forte;
  2. paleta e tipografia iguais às do contrato em todas as cenas;
  3. composição: nada colado na borda, respiro consistente;
  4. legibilidade do texto contra o fundo real da cena;
  5. continuidade entre cenas vizinhas (posição, escala e estilo dos elementos que persistem);
  6. o conteúdo de cada cena é o que o pedido descreve.
  Fora da rubrica, de propósito: estouro, sobreposição, contraste numérico, tamanho mínimo e tempo, que são da T8/T10.
- Schema de resposta: o do `DiffCritic` (`approved`, `summary`, `findings[{severity, file, message}]`) mais `scene` e `timeSeconds`. Provider: `DiffCritic.ChooseProvider` com `VisualCritic:Provider`/`FallbackProvider`, restrito aos que têm `AcceptsImages`.
- Ordem em `JobFinisher`: integração → `testCommand` → estágios `integration` (T8) → **crítico visual** → reparo `VisualFeedback` (uma vez) → estágios `integration` de novo → estágios `final` (T10). Sem segunda crítica: depois do reparo, quem decide são as checagens.

- [x] **Step 1: Teste que falha.** `The_critic_runs_only_after_the_checks_pass`; `A_blocking_finding_goes_to_one_repair_and_the_critic_is_not_asked_again`; `With_no_provider_that_takes_images_the_job_ends_unverified`; `Without_a_geometry_stage_an_approval_still_ends_unverified`; `A_review_that_ends_after_the_terminal_writes_nothing`.
- [x] **Step 2:** Implementar crítico, rubrica e passo. `visual.finished` sempre é gravado depois de `visual.started`, com o motivo em `Skipped` quando não há revisão.
- [x] **Step 3:** Rodar a classe e `DiffCriticTests`. Commit.

### Task 14: Achados sobre os keyframes

**Files:**
- Modify: `src/Capataz.Web/src/panel/PreviewTab.tsx`, `previewState.ts`, `src/Capataz.Web/src/i18n/{pt,en}/shell.ts`
- Test: `src/Capataz.Web/src/panel/PreviewTab.test.ts`

- [x] **Step 1: Teste que falha.** `findingsFor(frame)` junta os achados de `check.finished` e `visual.finished` do mesmo tempo (±0,15 s) e cena; achado com caixa vira retângulo em coordenadas relativas ao still.
- [x] **Step 2:** Implementar: selo no keyframe com a contagem por severidade; ao abrir, a caixa desenhada sobre a imagem e a lista ao lado (regra, mensagem, origem: checagem ou crítico); filtro "só com achado"; comparação lado a lado do mesmo frame entre duas rodadas.
- [x] **Step 3:** `npm test`. Fim da Fase 3: build e suíte completa. Commit.

---

# Fase 4 — Planejamento por tipo

### Task 15: Regras do tipo no lead e no worker

**Files:**
- Modify: `src/Capataz.Core/Jobs/LeadPrompt.cs` (`JobPart`), `src/Capataz.Core/Jobs/SubtaskPrompt.cs` (ramo de mudança, linha 103), `src/Capataz.Core/Jobs/JobRunner/PlanReuser.cs` (chave), `src/Capataz.Core/Kinds/MotionKind.cs` (textos)
- Test: `tests/Capataz.Tests/KindPromptTests.cs`

**Interfaces:**
- `LeadPrompt.Build` recebe a `KindDefinition`; `LeadRules` entra **só** em `JobPart`, depois do pedido. `StablePrefix` não muda (o cache de prefixo do provider continua valendo para todos os tipos).
- `SubtaskPrompt.Build`: com `WorkerRules` não nulo, ele entra no lugar de `WorkerPrompts.EditOnly`. `WorkerPrompts.IsReadOnly` segue intocado.
- A chave de plano reaproveitado inclui o `kind`.
- `LeadRules` do `motion`, em resumo: a primeira subtarefa é o contrato e só ela toca os arquivos de contrato; uma subtarefa por cena, cada uma dona de um arquivo; nenhuma cena define cor, fonte, margem ou duração fora do contrato; o `acceptance` de cada cena cita as asserções que ela precisa cumprir; a montagem (composição raiz, transições) é a última subtarefa e depende de todas as cenas.
- `WorkerRules` do `motion`: só editar arquivos; ler `DESIGN.md` e `timeline.json` antes de escrever; usar os tokens do contrato, nunca valor solto; posição no tempo sempre pela âncora da cena; não renderizar nem rodar o projeto (as checagens voltam como achados).

- [x] **Step 1: Teste que falha.** `The_stable_prefix_is_identical_for_every_kind`; `A_code_job_prompt_is_byte_identical_to_today` (comparação com o texto atual gravado no teste); `A_motion_subtask_carries_the_kind_rules_and_not_edit_only`; `Plans_of_different_kinds_are_never_reused_for_each_other`.
- [x] **Step 2:** Implementar. Rodar a classe e `QuestionPromptTests`. Commit.

### Task 16: Contrato primeiro e proteção do contrato

**Files:**
- Modify: `src/Capataz.Core/Jobs/PlanValidator.cs`, `src/Capataz.Core/Orchestration/TaskOrchestrator.cs` (`DeliverAsync`, ao lado do `TestGuard`), `src/Capataz.Core/Jobs/JobRunner/TestProtection.cs`
- Create: `src/Capataz.Core/Jobs/ContractGuard.cs`, `src/Capataz.Core/Kinds/Templates/DESIGN.md`, `timeline.json`, `scene.motion.json` (modelos embutidos, citados em `LeadRules`)
- Test: `tests/Capataz.Tests/ContractPlanTests.cs`, `tests/Capataz.Tests/ContractGuardTests.cs`

**Interfaces:**
- `PlanValidator`, com `RequiresContract`: (a) existe exatamente uma subtarefa cujos `files` casam com `ContractFiles` e nenhuma outra os cita, senão o plano é rejeitado com a regra na mensagem (o lead tenta de novo, `MaxPlanAttempts = 2`); (b) toda outra subtarefa passa a depender dela, acrescentado pelo validador como ele já faz com arquivo compartilhado; (c) plano atômico vira duas subtarefas, contrato e execução.
- `ContractGuard.InspectAsync(worktrees, repo, base, commit, contractGlobs, isContractSubtask)`: em subtarefa que não é a de contrato, arquivo de contrato alterado é restaurado da base por overlay antes das checagens e gera o evento `tests.guarded` com o motivo; arquivo de contrato **apagado** falha a subtarefa.
- Modelo de `DESIGN.md`: tokens em YAML no topo (cores com papel, famílias e pesos, escala tipográfica com piso de 28 px a 1080p, margem segura em % do quadro, fps, tamanho, curva e duração padrão de entrada e saída, transições permitidas) e a justificativa em prosa abaixo.
- Modelo de `*.motion.json`: `appearsBy`, `before`, `staysInFrame`, `keepsMoving` (o formato do HyperFrames; no Remotion o `remotion-geometry.mjs` lê o mesmo arquivo e avalia `appearsBy` e `staysInFrame`).

- [x] **Step 1: Teste que falha.** `A_motion_plan_without_a_contract_subtask_is_rejected`; `Every_scene_depends_on_the_contract_after_validation`; `A_scene_that_edits_the_timeline_has_it_restored_before_the_checks`; `A_scene_that_deletes_an_assertion_file_fails`; `A_code_plan_is_validated_as_today`.
- [x] **Step 2:** Implementar. Rodar as duas classes e `PlanValidatorTests`. Commit.

### Task 17: Narração primeiro

**Files:**
- Create: `src/Capataz.Core/Media/NarrationTimeline.cs`, `src/Capataz.Core/Jobs/ContractCommands.cs`
- Modify: `src/Capataz.Core/Events/JobEvents.cs` (`contract.prepared`), `src/Capataz.Core/Jobs/JobScheduler.cs` (depois da subtarefa de contrato, antes do nível seguinte), `src/Capataz.Core/Kinds/Engines/IMotionEngine.cs` (`NarrationCommands`), `src/Capataz.Core/Kinds/KindDefinition.cs` (`ContractCommands`, no fim)
- Test: `tests/Capataz.Tests/NarrationTimelineTests.cs`, `tests/Capataz.Tests/ContractCommandsTests.cs`

**Interfaces:**
- A subtarefa de contrato escreve `narration/script.md`: uma frase por linha, cada uma com âncora (`[s1] Texto da frase.`), e em `timeline.json` cada cena aponta as âncoras que cobre, **sem** `start` nem `duration`.
- Depois que ela termina, o Capataz roda na worktree dela os `ContractCommands` do motor: síntese (`npx hyperframes tts`, voz e idioma do `.capataz.json`, padrão `pt-br`) e alinhamento (`npx hyperframes transcribe`, tempos por palavra). Nos dois motores o comando é o do HyperFrames, usado como ferramenta; projeto Remotion sem ele instalado usa `npx --yes hyperframes@<versão fixada>`.
- `NarrationTimeline.Bind(script, words, fps) → Timeline`: casa cada frase com o intervalo medido das suas palavras (comparação normalizada, tolerando pontuação e caixa), define `start` e `duration` de cada cena pelas âncoras que ela cobre, arredonda para frame e fecha os buracos. Frase que não casa com o áudio é erro, com a frase na mensagem.
- O resultado (`timeline.json` preenchido, `narration/voice.wav`, `narration/words.json`) é commitado na branch da subtarefa de contrato e sai o evento `contract.prepared` com duração total e número de cenas. As cenas partem dali.
- Sem `narration/script.md`, nada roda: `start` e `duration` são os que o lead escreveu.

- [x] **Step 1: Teste que falha.** `Scene_times_come_from_the_measured_words`; `A_sentence_missing_from_the_audio_is_an_error_that_names_it`; `Scenes_are_contiguous_after_rounding_to_frames`; `Without_a_script_no_command_runs`; `The_scenes_start_from_the_commit_that_holds_the_bound_timeline`.
- [x] **Step 2:** Implementar com o executor injetado. No Remotion, a duração chega à composição por `calculateMetadata` lendo `timeline.json` (regra em `WorkerRules`).
- [x] **Step 3:** Rodar as classes. Fim da Fase 4: build e suíte completa. Commit.

---

# Fase 5 — Pasta sem git

### Task 18: Adotar uma pasta comum

**Files:**
- Create: `src/Capataz.Core/Git/FolderAdoption.cs`, `src/Capataz.Core/Options/PlainFolderOptions.cs`
- Modify: `src/Capataz.Core/Jobs/JobService/JobRequestValidator.cs:222-234`, `src/Capataz.Core/Options/DataPaths.cs` (`FoldersDirectory`), `src/Capataz.Core/Events/JobEvents.cs` (`folder.adopted`), `src/Capataz.Core/Contracts/JobContracts.cs` (`CreateJobRequest.AdoptFolder`), `src/Capataz.Cli/McpTools.cs`, `src/Capataz.Cli/CliArgs.cs`, `src/Capataz.Client/I18n/cli-run.{pt,en}.json`, `docs/jobs.md`
- Test: `tests/Capataz.Tests/FolderAdoptionTests.cs` (Slow, usa git)

**Interfaces:**
- `FolderAdoption.AdoptAsync(string folder, KindDefinition kind, ct) → AdoptedFolder(string Root, string GitDir, string Commit)`.
- Como: `git init --separate-git-dir <DataDirectory>/folders/<hash do caminho>` dentro da pasta. Fica nela só um arquivo `.git` de uma linha; o histórico mora no diretório de dados, e todo comando git existente funciona sem mudança.
- `info/exclude` do repositório recebe: os globs de `Outputs`, `node_modules/`, `.capataz/`, `out/`, e cada arquivo acima de `MaxTrackedFileMb`.
- Antes de cada job, o estado da pasta é commitado (`capataz: estado da pasta`); o `baseRef` do job é esse commit. Nada é enviado a remoto: o repositório não tem um.
- Recusa, antes de qualquer `git add`: raiz de unidade, pasta do perfil do usuário e suas pastas padrão de primeiro nível (Documentos, Área de Trabalho, Downloads), pasta dentro de outro repositório git, mais de `MaxFiles` arquivos a rastrear.
- Validador: pasta que não é repositório deixa de ser erro quando `PlainFolders:Enabled` e (o pedido traz `adoptFolder: true` ou a pasta já foi adotada). Sem isso, a mensagem de erro de hoje ganha a frase que diz como adotar. A pasta é adotada na aceitação do job e o evento `folder.adopted` vai no log dele.

- [x] **Step 1: Teste que falha.** `A_plain_folder_gets_a_git_file_and_the_history_lives_in_the_data_directory`; `Files_over_the_size_limit_and_declared_outputs_are_not_committed`; `The_user_profile_and_a_drive_root_are_refused`; `A_folder_with_too_many_files_is_refused_before_anything_is_added`; `Without_the_flag_the_request_is_rejected_and_says_how`.
- [x] **Step 2:** Implementar. Rodar a classe e `JobAcceptTests`. Commit.

### Task 19: Entrega na pasta e arquivos grandes

**Files:**
- Create: `src/Capataz.Core/Git/WorktreeAssets.cs`, `src/Capataz.Core/Artifacts/ArtifactExporter.cs`
- Modify: `src/Capataz.Core/Git/WorktreeSetup.cs` (chamar a sincronização), `src/Capataz.Core/Jobs/BranchMerger.cs`, `src/Capataz.Core/Jobs/JobRunner/JobAutoMerger.cs`
- Test: `tests/Capataz.Tests/WorktreeAssetsTests.cs`, `tests/Capataz.Tests/ArtifactExporterTests.cs`

**Interfaces:**
- `WorktreeAssets.SyncAsync(sourceRoot, worktree, excludedFiles, ct)`: os arquivos que ficaram fora dos commits por tamanho entram na worktree por link físico quando origem e destino estão no mesmo volume, senão por cópia; nunca os de `Outputs`. Roda no preparo da worktree, junto de `copyFiles`.
- `ArtifactExporter.ExportAsync(job, targetRoot, ct)`: no merge do job (`capataz_merge_job`, botão da web, auto-merge), cada artefato `final` da última versão é copiado para `targetRoot/<Name>`. Arquivo existente com conteúdo diferente é preservado como `<nome>.anterior<ext>` antes da troca. Vale também para repositório git comum com saída ignorada.
- Merge em pasta adotada: o mesmo de hoje (a pasta é a árvore principal do repositório). Mudança local não commitada desde o início do job é commitada antes como estado da pasta; conflito segue o caminho de conflito de hoje.

- [x] **Step 1: Teste que falha.** `A_large_input_is_linked_on_the_same_volume_and_copied_across_volumes` (decisor de volume injetado); `Declared_outputs_are_never_synced_in`; `The_final_video_lands_in_the_folder_on_merge`; `An_existing_different_file_is_kept_under_another_name`.
- [x] **Step 2:** Implementar. Rodar as classes. Fim da Fase 5: build e suíte completa. Commit.

---

# Fase 6 — Ferramentas e anexos

### Task 20: Comandos permitidos por tipo

O padrão continua sendo o worker **não** rodar nada: as checagens são do Capataz (T8) e voltam como achados. Esta tarefa cobre o que precisa de comando durante a edição (medir um áudio com `ffprobe`, listar composições) e fecha o `run_command` aberto.

**Files:**
- Create: `src/Capataz.Core/Workers/CommandPolicy.cs`
- Modify: `src/Capataz.Core/Workers/IWorker.cs` (`WorkerSettings.Commands`, no fim), `ClaudeWorker.cs` (`BuildArguments`), `GeminiWorker.cs` (`RunCommandToolAsync`), `CodexWorker.cs`, `src/Capataz.Core/Orchestration/TaskOrchestrator.cs` (passar a política do tipo), `src/Capataz.Core/Options/KindOptions.cs`, `settings/meta/execucao.ts` + `en/`, `docs/config.md`
- Test: `tests/Capataz.Tests/CommandPolicyTests.cs`, `tests/Capataz.Tests/ClaudeWorkerCommandTests.cs`

**Interfaces:**
- `CommandPolicy(IReadOnlyList<string> Prefixes)` com `bool Allows(string command)`. Recusa sempre, qualquer que seja o prefixo: encadeamento e redirecionamento (`;`, `&&`, `||`, `|`, `>`, `<`, crase, `$(`), quebra de linha e caminho fora da pasta de trabalho.
- Padrão de `Kinds:motion:Commands`: vazio. Sugestão documentada para quem quiser ligar: `ffprobe`, `npx hyperframes lint`, `npx remotion compositions`.
- `claude`: com a lista não vazia, `Bash` entra em `--tools`, sai de `--disallowedTools`, e cada prefixo vira `--allowedTools "Bash(<prefixo>:*)"`. O modo de permissão não muda: o que não está na lista pediria confirmação e, sem ninguém para confirmar, é negado.
- `gemini` (REST): `RunCommandToolAsync` consulta a política antes de iniciar o processo; recusado devolve ao modelo `command not allowed: <prefixos permitidos>`. Com `Workers:CommandPolicy = open` e `kind = code`, o comportamento é o de hoje.
- `codex`: sandbox `workspace-write` como hoje; a lista entra só no texto das regras do worker.
- `dsh`, `opencode`, `copilot`, ACP: sem imposição própria. Em job `motion`/`document` com lista vazia eles continuam elegíveis; a regra vai no prompt e a proteção efetiva é a do contrato (T16) e das checagens.

- [ ] **Step 1 (exploração, 30 min):** conferir no `claude --help` desta máquina e num `claude -p` de teste que `--tools Read,Edit,Write,Glob,Grep,Bash` com `--allowedTools "Bash(ffprobe:*)"` permite `ffprobe -version` e nega `whoami`. Se não negar, o `claude` fica sem comandos e a tarefa segue só com o `gemini`.
- [ ] **Step 2: Teste que falha.** `A_command_with_a_pipe_or_a_redirect_is_refused_whatever_the_prefix`; `Only_listed_prefixes_pass`; `Claude_gets_bash_only_for_the_listed_prefixes`; `Claude_arguments_for_a_code_job_are_unchanged`; `Gemini_refuses_a_command_outside_the_list_without_starting_a_process`.
- [ ] **Step 3:** Implementar. Rodar as classes e os testes de argumentos do `ClaudeWorker`. Commit.

### Task 21: MCP em job de mudança

**Files:**
- Create: `src/Capataz.Core/Jobs/JobMcp.cs` (a resolução hoje dentro do `DirectAnswerer`, extraída)
- Modify: `src/Capataz.Core/Jobs/DirectAnswerer.cs:148-253` (passa a usar `JobMcp`), `src/Capataz.Core/Orchestration/TaskOrchestrator.cs` (`WorkerSettings.McpServers` e `McpApproval` nas subtarefas), `src/Capataz.Core/Jobs/JobScheduler.cs`, `src/Capataz.Core/Options/KindOptions.cs`
- Test: `tests/Capataz.Tests/JobMcpTests.cs`

**Interfaces:**
- `JobMcp.ResolveAsync(job, kind, worker, ct) → (IReadOnlyList<ResolvedMcpServer> Servers, McpApprovalEndpoint? Approval, IReadOnlyList<string> Skipped)`. Servidores = interseção de `Kinds:<tipo>:McpServers`, a lista do workspace e a allowlist global (`CapatazOptions.McpServers`), filtrada por alcance (`McpReachability`) e pelo que o worker suporta (`McpSupport`: `Gated` recebe todos; `TrustedOnly` só os `trusted`; `None` nenhum, com `mcp.skipped`).
- `kind = code`: nenhum, como hoje.
- Regra de Dois: uma subtarefa que recebe servidor MCP não `trusted` roda sem comandos (T20 vazia para ela) e num worker sem rede própria; se o worker escolhido tem `Network: true`, o servidor é pulado com `mcp.skipped` e o motivo.
- Aprovação: o `McpApprovalBroker` de hoje. Pedido sem resposta em 10 minutos é negado e a subtarefa segue sem a ferramenta.

- [x] **Step 1: Teste que falha.** `A_code_job_gets_no_server`; `A_motion_job_gets_only_what_kind_workspace_and_global_list_share`; `A_trusted_only_worker_gets_only_trusted_servers`; `An_untrusted_server_is_skipped_for_a_worker_with_network`; `An_unanswered_approval_is_denied_and_the_subtask_goes_on`.
- [x] **Step 2:** Extrair, ligar e manter os testes do `DirectAnswerer` verdes sem mudança. Commit.

### Task 22: Anexos binários

**Files:**
- Modify: `src/Capataz.Core/Workspaces/WorkspaceFileStore.cs`, `src/Capataz.Server/WorkspaceEndpoints.cs` (envio `multipart/form-data` ao lado do JSON; leitura binária), `src/Capataz.Core/Workspaces/WorkspaceContextBuilder.cs`, `src/Capataz.Core/CapatazOptions.cs` (`WorkspaceOptions`), `src/Capataz.Core/Git/WorktreeSetup.cs`, `src/Capataz.Core/Jobs/DirectAnswerer.cs`, `src/Capataz.Web/src/` (envio por arrastar e miniatura no contexto), `i18n/{pt,en}/session.ts`, `docs/api.md`
- Test: `tests/Capataz.Tests/WorkspaceBinaryFilesTests.cs`

**Interfaces:**
- Extensões novas: `.png .jpg .jpeg .webp .gif .svg .pdf .wav .mp3 .m4a .ogg .mp4 .webm .ttf .otf .woff2`. O tipo real é conferido pelo `MimeSniffer` (T3) e tem de combinar com a extensão; `.svg` é guardado como texto e nunca servido `inline`.
- `SaveFileAsync(workspaceId, fileName, Stream content, ct)`; limites `MaxUploadedBinaryBytes` e `MaxWorkspaceBinaryBytes`, separados dos de texto.
- Contexto: binário não entra no texto; vira uma linha (`anexo: logo.png, image/png, 84 kB`).
- Chat: imagem e PDF chegam ao modelo como arquivo (`--add-dir` da pasta de arquivos do workspace no `claude`; `Images` da T12 nos providers HTTP).
- Job com pasta: os anexos são copiados para `.capataz/anexos/` na worktree (fora dos commits) e o caminho entra no prompt do lead e das subtarefas. As imagens vão também ao crítico visual como referência (T13).

- [x] **Step 1: Teste que falha.** `A_png_is_stored_and_listed_with_its_real_type`; `A_file_whose_bytes_do_not_match_its_extension_is_refused`; `A_binary_file_never_enters_the_text_context`; `Attachments_are_copied_into_the_worktree_and_stay_out_of_the_commit`.
- [x] **Step 2:** Implementar servidor e web. Rodar a classe e `npm test`. Fim da Fase 6: build e suíte completa. Commit.

---

# Fase 7 — Documentos e acabamento

### Task 23: Tipo `document`

**Files:**
- Create: `src/Capataz.Core/Kinds/DocumentKind.cs`, `src/Capataz.Core/Kinds/Engines/TypstEngine.cs`, `MarpEngine.cs`
- Modify: `src/Capataz.Core/Jobs/VisualRubrics.cs` (`Document`), `src/Capataz.Core/Kinds/Engines/EngineDetector.cs`
- Test: `tests/Capataz.Tests/DocumentKindTests.cs`

**Interfaces:**
- Motores por arquivo de entrada: `*.typ` → Typst (`typst compile <entrada> out/<nome>.pdf` e `typst compile <entrada> out/.capataz/pages/p-{n}.png`); `*.md` com `marp: true` → Marp (`npx @marp-team/marp-cli <entrada> --pdf` e `--images png`).
- Estágios: `compile` (integration, por código de saída), `pages` (integration, coleta `preview`), crítico visual sobre a folha das páginas, `final` (PDF como `final`).
- `ContractFiles`: `DESIGN.md` e o arquivo de tema; `RequiresContract` só quando o plano tem mais de uma subtarefa.
- Rubrica (binária, com a página como evidência): página com texto cortado ou estourado; página quase vazia; hierarquia de títulos consistente; contraste do texto; figura e tabela legíveis; o conteúdo cobre o que o pedido listou.
- Fora desta tarefa, de propósito: `.pptx`, `.docx`, `.xlsx` nativos (pedem LibreOffice para renderizar, que não está na máquina). Entram numa tarefa futura sobre o mesmo `KindDefinition`, sem mudança de motor.

- [x] **Step 1 (exploração, 30 min):** conferir `typst --version` e `npx @marp-team/marp-cli --version` na máquina e os dois comandos de exportação por página. O que não estiver instalado vira erro de validação com a instrução de instalar.
- [x] **Step 2: Teste que falha.** `A_typ_file_selects_typst_and_a_marp_markdown_selects_marp`; `Pages_are_collected_as_previews_and_the_pdf_as_final`; `A_single_subtask_document_needs_no_contract`.
- [x] **Step 3:** Implementar. Rodar a classe. Commit.

### Task 24: Criar projeto, skill e documentação

**Files:**
- Modify: `src/Capataz.Cli/CliArgs.cs`, `src/Capataz.Cli/CliRunner.cs` (`capataz new motion|document <pasta> [--engine hyperframes|remotion|typst|marp]`), `src/Capataz.Cli/McpTools.cs` (texto de `capataz_create_job`), o texto da skill `delegate-to-capataz` do plugin, `src/Capataz.Client/I18n/cli-run.{pt,en}.json`, `README.md`, `docs/jobs.md`, `docs/api.md`, `docs/config.md`, `docs/architecture.md`, `CLAUDE.md` (mapa e a seção "Como adicionar um tipo de entrega")
- Create: `docs/kinds.md`
- Test: `tests/Capataz.Tests/NewProjectCommandTests.cs`

- [x] **Step 1: Teste que falha.** `New_motion_writes_the_repo_config_the_contract_templates_and_gitignore` (executor falso para o `npx`); `New_refuses_a_folder_that_is_not_empty`.
- [x] **Step 2:** Implementar `capataz new`: roda o `init` do motor (`npx hyperframes init` ou `npx create-video@latest`), instala as skills oficiais do motor no projeto (`npx hyperframes skills update` ou `npx remotion skills add`), escreve `.capataz.json` (`kind`, `engine`, `outputs`), os modelos de contrato (T16), `.gitignore` com `out/` e `.capataz/`, e faz `git init` com o primeiro commit. As skills do Remotion são instaladas pelo comando dele, nunca copiadas para o Capataz (o repositório delas não tem licença declarada).
- [x] **Step 3:** `docs/kinds.md`: o que é um tipo, os campos de `KindDefinition`, o que o `.capataz.json` pode declarar, os estágios de cada motor, a ordem do fluxo (contrato → narração → cenas → checagens → crítico → render), como ler a aba Preview, e "Como adicionar um tipo de entrega" e "Como adicionar um motor" em passos numerados.
- [x] **Step 4:** Skill e descrição do MCP: quando passar `kind`, que `testCommand` é opcional em `motion`/`document` (os estágios cobrem), e que o resultado se lê em `capataz_get_job` (artefatos e achados), não só no diff. Licença do Remotion em uma linha (grátis até 3 pessoas). Commit.

### Task 25: Medição final

**Files:**
- Create: `docs/M-motion/relatorio.md`

- [ ] **Step 1:** Repetir os três casos da T0 nos dois motores com `kind: motion`.
- [ ] **Step 2:** Mesma tabela da linha de base (tempo por fase, tokens, custo, defeitos nas seis classes contados à mão no vídeo final), mais: achados por estágio e por rodada, rodadas de reparo, quantos defeitos a checagem pegou e o crítico não, e o contrário.
- [ ] **Step 3:** Critério de pronto: defeitos de layout no vídeo final caem pelo menos à metade em relação à linha de base nos dois motores; nenhum job termina "aprovado" com estouro ou sobreposição visível; o tempo total não passa de 2× o da linha de base. O que não bater vira item nomeado no relatório, com a causa.
- [ ] **Step 4:** `dotnet build Capataz.sln --nologo`, `dotnet test tests/Capataz.Tests`, `npm test`. Commit.

---

## Ordem e dependências

```
F0: T0 ─┐  T1 → T2
F1: T3 → T4 → T5 → T6      T7 (depois de T3)
F2: T8 (T2, T4) → T9 → T10 → T11
F3: T12 → T13 (T9, T11) → T14 (T6)
F4: T15 (T2) → T16 → T17 (T9)
F5: T18 (T2) → T19 (T3)
F6: T20 (T2)   T21 (T2)   T22 (T3, T12)
F7: T23 (T13)  T24 (tudo)  T25 (tudo)
```

As Fases 1 e 4 não dependem uma da outra depois da Fase 0, nem a Fase 5 das Fases 2 a 4: podem andar em paralelo, em sessões separadas. O primeiro vídeo conferido de ponta a ponta sai ao fim da Fase 3 (HyperFrames, em repositório git, sem narração); as Fases 4 a 6 sobem a qualidade e o alcance.

## Fora do escopo

- Geração de imagem e de vídeo por modelo de difusão (o motion aqui é por código).
- Render na nuvem (Remotion Lambda): local basta para vídeo de até poucos minutos.
- Julgar vídeo pelo modo de vídeo nativo do Gemini: a 1 FPS ele perde transições; pode entrar depois como juiz opcional de ritmo.
- Sandbox de sistema para comandos do worker no Windows (o do Claude Code não existe no Windows nativo); a contenção deste plano é lista de comandos, contrato protegido e checagem do Capataz.
- Sincronizar artefatos entre máquinas: cada PC tem os seus, como o banco e os logs.
