# Plano de Implementação: Log de Atividade (`ActivityLog`)

## Situação em 28/12/2026

- Substituído pela linha do tempo (`Timeline.tsx`, `job/Activity.tsx`, `GET /jobs/{id}/activity` em `JobEndpoints.cs`); não se executa.
- Falta (código, pouco valor, fora do plano de pendências): filtro "Marcos" e botão "Limpar filtros".
- Comportamento na tela (rolagem, "Ao vivo", cópia): não confirmado.

> **Substituído** por `PLAN.md` (linha do tempo de atividade, branch `feat/timeline-atividade`). Este plano nunca foi executado; dele foram
> aproveitados a releitura do log bruto, os filtros e o botão "↓ Ao vivo". Mantido só como histórico.

## Visão Geral e Arquivos-Chave Identificados

### Backend (`Capataz.Core`, `Capataz.Server`, `Capataz.Cli`)
- `src/Capataz.Core/Workers/WorkerActivity.cs` — record `WorkerActivity(int? Step, string Tool, string? Target, string? Scope, string? Description, [property: JsonIgnore] string? Input = null)`.
- `src/Capataz.Core/Workers/WorkerActivityParser.cs` — `WorkerActivityParser.Feed(string line)` converte linhas JSONL em `WorkerActivity`.
- `src/Capataz.Core/Workers/StuckDetector.cs` — `FeedActivity(WorkerActivity activity)` detecta loops de ferramentas.
- `src/Capataz.Core/Workers/TrajectoryTracker.cs` — rastreia chamadas de ferramentas e alterações de arquivo durante a execução.
- `src/Capataz.Core/CapatazOptions.cs` — `WorkerLog(string taskId)` aponta para `logs/{taskId}.jsonl`.
- `src/Capataz.Server/JobEndpoints.cs` — registra os endpoints `/jobs` (`GetAsync`, `StreamEventsAsync`, etc.).
- `src/Capataz.Cli/LiveRenderer.cs` — consome `EventTypes.WorkerActivity` e formata com `ActivityText(JsonElement a)`.

### Frontend (`Capataz.Web` e assets em `Capataz.Server/wwwroot`)
- `src/Capataz.Web/src/types.ts` — definições de tipos (`JobState`, `WorkerActivity`, eventos).
- `src/Capataz.Web/src/store.ts` — estado reativo (`jobData`, `onFrame`, `ACTIVITY_END`, `refreshJob`).
- `src/Capataz.Web/src/Job.tsx` — renderiza `JobBlock`, `LiveLog`, `SubtaskCard` e `isNaturalAnswer`.
- `src/Capataz.Web/src/styles.css` — estilos da UI Web.
- `src/Capataz.Server/wwwroot/app.js` e `src/Capataz.Server/wwwroot/app.css` — bundle gerado por `npm run build` em `src/Capataz.Web`.

---

## Fase 1 — Modelo de Atividade e Invariantes no Core
1. Estender `WorkerActivity` (`src/Capataz.Core/Workers/WorkerActivity.cs`) e `WorkerActivityParser` (`src/Capataz.Core/Workers/WorkerActivityParser.cs`) com `Kind` (ex.: `"tool"`, `"thought"`), preservando compatibilidade total do payload de `worker.activity` com `src/Capataz.Cli/LiveRenderer.cs`.
2. Atualizar `StuckDetector` (`src/Capataz.Core/Workers/StuckDetector.cs`) e `TrajectoryTracker` (`src/Capataz.Core/Workers/TrajectoryTracker.cs`) para ignorar atividades com `Kind != "tool"`.

## Fase 2 — Endpoint Histórico `GET /jobs/{id}/activity`
1. Em `src/Capataz.Server/JobEndpoints.cs`, adicionar `jobs.MapGet("/{id}/activity", ...)`.
2. Retornar `404` se o job não existir; caso contrário `200` com `{ "truncated": bool, "items": [...] }`.
3. Reconstruir atividades lendo `WorkerLog(taskId)` (`logs/{taskId}.jsonl`) com `WorkerActivityParser`:
   - Inserir as atividades reconstruídas de cada subtarefa **imediatamente após o evento `worker.started` daquela subtarefa** (antes de `worker.finished`), preservando a ordem do arquivo e usando `worker.started.occurredAt` como `at`.
4. Limitar o retorno a no máximo `1000` itens, mantendo todos os eventos duráveis e truncando apenas excesso de atividades intermediárias se ultrapassar o teto (sinalizando `truncated: true`).

## Fase 3 — Store e Timeline no Frontend (`store.ts` e `types.ts`)
1. Atualizar `src/Capataz.Web/src/types.ts` com os tipos de resposta de `GET /jobs/{id}/activity` e itens de `timeline`.
2. Atualizar `src/Capataz.Web/src/store.ts` para:
   - Acumular `timeline` via SSE sem duplicar itens já recebidos.
   - Buscar `GET /jobs/{id}/activity` sob demanda com estado de carregando e cache em memória (sem refazer fetch nem duplicar se `timeline` já foi preenchida via SSE na sessão atual).
   - Encerrar estados ativos/spinner ao receber `worker.finished`, `task.*` ou evento terminal (`TERMINAL` / `ACTIVITY_END`).

## Fase 4 — Componente `ActivityLog` e Integração em `Job.tsx`
1. Substituir/evoluir `LiveLog` em `src/Capataz.Web/src/Job.tsx` (ou criar `ActivityLog.tsx` + estilos em `src/Capataz.Web/src/styles.css`):
   - **Abertura e histórico:** abrir automaticamente ao iniciar o job, recolher automaticamente ao concluir com sucesso e manter aberto em falha. Em `isNaturalAnswer` (drawer "Detalhes"), só buscar `GET /jobs/{id}/activity` quando o drawer/log abrir.
   - **Faixa ao vivo:** mostrar passo ativo da subtarefa filtrada ou uma linha compacta por subtarefa rodando (ou `lead` em `planning`), usando `<Elapsed />` isolado para evitar re-render da timeline a cada segundo.
   - **Agrupamento (`groupTimeline`):** agrupar `read`/`search` consecutivos apenas da mesma `subtaskId`, quebrando ao surgir `edit`, `command`, `thought`, bloco de teste ou marco do orquestrador. Bloco `verify.output` começa recolhido se passou e aberto automaticamente se falhou.
   - **Filtros, scroll e cópia:** filtros rápidos (`Tudo`, `Marcos`, `Edições`, `Testes`) combinando com `AND` ao filtro de subtarefa (com estado vazio + botão "Limpar filtros"); auto-scroll pausa ao subir e exibe `↓ Ao vivo`; botão `Copiar` copia texto legível no modo `Atividade` e texto bruto no modo `Bruto`.
2. Executar `npx tsc --noEmit && npm run build` em `src/Capataz.Web` (atualizando `src/Capataz.Server/wwwroot/app.js` e `app.css`) e `dotnet test`.
