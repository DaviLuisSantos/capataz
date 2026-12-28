# Pesquisa e Plano de Implementação: Barra de Plano/To-dos acima do Chat (`PlanBar`)

## Situação em 28/12/2026

- Feito: `PlanBar.tsx` montada em `Pane.tsx`, com salto para o cartão `subtask-{id}` (`job/Cards.tsx`).
- Falta: nada de código identificado.
- Estados visuais da Etapa 5 (planejando, rodando, falha, concluído): não confirmado.

> **Concluído**: a barra existe em `src/Capataz.Web/src/PlanBar.tsx`. O texto abaixo fica como registro.

## 1. Contexto e Análise Atual no Capataz

O Capataz já possui toda a modelagem de plano e progresso de subtarefas no backend (`Capataz.Core` / `Capataz.Server`) e no frontend (`Capataz.Web`):

- **Tipos (`src/Capataz.Web/src/types.ts`):**
  - `JobStatus`: `'preparing' | 'planning' | 'planned' | 'running' | 'completed' | 'failed' | 'cancelled'`
  - `SubtaskStatus`: `'pending' | 'queued' | 'running' | 'verifying' | 'succeeded' | 'failed' | 'skipped' | 'cancelled'`
  - `JobState` já expõe `plan?: { subtasks: PlanSubtask[]; summary?: string | null; atomic?: boolean } | null`, `subtasks: SubtaskState[]` e `completedSubtasks: string[]`.
- **Renderização atual (`src/Capataz.Web/src/Pane.tsx` e `src/Capataz.Web/src/Job.tsx`):**
  - Cada job é renderizado como um `JobBlock` dentro da área rolável de mensagens.
  - As subtarefas (`SubtaskCard`) ficam dentro do `JobBlock`, junto com logs e metadados.
  - **Gap:** quando o log cresce ou o usuário rola o histórico, a visão geral do plano desaparece. Acima do `Composer.tsx` não há nenhuma barra fixa de acompanhamento.

---

## 2. Pesquisa de Mercado e Projetos Irmãos

- **Cursor (Agent / Plan Mode):** utiliza um card/barra colapsável fixo próximo à área de entrada, com contador de etapas (`3/5 completed`), atualização automática conforme tool calls avançam e colapso para 1 linha durante execução.
- **Claude Code / DeepSeek Harness:** mantém uma lista viva de to-dos (`pending` → `in_progress` → `completed`) ancorada logo acima do composer, com cabeçalho resumido (`3 completed · 1 in progress`) e bolinhas de status simples.
- **Ecossistema aberto (AI Elements `task.tsx`, LangChain Deep Agents, HextaUI `AgentTodosStatus`):** adotam o padrão de **barra reativa ancorada acima do composer**, lendo diretamente o estado do stream/job sem duplicar estado no cliente.

---

## 3. Plano Detalhado de Implementação

### Etapa 1 — Criar `src/Capataz.Web/src/PlanBar.tsx`
- **Entrada:** `job: JobState | null` (derivado do último job da `thread` ativa em `Pane.tsx`).
- **Regra de exibição:** renderizar apenas quando `job` existir e `job.subtasks.length > 0` (ou `job.plan?.subtasks?.length > 0`).
- **Estado local:** `expanded` (booleano).
  - Padrão sugerido: aberto enquanto `job.status === 'running' || job.status === 'planning'`, recolhido automaticamente quando `job.status === 'completed'` (respeitando toggle manual do usuário).
- **Cabeçalho (1 linha):**
  - Título + progresso: `Plano · X/Y concluídas`
  - Resumo de estado ativo: ex. `1 rodando`, `1 verificando`, `1 falhou`
  - Botão de expandir/recolher (`Icon` chevron) com `aria-expanded`.
- **Lista de itens (quando expandido):**
  - Reaproveitar `Dot` e `Tone` de `src/Capataz.Web/src/ui.tsx`:
    - `succeeded` → `ok`
    - `running` / `verifying` → `run`
    - `failed` → `bad`
    - `pending` / `queued` / `skipped` / `cancelled` → `muted`
  - Exibir `s.id` (mono) + `s.title` (truncado com ellipsis em 1 linha).
  - Ao clicar em um item, disparar callback `onSelectSubtask(s.id)`.

### Etapa 2 — Ancorar no `Pane.tsx`
- Em `src/Capataz.Web/src/Pane.tsx`, obter o `JobState` completo do último job da `thread` (`const lastJob = thread?.jobs.at(-1); const lastJobState = lastJob ? jobData.value[lastJob.id]?.j ?? null : null;`).
- Renderizar `<PlanBar job={lastJobState} onSelectSubtask={...} />` imediatamente acima de `<Composer ... />`.

### Etapa 3 — Navegação para o `SubtaskCard` em `Job.tsx`
- Em `src/Capataz.Web/src/Job.tsx`, adicionar `id={`subtask-${s.id}`}` no elemento raiz de `SubtaskCard`.
- No callback `onSelectSubtask(id)` do `Pane.tsx`, executar `document.getElementById(\`subtask-${id}\`)?.scrollIntoView({ behavior: 'smooth', block: 'center' })`.

### Etapa 4 — Estilização em `src/Capataz.Web/src/styles.css`
- Criar classes `.plan-bar`, `.plan-bar-header`, `.plan-bar-list`, `.plan-bar-item` seguindo os tokens de cor, borda e espaçamento já usados no `.composer` e `.card`.
- Garantir altura máxima controlada na lista expandida (ex.: `max-height: 180px; overflow-y: auto`) para não comprimir a área de chat em telas menores.

### Etapa 5 — Verificação
- Rodar `npm run build` / `tsc` em `src/Capataz.Web` para validar tipagem e bundle.
- Verificar visualmente os estados: `planning`, `running` (com subtarefas mistas), `failed` e `completed` (colapso automático).
