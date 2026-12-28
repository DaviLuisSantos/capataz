# Plano de Implementação — Consolidação e Agente Generalista Completo

## Situação em 28/12/2026

- Feito: fases 1 a 3 (`CheckScore.cs`, `FactualAuditStep.cs`, `GeneralKind.cs`, `TextCritic.cs`), Fase 0 (anexos com GUID, `AccentFolding`,
- orçamento no `VisualCritic`, `ContractGuard` no reparo; arquivo grande usa `LinkedOriginals`, não `ReadOnly`), 4.1 e 4.2 (`acceptedFolders`, `UiCapture.cs`).
- Medição: rodadas em `docs/M-generalista/relatorio.md`, com Typst. As quantidades da 5.1 (5 HyperFrames, meta 4/5): não confirmado.
- 4.3 (dois testes `Slow`): não confirmado por execução aqui; `c290d2a8` declara a suíte sem falhas e a Onda 3 do plano de pendências os roda.

## Premissas e Restrições Globais (mantidas do projeto)
- **`kind = code` intacto**: nenhuma mudança em prompts, argumentos de worker, eventos ou chave de cache para jobs `code`.
- **Direção de dependências**: `Kinds`, `Artifacts` e `Media` não dependem de `Jobs`, `Workers` nem `Budget` (`ArchitectureTests`).
- **Eventos e configurações retrocompatíveis**: campos novos em eventos entram opcionais no fim; opções novas cobrem `Options/`, `CapatazOptions`, `ConfigSchema.cs`, `settings/meta/{,en/}` e `docs/config.md`.
- **i18n**: todo texto visível em `pt` e `en` (`Capataz.Client/I18n` e `Capataz.Web/src/i18n`).
- **Testes**: testes unitários rápidos com executores falsos; testes com git/processo real marcados com `[Trait("Category", "Slow")]`.

---

## Fase 0 — Fechar pendências imediatas e bugs de segurança/confiabilidade

**Objetivo:** estabilizar o working tree atual e eliminar os defeitos conhecidos antes de empilhar novas funcionalidades.

### Tarefa 0.1 — Finalizar e validar as mudanças locais em aberto
- **Arquivos:** `src/Capataz.Core/Jobs/PlanCache.cs`, `src/Capataz.Core/Jobs/JobRunner/JobPlanner.cs`, `src/Capataz.Core/Workers/OpenCodeWorker.cs`, `src/Capataz.Core/Kinds/MotionKind.cs`, `src/Capataz.Core/Kinds/MotionTemplates.cs`, `docs/jobs.md`, `tests/Capataz.Tests/LeadPlanningTests.cs`, `tests/Capataz.Tests/OpenCodeWorkerTests.cs`.
- **Ação:** rodar build e testes das classes alteradas e commitar como base limpa antes da Fase 1.

### Tarefa 0.2 — Corrigir lacunas conhecidas de segurança e integridade
1. **Proteção de arquivos grandes em `PlainFolders`:** em `src/Capataz.Core/Git/WorktreeAssets.cs`, ao criar hardlink para uma worktree de worker, definir `FileAttributes.ReadOnly` no alvo (ou fazer cópia quando o arquivo é pequeno o suficiente / configurável) e validar no pós-execução que o hash/tamanho dos `LargeFiles` não foi alterado, evitando que um worker corrompa arquivos originais da pasta do usuário.
2. **Colisão de nomes em anexos:** em `src/Capataz.Core/Workspaces/WorkspaceAttachments.cs`, adicionar sufixo curto único (GUID/contador) ao nome salvo em disco para evitar colisão de dois envios com o mesmo nome no mesmo milissegundo.
3. **Orçamento e saúde no `VisualCritic`:** em `src/Capataz.Core/Jobs/VisualCritic.cs`, injetar `IBudgetGuard` e `IWorkerHealth` (espelhando `src/Capataz.Core/Jobs/DiffCritic.cs`) para pular provedores sem orçamento ou com circuito aberto e registrar custo/uso no orçamento.
4. **Cobertura completa do `ContractGuard`:** estender a aplicação de `src/Capataz.Core/Verification/ContractGuard.cs` para também cobrir commits parciais de worker que estoura timeout e commits de reparo de integração, restaurando arquivos de contrato removidos ou editados indevidamente.
5. **Fold de acentos sob `InvariantGlobalization`:** substituir `Normalize(FormD)` em `SqliteMemorySearch.Fold` e `DocumentSections.Fold` por tabela explícita de diacríticos latinos (ou fallback determinístico) para que buscas sem acento (`ola` ↔ `olá`) funcionem em ambientes sem ICU.

- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~WorktreeAssets|WorkspaceAttachments|VisualCritic|ContractGuard|Memory"` e `dotnet test tests/Capataz.Tests`.

---

## Fase 1 — Guarda contra regressão no reparo e disciplina de checagens

**Objetivo:** impedir que uma tentativa de reparo piore o commit (como ocorreu na rodada 6 do HyperFrames) e garantir consistência após reparos.

### Tarefa 1.1 — Comparador de progresso e rollback para o melhor commit em `CheckStep`
- **Arquivos:** `src/Capataz.Core/Jobs/JobRunner/CheckStep.cs`, novo `src/Capataz.Core/Jobs/CheckScore.cs`, `src/Capataz.Core/Jobs/RepairPrompt.cs`, `tests/Capataz.Tests/CheckStepTests.cs`.
- **Mudança:**
  - Definir `CheckScore(int PassedStages, int BlockingCount, int WarningCount)` com comparação lexicográfica (mais estágios aprovados > menos `blocking` > menos `warning`).
  - No loop de `CheckStep.RunAsync`, rastrear `bestCommit` e `bestScore`.
  - Se o commit reparado **regredir** em relação a `bestScore`:
    - Não avançar `commit` para o commit piorado; na próxima rodada, reparar novamente a partir de `bestCommit` (resetando a branch de integração para `bestCommit` ou passando `bestCommit` como base).
    - Incluir no `tail` do `RepairRequest` um resumo curto do que regrediu na tentativa descartada (ex.: *"Previous repair attempt regressed: introduced 2 new blocking findings (motion_frozen) and was discarded."*).

### Tarefa 1.2 — Re-execução de `testCommand` após reparo por achado
- **Arquivos:** `src/Capataz.Core/Jobs/JobRunner/CheckStep.cs`, `src/Capataz.Core/Jobs/JobRunner/VisualStep.cs`, `IntegrationVerifier.cs` / `JobRunner.cs`.
- **Mudança:** quando o job tiver `testCommand` configurado e o commit mudar por `RepairKind.CheckFindings` ou `RepairKind.VisualFeedback`, rodar novamente o `testCommand` sobre o commit reparado antes de finalizar.

### Tarefa 1.3 — Promoção seletiva de avisos críticos em `motion`
- **Arquivos:** `src/Capataz.Core/Options/CheckOptions.cs`, `src/Capataz.Core/Kinds/Engines/HyperFramesEngine.cs`, `src/Capataz.Core/Jobs/CheckPipeline.cs`, `ConfigSchema.cs`, `settings/meta/`, `docs/config.md`.
- **Mudança:** em vez de `--strict` global (que bloqueava por avisos cosméticos do Studio), suportar `PromoteWarnings` por estágio/opção (padrão no HyperFrames promovendo regras de defeito real ao espectador como `motion_frozen` e estouro de viewport), mantendo avisos de edição do Studio como `warning`.

- **Verificação:** testes unitários em `CheckStepTests` provando que (1) reparo que introduz novo `blocking` é descartado e a rodada seguinte parte do `bestCommit`, (2) `testCommand` roda após reparo visual, (3) aviso promovido bloqueia e aviso comum não bloqueia.

---

## Fase 2 — Fidelidade factual em `document` e validação do Typst

**Objetivo:** evitar que documentos inventem dados inexistentes (e-mail, site, horário, cifras) e provar o motor Typst.

### Tarefa 2.1 — Estágio determinístico de auditoria factual (`FactualAudit`)
- **Arquivos:** novo `src/Capataz.Core/Kinds/FactualAudit.cs` (sem depender de `Jobs`/`Workers`), integração em `src/Capataz.Core/Jobs/CheckPipeline.cs` e `src/Capataz.Core/Kinds/DocumentKind.cs`, `tests/Capataz.Tests/FactualAuditTests.cs`.
- **Mudança:**
  - Extrair entidades verificáveis do conteúdo gerado (e-mails, URLs, telefones, horários `HH:MM`, datas específicas, percentuais/valores monetários) ignorando metadados de tema/CSS/front-matter.
  - Comparar contra um corpus permitido composto por: `OriginalPrompt` + arquivos de texto pré-existentes no `BaseCommit` + anexos textuais do workspace.
  - Qualquer entidade ausente do corpus gera um `CheckFinding` (`Rule = "ungrounded_entity"`, severidade configurável — padrão `blocking` para e-mail/URL/telefone e `warning` para datas/números, com opção `Checks:FactualAudit` para desligar quando o usuário pede conteúdo fictício/exemplo).
  - Detectar também marcadores de rascunho (`TODO`, `TBD`, `Lorem ipsum`, `[inserir ...]`).

### Tarefa 2.2 — Reforço da rubrica de `document`
- **Arquivos:** `src/Capataz.Core/Kinds/DocumentKind.cs`, `src/Capataz.Core/Jobs/JobRunner/VisualStep.cs`.
- **Mudança:** adicionar critério `7. grounding` na rubrica do `DocumentKind` verificando se há dados de contato, estatísticas ou citações não respaldados pelo pedido.

### Tarefa 2.3 — Validação real do Typst
- **Ação (operacional na máquina de teste):** instalar `Typst.Typst`, rodar `capataz new document <pasta> --engine typst`, executar 1 job real simples e 1 dividido em seções com contrato (`theme.typ` + `DESIGN.md`), corrigindo qualquer divergência de flags/saída em `src/Capataz.Core/Kinds/Engines/DocumentEngines.cs`.

- **Verificação:** `FactualAuditTests` (e-mail inventado bloqueia; e-mail presente no prompt ou anexo passa; CSS/URLs de fonte no `theme.css` não disparam falso positivo).

---

## Fase 3 — Novo tipo de entrega `general` (tarefas generalistas não-compiláveis)

**Objetivo:** permitir que o Capataz execute tarefas generalistas fora de código/vídeo/PDF (relatórios em Markdown, análise/transformação de CSV/JSON, síntese de pesquisa, organização e redação estruturada) com contrato, checagem estrutural + factual e crítico textual.

### Tarefa 3.1 — `JobKinds.General`, `GeneralKind` e checagens estruturais
- **Arquivos:**
  - Modificar: `src/Capataz.Core/Contracts/JobKinds.cs` (adicionar `General = "general"`), `src/Capataz.Core/Kinds/KindRegistry.cs`, `src/Capataz.Core/Options/KindOptions.cs`, `src/Capataz.Core/Kinds/KindStageSource.cs`, `ConfigSchema.cs`, `settings/meta/{,en/}`, `tests/Capataz.Tests/ArchitectureTests.cs`.
  - Criar: `src/Capataz.Core/Kinds/GeneralKind.cs`, `src/Capataz.Core/Kinds/GeneralValidator.cs`, `tests/Capataz.Tests/GeneralKindTests.cs`.
- **Definição do `GeneralKind`:**
  - `ContractFiles`: `["BRIEF.md"]`, `ContractWhenSplit: true` (só cria contrato quando o plano tem > 1 subtarefa).
  - `Outputs` padrão: `out/**/*.md`, `out/**/*.txt`, `out/**/*.csv`, `out/**/*.json`, `out/**/*.html` (todos `ArtifactRoles.Final`; substituíveis via `.capataz.json`).
  - `LeadRules` e `WorkerRules`: foco em fidelidade aos insumos/anexos, estrutura clara, entrega em `out/`, uma subtarefa para tarefas simples e `BRIEF.md` + partes + consolidação para tarefas longas.
  - **Checagens determinísticas (`GeneralValidator`)** rodando em `integration` sem depender de ferramentas externas:
    - Ao menos um arquivo de saída declarado foi produzido e não está vazio.
    - `*.json`: parse válido com `JsonDocument`.
    - `*.csv`: cabeçalho não vazio e contagem de colunas consistente entre linhas.
    - `*.md`: sem placeholders (`TODO`, `TBD`, `Lorem ipsum`), links relativos existentes no repositório.
    - `FactualAudit` (reaproveitado da Fase 2).

### Tarefa 3.2 — Crítico textual por rubrica (`TextCritic` / `TextReviewStep`)
- **Arquivos:**
  - Criar: `src/Capataz.Core/Jobs/TextCritic.cs`, `src/Capataz.Core/Jobs/JobRunner/TextReviewStep.cs`, `tests/Capataz.Tests/TextCriticTests.cs`.
  - Modificar: `src/Capataz.Core/Kinds/KindDefinition.cs` (adicionar `string? TextRubric = null` no fim), `JobRunner.cs` (chamar `TextReviewStep` após `CheckStep` para kinds com `TextRubric`), `ServiceCollectionExtensions.cs`, `Support/Build.cs`.
- **Mudança:**
  - Espelha o fluxo de `src/Capataz.Core/Jobs/JobRunner/VisualStep.cs` usando `ITextCompletion` (sem exigir modelo com visão, respeitando `IBudgetGuard` e `IWorkerHealth`).
  - Recebe o pedido original, `BRIEF.md` (se existir) e os artefatos finais textuais (com truncamento controlado por tamanho).
  - Avalia com rubrica binária (`completeness`, `grounding`, `structure`, `tone`, `no_placeholders`); achados `blocking` disparam reparo (no máximo 2 rodadas, passando pela guarda contra regressão da Fase 1).
  - Sem checagem formal de domínio, o resultado só é marcado como verificado se as checagens estruturais + factual + crítico aprovarem; caso contrário termina `unverified: true`.

### Tarefa 3.3 — Insumos de leitura, CLI, MCP e Preview na Web UI
- **Arquivos:** `src/Capataz.Cli/NewProject.cs` (`capataz new general <pasta>`), `src/Capataz.Cli/McpTools.cs`, `src/Capataz.Cli/CliArgs.cs`, `src/Capataz.Web/src/panel/PreviewTab.tsx`, `src/Capataz.Web/src/i18n/{pt,en}/`, `src/Capataz.Core/Workspaces/WorkspaceAttachments.cs`.
- **Mudança:**
  - Disponibilizar anexos textuais (`.md`, `.txt`, `.csv`, `.json`) diretamente em `.capataz/anexos/` como leitura nas worktrees (sem precisar do truque `copiar.txt` quando são apenas insumo).
  - Adicionar `general` no seletor de tipo da Web UI, CLI e MCP.
  - Na aba **Preview**, renderizar visualização segura para `.md`, `.csv` (tabela) e `.json` (formatado), mantendo `X-Content-Type-Options: nosniff` e `Content-Security-Policy: sandbox` no endpoint `/artifacts/{id}`.

- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~GeneralKind|TextCritic|Architecture"` e `npm test` em `src/Capataz.Web`.

---

## Fase 4 — Endurecimento de `PlainFolders`, Web UI e testes `Slow` quebrados

**Objetivo:** fechar as lacunas de UX em pastas sem git e limpar a dívida de testes lentos.

### Tarefa 4.1 — UX de pastas sem git na Web UI
- **Arquivos:** seletor de pastas em `src/Capataz.Web/src/` (componentes de workspace/pasta), `src/Capataz.Web/src/store.ts`.
- **Mudança:**
  - Exibir a ação "usar esta pasta mesmo assim" durante a navegação de pastas no seletor.
  - Persistir o aceite da pasta no estado/armazenamento do workspace para não se perder ao recarregar a página.

### Tarefa 4.2 — Conferência visual automatizada da Web UI
- **Arquivos:** `tests/Capataz.Tests/UiCapture.cs` (e testes associados).
- **Mudança:** gerar capturas headless (Edge/Playwright) das novas superfícies: anexos com miniatura, Preview de vídeo/PDF/Markdown e fluxo de adoção de pasta sem git.

### Tarefa 4.3 — Investigar e corrigir os dois testes `Slow` falhando
- **Testes:**
  - `RouteTelemetryTests.A_job_with_a_lead_two_subtasks_and_a_repair_has_four_routes`
  - `JobAcceptTests.Accept_returns_before_the_slow_preparation_and_the_job_runs_after_it`
- **Ação:** diagnosticar causa raiz (ex.: evento final `memory.consolidated` vs `job.completed`), corrigir código ou asserção conforme o contrato real de eventos e validar com `--filter`.

---

## Fase 5 — Bateria de medição real e critérios de aceitação

**Objetivo:** substituir impressões por taxa de acerto medida em jobs reais.

### Tarefa 5.1 — Executar bateria controlada e registrar em `docs/M-generalista/relatorio.md`
1. **`motion` (HyperFrames):** 5 execuções consecutivas do caso de 2 cenas (meta: ≥ 4/5 entregues e verificadas sem regressão no reparo) + 1 execução narrada (`tts` + `transcribe`) + 1 execução de dados.
2. **`document`:** 3 execuções em Marp (incluindo anexo e teste de fidelidade factual) + 2 execuções em Typst.
3. **`general` em `PlainFolders` (pasta comum sem git):**
   - Caso A: relatório analítico em Markdown a partir de 2 anexos de texto/CSV.
   - Caso B: transformação e síntese de um CSV + resumo em JSON/MD.
   - Caso C: documento multi-seção com `BRIEF.md` e consolidação em `out/`.

### Tarefa 5.2 — Atualizar documentação
- **Arquivos:** `docs/kinds.md`, `docs/config.md`, `docs/PLANO.md`.
- **Mudança:** documentar o tipo `general`, `FactualAudit`, guarda contra regressão no reparo e os números reais medidos na Fase 5.

---

## Riscos e pontos de replanejamento ("Re-plan if")
- **Replanejar se** a taxa de sucesso do HyperFrames em 5 execuções ficar abaixo de 60% mesmo após a Fase 1: o gargalo então não é o orquestrador, mas a estratégia de geração de cenas (ex.: reduzir o volume de regras de prompt substituindo por templates/componentes pré-validados no scaffold).
- **Replanejar se** `FactualAudit` gerar falsos positivos frequentes em documentos legítimos (ex.: números de seção, anos ou exemplos pedidos explicitamente): ajustar para modo `warning` por padrão ou exigir lista branca de seções.
- **Replanejar se** `WorktreeAssets` com `ReadOnly` quebrar ferramentas de build/render (ffmpeg/node/typst) que tentem abrir arquivos grandes com flag de escrita: nesse caso, manter leitura/escrita apenas por cópia sob demanda ou isolar em diretório de entrada somente leitura.
- **Replanejar se** os dois testes `Slow` revelarem mudança intencional de arquitetura de eventos (ex.: `memory.consolidated` emitido após `job.completed`): alinhar o contrato de eventos antes de alterar o teste.
