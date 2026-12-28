# Plano de Implementação — Usabilidade do Modo Chat em Projects (Workspaces)

## Situação em 28/12/2026

- Feito: `WorkspaceCreateModal`, `WorkspaceHub`, `ProjectContextDrawer` com `context-budget` e MCP por sessão, starter prompts,
- anexos por arrastar no `Composer`, editar pedido no `JobBlock`, exportar conversa.
- Falta (código): Painel de Leitura (4.4), deixado fora pelo dono no `.claude/plans/2026-12-28-pendencias-pos-fechamento.md`.
- Critérios visuais das fases (streaming sem salto, identidade, estados vazios): não confirmado.

**Data:** 2026-12-15  
**Escopo:** Melhorar a experiência conversacional (`Chat`) dentro de Projects (`Workspaces`) no Capataz, incorporando os melhores padrões de mercado (Claude Projects, ChatGPT Projects, LibreChat, NotebookLM e Cherry Studio) sem quebrar nem complicar o fluxo atual de `Code` e repositórios Git.

---

## 1. Contexto, Não-Objetivos e Invariantes

### Objetivo
Transformar o modo `Chat` em Projects no Capataz em uma interface verdadeiramente *chat-first*: criação e gestão fluida de projetos, streaming contínuo sem saltos de layout, chamadas MCP legíveis, painel lateral de contexto com visibilidade de capacidade, controle granular de conhecimento e ações conversacionais avançadas (bifurcar, trocar modelo, salvar resposta no projeto, anexar arquivos por turno e templates rápidos).

### Não-Objetivos (fora do escopo)
- Colaboração multi-usuário, RBAC, compartilhamento por link público ou SSO.
- Banco vetorial / indexação RAG pesada obrigatória (o modelo de contexto curado + budget visível + leitura sob demanda/MCP resolve melhor para uso pessoal/homelab).
- Geração nativa de áudio/podcast ou imagens (podem ser acopladas via MCP quando necessário).

### Invariantes Obrigatórias
1. **Zero regressão em `Code`:** Projetos em modo `code` e sessões soltas de código mantêm exatamente o fluxo, controles (`modo`, `plano`, `corrida`, `reproTest`, worktrees, `DiffView`, `merge`) e comportamento atuais.
2. **Contratos HTTP retrocompatíveis:** Alterações em DTOs e endpoints devem ser estritamente aditivas (campos opcionais com default nulo/seguro).
3. **Segurança de credenciais MCP:** `Headers` e `Env` de `CapatazOptions.McpServers` nunca são retornados em endpoints ou expostos na UI; `GET /workspaces/mcp-servers` expõe apenas `name`, `type`, `url` e `command`.
4. **Higiene de HTML/Markdown e Paths:** Todo Markdown renderizado (incluindo instruções do projeto) deve passar por `markdownHtml()` (`DOMPurify`); leituras/gravações em `workspace-files/{workspaceId}` devem manter proteção contra path traversal.
5. **Validação obrigatória por fase:** Nenhuma fase é considerada concluída sem testes unitários novos para o comportamento adicionado, `dotnet test`, `npm run typecheck`, `npm test` e `npm run build` em `src/Capataz.Web` (atualizando `src/Capataz.Server/wwwroot/*`).

---

## Fase 1 — Correções Estruturais de Projetos, Hub, Sidebar e Identidade no Chat

**Objetivo:** Eliminar fluxos quebrados/incompletos de criação, navegação, Markdown, filtro e identificação visual de Projects (especialmente em projetos de Chat sem `repoPath`).

### 1.1 Modal dedicado de criação de Projeto (`WorkspaceCreateModal`)
- **Problema atual:** Clicar em `+ Novo projeto` em `Sidebar.tsx` ou em `Novo projeto…` em `CommandPalette.tsx` chama `openWorkspaceHub(null); paletteOpen.value = true;`, reabrindo a paleta em loop sem nenhum formulário de criação.
- **Arquivos:**
  - `src/Capataz.Web/src/WorkspaceCreateModal.tsx` (novo)
  - `src/Capataz.Web/src/workspaces.ts`
  - `src/Capataz.Web/src/App.tsx`
  - `src/Capataz.Web/src/Sidebar.tsx`
  - `src/Capataz.Web/src/CommandPalette.tsx`
  - `src/Capataz.Web/src/styles.css`
- **O que implementar:**
  1. Exportar signal `createWorkspaceModalOpen = signal<boolean>(false)` e helper `openCreateWorkspaceModal()` em `workspaces.ts`.
  2. Criar `WorkspaceCreateModal` (padrão `.modal-back` / `.modal` existente) com:
     - **Nome** (obrigatório, foco inicial).
     - **Descrição** (opcional).
     - **Modo padrão:** seletor segmentado `Chat` (`chat`) vs `Code` (`code`).
     - **Repositório / Pasta (opcional):** botão para escolher pasta via `openPicker(...)`, com opção de limpar (`null`). Exibir aviso discreto se `Code` estiver selecionado sem pasta (embora o usuário possa vincular depois).
     - **Modo de memória:** `Herda do repositório` (`inherit`) vs `Isolada no projeto` (`project_only`).
     - **Servidores MCP:** checkboxes carregados via `loadMcpServers()`.
  3. Ao confirmar, chamar `createWorkspace(...)`, fechar o modal e oferecer ação direta consistente (abrir o Hub do projeto criado ou iniciar nova sessão nele; padrão recomendado: abrir o Hub se o usuário quiser configurar instruções/conhecimento ou botão secundário *"Criar e iniciar chat"*).
  4. Trocar os gatilhos em `Sidebar.tsx` e `CommandPalette.tsx` para chamar `openCreateWorkspaceModal()`.

### 1.2 Consertar ações stubadas, Markdown e Quick Composer no `WorkspaceHub.tsx`
- **Arquivos:**
  - `src/Capataz.Web/src/WorkspaceHub.tsx`
  - `src/Capataz.Web/src/markdown.ts`
  - `src/Capataz.Web/src/styles.css`
- **O que implementar:**
  1. **Aba `Sessões`:** substituir os comentários `/* TODO */`:
     - `onOpen`: chamar `openSession(thread.rootId); openWorkspaceHub(null);`.
     - `onRename`: adicionar estado inline de edição na `SessionRow` (ou no Hub) chamando `patchThreadMeta(thread.rootId, { title })` com suporte a `Enter`/`Escape`.
     - `onSplit`: chamar `splitThread(thread.rootId)` e abrir `newSession(seed.repoPath ?? undefined, { workspaceId: seed.workspaceId ?? id, baseRef: seed.suggestedBaseRef ?? undefined, initialPrompt: seed.summaryCheckpoint || undefined, defaultMode: (ws.defaultMode as WorkspaceMode) ?? undefined })`, fechando o Hub (`openWorkspaceHub(null)`).
  2. **Renderização segura de Instruções:** substituir `dangerouslySetInnerHTML={{ __html: ws.instructions }}` e `dangerouslySetInnerHTML={{ __html: ws.pendingInstructions }}` por `markdownHtml(...)` (com `enhanceMarkdown` via componente ou ref), garantindo formatação Markdown real e sanitização contra XSS.
  3. **Quick Composer do Hub:**
     - Permitir envio com `Enter` (com `Shift+Enter` para quebra de linha) no `<textarea>`.
     - Substituir os `<select>` nativos por `<MenuPill>` (consistência visual com o restante da UI).
     - Quando `composerMode2 === 'chat'`, ocultar os seletores `composerMode` (`Auto/Pergunta/Mudança`) e `composerPlan` (`Plano`).
     - Na chamada `sendPrompt(sessionKey, promptText, ...)`: repassar efetivamente `composerMode`, `composerPlan === 'auto' ? undefined : composerPlan` e `composerWorker === 'auto' ? undefined : composerWorker` (em vez de `'auto'` fixo).

### 1.3 Sidebar, Filtro de Projetos e Títulos Automáticos
- **Arquivos:**
  - `src/Capataz.Web/src/Sidebar.tsx`
  - `src/Capataz.Web/src/TabBar.tsx`
  - `src/Capataz.Web/src/Pane.tsx`
  - `src/Capataz.Web/src/CommandPalette.tsx`
  - `src/Capataz.Web/src/store.ts`
- **O que implementar:**
  1. **Separar expandir/recolher de abrir o Hub em `WorkspaceItem` (`Sidebar.tsx`):**
     - A seta `chev` deve ser um botão dedicado que chama apenas `toggle(ws.workspace.id, open)`.
     - Clicar no nome/ícone do projeto abre `openWorkspaceHub(ws.workspace.id)`.
  2. **Filtro unificado na Sidebar (`query`):**
     - Aplicar `words` também em `workspaceSummaries` e suas `sessions`: se o nome/descrição do projeto casar, manter o projeto e suas sessões; caso contrário, filtrar as sessões pelo `threadDisplayTitle(thread)` e pelos prompts dos jobs (`t.jobs.some(...)`), ocultando projetos sem correspondência durante a busca.
  3. **Exibição e atualização de títulos automáticos:**
     - Usar `threadDisplayTitle(thread)` em `TabBar.tsx` (com `clip(..., 28)`), `Pane.tsx` (`title` do painel) e `CommandPalette.tsx` (`sessionItems`).
     - Em `store.ts` (`refreshJob`), quando um job raiz (`!j.continuesFrom`) transicionar para terminal (`was && !was.isTerminal && j.isTerminal`), agendar chamada leve de `loadThreadMeta()` (com debounce curto, ex.: 1.5s, para capturar o título gerado em segundo plano pelo `ThreadTitleService`).

### 1.4 Identidade do Projeto sempre visível (incluindo Chat sem `repoPath`)
- **Arquivos:**
  - `src/Capataz.Web/src/Pane.tsx`
  - `src/Capataz.Web/src/TabBar.tsx`
  - `src/Capataz.Web/src/Composer.tsx`
  - `src/Capataz.Web/src/styles.css`
- **O que implementar:**
  1. **`Pane.tsx`:** exibir o badge clicável `workspaceName` no `.pane-head` **também no modo `single`** (remover a trava `!single` para o badge de workspace), junto de um badge discreto `Chat` quando `(thread ? thread.last.chat === true : draft?.defaultMode === 'chat')`.
  2. **`TabBar.tsx`:** quando `thread` ou `draft` tiver `workspaceId` (via `threadMetaMap` ou `draft.workspaceId`), resolver o nome do workspace. Para rascunhos sem `repoPath` e com `workspaceId`, exibir `Nova · <Nome do Projeto>`; incluir nome do workspace no `proj` da aba quando houver múltiplos contextos/projetos abertos.
  3. **`Composer.tsx`:** quando `thread` existir e `!projectPath`, se pertencer a um workspace (`workspaceName`), exibir `<span class="pill">` com o nome do projeto (e clique opcional para abrir o Hub) em vez de uma pílula vazia só com o ícone de pasta.

### Critérios de verificação da Fase 1
- `npm run typecheck`, `npm test`, `npm run build` em `src/Capataz.Web`.
- Novos testes em Vitest cobrindo: filtro de workspaces na sidebar/lógica pura, fallback de `threadDisplayTitle` e parâmetros do quick composer.

---

## Fase 2 — Experiência Chat-First no `Pane`, `Composer`, `JobBlock` e MCPs

**Objetivo:** Remover a aparência e o ruído de pipeline de CI/CD durante conversas em modo Chat, garantindo streaming fluido e visibilidade clara de ferramentas MCP.

### 2.1 Streaming contínuo sem salto de layout (`Job.tsx`)
- **Problema atual:** Enquanto `!j.isTerminal`, `JobBlock` renderiza `DecisionSection`, `Pipeline`, `SubtaskCard` ("Answer the question"), `Timeline` inteira aberta e `FinalCard` de execução; ao concluir, troca abruptamente para `renderNaturalAnswer`, causando salto visual e confusão para o usuário de chat.
- **Arquivos:**
  - `src/Capataz.Web/src/Job.tsx`
  - `src/Capataz.Web/src/styles.css`
- **O que implementar:**
  1. Unificar a renderização de turnos conversacionais (`isChatTurn = !!j && (j.chat === true || (j.question === true && !j.plan && j.subtasks.length <= 1))`) em `renderChatTurn(j)` (tratando tanto `!j.isTerminal` quanto `completed`, mantendo fluxo claro de erro/cancelamento em `failed`/`cancelled` com botões de retry/editar).
  2. **Durante a geração (`!j.isTerminal`):**
     - Renderizar dentro de `.assistant-turn` o cabeçalho com `assistantName`, `answerModel`, `typing-dots`, `<Elapsed />` e botão compacto `Parar` (`cancelJob`).
     - Logo abaixo do cabeçalho (e acima do texto), exibir uma linha/acordeão discreto de status das ferramentas em execução (ex.: *"Usando [vault] buscar nota…"* enquanto ativa, ou *"N ações executadas ▾"* clicável para expandir a `Timeline` completa sem poluir o fluxo).
     - Renderizar `d.draft` ao vivo com `MarkdownBody` à medida que chegam os eventos `answer.delta` (com placeholder sutil *"Pensando…"* apenas enquanto `d.draft` estiver vazio).
  3. **Ao concluir (`status === 'completed'`):**
     - Manter exatamente o mesmo container `.assistant-turn`, substituindo os indicadores de execução por `dur · usd4` e a barra de ações da resposta (`Copiar`, `Detalhes`).
     - Quando `j.chat === true`, manter `DecisionSection` oculto do corpo principal (acessível apenas dentro do drawer `Detalhes`), pois o roteamento em Chat é direto.

### 2.2 Formatação amigável de chamadas MCP (`activity.ts`, `Timeline.tsx`)
- **Arquivos:**
  - `src/Capataz.Web/src/activity.ts`
  - `src/Capataz.Web/src/activity.test.ts`
  - `src/Capataz.Web/src/Timeline.tsx`
  - `src/Capataz.Web/src/ui.tsx`
- **O que implementar:**
  1. Em `activity.ts`, adicionar parser para nomes de ferramentas MCP no formato Claude (`mcp__<server>__<tool>`) e formatos similares (`mcp:<server>:<tool>` / `mcp/<server>/<tool>`).
  2. Normalizar `tool` para exibição humana (substituindo `_` e `-` por espaços no nome da ferramenta) e produzir em `callText(c)` algo como `[vault] buscar nota` + `target` limpo (se houver e não for JSON bruto).
  3. Adicionar helper `mcpCallInfo(toolName)` exportado para uso também no indicador discreto de atividade do `Job.tsx`.
  4. Em `Timeline.tsx`, adicionar prop opcional `chatMode?: boolean`; quando `true`, ocultar os filtros de código `Edições` e `Testes`, mantendo `Tudo` e `Falhas`.

### 2.3 Composer adaptativo para Chat + propagação de `DefaultModel`
- **Backend:**
  - `src/Capataz.Core/Jobs/JobService.cs`
  - `src/Capataz.Core/Jobs/DirectAnswerer.cs`
  - `tests/Capataz.Tests/PromptSubmissionTests.cs`
  - **Alterações:**
    1. Em `JobService.PrepareAsync`: quando `string.IsNullOrWhiteSpace(request.Model)` e `workspaceDetail?.Workspace.DefaultModel is { Length: > 0 } defaultModel`, herdar `defaultModel` (no caminho de `chat == true`, e também quando `given` vier do workspace).
    2. Garantir em `DirectAnswerer.TryAnswerAsync` que `decision.Model` e `decision.Effort` sejam repassados em `PolicyRequest` (`PlannedModel`, `PlannedEffort`) e preservados na rota final quando aplicáveis, para que o modelo escolhido no Composer ou no `DefaultModel` do workspace realmente chegue ao `WorkerSettings`.
- **Frontend:**
  - `src/Capataz.Web/src/Composer.tsx`
  - `src/Capataz.Web/src/Pane.tsx`
  - `src/Capataz.Web/src/commands.ts`
  - `src/Capataz.Web/src/store.ts`
  - `src/Capataz.Web/src/styles.css`
  - **Alterações:**
    1. Calcular `isChat` de forma consistente no `Composer` e `Pane` (considerando `thread.last.chat`, `draft?.defaultMode === 'chat'` ou `options.chat === true`).
    2. Quando `isChat === true`:
       - Ocultar `modo` (`auto/read/change`), `plano`, aviso `sem testes` e, dentro de `opções`, ocultar `corrida` e `teste de reprodução`.
       - Em rascunho de workspace que possua `repoPath`, exibir toggle segmentado compacto `Chat | Code` (atualizando `drafts.value[k].defaultMode`).
       - Exibir seletores de **Worker**, **Modelo** (MenuPill com opções sugeridas por worker + entrada livre/customizada) e **Esforço** diretamente na linha principal do composer.
       - Exibir chips compactos dos servidores MCP ativos do projeto (lendo do workspace), com tooltip informando os servidores e clique abrindo o Drawer de Contexto / Hub.
       - Usar placeholders conversacionais adequados e filtrar o autocomplete `/` (`CMDS` filtrados por contexto de chat: manter `/novo`, `/separar`, `/cancelar`, `/corrigir`; ocultar `/planejar`, `/executar`, `/sem-plano`, `/diff`, `/merge`, `/descartar`, `/sincronizar`).

### 2.4 Empty State contextual do Projeto (`Pane.tsx`)
- **Arquivos:** `src/Capataz.Web/src/Pane.tsx`, `src/Capataz.Web/src/styles.css`.
- **O que implementar:**
  1. Corrigir em `Empty`: quando `draft?.workspaceId` estiver definido, usar exclusivamente `draft.projectPath` (nunca cair em `activeProject.value`).
  2. Quando `draft?.workspaceId` existir (e especialmente em modo `Chat`), substituir o texto genérico de Git/branches por um cartão limpo de boas-vindas do Projeto:
     - Nome e descrição do Projeto.
     - Chips informativos do contexto ativo (`Instruções ativas`, `N itens de conhecimento`, `MCPs: ...` ou aviso discreto se vazio).
     - Botão rápido para abrir o **Contexto do Projeto** (Drawer/Hub).
     - Até 3 sessões recentes do mesmo projeto para retomada em 1 clique.

### Critérios de verificação da Fase 2
- `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter "FullyQualifiedName~PromptSubmission|FullyQualifiedName~DirectAnswerer|FullyQualifiedName~Workspace"`
- `npm run typecheck`, `npm test`, `npm run build` em `src/Capataz.Web`.
- Novos testes: parser MCP em `activity.test.ts` e herança/propagação de `DefaultModel` em `PromptSubmissionTests.cs`.

---

## Fase 3 — Project Context Drawer, Budget Visível, Controle de Conhecimento e Override de MCP por Turno

**Objetivo:** Tornar o contexto do projeto transparente e editável lado a lado com o chat, com medidor de capacidade real e controle de MCPs por sessão/turno.

### 3.1 Backend — Diagnóstico de Budget, Edição de Itens de Contexto e Override de MCP
- **Arquivos:**
  - `src/Capataz.Core/CapatazOptions.cs`
  - `src/Capataz.Core/Workspaces/WorkspaceModels.cs`
  - `src/Capataz.Core/Workspaces/WorkspaceContextBuilder.cs`
  - `src/Capataz.Core/Workspaces/IWorkspaceStore.cs`
  - `src/Capataz.Core/Persistence/SqliteWorkspaceStore.cs`
  - `src/Capataz.Core/Workspaces/WorkspaceFileStore.cs`
  - `src/Capataz.Server/WorkspaceEndpoints.cs`
  - `src/Capataz.Core/Jobs/JobModels.cs`
  - `src/Capataz.Core/Events/JobEvents.cs`
  - `src/Capataz.Core/Jobs/JobService.cs`
  - `src/Capataz.Core/Jobs/DirectAnswerer.cs`
- **O que implementar:**
  1. **Budget configurável em `WorkspaceOptions` (`CapatazOptions.cs`):** adicionar `ContextMaxChars` (default `32_000`) e `MaxContextFileChars` (default `12_000`). Repassar esses valores em `DirectAnswerer.BuildProjectContextAsync` e `JobScheduler` (mantendo as constantes `WorkspaceContextBuilder.DefaultMaxChars` / `MaxFileChars` como fallback padrão para não quebrar assinaturas/testes existentes).
  2. **Relatório estruturado em `WorkspaceContextBuilder.cs`:**
     - Criar `BuildWithReportAsync(WorkspaceDetail detail, string? repoRoot, int maxChars, int maxFileChars, string? filesRoot, CancellationToken ct)` retornando `WorkspaceContextBuildResult`:
       - `Text`, `TotalChars`, `BudgetChars`, `InstructionsChars`, `InstructionsTruncated`
       - `IReadOnlyList<WorkspaceContextItemBudget> Items` (`ItemId`, `Label`, `Kind`, `Pinned`, `IncludedChars`, `OriginalChars`, `Truncated`, `Overflow`, `Missing`).
     - Fazer `BuildAsync` delegar para `BuildWithReportAsync`.
  3. **Edição de item de contexto:**
     - Adicionar `WorkspaceContextItemPatch(string? Label = null, string? Value = null, bool? Pinned = null, int? SortOrder = null)` e `UpdateContextItemAsync(...)` em `IWorkspaceStore` e `SqliteWorkspaceStore`.
  4. **Leitura segura de arquivo enviado:**
     - Adicionar `ReadTextFileAsync(string workspaceId, string storedName, CancellationToken ct)` em `WorkspaceFileStore` com a mesma validação anti-traversal de `DeleteFile`.
  5. **Novos endpoints em `WorkspaceEndpoints.cs`:**
     - `GET /workspaces/{id}/context-budget` → retorna o resumo do budget e o status de cada item (`TotalChars`, `BudgetChars`, `Items`, sem expor conteúdo bruto).
     - `PATCH /workspaces/{id}/context/{itemId}` → atualiza `pinned`, `label`, `value` (para notas) e `sortOrder`.
     - `GET /workspaces/{id}/files/{itemId}` → retorna `{ id, label, content }` para preview de arquivos/notas na UI.
  6. **Override de MCPs por job/turno:**
     - Adicionar `IReadOnlyList<string>? McpServers = null` em `CreateJobRequest` e `JobCreated` (gravar em `JobService.ValidateAsync`/`PrepareAsync`, validando que os nomes informados existem em `CapatazOptions.McpServers`).
     - Em `DirectAnswerer.ResolveMcpServersAsync`: quando `job.McpServers is not null` (inclusive lista vazia `[]` para desativar MCPs naquele turno), usar `job.McpServers`; quando `null`, herdar `detail.Workspace.McpServers`.

### 3.2 Frontend — `ProjectContextDrawer` acoplado ao `Pane`
- **Arquivos:**
  - `src/Capataz.Web/src/ProjectContextDrawer.tsx` (novo)
  - `src/Capataz.Web/src/Pane.tsx`
  - `src/Capataz.Web/src/workspaces.ts`
  - `src/Capataz.Web/src/types.ts`
  - `src/Capataz.Web/src/store.ts`
  - `src/Capataz.Web/src/styles.css`
- **O que implementar:**
  1. Botão `Contexto` no `.pane-head` sempre que a sessão ou rascunho tiver `workspaceId`, com contagem de itens e indicador visual caso haja `pendingInstructions` ou algum item truncado/em overflow.
  2. Reaproveitar a infraestrutura de drawer lateral direito redimensionável do `SessionDecisions` (`inspectorWidth`, `insp-resizer`), mantendo `Contexto` e `Decisões` mutuamente exclusivos no mesmo `Pane`.
  3. Conteúdo do `ProjectContextDrawer`:
     - **Medidor de capacidade:** barra de progresso (`totalChars / budgetChars` e percentual) com badges de alerta para instruções truncadas, arquivos cortados ou itens em overflow.
     - **Instruções do Projeto:** leitura em Markdown (`markdownHtml`), banner de *Proposta pendente* com ações `Aplicar`/`Descartar` e edição rápida inline.
     - **Conhecimento:** lista de itens (`pinned` primeiro) com botão de **Fixar/Desafixar** (`PATCH`), **Visualizar/Editar** (`GET /files/{itemId}` ou nota inline), **Remover**, criação rápida de **Nota** e área de **drag-and-drop** de arquivos direto no drawer (`uploadWorkspaceFile`).
     - **Servidores MCP (nesta sessão):** lista dos MCPs configurados no projeto com checkboxes para ativar/desativar na sessão atual via `setPaneOptions(k, { mcpServers })` (enviado em `POST /jobs` via `store.ts`) + atalho para abrir Configurações completas no Hub.

### Critérios de verificação da Fase 3
- Testes C#: `WorkspaceContextBuilder` (`BuildWithReportAsync` com truncamento/overflow), `SqliteWorkspaceStore.UpdateContextItemAsync`, endpoints `context-budget`, `PATCH context`, `GET files` e override de `McpServers` em `JobService`/`DirectAnswerer`.
- `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter "FullyQualifiedName~Workspace|FullyQualifiedName~DirectAnswerer|FullyQualifiedName~PromptSubmission"`
- `npm run typecheck`, `npm test`, `npm run build` em `src/Capataz.Web`.

---

## Fase 4 — Ações Conversacionais Avançadas, Anexos por Turno, Starter Prompts e Painel de Leitura

> **Substituída** (2026-12-16) pelo plano da interface Prumo, parte 2 (`docs/interface-prumo-implementation-plan.md`),
> que entregou estes recursos. O texto abaixo fica como registro.

**Objetivo:** Entregar os recursos de produtividade que diferenciam um workspace de chat moderno (LibreChat + NotebookLM + Claude Artifacts) aproveitando a arquitetura de event-sourcing e multi-painel do Capataz.

### 4.1 Ações por mensagem no Chat (`Job.tsx`, `Pane.tsx`, `store.ts`)
- **"Salvar no Projeto":** botão na barra de ações da resposta (`.answer-actions`, visível quando a thread tem `workspaceId`) que abre um popover compacto com título sugerido e escolha entre `Nota` (`addWorkspaceContext`) ou `Arquivo .md` (`uploadWorkspaceFile`), atualizando o cache do workspace.
- **"Refazer / Trocar modelo":** menu na resposta com:
  - *Tentar novamente* (reenvia o mesmo prompt continuando do turno anterior `jobs[i - 1]?.id`, ou nova sessão se `i === 0`).
  - *Refazer com outro worker/modelo* (abre seletor rápido e dispara nova ramificação).
  - *Comparar lado a lado* (abre nova sessão em `split` com `continuesFrom` equivalente e outro worker selecionado).
- **"Editar & Bifurcar (Fork)":** botão na bolha do usuário (`bubble-row`) que abre uma nova sessão (ou `split`) continuando de `jobs[i - 1]?.id` (ou rascunho no mesmo workspace se `i === 0`) já preenchida com o texto do prompt para edição sem apagar a linha original.

### 4.2 Anexos por turno no Composer (Drag-and-drop + botão `+`)
- **Arquivos:** `src/Capataz.Web/src/Composer.tsx`, `src/Capataz.Web/src/styles.css`.
- **O que implementar:**
  1. Aceitar drag-and-drop e botão `+ Anexar` no `Composer` para arquivos de texto/código (`.md,.txt,.json,.yaml,.yml,.csv,.xml,.sql,.cs,.ts,.js,.py`).
  2. Exibir pills de anexo acima do textarea com nome, tamanho em chars e duas ações explícitas:
     - **Só nesta mensagem** (padrão): ao enviar, anexa o conteúdo delimitado em blocos Markdown ao prompt enviado (com alerta visual caso o total passe de um limite seguro, ex. 40k chars).
     - **Salvar no Projeto** (disponível quando em um workspace): envia via `uploadWorkspaceFile` para a base permanente do projeto e remove da lista efêmera.

### 4.3 Starter Prompts (Templates rápidos por Projeto)
- **Backend:**
  - `src/Capataz.Core/Workspaces/WorkspaceModels.cs`: adicionar `public sealed record WorkspaceStarterPrompt(string Title, string Prompt, string? Command = null);` e `IReadOnlyList<WorkspaceStarterPrompt>? StarterPrompts = null` em `Workspace` e `WorkspaceUpsert`.
  - `src/Capataz.Core/Persistence/` (`WorkspaceEntity`, `CapatazDbContext`, `SqliteWorkspaceStore`, nova migration EF Core + `.Designer.cs` + `CapatazDbContextModelSnapshot` seguindo o padrão de `20261214224318_AddWorkspaceMcpFields.cs`): adicionar coluna `StarterPromptsJson` (`string?`).
- **Frontend:**
  - `src/Capataz.Web/src/types.ts`, `src/Capataz.Web/src/WorkspaceHub.tsx`, `src/Capataz.Web/src/Pane.tsx`, `src/Capataz.Web/src/Composer.tsx`.
  - CRUD simples de templates no `WorkspaceHub.tsx`.
  - Renderizar os starter prompts como chips clicáveis no `Empty` do Projeto (preenchendo ou enviando imediatamente).
  - Quando o starter prompt tiver `command` (ex.: `roteiro`), incluí-lo dinamicamente no autocomplete `/` do `Composer` dentro daquele projeto.

### 4.4 Painel de Leitura (Artifact Leve) + Exportar Conversa
- **Arquivos:** `src/Capataz.Web/src/Job.tsx`, `src/Capataz.Web/src/Pane.tsx`, `src/Capataz.Web/src/CommandPalette.tsx`, `src/Capataz.Web/src/markdown.ts`, `src/Capataz.Web/src/styles.css`.
- **O que implementar:**
  1. Em respostas longas ou blocos de código grandes, oferecer botão **"Abrir no painel"** no `Job.tsx`, exibindo o conteúdo no drawer lateral direito em modo leitura ampla (Markdown formatado, cópia limpa e botão *"Salvar como arquivo no Projeto"*).
  2. Ação **"Exportar conversa (.md)"** no menu/header da sessão e na `CommandPalette`, gerando um arquivo `.md` limpo com título, projeto e todos os turnos (prompt + resposta) para download local.

### Critérios de verificação da Fase 4
- Testes EF Core e endpoints para `StarterPrompts` (`WorkspaceStoreTests`, `WorkspaceV2EndpointsTests`).
- Suíte completa: `dotnet test Capataz.sln --blame-hang-timeout 90s --blame-hang-dump-type none`.
- Frontend: `npm run typecheck`, `npm test`, `npm run build` em `src/Capataz.Web`.

---

## Ordem Recomendada de Execução no Capataz

| Fase | Escopo principal | Risco | Dependência | Validação |
| :--- | :--- | :--- | :--- | :--- |
| **Fase 1** | Modal de criação, Hub TODOs, Markdown, Sidebar, Identidade do Projeto | Baixo | Nenhuma | `npm run typecheck && npm test && npm run build` |
| **Fase 2** | Streaming contínuo, MCP legível, Composer Chat, `DefaultModel`, Empty State | Médio | Fase 1 | `dotnet test` (filtrado) + `npm test && npm run build` |
| **Fase 3** | Context Drawer, Budget API, Edição/Pin de itens, Override de MCP | Médio-Alto | Fases 1 e 2 | `dotnet test` (filtrado) + `npm test && npm run build` |
| **Fase 4** | Ações de turno (fork/refazer/salvar), anexos no composer, Starter Prompts (migration), Artifact/Export | Médio-Alto | Fases 1–3 | `dotnet test Capataz.sln` + `npm test && npm run build` |
