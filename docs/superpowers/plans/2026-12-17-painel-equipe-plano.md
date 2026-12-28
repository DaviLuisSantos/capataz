# Painel Equipe: plano, dependências e time — Implementation Plan

## Situação em 28/12/2026

- Feito: `panel/teamGraph.ts` e teste; `panel/team/{PlanReview,TeamSummary,TeamGraph,TeamMembers}.tsx` (com `TeamProgress`), usados em
- `TeamTab.tsx`, `css/team.css`. Depois a aba ganhou `TeamConsoleHeader` e `TeamRuntimePanel`, fora deste plano.
- Falta: nada de código identificado. Task 7 (verificação visual nos três tamanhos de tela): não confirmado.
- `[x]` só nos passos de implementação cujos arquivos existem; textos, interações e layout não foram conferidos na tela.

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Reescrever a aba Equipe do painel lateral direito para mostrar resumo, revisão do plano, grafo de dependências, executores e progresso geral.

**Architecture:** Lógica pura (níveis, cadeias, contagens, layout) em `panel/teamGraph.ts`, testada com vitest. Cada bloco é um componente Preact pequeno em `panel/team/`, montado por `TeamTab`. Só web: nada muda no backend; as ações usam `executePlan` e `discardJob` de `store.ts`.

**Tech Stack:** Preact + `@preact/signals`, TypeScript, SVG à mão, vitest, CSS do app (`src/css/`).

**Spec:** `docs/superpowers/specs/2026-12-17-painel-equipe-plano-design.md`

## Global Constraints

- Todo comando roda em `src/Capataz.Web`; testes com `npm test`, tipos com `npm run typecheck`. Sem `dotnet test` (só web mudou).
- Sem dependência nova no `package.json`. Grafo em SVG feito à mão.
- Textos da interface em português. Estados: pending/queued = "Aguardando"; running/verifying = "Em andamento"; succeeded = "Entregue"; failed = "Falhou"; skipped = "Ignorada"; cancelled = "Cancelada"; plano ainda não executado = "Plano em revisão".
- Usar os tokens de CSS existentes (`--ln`, `--g0`, `--g1`, `--ok`, `--run`, `--bad`, `--fio`, `--r-sm`, `--k`). CSS novo em `src/css/team.css`, importado em `styles.css`.
- Descartar plano tem confirmação dupla; Aprovar e executar não pergunta de novo.
- Fora de escopo: Captain, caixa de entrada, mensagens, edição do plano no painel, mexer em `PlanBar`, `job/Plan.tsx` ou no chat.
- Commits: o repo tem alterações não relacionadas no working tree. Faça `git add` e `git commit` só pelos caminhos da tarefa. Mensagem sem nenhuma atribuição a IA (regra do usuário).

## Review Focus

- Ciclo em `dependsOn` (o validador não deveria deixar, mas o grafo não pode travar): níveis terminam e o nó aparece.
- `dependsOn` apontando para id que não existe: ignorado, sem quebrar o layout.
- Plano de 1 tarefa: sem grafo, só a lista.
- Pré-requisito falhou: o nó dependente aparece bloqueado, e o detalhe cita o pré-requisito que falhou.
- Painel estreito (280 px) e plano com 20+ tarefas: grafo rola na horizontal, lista rola na vertical, nada estoura.

---

## File Structure

- Create `src/panel/teamGraph.ts`: lógica pura (itens, níveis, cadeias, contagens, layout, agrupamento por executor).
- Create `src/panel/teamGraph.test.ts`: testes da lógica.
- Create `src/panel/team/TeamSummary.tsx`: cartões + barra segmentada.
- Create `src/panel/team/TeamGraph.tsx`: grafo, destaque, seleção, detalhe do nó.
- Create `src/panel/team/TeamMembers.tsx`: árvore de executores e lista de progresso geral.
- Create `src/panel/team/PlanReview.tsx`: passos, aviso e barra de ações.
- Create `src/css/team.css`; modify `src/styles.css` (import).
- Modify `src/panel/TeamTab.tsx` (monta os blocos) e `src/SidePanel.tsx` (aba aparece também com plano em revisão).

### Task 1: Lógica pura do time

**Files:**
- Create: `src/panel/teamGraph.ts`
- Test: `src/panel/teamGraph.test.ts`

**Interfaces:**
- Produces (todas exportadas de `teamGraph.ts`):
  - `type TeamStage = 'wait' | 'run' | 'done' | 'bad' | 'skip'`
  - `interface TeamItem { id: string; title: string; worker: string; dependsOn: string[]; status: SubtaskStatus | 'planned'; durationMs?: number | null; costUsd?: number | null }`
  - `teamItems(job: JobState): TeamItem[]`: de `job.subtasks`; se vazio, de `job.plan?.subtasks` com `status: 'planned'`; `dependsOn` sempre array.
  - `stageOf(status: TeamItem['status']): TeamStage` (succeeded=done; running/verifying=run; failed=bad; skipped/cancelled=skip; o resto=wait).
  - `levels(items: TeamItem[]): Record<string, number>`: nível 0 sem pré-requisitos; senão 1 + maior nível dos pré-requisitos existentes; ciclo: o nó que fecha o ciclo recebe o nível calculado até ali, sem laço infinito.
  - `chain(items: TeamItem[], id: string): { up: Set<string>; down: Set<string> }`: todos os ancestrais e descendentes (transitivos), sem o próprio `id`.
  - `blockers(items: TeamItem[], id: string): string[]`: pré-requisitos diretos que ainda não estão `done`.
  - `counts(items: TeamItem[]): { total: number; done: number; running: number; waiting: number; bad: number }`
  - `layout(items: TeamItem[]): { nodes: Record<string, { x: number; y: number }>; width: number; height: number; w: number; h: number }`: nó 168×64, vão de coluna 56, vão de linha 12, margem 8; coluna = nível, linha = ordem do plano dentro do nível.
  - `byWorker(items: TeamItem[]): { worker: string; items: TeamItem[]; done: number }[]`: na ordem em que cada worker aparece no plano.

- [x] **Step 1: Escrever os testes que falham** em `teamGraph.test.ts`:
  - `levels` de cadeia t1→t2→t3 é `{t1:0,t2:1,t3:2}`; de diamante (t2 e t3 dependem de t1, t4 de t2 e t3) dá t4 = 2.
  - `levels` com `dependsOn: ['x']` inexistente trata como sem pré-requisito (nível 0); com ciclo t1↔t2 termina e devolve os dois ids.
  - `chain(diamante, 't2')` = `up {t1}`, `down {t4}`.
  - `blockers` devolve só os pré-requisitos diretos não entregues.
  - `counts` conta 3 entregues, 1 rodando, 2 aguardando, 1 falha num exemplo de 7 itens.
  - `teamItems` usa `plan.subtasks` com status `'planned'` quando `subtasks` está vazio.
  - `layout`: dois itens no mesmo nível ficam na mesma `x` e `y` diferentes; `width`/`height` cobrem todos os nós.
  - `byWorker` agrupa e conta `done`.
- [ ] **Step 2: Rodar e ver falhar:** `npm test -- teamGraph`. Esperado: FAIL, módulo inexistente.
- [x] **Step 3: Implementar** as funções acima em `teamGraph.ts`. Níveis por busca com memo e um conjunto "em visita" para quebrar ciclo.
- [ ] **Step 4: Rodar e ver passar:** `npm test -- teamGraph`. Esperado: PASS.
- [ ] **Step 5: Commit**
```bash
git add src/panel/teamGraph.ts src/panel/teamGraph.test.ts
git commit -m "Lógica pura do painel Equipe: níveis, cadeias, contagens e layout"
```

### Task 2: A aba Equipe aparece com o plano em revisão

**Files:**
- Modify: `src/SidePanel.tsx` (cálculo de `subtasks` em `SidePanel`)
- Modify: `src/panel/TeamTab.tsx` (guarda `!job?.subtasks.length`)

**Interfaces:**
- Consumes: `teamItems` da Task 1.

Hoje a aba só existe com `subtasks > 1` e o `TeamTab` devolve "Nenhuma subtarefa" quando `job.subtasks` está vazio; com o job em `planned` as subtarefas só existem em `job.plan`.

- [ ] **Step 1: Teste que falha** em `panel.test.ts` não muda (`panelTabs` continua igual). Em vez disso, acrescentar em `teamGraph.test.ts` o teste "plano de 2 tarefas em revisão gera 2 itens" (já coberto na Task 1; confirmar que passa).
- [ ] **Step 2: Em `SidePanel`**, trocar o terceiro argumento de `panelTabs` por `Math.max(job.subtasks.length, job.plan?.subtasks.length ?? 0)`, lendo o job de `jobData.value[jobId]?.j`.
- [ ] **Step 3: Em `TeamTab`**, trocar a guarda por `teamItems(job).length === 0`.
- [ ] **Step 4: Verificar:** `npm run typecheck && npm test`. Esperado: sem erros.
- [ ] **Step 5: Commit**
```bash
git add src/SidePanel.tsx src/panel/TeamTab.tsx
git commit -m "Aba Equipe também com o plano em revisão"
```

### Task 3: Resumo e barra de progresso

**Files:**
- Create: `src/panel/team/TeamSummary.tsx`
- Create: `src/css/team.css`; Modify: `src/styles.css`

**Interfaces:**
- Consumes: `TeamItem`, `counts`, `stageOf`, `byWorker`.
- Produces: `TeamSummary({ items }: { items: TeamItem[] })`.

- [x] **Step 1: Implementar `TeamSummary`:** título "Resumo", linha explicativa "Quantas tarefas o plano tem e como estão andando". Quatro cartões: Progresso (`done/total` + anel SVG com `stroke-dasharray`), Executores (`ativos/total`, onde ativos = workers com tarefa em andamento, e "N rodando"), Em andamento / aguardando (`running · waiting`), Entregues. Abaixo, barra com um `<span>` por tarefa, classe `s-${stageOf(...)}`, `title` com id e título.
- [ ] **Step 2: CSS** em `team.css`: grade 2×2, cartões com `--g1`/`--ln`, anel com `--ok`, segmentos coloridos por estado, tudo em `calc(var(--k, 1) * Npx)` como `timeline.css`. Importar em `styles.css`.
- [ ] **Step 3: Verificar:** `npm run typecheck`. Esperado: sem erros. Ver o bloco montado só na Task 6.
- [ ] **Step 4: Commit**
```bash
git add src/panel/team/TeamSummary.tsx src/css/team.css src/styles.css
git commit -m "Painel Equipe: resumo e barra de progresso"
```

### Task 4: Grafo de dependências

**Files:**
- Create: `src/panel/team/TeamGraph.tsx`
- Modify: `src/css/team.css`

**Interfaces:**
- Consumes: `layout`, `chain`, `blockers`, `stageOf`, `TeamItem`; `providerModelLabel`, `routeFor` de `fmt`; `JobState`.
- Produces: `TeamGraph({ job, items, onOpen }: { job: JobState; items: TeamItem[]; onOpen: (id: string) => void })`.

- [x] **Step 1: Renderizar** um contêiner com rolagem horizontal e um `<svg>` com as setas (curva cúbica da borda direita do pré-requisito à borda esquerda do dependente) por baixo dos nós, que são `<button>` posicionados em absoluto pelo `layout`. Nó: id, título (2 linhas com corte), executor curto e rótulo de estado, borda esquerda colorida pelo estado. Menos de 2 itens: não renderiza o grafo (a lista da Task 5 cobre).
- [ ] **Step 2: Destaque e seleção.** Estado local `hover` e `pinned` (ids). Com `pinned ?? hover`, nós fora de `{id} ∪ up ∪ down` ficam esmaecidos e as setas da cadeia ganham realce. Clique no nó fixa (clique de novo solta) e chama `onOpen(id)`; `Esc` com algo fixado solta a seleção e chama `stopPropagation()` para não fechar o painel; sem seleção o `Esc` segue seu caminho normal.
- [ ] **Step 3: Detalhe do nó selecionado** abaixo do grafo: id e título, executor e modelo (`routeFor(job.routes, 'subtask:'+id)`), "Espera por: …" (`blockers`, ou "nada" se vazio) e "Libera: …" (descendentes diretos, ou "nenhuma tarefa"), com o pré-requisito que falhou marcado.
- [ ] **Step 4: Legenda** sob o título: "Da esquerda para a direita: o que vem antes libera o que vem depois. Passe o mouse para ver a cadeia de cada tarefa."
- [ ] **Step 5: Verificar:** `npm run typecheck && npm test`. Esperado: sem erros.
- [ ] **Step 6: Commit**
```bash
git add src/panel/team/TeamGraph.tsx src/css/team.css
git commit -m "Painel Equipe: grafo de dependências com destaque e detalhe"
```

### Task 5: Executores e progresso geral

**Files:**
- Create: `src/panel/team/TeamMembers.tsx`
- Modify: `src/css/team.css`

**Interfaces:**
- Consumes: `byWorker`, `stageOf`, `TeamItem`; `providerModelLabel`, `routeFor`, `secs`, `usd4` de `fmt`; `Dot` de `ui`.
- Produces: `TeamMembers({ job, items, onOpen })` e `TeamProgress({ items, onOpen })`, ambos com a mesma forma de props do `TeamGraph` (`TeamProgress` sem `job`).

- [x] **Step 1: `TeamMembers`:** um `<details open>` por worker (árvore que recolhe). Resumo: nome curto, modelo da primeira rota do worker, estado ("rodando" se alguma tarefa roda, senão "parado"), `feitas/total`. Dentro, chips com os ids das tarefas (cor pelo estado) que chamam `onOpen`.
- [ ] **Step 2: `TeamProgress`:** lista rolável (altura máxima, rolagem vertical) com `Dot`, id, título, rótulo de estado em português, duração e custo quando existirem.
- [ ] **Step 3: Verificar:** `npm run typecheck`. Esperado: sem erros.
- [ ] **Step 4: Commit**
```bash
git add src/panel/team/TeamMembers.tsx src/css/team.css
git commit -m "Painel Equipe: executores e progresso geral"
```

### Task 6: Revisão do plano e montagem final

**Files:**
- Create: `src/panel/team/PlanReview.tsx`
- Modify: `src/panel/TeamTab.tsx`, `src/css/team.css`

**Interfaces:**
- Consumes: `executePlan`, `discardJob`, `dialog`, `announce` de `store`; `JobState`.
- Produces: `PlanReview({ job, k }: { job: JobState; k: string })`, renderizado só com `job.status === 'planned'`.

- [x] **Step 1: `PlanReview`:** passos "1 Revisar plano → 2 Executar" e a frase "Os executores só começam depois da aprovação. Aprovar cria N executores e agenda M tarefas." (N = workers distintos, considerando as trocas de `planWorkers`). Barra fixa no rodapé do painel (`position: sticky; bottom: 0`) com três botões:
  - **Aprovar e executar:** `executePlan(job.id)`; desabilita enquanto roda; erro vai para `announce`.
  - **Voltar ao chat para revisar:** foca o `textarea` do composer do mesmo pane (`document.querySelector('.pane textarea')` dentro do pane do painel) e não altera o job.
  - **Descartar plano:** `dialog.value` com `danger: true` e texto "Descartar este plano?"; no `onOk`, um segundo `dialog.value` ("Isso apaga as branches deste pedido. Não mexe na sua branch. Confirmar?") que então chama `discardJob(job.id)`.
- [ ] **Step 2: Montar `TeamTab`** na ordem: `PlanReview` (se `planned`), `TeamSummary`, `TeamGraph`, `TeamMembers`, `TeamProgress`. Cada bloco com `<h3>` e uma linha explicativa. `onOpen(id)` mantém o comportamento atual (`setActivityFilter` + `openPanel(... tab: 'activity')`). Remover o `STATE`/`card` antigos que ficarem sem uso. Mensagem "o lead ainda está planejando" quando o job está em `planning` e sem plano.
- [ ] **Step 3: Verificar:** `npm run typecheck && npm test`. Esperado: tudo passa.
- [ ] **Step 4: Commit**
```bash
git add src/panel/team/PlanReview.tsx src/panel/TeamTab.tsx src/css/team.css
git commit -m "Painel Equipe: revisão do plano e montagem dos blocos"
```

### Task 7: Verificação visual

**Files:** nenhum.

- [ ] **Step 1:** subir a web (`npm run dev`), abrir um job `planned` com 10 tarefas e dependências, e um job em execução.
- [ ] **Step 2:** conferir nos viewports 960×720, 1280×860, 1440×900: nada estoura, grafo rola na horizontal, lista na vertical, barra de ações fica visível no rodapé do painel.
- [ ] **Step 3:** conferir: passar o mouse destaca a cadeia, clique fixa, `Esc` solta sem fechar o painel, descartar pede duas confirmações, aprovar executa.
- [ ] **Step 4:** `npm test && npm run typecheck`. Esperado: tudo verde. Reportar o que não foi possível verificar.

## Self-review

- Cobertura da spec: resumo (T3), revisão e confirmação dupla (T6), grafo com destaque/fixar/detalhe (T4), executores em árvore (T5), progresso geral (T5), estados em português (Global Constraints), aba visível com plano em revisão (T2).
- Tipos: `TeamItem`, `teamItems`, `stageOf`, `layout`, `chain`, `blockers`, `byWorker` definidos na T1 e usados com os mesmos nomes depois.
- Review Focus: ciclo, id inexistente e contagens estão nos testes da T1; 1 tarefa e painel estreito na T4 e T7.
