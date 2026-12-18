# Comparativo: Orquestração e Planejamento — Capataz vs DSH Agent-Teams vs Claude Sub-Agents / Agent Teams

**Data:** 2026-12-17  
**Objetivo:** Analisar como cada sistema faz orquestração e planejamento, identificar pontos fortes e propor melhorias para o Capataz.

---

## Visão Geral das Três Abordagens

| Aspecto | **Capataz** | **DSH Agent-Teams** | **Claude Sub-Agents / Agent Teams** |
|---------|-------------|---------------------|-------------------------------------|
| **Paradigma** | Lead planeja → Workers executam em worktrees isoladas | Role-based DAG de subagentes concorrentes | Lead coordena teammates independentes com task list compartilhada |
| **Unidade de trabalho** | Job → Plan (subtasks) → Subtask (worker) | Mission → Roles (com dependências) → Role subagent | Task list (pending/in-progress/completed) → Teammate claim |
| **Isolamento** | Git worktrees por subtask | Process-local, context windows independentes | Context windows independentes por teammate |
| **Comunicação** | Event log estruturado + handoffs | Eventos `team/*` duráveis | Mailbox (JSON files) + task list compartilhada |
| **Modelo de execução** | Sequencial por wave, paralelo dentro da wave | DAG com concorrência limitada (max 4) | Auto-coordenação via claim + mensagens diretas |

---

## 1. Capataz (Projeto Atual)

### Arquitetura de Planejamento
- **Lead** (`ILead`): interface única com múltiplas implementações (`ClaudeLead`, `CodexLead`, `GeminiLead`, `DshLead`, `OpenRouterLead`, `AcpLead`)
- **PlanSchema**: JSON Schema rígido com limites (max 24 subtasks, 8000 chars descrição, 200 arquivos)
- **JobPlanner**: orquestra todo o ciclo — repo map, worker list, checkout, web research, explorer trial → lead prompt → validação → retry com fallback de leads

### Prompt do Lead (LeadPrompt.cs)
```
1. Regras fixas (mesmas para todo job)
2. Formato de resposta (JSON schema)
3. Repository map (estável por repo/commit)
4. Project context (estável por projeto)
5. Job-specific constraints (workers, signals, build command)
6. Explorer handoff / Web research / Referenced files
7. Job prompt
8. Previous error (se retry)
9. OutOfTurns instruction
```

### Execução
- **Race mode**: job.Race > 1 → cada contestant recebe o request inteiro, sem lead
- **SkipPlan**: plano sintético de 1 subtask
- **StreamPlan**: subtasks raiz começam enquanto lead escreve o plano
- **Plan cache**: chave inclui prompt, commit, workers, modelo lead, build command, etc.
- **Workers** (`IWorker`): executam prompt na worktree isolada; não rodam testes/build — verificação posterior

### Qualidade / Verificação
- `JobVerifier`, `WaveVerifier`, `IntegrationVerifier`, `IntegrationReviewer`, `IntegrationRepair`
- `RaceArbiter`, `RaceJudge`, `RaceTieJudge` para modo race
- `RepairEngine` para correção iterativa

---

## 2. DSH Agent-Teams (Plugin DeepSeek Harness)

### Conceito Central
- **Mission** decomposta em **Role Assignments** executados como **DAG de dependências**
- Roles com dependências satisfeitas rodam **concorrentemente** (até `maxConcurrentRoles=4`)
- Output de cada role alimenta roles dependentes
- Falha/cancelamento de dependência → roles downstream **blocked**

### Configuração
```yaml
# Template (engineering)
roles:
  - id: planner
    prompt: "Decompose mission into implementation plan..."
  - id: implementer
    depends_on: [planner]
    prompt: "Execute the plan..."
  - id: reviewer
    depends_on: [implementer]
    prompt: "Review the implementation..."

# Ou inline roster
team:
  - name: researcher
    role: research
  - name: coder
    role: implement
```

### API
```typescript
TeamEngine.start({task, team: "engineering" | {roles[]}, run_in_background?})
→ TeamRun { runId, status, events, result, cancel(), dispose() }
```

### Eventos Duráveis (`team/*`)
- `team/start`, `team/plan`, `team/role/start`, `team/role/end`, `team/end`
- Parent request: prefix-stable para KV cache
- Child/planner requests: independentes

### Limitações Atuais
- Saídas apenas free-form text (sem JSON schema enforcement)
- Sem human-in-the-loop plan review
- Process-local apenas
- `toolFilter` por role não configurável

---

## 3. Claude Sub-Agents / Agent Teams

### Sub-Agents (Dentro de uma Sessão)
- **Contexto próprio** (context window isolado)
- **System prompt customizado** + **tool access específico**
- **Built-ins**: Explore, Plan, General-purpose
- **Custom**: Markdown com YAML frontmatter em `.claude/agents/` (project) ou `~/.claude/agents/` (user)

```yaml
# Frontmatter
name: security-reviewer
description: "Audit auth module for vulnerabilities"
tools: [Read, Write, Edit, Bash, Grep, Glob]
model: sonnet
permissionMode: manual
hooks: {PreToolUse: [...]}
mcpServers: [...]
isolation: worktree  # opcional
```

- **Invocation**: `Task` tool com `subagent_type` ou delegação automática
- **Nested**: profundidade limitada
- **Background/foreground**: `run_in_background`
- **Concorrência**: múltiplas chamadas `Task` na mesma mensagem rodam **paralelamente** (3x speedup)

### Agent Teams (Múltiplas Sessões Claude Code)
- **Team Lead**: sessão principal que spawn teammates
- **Teammates**: instâncias Claude Code independentes
- **Shared Task List**: pending/in-progress/completed + dependencies
- **Mailbox**: `~/.claude/teams/{team-name}/inboxes/{agent-name}.json`
- **Display modes**: in-process (agent panel) ou split panes (tmux/iTerm2)

### Spawning
```bash
# Via prompt natural
"Spawn 3 teammates to review PR #142: security, performance, test coverage"

# Via subagent definition
"Spawn a teammate using the security-reviewer agent type"
```

### Permissões
- In-process: segue regras live do lead (`--disallowedTools`, `--tools`, `--allowedTools`)
- Split-pane: próprias settings, `--disallowedTools`/`--tools` passados (v2.1.309+)

---

## Comparação Detalhada

| Dimensão | Capataz | DSH Agent-Teams | Claude Sub-Agents | Claude Agent Teams |
|----------|---------|-----------------|-------------------|---------------------|
| **Planejamento** | Lead dedicado com prompt estruturado + schema JSON | Role `planner` no template ou inline | Subagent `Plan` built-in ou custom | Lead planeja + task list compartilhada |
| **Validação do plano** | `PlanValidator` rigoroso (schema + workers + arquivos) | Não há (free-form) | Não há schema enforcement | TaskCreated/TaskCompleted hooks |
| **Retry / Fallback** | Múltiplos leads, max attempts, replan on max turns | Não documentado | Subagent pode falhar, lead re-tenta | Teammate falha → lead re-spawn ou reassign |
| **Paralelismo** | Waves (dependsOn), race mode | DAG com maxConcurrentRoles | Task tool calls paralelos na mesma mensagem | Teammates claim tasks independentes |
| **Isolamento de arquivos** | Git worktrees por subtask | Não (process-local) | Opcional `isolation: worktree` | Cada teammate own context; evitar conflitos manual |
| **Contexto compartilhado** | Repo map, project context, memory, conversation | Parent prefix para KV cache | Carregam CLAUDE.md, MCP, skills | Carregam mesmo project context; mailbox para msg |
| **Comunicação** | Event log estruturado + handoffs | Eventos `team/*` | Return value + SendMessage (named) | Mailbox JSON + task list + SendMessage direto |
| **Verificação qualidade** | Pipeline: verifier → reviewer → repair → integration | Role `reviewer` no template | Subagent reviewer custom | Hooks TaskCompleted + lead synthesis |
| **Custo tokens** | Otimizado: prompt cache prefix-stable | Parent prefix-stable, child independentes | Subagent results summarized back | **Significativamente maior** (cada teammate = context window) |
| **Human-in-loop** | PlanOnly mode, hooks | Não | Permission prompts | Lead aprova plans; permission prompts bubble up |
| **Persistência** | Event log, plan cache, job state | TeamRun result + eventos | Session transcripts | Team config + task list (disk) + mailbox |
| **Extensibilidade** | ILead, IWorker interfaces + DI | Template roles + inline roster | Subagent definitions (scoped) | Subagent definitions para teammates |

---

## Pontos Fortes de Cada Abordagem

### Capataz
✅ **Planejamento rigoroso** com schema validation e retry/fallback de leads  
✅ **Isolamento real** via git worktrees — zero conflitos de arquivo  
✅ **Pipeline de qualidade** completo (verify → review → repair → integrate)  
✅ **Cache otimizado** com prefix-stable prompts  
✅ **Race mode** para comparação de abordagens  
✅ **Arquitetura limpa** com dependency rules testadas (ArchitectureTests)

### DSH Agent-Teams
✅ **DAG declarativo** simples e visual  
✅ **Concorrência controlada** nativa  
✅ **Eventos duráveis** para observabilidade  
✅ **Templates reutilizáveis** (engineering, research)  
✅ **Integração nativa** no DeepSeek Harness

### Claude Sub-Agents
✅ **Leveza**: roda dentro da sessão, sem overhead de múltiplos processos  
✅ **Paralelismo nativo** do Task tool (3x speedup)  
✅ **Scopes hierárquicos** para definições reutilizáveis  
✅ **Worktree isolation** opcional por subagent  
✅ **Background execution** para tarefas longas

### Claude Agent Teams
✅ **Colaboração real**: teammates se comunicam, desafiam uns aos outros  
✅ **Task list compartilhada** com dependências automáticas  
✅ **Split-pane UX** para monitoramento visual  
✅ **Subagent definitions** como roles reutilizáveis  
✅ **Melhor para**: code review paralelo, hipóteses competidoras, features cross-layer

---

## Recomendações para Capataz

Baseado na comparação, o Capataz já tem a **arquitetura mais robusta** para execução de código com qualidade. Pontos de melhoria inspirados nos outros:

1. **Task list compartilhada estilo Agent Teams** — permitir que workers vejam/claim tasks (hoje é lead-centric)
2. **Subagent definitions** — formalizar roles de worker (security, performance, etc.) como definitions reutilizáveis
3. **DAG visual do plano** — exportar plan como graph para debugging
4. **Hooks de qualidade** — `TaskCreated`/`TaskCompleted` hooks para enforcement customizado
5. **Background workers** — para subtasks longas (inspirado em `run_in_background`)
6. **Split-pane UX opcional** — para monitorar workers em tempo real (tmux/iTerm2)

O Capataz ganha em **rigor de execução e qualidade**; os outros ganham em **flexibilidade de colaboração e UX**.