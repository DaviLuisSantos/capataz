# Plano de Implementação — Melhorias de Orquestração (Ondas)

Baseado no comparativo `reports/Orquestração_e_Planejamento_Comparativo.md`.

---

## Onda 1 — Fundação: Task List Compartilhada + Worker Claim
**Objetivo:** Permitir que workers vejam o plano, claimem subtasks e reportem progresso (estilo Agent Teams), mantendo isolamento via worktree.

### Entregáveis
1. **`IWorkerTaskList`** — interface para workers acessarem task list do job
   - `GetAvailableSubtasks(jobId)` → subtasks com `dependsOn` satisfeitos
   - `ClaimSubtask(jobId, subtaskId, workerName)` → file-lock atomic
   - `UpdateProgress(jobId, subtaskId, status, note)`
   - `CompleteSubtask(jobId, subtaskId, result)`

2. **`JobTaskList`** — implementação persistida em `~/.capataz/tasks/{jobId}/tasklist.json`
   - Estados: `Pending` | `Claimed` | `InProgress` | `Completed` | `Failed` | `Blocked`
   - Dependencies auto-unblock on completion

3. **Integração no `JobRunner`**
   - Após `PlanCreated`, popular task list
   - Workers consultam task list em vez de receberem subtask direto
   - `JobDelivery` → `JobPlanner` coordena claim

4. **Eventos novos**
   - `SubtaskClaimed`, `SubtaskProgress`, `SubtaskCompleted`, `SubtaskFailed`

### Testes
- Unit: `JobTaskList` concurrency (file lock), dependency unblock
- Integration: job com 3 subtasks paralelas, workers claim simultâneo

### Critério de Aceitação
- Job com subtasks independentes: workers claimam e executam em paralelo sem lead assignar
- Dependencies respeitadas: subtask B só fica available após A completar
- Nenhuma regressão em race mode / skip plan / stream plan

---

## Onda 2 — Worker Roles / Subagent Definitions
**Objetivo:** Formalizar roles de worker reutilizáveis (security, performance, refactor, test-writer, etc.) inspirado em Claude subagent definitions.

### Entregáveis
1. **`WorkerDefinition`** (`.capataz/workers/{name}.md` com frontmatter YAML)
```yaml
name: security-reviewer
description: "Audit code for vulnerabilities: auth, input validation, secrets"
model: claude-3.5-sonnet
tools: [Read, Write, Edit, Bash, Grep, Glob]
permissionMode: manual
hooks:
  PreToolUse: [security-scan]
skills: [owasp-top-10]
isolation: worktree
```

2. **`WorkerCatalog`** — carrega definitions de:
   - Project: `.capataz/workers/`
   - User: `~/.capataz/workers/`
   - Managed/Plugin: futuramente

3. **Integração no Lead Prompt**
   - Lead vê workers disponíveis + definitions
   - `PlanSchema.worker` vira enum dos workers permitted (incluindo custom)
   - Lead referencia `decisions` da definition no subtask

4. **Worker Factory** — instancia `IWorker` com config da definition
   - Model, tools, permissionMode, hooks, skills aplicados

### Testes
- Unit: WorkerCatalog loading precedence, frontmatter parsing
- Integration: job usa worker custom "security-reviewer" do projeto

### Critério de Aceitação
- Definir worker em `.capataz/workers/` → disponível no lead prompt automaticamente
- Worker custom respeita model/tools/permissionMode da definition
- Precedência: project > user > managed > built-in

---

## Onda 3 — Quality Hooks + Visual Plan DAG
**Objetivo:** Hooks `TaskCreated`/`TaskCompleted` para enforcement + export DAG do plano para debugging/monitoring.

### Entregáveis
1. **Hook System** (inspirado em Claude hooks)
   - `TaskCreatedEvent` → pode reject (exit 2) + feedback
   - `TaskCompletedEvent` → pode reject + feedback
   - `SubtaskStartedEvent`, `SubtaskCompletedEvent`
   - Config em `CapatazOptions.Hooks`

2. **Plan DAG Export**
   - `Plan.ToDag()` → nodes (subtasks) + edges (dependsOn)
   - Formatos: Mermaid, GraphViz DOT, JSON
   - CLI: `capataz plan dag <jobId> --format mermaid`

3. **Web UI Integration** (se `Capataz.Web` ativo)
   - Página `/job/{id}/plan` com grafo interativo
   - Status por node (pending/running/done/failed)
   - Click node → subtask details + logs

### Testes
- Unit: Hook execution, rejection flow
- Integration: hook que valida `files` não vazios, rejeita subtask sem acceptance
- Web: render DAG com 10+ nodes

### Critério de Aceitação
- Hook `TaskCreated` pode bloquear subtask inválido antes de worker iniciar
- DAG exportado abre em mermaid.live corretamente
- Web UI mostra progresso em tempo real

---

## Onda 4 — Background Workers + Split-Pane Monitoring
**Objetivo:** Workers long-running em background + UX de monitoramento (tmux/iTerm2 style).

### Entregáveis
1. **Background Worker Mode**
   - `Subtask.Background = true` no plano
   - Worker roda detached; lead monitora via task list + eventos
   - `JobRunner` não bloqueia em `await worker.RunAsync()` para background
   - `JobEnder` aguarda background workers no final

2. **Split-Pane Monitor (CLI)**
   - `capataz monitor <jobId>` → abre tmux session com panes por worker
   - Cada pane: tail do log do worker + status
   - Requer tmux instalado; fallback: in-process TUI com tabs

3. **Progress Aggregation**
   - `JobProgress` event periódico com % por worker
   - Estimativa de tempo restante baseada em histórico

### Testes
- Integration: job com 1 background + 2 foreground workers
- Manual: `capataz monitor` em tmux mostra panes corretos

### Critério de Aceitação
- Background worker não bloqueia lead; job completa quando todos terminam
- Monitor mostra logs de todos workers simultaneamente
- Graceful shutdown: Ctrl+C no monitor → envia shutdown request aos workers

---

## Onda 5 — Advanced: Competing Hypotheses / Parallel Review
**Objetivo:** Modos especializados inspirados no uso "competing hypotheses" do Agent Teams.

### Entregáveis
1. **Race Mode Enhancement**
   - `job.Race = N` → spawn N workers com mesma prompt, prompt variations
   - `RaceArbiter` melhorado: sintetiza achados, identifica consenso
   - Output: `RaceResult` com `Consensus`, `DissentingViews`, `RecommendedApproach`

2. **Parallel Review Mode**
   - `job.ReviewMode = Parallel` → reviewers independentes (security, perf, tests, docs)
   - Cada reviewer roda em worktree isolada com repo map filtrado
   - `ReviewAggregator` combina findings, deduplica, prioriza

3. **Debate Protocol** (experimental)
   - Workers podem `SendMessage` uns aos outros via task list mailbox
   - Structured debate rounds: claim → evidence → rebuttal → consensus
   - Lead sintetiza resultado final

### Testes
- Integration: race mode com 3 contestants em bug real
- Integration: parallel review em PR com 4 lenses

### Critério de Aceitação
- Race mode produz consenso acionável, não apenas "winner"
- Parallel review cobre mais surface area que single reviewer
- Debate protocol converge em < 5 rounds para questões técnicas claras

---

## Dependências Entre Ondas

```
Onda 1 (Task List) ──────────────────┐
                                     │
Onda 2 (Worker Roles) ───────────────┤
                                     ├──→ Onda 3 (Hooks + DAG) ──→ Onda 4 (Background + Monitor)
                                     │         │
Onda 3 (Hooks + DAG) ◄───────────────┘         │
                                               ▼
                                        Onda 5 (Advanced Modes)
```

- Onda 1 é pré-requisito para 3, 4, 5
- Onda 2 é pré-requisito para 5 (reviewers especializados)
- Onda 3 pode rodar em paralelo com 2 após 1
- Onda 4 requer 1 + 3

---

## Estimativa de Esforço

| Onda | Complexidade | Tempo Estimado | Prioridade |
|------|--------------|----------------|------------|
| 1 | Alta (core change) | 2-3 semanas | **Crítica** |
| 2 | Média | 1-2 semanas | **Alta** |
| 3 | Média | 1-2 semanas | **Alta** |
| 4 | Média-Alta | 2-3 semanas | Média |
| 5 | Alta (experimental) | 3-4 semanas | Baixa |

---

## Riscos e Mitigação

| Risco | Probabilidade | Impacto | Mitigação |
|-------|---------------|---------|-----------|
| Task list concurrency bugs | Alta | Alto | File lock + testes de stress com 10+ workers paralelos |
| Breaking changes no lead prompt | Média | Alto | Versionamento de `PlanSchema.Version`, migration path |
| Hook performance overhead | Baixa | Médio | Async non-blocking hooks, timeout configurável |
| Background worker cleanup | Média | Alto | JobEnder com timeout + force-kill, worktree cleanup garantido |
| tmux dependency no Windows | Alta | Médio | WSL fallback, TUI in-process como alternativa |

---

## Métricas de Sucesso

- **Onda 1**: Tempo médio de job com 5+ subtasks paralelas ↓ 40%
- **Onda 2**: % jobs usando worker custom > 30% em 3 meses
- **Onda 3**: Hooks pegam > 50% dos erros de planejamento antes de worker iniciar
- **Onda 4**: Jobs long-running (>30min) completam sem lead timeout
- **Onda 5**: Race mode resolve bugs que single approach falhou em > 20% dos casos