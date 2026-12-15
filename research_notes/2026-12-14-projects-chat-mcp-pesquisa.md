# Pesquisa: Projects (Workspaces) focados em Chat com MCP e uso híbrido (Code + Chat) no Capataz

**Data:** 2026-12-14  
**Contexto:** Uso de Projects (Workspaces) no Capataz para fluxos majoritariamente de chat governados por instruções densas e servidores MCP no homelab (ex.: Vault Obsidian / Programador Filósofo, `pf_*`, `yt_*`, `arco_*`, `vidiq_*`), mantendo ou não um repositório Git local (`E:\Obsidian`) e permitindo misturar threads de `Chat` e `Code` no mesmo Project.

---

## 1. O que o Capataz já resolve hoje

A estrutura atual de Workspaces já entrega a base de compartilhamento de contexto:
- **Injeção unificada em Chat/Question e Code/Job:** `WorkspaceContextBuilder.BuildAsync` (`src/Capataz.Core/Workspaces/WorkspaceContextBuilder.cs`) monta os blocos `## Project instructions` e `## Project knowledge` com limite padrão de `DefaultMaxChars = 16_000` (`MaxFileChars = 4_000` por arquivo).
- **Pontos de injeção:** tanto `DirectAnswerer.BuildProjectContextAsync` (`src/Capataz.Core/Jobs/DirectAnswerer.cs`) quanto `JobScheduler` (`src/Capataz.Core/Jobs/JobScheduler.cs`) injetam esse contexto.
- **Agrupamento de conversas:** threads de `Question` e `Code` compartilham o mesmo `WorkspaceId` e aparecem juntas no Project.
- **Nota sobre `InstructionsMode`:** para instruções manuais extensas (ex.: ~6 mil chars), o Project deve permanecer com `InstructionsMode = "manual"`, pois `WorkspaceInstructionsSynthesizer` usa `WorkspaceOptions.MaxInstructionsChars = 6000` (`src/Capataz.Core/CapatazOptions.cs`) para resumir/reescrever instruções.

---

## 2. Diagnóstico das 3 travas no código atual

### Trava 1 — Workers desligam ou não recebem servidores MCP
- **`ClaudeWorker` (`src/Capataz.Core/Workers/ClaudeWorker.cs`):**
  - `BuildArguments` executa com `--restricted`, `--tools` restrito a `Read,Edit,Write,Glob,Grep` (ou `Read,Glob,Grep` em read-only) e `--disallowedTools Bash,PowerShell,WebFetch,WebSearch`.
  - Com `options.StablePrefix` ativo, passa `--disable-slash-commands` e `--strict-mcp-config` **sem** `--mcp-config`, zerando qualquer servidor MCP.
- **`AcpWorker` (`src/Capataz.Core/Workers/AcpWorker.cs`):**
  - Na chamada `session/new` (linha 318), envia fixamente `mcpServers = Array.Empty<object>()`.
- **`CodexWorker` (`src/Capataz.Core/Workers/CodexWorker.cs`):**
  - Roda `codex exec --json --ephemeral --sandbox read-only|workspace-write -C ...` sem injeção dinâmica de MCP por workspace (lê apenas `config.toml`).
- **`OpenCodeWorker` (`src/Capataz.Core/Workers/OpenCodeWorker.cs`):**
  - Executa `opencode run --format json -m ... --dir ...` sem gerar configuração de MCP por workspace.
- **`GeminiWorker` (`src/Capataz.Core/Workers/GeminiWorker.cs`):**
  - Usa a API REST `generateContent` com `ToolDeclarations` fixos em C#, sem cliente MCP integrado.

### Trava 2 — Modo `Question` é hard-coded para Q&A read-only sobre código
- **`SubtaskPrompt.BuildQuestion` (`src/Capataz.Core/Jobs/SubtaskPrompt.cs`):**
  - Abre com `"Answer the question below about the code in this repository."`, injeta `## Repository map` e fecha com `WorkerPrompts.ReadOnly`.
- **`DirectAnswerer.TryAnswerAsync` (`src/Capataz.Core/Jobs/DirectAnswerer.cs`):**
  - Tira um snapshot de `HEAD` + `git status` antes e depois do turno (`SnapshotAsync`) e falha o job com `RepoChangedReason` (`"o repositório mudou durante a resposta"`) se qualquer arquivo no repositório mudar.
- **`ClaudeRouter` (`src/Capataz.Core/Jobs/ClaudeRouter.cs`):**
  - Classifica `question: true` apenas quando o pedido precisa só ler o repositório. Pedidos de escrita via MCP (ex.: registrar nota/ideia no vault) podem ser classificados como alteração de código e abrir plano/worktree/merge.

### Trava 3 — Todo job exige `RepoPath` como repositório Git válido
- **`WorkspaceModels.cs`:** `Workspace.RepoPath` já é `string?` (opcional).
- **`JobService.ValidateAsync` (`src/Capataz.Core/Jobs/JobService.cs`):**
  - Valida `repoPath` obrigatório e chama `worktrees.GetRepositoryRootAsync` / `ResolveCommitAsync` (linhas 318–333) **antes** de resolver `workspaceId` (linha 339).
- **`DirectAnswerer.TryAnswerAsync` (`src/Capataz.Core/Jobs/DirectAnswerer.cs`):**
  - Chama `git rev-parse HEAD` em `job.RepoPath` e compara com `job.BaseCommit` (linhas 79–81).

---

## 3. Pesquisa de soluções por trava

### Solução para a Trava 1 (MCPs configuráveis por Workspace)
Centralizar o catálogo de servidores MCP em `CapatazOptions.McpServers` (`capataz.json`) e permitir que cada `Workspace` selecione uma lista de nomes (`McpServers`), repassada via `WorkerSettings`:

1. **Claude Code CLI (`ClaudeWorker`):**
   - `--mcp-config <caminho-json>` + `--strict-mcp-config` isola o run para carregar **somente** os MCPs selecionados pelo Workspace (sem vazar MCPs globais para projetos de código comuns).
   - `--allowedTools "mcp__<nome>__*"` pré-aprova as ferramentas MCP para execução não-interativa com `-p`.
   - Em modo Chat com MCP, manter `--tools Read,Glob,Grep` garante leitura local sem risco de edição direta em disco, enquanto a escrita ocorre exclusivamente pelo MCP.
2. **ACP (`AcpWorker` — Copilot, Antigravity, etc.):**
   - A especificação do Agent Client Protocol (`session/new`) define `mcpServers` aceitando `stdio` (obrigatório em todos os agentes ACP: `name`, `command`, `args`, `env`) e, quando anunciado em `agentCapabilities.mcpCapabilities`, `http` (`type: "http"`, `name`, `url`, `headers`) e `sse` (`type: "sse"`, `name`, `url`, `headers`).
   - Se um agente ACP não suportar `http`/`sse` nativamente, um bridge `stdio` (ex.: `mcp-remote`) resolve de forma uniforme.
3. **Demais workers (paridade futura — Fase 3):**
   - **OpenCode:** passar arquivo JSON temporário via variável de ambiente `OPENCODE_CONFIG` (`"mcp": { ... }`).
   - **Codex CLI:** lê `[mcp_servers.<name>]` em `config.toml`; conexões HTTP remotas funcionam fora do bloqueio de rede de subprocessos do sandbox (`[sandbox_workspace_write] network_access = true` só é necessário se subprocessos/stdio precisarem de rede).
   - **GeminiWorker:** exige cliente MCP em C# (ex.: SDK `ModelContextProtocol`) para converter `tools/list` em `functionDeclarations`.

**Por que manter MCP em vez de operar direto no `E:\Obsidian` local?**  
O servidor MCP no homelab já centraliza regras de consistência (commit/push automático, carimbo `atualizado`, atualização de `Agora.md`/mapa/links, trava `propor_script`) e compartilha o estado com Claude Web/Mobile e ChatGPT. Contornar o MCP editando `.md` direto no disco local criaria divergência de Git e pularia esses ganchos.

### Solução para a Trava 2 (Modo explícito `Chat` separado de `Question`)
- Criar o modo `Chat` (`CreateJobRequest.Chat`, `JobCreated.Chat`, `WorkspaceModes.Chat = "chat"`):
  - **`SubtaskPrompt.BuildChat`:** prompt neutro sem `"about the code in this repository"`, sem `RepoMap` forçado e sem `WorkerPrompts.ReadOnly`/`EditOnly`. Mantém `## Project instructions`, `## Project knowledge` e `## Earlier conversation`.
  - **Bypass do `ClaudeRouter`:** vai direto para o `DirectAnswerer` com o `DefaultWorker`/`DefaultModel` do Workspace (sem risco de disparar worktree por pedir uma ação via MCP).
  - **Sem `SnapshotAsync` / `RepoChangedReason`:** permite que o turno opere via MCP sem falhar por mudança de estado externo ou sync de fundo.
  - **Convivência Code + Chat:** no mesmo Project, o usuário pode manter `DefaultMode = "chat"` para operar via MCP e alternar manualmente para `Code` quando quiser abrir worktree para editar código (ex.: scripts `pf.py` em `E:\Obsidian`).

### Solução para a Trava 3 (`RepoPath == null` no modo Chat)
- Inverter a ordem em `JobService.ValidateAsync`: resolver `workspaceId` **antes** da validação de `repoPath` para herdar `RepoPath`, `DefaultMode`, `DefaultWorker` e `DefaultModel`.
- Se `isChat == true` e `repoPath` for nulo/vazio:
  - Permitir `RepoRoot = ""`, `BaseRef = ""`, `BaseCommit = ""`.
  - No `DirectAnswerer`, quando `string.IsNullOrEmpty(job.RepoPath)`, pular `git rev-parse HEAD`, `SnapshotAsync` e `RepoMapAsync`, usando `<DataDirectory>/workspace-files/{workspaceId}` como `workingDirectory` (transformando os arquivos enviados ao Workspace na própria "caixa de entrada" local do projeto).
- Se `isChat == false` (modo `Code` / `Question` de código) e `repoPath` continuar vazio, manter erro de validação exigindo repositório Git.

---

## 4. Roadmap em 3 fases

1. **Fase 1:** Catálogo de `McpServers` no `CapatazOptions` + `McpServers` e `DefaultMode` no `Workspace` + suporte a MCP no `ClaudeWorker` e `AcpWorker` + modo `Chat` (`BuildChat`, bypass do router, sem snapshot).
2. **Fase 2:** `RepoPath == null` no modo `Chat` (`JobService` + `DirectAnswerer` com fallback de `cwd` para `workspace-files/{workspaceId}`).
3. **Fase 3 (posterior):** Paridade de MCP para `OpenCodeWorker` (`OPENCODE_CONFIG`), `CodexWorker` e cliente MCP no `GeminiWorker`.
