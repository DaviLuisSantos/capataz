# Inventário interno: pontos de decisão, bandit, modelo de cota e dados empíricos do Capataz

Escopo: código em `D:\Desenvolvimento\capataz` no commit `d64584b` (2026-12-09 10:44 −03) e o banco real de eventos. Somente leitura.

Convenções de fonte usadas neste arquivo:

- Código: link `arquivo:linhas` relativo a este arquivo (`../../src/...`).
- Banco: `[Qn]` = consulta SQL listada em "Consultas (SQL) e scripts", na seção (d). Todas rodaram sobre a CÓPIA `C:\Users\davil\AppData\Local\Temp\claude\s\223460796968\scratchpad\real\capataz.db`, feita a partir de `\\127.0.0.1\C$\Users\davil\AppData\Local\Capataz\capataz.db` (o caminho `%LOCALAPPDATA%\Capataz` visto de dentro da sessão é a sombra MSIX com 24 eventos e não é o banco real). O original não foi escrito.
- `[Q0+py]` = leitura completa `select id, taskId, seq, type, occurredAt, payload, jobId, subtaskId from events order by id` com agregação em Python (percentis por interpolação linear), scripts `a2.py`–`a8.py` no scratchpad.
- Horário local = UTC−3 (o offset dos commits do repositório).

Aviso que vale para todas as seções: o último evento do banco é de 2026-12-08 18:09 UTC (15:09 −03) [Q1]. Bandit, modo `hybrid` como padrão, corrida, taxonomia de cota, `QuotaSignalParser`, `RateLimitTelemetry`, `QuotaReservations`, scout, revisor de onda e juiz de desempate entraram no código DEPOIS disso (datas na seção b). O banco não tem nenhuma observação produzida por esses componentes.

## (a) Quais são os pontos de decisão do pipeline, quem decide hoje, o que lê, o que registra e quanto custa?

### Takeaway
Das 37 linhas mapeadas, 8 envolvem chamada de LLM (linhas 3, 4, 5, 7, 16, 28, 35 e 36: roteador Haiku e seus fallbacks, lead Sonnet/Opus, scout, crítico/revisor de onda, juiz de desempate da corrida), 1 é estatística (bandit, hoje em sombra) e as outras 28 são regra fixa, limiar ou fórmula. No banco, só roteador e lead têm eventos: 15 chamadas (US$ 0,0127) e 13 chamadas (US$ 4,0876).

### Cited Findings

Tabela de pontos de decisão. "Custo" = custo da decisão em si (não do trabalho que ela dispara). Medidas de custo vêm de [Q6], [Q7], [Q8].

| # | Ponto de decisão | Quem decide hoje | Entradas lidas | Sinais registrados | Custo | Fonte |
|---|---|---|---|---|---|---|
| 1 | Pedido é sincronização git (pull/push)? | Regra (`GitSyncRequest.Parse`) | prompt | `job.created.gitSync` | 0 | [JobService.cs:280-297](../../src/Capataz.Core/Jobs/JobService.cs#L280-L297) |
| 2 | Modo do assessor (off/shadow/hybrid/on/bandit) | Configuração; padrão `"hybrid"` | `Router.Advisor` | — | 0 | [JobService.cs:299-306](../../src/Capataz.Core/Jobs/JobService.cs#L299-L306), [CapatazOptions.cs:320](../../src/Capataz.Core/CapatazOptions.cs#L320) |
| 3 | Saída do job: `answer` / `direct` / `plan` | `hybrid`: `RuleAdvisor` (regex) se `Confidence == "high"`, senão LLM `claude -p --model haiku` sem ferramentas, com JSON schema | prompt, conversa anterior, prompt anterior, worker anterior | `job.created.decision{question, plan, exit, reason, source, usage}`, `job.created.advice{exit, rule, confidence}` | Haiku: média 5.440 tokens/chamada, mediana US$ 0,00069, mediana 2,9 s (n=15) | [JobService.cs:384-415](../../src/Capataz.Core/Jobs/JobService.cs#L384-L415), [RuleAdvisor.cs:56-92](../../src/Capataz.Core/Jobs/RuleAdvisor.cs#L56-L92), [ClaudeRouter.cs:27-96](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L27-L96), [ClaudeRouter.cs:464-526](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L464-L526) |
| 4 | Worker do job | Mesma chamada do #3 (Haiku) ou `RuleAdvisor.PickWorker` (ordem por `CostRank` × multiplicador de pico, afinidade de thread, `NearQuota`, `OftenFails`) | catálogo elegível, cota (% usado), histórico (Wilson), worker anterior | `decision.worker`, `advice.worker`, `advice.rule` | incluso no #3 | [RuleAdvisor.cs:95-140](../../src/Capataz.Core/Jobs/RuleAdvisor.cs#L95-L140), [ClaudeRouter.cs:541-581](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L541-L581) |
| 5 | Modelo e esforço do job | Haiku (campos do schema), depois `ModelPolicy.RouteAsync` (troca por orçamento) | listas `Models`/`Efforts` do catálogo | `decision.model`, `decision.effort` | incluso no #3 | [ClaudeRouter.cs:98-107](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L98-L107), [ModelPolicy.cs:64-86](../../src/Capataz.Core/Jobs/ModelPolicy.cs#L64-L86) |
| 6 | Sobrescritas da resposta do roteador | Regra: `confident != true` → pergunta; worker `Direct` nunca planeja; mudança para worker barato (`NeedsPlan` ou `PlanForWorkers = ["dsh"]`) sempre recebe `Plan = true` | resposta do LLM, catálogo | resultado final em `decision` (a resposta bruta do LLM não é gravada) | 0 | [ClaudeRouter.cs:410-415](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L410-L415), [ClaudeRouter.cs:343-347](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L343-L347) |
| 7 | Roteador indisponível (orçamento Claude, executável, timeout 30 s, resposta inválida) | Regra: se `Router.Fallback` estiver configurado (codex, dsh ou antigravity; nulo por padrão e ausente do `config.json` real), outro LLM faz o papel de roteador; senão, ou se ele falhar, `RuleRouter` (pergunta, worker não-`Direct` de menor `CostRank`) | motivo da falha | `decision.source` (`"haiku"`, nome do fallback ou `"rules"`) | 0, ou 1 chamada do provider de fallback | [ClaudeRouter.cs:109-150](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L109-L150), [RuleRouter.cs:24-30](../../src/Capataz.Core/Jobs/RuleRouter.cs#L24-L30) |
| 8 | Worker×modelo por bandit | Estatístico (Thompson Beta hierárquico com desconto); aplicado só no modo `"bandit"` | histórico de execuções (30 dias), cota, custo e duração médios | `decision.bandit` (`BanditTrace`) | 0 chamadas; 1.000 sorteios em memória | [BanditSelector.cs:44-97](../../src/Capataz.Core/Jobs/BanditSelector.cs#L44-L97), [JobService.cs:473-485](../../src/Capataz.Core/Jobs/JobService.cs#L473-L485) |
| 9 | Pular o plano sem roteador | Regra (`PlanHeuristic`: ≤ 300 caracteres, ≤ 2 arquivos citados, sem palavras amplas) | prompt | `job.created.skipPlan` | 0 | [PlanHeuristic.cs:8-74](../../src/Capataz.Core/Jobs/PlanHeuristic.cs#L8-L74), [JobService.cs:420-433](../../src/Capataz.Core/Jobs/JobService.cs#L420-L433) |
| 10 | Pedido executa um plano anterior → passa pelo lead | Regra (`PlanExecutionRequest.Matches`) | prompt e prompt anterior | `skipPlan=false` | 0 | [JobService.cs:357-362](../../src/Capataz.Core/Jobs/JobService.cs#L357-L362), [PlanExecutionRequest.cs:23](../../src/Capataz.Core/Jobs/PlanExecutionRequest.cs#L23) |
| 11 | Elegibilidade de worker | Regra: circuito aberto; cota ≥ `AvoidAtPercent`; orçamento; janela de contexto. Se nenhum sobra, os limitados voltam | saúde, cota (`Peek`), `BudgetStatus`, tokens estimados do prompt | nenhum evento próprio | 0 | [WorkerCatalog.cs:144-213](../../src/Capataz.Core/Workers/WorkerCatalog.cs#L144-L213), [ContextFit.cs:16-24](../../src/Capataz.Core/Jobs/ContextFit.cs#L16-L24) |
| 12 | Competidores da corrida (`--race N`) | Regra: um worker por família de modelo, famílias mais baratas primeiro; roteador, assessor e bandit não participam | elegíveis | `allowedWorkers` | 0 | [JobService.cs:341-355](../../src/Capataz.Core/Jobs/JobService.cs#L341-L355), [RaceRoster.cs:12](../../src/Capataz.Core/Jobs/RaceRoster.cs#L12) |
| 13 | Job é correção de bug → exige teste de reprodução | Regex (`BugFixDetector.IsBugFix`) | prompt, issues | `job.created.reproTest` | 0 | [BugFixDetector.cs:25](../../src/Capataz.Core/Jobs/BugFixDetector.cs#L25) |
| 14 | Reescalar job direto que falhou | Regra (`escalateOnFailure`); novo job passa pelo lead | `skipPlan`, pedido | `job.escalated`, `job.created.escalatedFrom` | 0 (o novo job paga um lead) | [JobService.cs:434-436](../../src/Capataz.Core/Jobs/JobService.cs#L434-L436), [JobRunner.cs:1018-1034](../../src/Capataz.Core/Jobs/JobRunner.cs#L1018-L1034), [JobEscalator.cs](../../src/Capataz.Core/Jobs/JobEscalator.cs) |
| 15 | Provider/modelo/esforço do lead | Regra (`ModelPolicy.LeadAsync`): `sonnet`/`low`; tentativa > 1 usa `EscalationModel = "opus"`; fallback `codex` | `LeadOptions`, orçamento de chamadas Claude | `plan.requested.route` | 0 | [ModelPolicy.cs:88-111](../../src/Capataz.Core/Jobs/ModelPolicy.cs#L88-L111), [CapatazOptions.cs:486-500](../../src/Capataz.Core/CapatazOptions.cs#L486-L500) |
| 16 | Conteúdo do plano: nº de subtarefas, arquivos, `dependsOn`, worker de cada subtarefa, `atomic`, `verifyAlone` | LLM lead (`claude` Sonnet, somente leitura, `MaxTurns = 15`) | mapa do repositório, lista de workers (ordenada do mais barato ao mais caro), texto de cota e histórico, memória do repositório, falha anterior | `plan.created{plan, attempts[tokens, costUsd, durationMs, turns, model], addedDependencies}` | mediana US$ 0,2518, média US$ 0,3144, mediana 20,9 s, máx. 250,8 s (n=13); 2 a 56 turnos nas 11 chamadas com turnos gravados | [LeadPrompt.cs:15-103](../../src/Capataz.Core/Jobs/LeadPrompt.cs#L15-L103), [JobRunner.cs:175-279](../../src/Capataz.Core/Jobs/JobRunner.cs#L175-L279) |
| 17 | Lista de workers entregue ao lead | Regra: remove quem está ≥ `WarnAtPercent` (se sobrar alguém) e põe o worker roteado em primeiro | `RouteSignals`, `decision` | — | 0 | [JobRunner.cs:389-417](../../src/Capataz.Core/Jobs/JobRunner.cs#L389-L417) |
| 18 | Plano rejeitado → nova tentativa | Regra (validação mecânica; `MaxPlanAttempts = 2`) | plano | `plan.rejected` | 1 chamada de lead a mais | [JobRunner.cs:57](../../src/Capataz.Core/Jobs/JobRunner.cs#L57), [JobRunner.cs:223](../../src/Capataz.Core/Jobs/JobRunner.cs#L223) |
| 19 | Plano sintético (1 subtarefa, sem lead) quando `skipPlan` | Regra | job | `plan.created` com `attempts = []` | 0 | [JobRunner.cs:190-195](../../src/Capataz.Core/Jobs/JobRunner.cs#L190-L195), [JobRunner.cs:606](../../src/Capataz.Core/Jobs/JobRunner.cs#L606) |
| 20 | Pergunta respondida no próprio diretório | Regra de elegibilidade (`AnswersInPlace`, contexto, circuito, orçamento, HEAD == base) | catálogo, saúde, orçamento | `subtask.scheduled`, `task.*` | 0 | [DirectAnswerer.cs:55-79](../../src/Capataz.Core/Jobs/DirectAnswerer.cs#L55-L79), [DirectAnswerer.cs:232-260](../../src/Capataz.Core/Jobs/DirectAnswerer.cs#L232-L260) |
| 21 | Concorrência (tarefas simultâneas) | Fórmula na inicialização: `min(MaxConcurrency=6, (RAM livre − 2048 MB) / 1536 MB)` | RAM livre | linha de log `Concurrency: N` | 0 | [ConcurrencyPlanner.cs:8](../../src/Capataz.Core/Orchestration/ConcurrencyPlanner.cs#L8), [ServiceCollectionExtensions.cs:48-60](../../src/Capataz.Server/ServiceCollectionExtensions.cs#L48-L60) |
| 22 | Ordem das subtarefas | Algoritmo (prioridade por caminho crítico do grafo) | plano | — | 0 | [JobScheduler.cs:48](../../src/Capataz.Core/Jobs/JobScheduler.cs#L48), [JobScheduler.cs:574](../../src/Capataz.Core/Jobs/JobScheduler.cs#L574) |
| 23 | Prioridade na fila de tarefas | Regra: prompt somente leitura → `Interactive`, senão `Batch`; FIFO de dois níveis em memória | prompt | — | 0 | [QueuedSubtaskRunner.cs:46](../../src/Capataz.Core/Jobs/QueuedSubtaskRunner.cs#L46), [TaskQueue.cs:25-61](../../src/Capataz.Core/Orchestration/TaskQueue.cs#L25-L61) |
| 24 | Admissão do job | Nenhuma: o job começa em `Task.Run` assim que é criado; não existe fila nem agendamento de jobs | — | — | 0 | [JobRunnerHost.cs:18-48](../../src/Capataz.Core/Jobs/JobRunnerHost.cs#L18-L48) |
| 25 | Worker/modelo/esforço da subtarefa | Regra (`ModelPolicy.SubtaskAsync`): o worker que o plano nomeou; troca ou recusa por orçamento | plano, orçamento | `subtask.scheduled.route{plannedWorker, worker, reason, diverged}` | 0 | [ModelPolicy.cs:113-141](../../src/Capataz.Core/Jobs/ModelPolicy.cs#L113-L141) |
| 26 | Troca preventiva antes de rodar (contexto pequeno ou circuito aberto) | Regra | tokens do prompt, saúde | `route.reason` | 0 | [JobScheduler.cs:234-248](../../src/Capataz.Core/Jobs/JobScheduler.cs#L234-L248) |
| 27 | Failover depois de falha | Regra (`ShouldFailover`, `MaxFailovers = 2`, próximo por `CostRank`) | classe da falha, elegíveis | `subtask.scheduled.route.reason = "worker_fallback"` | 0 | [JobScheduler.cs:180-202](../../src/Capataz.Core/Jobs/JobScheduler.cs#L180-L202), [JobScheduler.cs:355-408](../../src/Capataz.Core/Jobs/JobScheduler.cs#L355-L408) |
| 28 | Scout antes da subtarefa (desligado por padrão) | Worker escolhido por regra (configurado ou o `AnswersInPlace` de menor `CostRank`); o conteúdo é uma execução LLM somente leitura (timeout 180 s) | job, subtarefa, mapa do repositório | `scout.finished` | 1 execução de worker | [Scout.cs:126-199](../../src/Capataz.Core/Jobs/Scout.cs#L126-L199), [Scout.cs:240-278](../../src/Capataz.Core/Jobs/Scout.cs#L240-L278), [CapatazOptions.cs:190-199](../../src/Capataz.Core/CapatazOptions.cs#L190-L199) |
| 29 | Matar worker em loop | Regra (`RepeatToolThreshold = 4`, `RepeatOutputThreshold = 3`, `PingPongWindow = 6`, `MaxIdleSeconds = 0`) | atividades e linhas de saída | `task.failed` com `stuck_loop` | 0 | [StuckDetector.cs:35-158](../../src/Capataz.Core/Workers/StuckDetector.cs#L35-L158), [TaskOrchestrator.cs:131-185](../../src/Capataz.Core/Orchestration/TaskOrchestrator.cs#L131-L185), [CapatazOptions.cs:159-164](../../src/Capataz.Core/CapatazOptions.cs#L159-L164) |
| 30 | Timeout da subtarefa | Limiar fixo `SubtaskTimeoutSeconds = 900` | relógio | `worker.finished.timedOut` | 0 | [CapatazOptions.cs:73](../../src/Capataz.Core/CapatazOptions.cs#L73) |
| 31 | Circuit breaker (abrir/fechar por `worker|modelo` e por escopo de cota) | Contadores e limiares: 3 falhas seguidas, ou taxa ≥ 0,5 com ≥ 4 pedidos em 900 s; cooldown 300 s, fatal 1.800 s, backoff exponencial com jitter | resultado de cada execução, classe da falha | memória; `health.json` só para aberturas fatais | 0 | [WorkerHealth.cs:179-215](../../src/Capataz.Core/Workers/WorkerHealth.cs#L179-L215), [WorkerHealth.cs:355-433](../../src/Capataz.Core/Workers/WorkerHealth.cs#L355-L433), [CapatazOptions.cs:138-153](../../src/Capataz.Core/CapatazOptions.cs#L138-L153) |
| 32 | Aprovação da tarefa (`approved`) | Mecânico: código de saída do comando de build/teste (`FastGate` estreita o comando) | diff, comando de teste | `verify.finished`, `task.completed{approved, verified, noChanges, partial}` | tempo de verificação: mediana 22,0 s, p90 91,9 s (n=45) [Q14], [Q0+py] | [TaskOrchestrator.cs:287-295](../../src/Capataz.Core/Orchestration/TaskOrchestrator.cs#L287-L295) |
| 33 | Orçamento em dinheiro, janela de assinatura e nº de chamadas Claude | Aritmética: gasto do mês + reservas + estimativa ≥ limite; utilização 5h/7d ≥ 0,95; chamadas por dia/semana | log de eventos, `RateLimitTelemetry`, reservas | `budget.warning`, `budget.blocked` | 0 | [BudgetGuard.cs:24-66](../../src/Capataz.Core/Budget/BudgetGuard.cs#L24-L66), [BudgetGuard.cs:77-110](../../src/Capataz.Core/Budget/BudgetGuard.cs#L77-L110), [BudgetGuard.cs:132-164](../../src/Capataz.Core/Budget/BudgetGuard.cs#L132-L164) |
| 34 | Reparo: degrau 1 (o worker que falhou ou `Rung1Worker`; com `CrossModelRung1 = true`, falha por sem-alteração, limite de passos ou teste de integração vai ao worker `CheapRepair` de outra família com menor `CostRank`, nunca `claude`) e degrau 2 (Claude, até `MaxClaudeCalls = 2` por job) | Regra (`ModelPolicy.CheapRepairAsync`, `PickCrossModelAsync`, `EscalationAsync`); 1 tentativa por degrau | gatilho, família do modelo, saúde, orçamento | `repair.started{rung, worker, trigger, route}`, `repair.finished{succeeded, tokens, costUsd, durationMs, reason}`, `escalation.started` | 0 (o reparo em si é uma execução de worker) | [ModelPolicy.cs:147-302](../../src/Capataz.Core/Jobs/ModelPolicy.cs#L147-L302), [RepairEngine.cs:51-132](../../src/Capataz.Core/Jobs/RepairEngine.cs#L51-L132), [CapatazOptions.cs:395-400](../../src/Capataz.Core/CapatazOptions.cs#L395-L400) |
| 35 | Revisão: crítico do job e revisor de onda (ambos desligados por padrão) | LLM (provider `codex`, fallback `claude`; a escolha do provider é regra: família diferente da do worker que executou); achado `blocking` dispara reparo | diff (até 24.000 caracteres), pedido | `critic.*`, `wave.reviewed` | 1 chamada por revisão (timeout 120 s) | [DiffCritic.cs:69-204](../../src/Capataz.Core/Jobs/DiffCritic.cs#L69-L204), [JobScheduler.cs:432-491](../../src/Capataz.Core/Jobs/JobScheduler.cs#L432-L491), [CapatazOptions.cs:167-205](../../src/Capataz.Core/CapatazOptions.cs#L167-L205) |
| 36 | Vencedor da corrida | Ordenação em camadas por regra (não tocou testes existentes; reprodução passou; adicionou testes; menos linhas; menos arquivos; custo; ordem). Grupo empatado dentro de `TieTolerance = 0,2` vai a um LLM de outra família; sem veredito vale o primeiro da ordenação | diffs, resultado dos testes, reprodução | `race.finished{winnerId, reason, layer, entries}` | testes por candidato + até 1 chamada do juiz | [RaceJudge.cs:16-45](../../src/Capataz.Core/Jobs/RaceJudge.cs#L16-L45), [RaceArbiter.cs:117-152](../../src/Capataz.Core/Jobs/RaceArbiter.cs#L117-L152), [RaceTieJudge.cs:64-112](../../src/Capataz.Core/Jobs/RaceTieJudge.cs#L64-L112) |
| 37 | Guarda de testes, checagem de reprodução, auto-merge | Mecânico (diff de arquivos de teste; teste precisa falhar sem a correção; configuração do projeto) | diff, comando de teste | `tests.guarded`, `job.repro`, `job.automerge` | execuções de teste | [JobRunner.cs:796-820](../../src/Capataz.Core/Jobs/JobRunner.cs#L796-L820), [JobRunner.cs:864](../../src/Capataz.Core/Jobs/JobRunner.cs#L864), [JobRunner.cs:885-919](../../src/Capataz.Core/Jobs/JobRunner.cs#L885-L919) |

Outros fatos do inventário:

- A consolidação de memória do repositório é declarada "without an LLM" — [RepoMemoryConsolidator.cs:9-12](../../src/Capataz.Core/Memory/RepoMemoryConsolidator.cs#L9-L12); a tabela `repo_memories` tem 0 linhas [Q0+py].
- A fonte da decisão de rota nos 43 `job.created`: 26 sem `decision` (pedido explícito ou anterior ao roteador), 15 `"haiku"`, 2 `"rules"`; nenhuma com fonte `"advisor"`; nenhuma com `decision.bandit` [Q11].
- Os 13 planos feitos pelo lead têm 1 tentativa cada; as 2 chamadas em `claude-opus-5-5` são de 24/11, primeira tentativa, e não escalonamento de modelo [Q7], [Q0+py].
- O roteador é chamado quando qualquer um destes ficou em aberto no pedido: `Question`, `SkipPlan` ou `AllowedWorkers` — [JobService.cs:385-386](../../src/Capataz.Core/Jobs/JobService.cs#L385-L386).
- Concorrência efetiva decidida em 42 inicializações do servidor (27/11 a 09/12): valor 1 (1 vez), 2 (5), 3 (3), 4 (9), 5 (13), 6 (11) — `\\127.0.0.1\C$\Users\davil\AppData\Local\Capataz\logs\server.log` (linhas `Concurrency: N (configured 6, auto True, free RAM … MB)`), copiado para o scratchpad e contado por `a6.py`.
- Eventos de tipos nunca vistos no banco: `critic.*`, `race.*`, `scout.finished`, `wave.reviewed`, `budget.warning`, `budget.blocked`, `job.repro`, `job.accepted`, `job.automerge`, `tests.guarded`, `plan.rejected` [Q2].

### Inferences
- A decisão paga que mais pesa não é o roteador e sim o lead: 13 chamadas custaram 322 vezes o que custaram as 15 do roteador (US$ 4,0876 contra US$ 0,0127; [Q6], [Q7]).
- O worker de cada subtarefa de um job planejado é decidido pelo LLM lead (#16) e não pelo roteador nem pelo bandit; estes só definem o worker listado primeiro para o lead (#17).
- Não há ponto de decisão sobre QUANDO rodar: #24 mostra que todo job começa na hora; as únicas esperas são slots de concorrência (#21) e a fila de dois níveis (#23).

### Gaps
- A resposta bruta do roteador (antes das sobrescritas do #6) não é gravada, então não dá para medir quantas vezes a regra contrariou o LLM.
- Os tokens que o roteador e o lead gastam só para ler o texto de cota e histórico não são separáveis do resto da chamada.
- Custo das decisões #28, #35 e #36 não é mensurável: zero eventos desses tipos no banco [Q2].

## (b) Como o bandit está implementado: braços, contexto, recompensa, priors, desconto, onde é aplicado e onde é contornado?

### Takeaway
É um Thompson sampling Beta com três níveis de contexto (global → tipo de tarefa → repositório+tipo), desconto exponencial de meia-vida 21 dias e penalidades aditivas de custo, duração e cota subtraídas de cada sorteio; a recompensa é binária (tarefa aprovada). Ele só troca o worker no modo `"bandit"`, uma vez por job, e o banco não contém nenhum traço dele.

### Cited Findings
- Braços: cada worker elegível não-`Direct` × cada modelo da lista `Models` (ou modelo nulo quando a lista é vazia). Esforço não é braço; `claude` (`Direct`) nunca é braço — [BanditSelector.cs:149-153](../../src/Capataz.Core/Jobs/BanditSelector.cs#L149-L153), [WorkerCatalog.cs:51-62](../../src/Capataz.Core/Workers/WorkerCatalog.cs#L51-L62).
- Identidade do braço: `"worker"` ou `"worker:modelo"` em minúsculas. A observação histórica recebe o id a partir de `task.created.model`, e a consulta de estatística é por igualdade exata, sem recuo de `worker:modelo` para `worker` — [ArmStats.cs:4-8](../../src/Capataz.Core/Stats/ArmStats.cs#L4-L8), [ArmStats.cs:75-77](../../src/Capataz.Core/Stats/ArmStats.cs#L75-L77), [WorkerHistory.cs:55-63](../../src/Capataz.Core/Stats/WorkerHistory.cs#L55-L63), [WorkerHistory.cs:142-147](../../src/Capataz.Core/Stats/WorkerHistory.cs#L142-L147).
- Listas `Models` vigentes: `dsh` = `["deepseek-flash", "deepseek-v4-pro"]`, `codex` = `[]`, `claude` = `["sonnet", "opus"]` (padrões); `antigravity` vem do `config.json` real sem `Models` — [WorkerCatalog.cs:53-61](../../src/Capataz.Core/Workers/WorkerCatalog.cs#L53-L61), [WorkerCatalog.cs:82-99](../../src/Capataz.Core/Workers/WorkerCatalog.cs#L82-L99), `\\127.0.0.1\C$\Users\davil\AppData\Local\Capataz\config.json` (chaves do worker: `Description`, `Billing`, `CostRank`, `Command`).
- Contexto/hierarquia: três escopos aninhados, `"global"`, `"kind:{question|change}"`, `"repo:{repoKey}|kind:{kind}"`. `promptChars` é gravado no traço mas não entra na escolha — [BanditSelector.cs:44](../../src/Capataz.Core/Jobs/BanditSelector.cs#L44), [JobService.cs:598-600](../../src/Capataz.Core/Jobs/JobService.cs#L598-L600), [Routing.cs:31-33](../../src/Capataz.Core/Jobs/Routing.cs#L31-L33).
- Prior e posterior: começa em média 0,5 com força 2 (Beta(1,1)); em cada nível `a = mean·kappa + s`, `b = (1−mean)·kappa + f`, e a média resultante vira o prior do nível seguinte com força `PriorKappa = 6` — [BanditSelector.cs:51-60](../../src/Capataz.Core/Jobs/BanditSelector.cs#L51-L60), [CapatazOptions.cs:336](../../src/Capataz.Core/CapatazOptions.cs#L336).
- Recompensa: sucesso/falha por tarefa, vinda de `WorkerHistory`. Sucesso = `task.completed` aprovada e o teste do job não falhou (só em job de uma subtarefa); falha = motivos do worker (`Worker timed out`, `Worker exited with code`, `Worker finished without`, `max_steps`, `stuck_loop`, `worker_denied`); `NoChanges`, `Partial`, cancelamentos e falhas de infraestrutura não contam — [WorkerHistory.cs:107-176](../../src/Capataz.Core/Stats/WorkerHistory.cs#L107-L176).
- Desconto: peso `2^(−idade_em_dias / HalfLifeDays)`, `HalfLifeDays = 21`, dentro de uma janela dura de `HistoryDays = 30` — [ArmStats.cs:46-73](../../src/Capataz.Core/Stats/ArmStats.cs#L46-L73), [ArmStats.cs:92-93](../../src/Capataz.Core/Stats/ArmStats.cs#L92-L93), [BanditSelector.cs:157-160](../../src/Capataz.Core/Jobs/BanditSelector.cs#L157-L160), [CapatazOptions.cs:314-323](../../src/Capataz.Core/CapatazOptions.cs#L314-L323).
- Custo, duração e cota NÃO entram na recompensa; entram na escolha como penalidade subtraída de cada amostra Beta: `lambdaPerUsd·custo + muPerSec·duração + quotaPenalty·QuotaPressure`, com `LambdaPerUsd = 1.5`, `MuPerSec = 0.0005`, `QuotaPenalty = 0.25` — [BanditSelector.cs:63-65](../../src/Capataz.Core/Jobs/BanditSelector.cs#L63-L65), [BanditSelector.cs:77](../../src/Capataz.Core/Jobs/BanditSelector.cs#L77), [CapatazOptions.cs:337-339](../../src/Capataz.Core/CapatazOptions.cs#L337-L339).
- Custo de worker de assinatura = 0 ("its price is the quota pressure"); de worker pago = custo médio ponderado × multiplicador de pico — [BanditSelector.cs:178-189](../../src/Capataz.Core/Jobs/BanditSelector.cs#L178-L189).
- `QuotaPressure`: 0 até `WarnAtPercent`, 1 a partir de `AvoidAtPercent`, linear entre os dois; 0 sem leitura de cota; vira degrau quando os dois limiares coincidem — [BanditSelector.cs:191-203](../../src/Capataz.Core/Jobs/BanditSelector.cs#L191-L203). Na configuração real `Router.AvoidAtPercent = 75` e `WarnAtPercent` fica no padrão 75 — `\\127.0.0.1\C$\Users\davil\AppData\Local\Capataz\config.json`, [CapatazOptions.cs:309-312](../../src/Capataz.Core/CapatazOptions.cs#L309-L312).
- Seleção: 1.000 sorteios (`Samples`), fração de vitórias por braço, mistura com piso de exploração `ExploreFloor = 0.05` dividido igualmente, e o braço é sorteado dessas probabilidades (que são gravadas como propensões) — [BanditSelector.cs:69-97](../../src/Capataz.Core/Jobs/BanditSelector.cs#L69-L97), [CapatazOptions.cs:340-342](../../src/Capataz.Core/CapatazOptions.cs#L340-L342).
- Onde é aplicado: só quando `advisorBandit && decision.AutoWorkers && model is null && !forceClaude && !Direct`. Nos outros modos de assessor (shadow, hybrid, on) o traço é gravado com `Applied = false` — [JobService.cs:473-485](../../src/Capataz.Core/Jobs/JobService.cs#L473-L485), [JobService.cs:589-622](../../src/Capataz.Core/Jobs/JobService.cs#L589-L622).
- Onde é contornado: job `planOnly` ou corrida (`advising` falso) — [JobService.cs:305-306](../../src/Capataz.Core/Jobs/JobService.cs#L305-L306); job sem `decision` (roteador não chamado); workers nomeados no pedido (`AutoWorkers = false`); worker por subtarefa em job planejado (decide o lead — comentário "In a planned job the lead picks the worker of each subtask, so the bandit's arm is not what ran" em [AdvisorReport.cs:102-105](../../src/Capataz.Core/Stats/AdvisorReport.cs#L102-L105)); reparo ([ModelPolicy.cs:147-274](../../src/Capataz.Core/Jobs/ModelPolicy.cs#L147-L274)); failover ([JobScheduler.cs:355-408](../../src/Capataz.Core/Jobs/JobScheduler.cs#L355-L408)); elenco da corrida ([JobService.cs:341-343](../../src/Capataz.Core/Jobs/JobService.cs#L341-L343)); scout ([Scout.cs:240-251](../../src/Capataz.Core/Jobs/Scout.cs#L240-L251)); crítico ([DiffCritic.cs:156-188](../../src/Capataz.Core/Jobs/DiffCritic.cs#L156-L188)).
- Avaliação off-policy: SNIPS, Doubly Robust e ESS com `MaxWeight = 20` e `MinEss = 30`; usa só decisões com `Bandit.Applied == true` em jobs diretos não escalados; ali a recompensa é "job terminou em `job.completed`" (0/1), diferente da recompensa por tarefa que alimenta o bandit — [OffPolicy.cs:19-61](../../src/Capataz.Core/Stats/OffPolicy.cs#L19-L61), [AdvisorReport.cs:91-170](../../src/Capataz.Core/Stats/AdvisorReport.cs#L91-L170).
- Estado atual: `Router.Advisor` não está no `config.json` real, logo vale o padrão `"hybrid"` — bandit em sombra — [CapatazOptions.cs:320](../../src/Capataz.Core/CapatazOptions.cs#L320).
- Datas: `BanditSelector.cs`, `ArmStats.cs`, `OffPolicy.cs` e `FailureClass.cs` entraram no commit `e954bda` (2026-12-08 17:21 −03); o padrão `"hybrid"` entrou em `30fc5e0` (2026-12-08 23:58 −03) — `git log --diff-filter=A -- <arquivo>` e `git log -S'"hybrid"' -- src/Capataz.Core/CapatazOptions.cs`. Último evento do banco: 2026-12-08 15:09 −03 [Q1]. Traços de bandit no banco: 0 de 43 `job.created` [Q11].
- Amostra disponível para alimentar os braços, se o histórico atual fosse usado: 79 tarefas rotuladas pela regra do `WorkerHistory` (57 sucesso, 22 falha) e 9 não contadas; por worker: dsh 34/13, antigravity 15/7, codex 8/2, claude 0/0 [Q0+py]. `task.created.model` está preenchido em só 3 de 88 tarefas e `effort` em 5 [Q0+py].

### Inferences
- Com `AvoidAtPercent = WarnAtPercent = 75` na configuração real, a penalidade de cota do bandit é um degrau de 0,25, e o mesmo limiar já tira o worker do conjunto elegível (seção a, #11); a faixa linear do código não chega a operar.
- Um braço de assinatura só é penalizado por duração e por cota acima do limiar; abaixo do limiar, cota consumida tem custo zero para o bandit.
- Pela regra de identidade do braço, o histórico atual do `dsh` (51 tarefas, todas com modelo nulo, id `dsh`) não alimentaria nenhum dos dois braços do `dsh` (`dsh:deepseek-flash` e `dsh:deepseek-v4-pro`): eles partiriam só do prior, com custo e duração médios 0 e portanto sem penalidade. Os braços `codex` e `antigravity` (sem lista de modelos) casam com o histórico. Isto é leitura de código mais dados; o seletor não foi executado.

### Gaps
- Nenhuma medida de comportamento do bandit (propensões, taxa de exploração, concordância com o roteador): 0 traços no banco, porque o código é posterior ao último evento.
- Não rodei o seletor sobre o histórico para ver que braço ele escolheria: a tarefa proíbe compilar ou executar o repositório.

## (c) Como o modelo de cota está implementado: o que é lido, com que frequência, onde fica, se há histórico e como influencia decisões?

### Takeaway
A cota é um valor instantâneo "% usado + hora do reset" por janela, lido sob demanda com cache de 1 minuto e guardado só em memória (último valor); nenhum evento grava leitura de cota, então não existe histórico. A hora do reset só é usada como texto para o LLM, para descartar leitura vencida e para marcar quando um circuito reabre; não há ritmo de consumo, cota que expira, nem adiamento de trabalho.

### Cited Findings

O que é lido, por provider:

- Claude: `claude -p "/usage"` ("a local command that makes no model call"); janelas `session` (5 h) e `week`, esta também por modelo (`Scope`), com `UsedPercent`, `ResetsAt`, `ResetsText` — [ClaudeUsage.cs:10-16](../../src/Capataz.Core/Budget/ClaudeUsage.cs#L10-L16), [ClaudeUsage.cs:98-112](../../src/Capataz.Core/Budget/ClaudeUsage.cs#L98-L112). Registro: `public sealed record ClaudeUsageWindow(string Kind, string? Scope, double UsedPercent, DateTimeOffset? ResetsAt, string? ResetsText);`
- Claude, ao vivo: linhas `rate_limit_event` do CLI em execução (worker e lead) viram `RateLimitSnapshot` com utilização `five_hour` e `seven_day` e seus resets; sobrepõem a porcentagem do último poll enquanto forem mais novas — [ClaudeWorker.cs:183-222](../../src/Capataz.Core/Workers/ClaudeWorker.cs#L183-L222), [ClaudeLead.cs:57](../../src/Capataz.Core/Jobs/ClaudeLead.cs#L57), [ClaudeUsage.cs:116-143](../../src/Capataz.Core/Budget/ClaudeUsage.cs#L116-L143). Só esses dois chamam `telemetry.Report` (grep `ReportRateLimit|\.Report\(` em `src`).
- Codex: `account/rateLimits/read` do app-server; `primary`/`secondary` com `usedPercent`, `resetsAt`, `windowDurationMins` — [CodexUsage.cs:113-145](../../src/Capataz.Core/Budget/CodexUsage.cs#L113-L145).
- Antigravity: `agy usage --json`; buckets de 5 h → `session`, semanal → `week`; usado = `(1 − remaining_fraction)·100`; `reset_time` — [AntigravityUsage.cs:52-90](../../src/Capataz.Core/Budget/AntigravityUsage.cs#L52-L90).
- dsh (pago por uso): `QuotaSource: null`, sem leitor de saldo; o único controle é o limite mensal calculado do `estimatedCostUsd` do log de eventos — [WorkerCatalog.cs:53-55](../../src/Capataz.Core/Workers/WorkerCatalog.cs#L53-L55), [BudgetGuard.cs:24-66](../../src/Capataz.Core/Budget/BudgetGuard.cs#L24-L66).

Frequência:

- Cache de 1 minuto em cada leitor (`CacheFor = TimeSpan.FromMinutes(1)`); `Peek()` devolve o último valor sem esperar, mesmo vencido, e dispara a releitura em segundo plano — [ClaudeUsage.cs:74-95](../../src/Capataz.Core/Budget/ClaudeUsage.cs#L74-L95), [ClaudeUsage.cs:105](../../src/Capataz.Core/Budget/ClaudeUsage.cs#L105), [CodexUsage.cs:17](../../src/Capataz.Core/Budget/CodexUsage.cs#L17), [AntigravityUsage.cs:14](../../src/Capataz.Core/Budget/AntigravityUsage.cs#L14).
- Não há temporizador próprio: uma leitura no arranque (`UsageWarmUpHostedService`) e depois só quando alguém pede — [ServiceCollectionExtensions.cs:355-367](../../src/Capataz.Server/ServiceCollectionExtensions.cs#L355-L367).
- Com a Web UI aberta, `/claude/usage`, `/codex/usage`, `/antigravity/usage` e `/budget` são pedidos a cada 15 s (intervalo mediano 15,0 s; 115, 117, 114 e 116 pedidos no log) — `server.log`, contado por `a6.py`; endpoints em [StatsEndpoints.cs:14-16](../../src/Capataz.Server/StatsEndpoints.cs#L14-L16).

Onde fica e se há histórico:

- `UsageCache` guarda uma entrada só: `private volatile Entry? _entry;` — [ClaudeUsage.cs:34-37](../../src/Capataz.Core/Budget/ClaudeUsage.cs#L34-L37).
- `RateLimitTelemetry` guarda o último snapshot por fonte: `public void Report(RateLimitSnapshot s) => _latest[s.Source] = s;` — [RateLimitTelemetry.cs:14-21](../../src/Capataz.Core/Budget/RateLimitTelemetry.cs#L14-L21).
- `QuotaReservations` (custo retido de execuções em andamento) é "In-memory" — [QuotaReservations.cs:32-60](../../src/Capataz.Core/Budget/QuotaReservations.cs#L32-L60).
- Circuitos ficam em memória; em disco (`health.json`) só as aberturas fatais ainda vigentes — [WorkerHealth.cs:428-433](../../src/Capataz.Core/Workers/WorkerHealth.cs#L428-L433), [HealthStore.cs:14-48](../../src/Capataz.Core/Workers/HealthStore.cs#L14-L48). Não havia `health.json` na pasta de dados real no momento da inspeção (listagem de `\\127.0.0.1\C$\Users\davil\AppData\Local\Capataz\`).
- Nenhum dos 27 tipos de evento do banco carrega leitura de cota [Q2]; `server.log` registra só as linhas de requisição HTTP, sem o corpo das respostas (`a6.py`).
- Únicos vestígios persistidos de leituras: frases escritas pelo LLM roteador em `decision.reason`. Das 15 justificativas do Haiku, 6 mencionam cota e 5 trazem número — claude 24% e codex 77% (2026-11-25 20:07 UTC), codex 77% (25/11 20:12), claude "38% da cota semanal" (26/11 20:00), codex 16% (08/12 17:04), codex 17% (08/12 17:09); a sexta diz só "sem uso de cota do claude" (26/11 20:27) [Q16]. Há também um tempo até o reset dentro de um texto de erro: "Third-party quota reached … Resets in 2h28m12s" (antigravity, 2026-12-01 16:16 UTC) [Q9].

Como influencia decisões:

- Texto no prompt do roteador e do lead: `"- {worker}: {UsedPercent}% used (window: …, resets …)"` e, quando `autoWorkers && q.UsedPercent >= warnAtPercent`, `"{worker} is close to its limit: prefer another worker."` — [ClaudeRouter.cs:548-562](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L548-L562).
- Sinal por worker = a janela MAIS usada que casa com o escopo (`MaxBy(w => w.UsedPercent)`) — [RouteSignalsProvider.cs:48-70](../../src/Capataz.Core/Jobs/RouteSignalsProvider.cs#L48-L70).
- `RuleAdvisor.NearQuota`: `q.UsedPercent >= warnAtPercent` tira o worker da preferência — [RuleAdvisor.cs:128-130](../../src/Capataz.Core/Jobs/RuleAdvisor.cs#L128-L130).
- Exclusão no catálogo: `>= options.Value.Router.AvoidAtPercent` → `WorkerExclusions.Quota`; se ninguém sobra, os limitados voltam — [WorkerCatalog.cs:180-185](../../src/Capataz.Core/Workers/WorkerCatalog.cs#L180-L185), [WorkerCatalog.cs:202-204](../../src/Capataz.Core/Workers/WorkerCatalog.cs#L202-L204). Padrões: `AvoidAtPercent = 90`, `WarnAtPercent = 75` — [CapatazOptions.cs:309-312](../../src/Capataz.Core/CapatazOptions.cs#L309-L312); configuração real: `AvoidAtPercent = 75`.
- Lista de workers do lead: sai quem está ≥ `WarnAtPercent` — [JobRunner.cs:405-411](../../src/Capataz.Core/Jobs/JobRunner.cs#L405-L411).
- Bandit: `QuotaPressure` (seção b) — [BanditSelector.cs:191-203](../../src/Capataz.Core/Jobs/BanditSelector.cs#L191-L203).
- Janela de assinatura: `utilization = Math.Max(LiveUtilization(5h), LiveUtilization(7d))`; se `>= SubscriptionWindowThreshold` (0,95) troca por outro worker de assinatura ou recusa. Depende de `telemetry.Latest(source)`, que só o Claude alimenta — [BudgetGuard.cs:73-106](../../src/Capataz.Core/Budget/BudgetGuard.cs#L73-L106), [CapatazOptions.cs:390](../../src/Capataz.Core/CapatazOptions.cs#L390).
- Circuito de cota: sinal `QuotaExhausted` abre até `resetsAt`, senão `retryAfter`, senão o reset 5h/7d mais próximo da telemetria, senão o cooldown fatal; teto `QuotaExhaustedMaxSeconds = 18000`. `RateLimited` só estrangula (`RateLimitDefaultSeconds = 60`) — [WorkerHealth.cs:217-287](../../src/Capataz.Core/Workers/WorkerHealth.cs#L217-L287), [QuotaSignalParser.cs:5-59](../../src/Capataz.Core/Workers/QuotaSignalParser.cs#L5-L59), [CapatazOptions.cs:150-153](../../src/Capataz.Core/CapatazOptions.cs#L150-L153).
- Contagem de chamadas Claude por dia e por semana (UTC) contra `ClaudeCallsPerDay`/`ClaudeCallsPerWeek` (reais: 40 e 150) — [BudgetGuard.cs:132-164](../../src/Capataz.Core/Budget/BudgetGuard.cs#L132-L164), [BudgetGuard.cs:207-214](../../src/Capataz.Core/Budget/BudgetGuard.cs#L207-L214), `config.json` real.
- Dinheiro: `projected = spent + pending` contra `MonthlyMoneyUsd` (real: 10); `pending` = reservas em aberto + média de custo de 30 dias do worker — [BudgetGuard.cs:35-48](../../src/Capataz.Core/Budget/BudgetGuard.cs#L35-L48), [BudgetGuard.cs:112-130](../../src/Capataz.Core/Budget/BudgetGuard.cs#L112-L130).

Tempo até o reset, ritmo, cota que expira, adiamento:

- `ResetsAt` tem exatamente três usos fora dos leitores: texto do prompt ([ClaudeRouter.cs:554-556](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L554-L556)); descartar leitura cuja janela já virou — `utilization is { } u && (resetsAt is null || resetsAt > now) ? u : 0` ([BudgetGuard.cs:108-110](../../src/Capataz.Core/Budget/BudgetGuard.cs#L108-L110)); e a hora de reabrir o circuito de cota ou de encerrar o estrangulamento por rate limit ([WorkerHealth.cs:229-234](../../src/Capataz.Core/Workers/WorkerHealth.cs#L229-L234), [WorkerHealth.cs:258-263](../../src/Capataz.Core/Workers/WorkerHealth.cs#L258-L263), [WorkerHealth.cs:273-287](../../src/Capataz.Core/Workers/WorkerHealth.cs#L273-L287)) — grep `ResetsAt` em `src/Capataz.Core` e `src/Capataz.Server`.
- Busca por `pacing|pace|defer|burn rate|time to reset|use it or lose|expiring quota|off-peak|schedule later|idle quota|headroom` nos `.cs` de `src`: só 4 ocorrências, todas comentário — duas sobre reservas ("headroom" em [BudgetGuard.cs:39](../../src/Capataz.Core/Budget/BudgetGuard.cs#L39) e [QuotaReservations.cs:8](../../src/Capataz.Core/Budget/QuotaReservations.cs#L8)), uma em [JobScheduler.cs:310](../../src/Capataz.Core/Jobs/JobScheduler.cs#L310) e uma sobre preço "off-peak" em [CapatazOptions.cs:507](../../src/Capataz.Core/CapatazOptions.cs#L507).
- A única lógica de horário é o multiplicador de pico do preço do dsh (janelas UTC `01:00-04:00` e `06:00-10:00`, segunda a sexta, multiplicador 2), usado para ordenar no `RuleAdvisor` e no custo do bandit — [PriceCalculator.cs:16-35](../../src/Capataz.Core/Workers/PriceCalculator.cs#L16-L35), [CapatazOptions.cs:467-479](../../src/Capataz.Core/CapatazOptions.cs#L467-L479), [RuleAdvisor.cs:97-101](../../src/Capataz.Core/Jobs/RuleAdvisor.cs#L97-L101).
- Jobs começam na criação, sem fila de admissão — [JobRunnerHost.cs:34-48](../../src/Capataz.Core/Jobs/JobRunnerHost.cs#L34-L48).

Datas dos componentes: `ClaudeUsage.cs` 2026-11-25, `CodexUsage.cs` 2026-11-25, `AntigravityUsage.cs` 2026-12-08 10:13, `WorkerHealth.cs` 2026-12-08 11:59, `RateLimitTelemetry.cs` 2026-12-08 23:58, `QuotaSignalParser.cs` e `QuotaReservations.cs` 2026-12-09 09:07 (todos −03) — `git log --diff-filter=A -- <arquivo>`.

### Inferences
- Toda a lógica de cota é do tipo "evitar quando está alto": nenhuma linha prefere um worker porque a cota dele vai zerar sem uso, e nenhuma compara % usado com a fração da janela já decorrida.
- A troca por janela de assinatura (≥ 0,95) e o "reset mais próximo" do circuito só funcionam para Claude, porque Codex e Antigravity não alimentam `RateLimitTelemetry`; para eles o único freio antes do erro é o limiar `AvoidAtPercent` sobre a leitura com cache.
- A única exaustão real vista no banco foi de saldo pré-pago do dsh (dois `402 Insufficient Balance` em 08/12), justamente o worker sem leitor de cota; o limite mensal interno estava longe (US$ 0,30 gasto em dezembro contra limite 10; [Q0+py]).
- Como o sinal é a janela mais usada, uma janela semanal em 76% bloqueia o worker mesmo com a janela de 5 h vazia, e vice-versa.

### Gaps
- "Leituras de cota ao longo do tempo" não são obtíveis: o sistema nunca persistiu leitura, só existem os 5 números citados em texto livre do roteador e 1 tempo até o reset num erro.
- Não é possível dizer quanta cota de assinatura venceu sem uso nem quantas vezes um worker ficou excluído por cota: não há evento para isso (0 `budget.*`; exclusões do catálogo não são gravadas).
- Não verifiquei o formato real da saída de `/usage`, do app-server do Codex e de `agy usage` contra os parsers: a tarefa é somente leitura e não executa os CLIs.

## (d) O que o banco de eventos mostra (2026-11-24 20:24 UTC a 2026-12-08 18:09 UTC)?

### Takeaway
São 940 eventos, 43 jobs e 88 tarefas em 7 dias com atividade (6 com jobs), todos entre 10h e 17h59 locais de terça a sexta; 76% das tarefas foram aprovadas e 32 de 41 desfechos de job contam como aprovados (78,0%). O custo estimado soma US$ 8,79: lead 46,5%, workers 36,9%, reparo degrau 2 (Claude) 14,6%, reparo degrau 1 2,0%, roteador 0,14%; 95,4% dos 137 milhões de tokens são leitura de cache. Só 1 das 29 células worker × tipo × repositório tem 10 ou mais desfechos rotulados.

### Cited Findings

#### Totais
- 940 eventos; primeiro 2026-11-24 20:24:55 UTC, último 2026-12-08 18:09:10 UTC; 7 dias distintos com eventos; `repo_memories` com 0 linhas [Q1].
- 43 `job.created`; estado final: 33 concluídos (1 deles `planOnly`), 8 falhos, 2 cancelados. Há 9 eventos `job.failed` porque um job falhou por `interrupted`, foi retomado (`job.resumed` = 1) e concluiu [Q3], [Q0+py].
- Perguntas × mudanças (jobs): 11 perguntas (9 concluídas, 2 falhas) e 32 mudanças (24 concluídas, 6 falhas no estado final, 2 canceladas); 2 jobs de sincronização git (`gitSync`) e 1 `planOnly` [Q3b], [Q0+py].
- Taxa de aprovação pela regra do `StatsService` (eventos `job.completed` não-`planOnly` ÷ (esses + eventos `job.failed`)): 32/41 = 78,0% [Q3c]; regra em [StatsService.cs:170-189](../../src/Capataz.Core/Stats/StatsService.cs#L170-L189). Pelo estado final, sem `planOnly` e sem cancelados: 32/40 = 80,0% [Q0+py].
- 88 tarefas (`task.created`), todas com evento terminal; 67 dentro de job e 21 avulsas; 11 somente leitura (pergunta) e 77 de mudança [Q4b], [Q4c].
- 30 das 88 tarefas e 7 dos 43 jobs rodaram em repositórios temporários de teste (`…\Temp\…\bench\t1`–`t5`, `e2e`, `e2e2`, `capataz-m0\repo`, `agy-teste`); repositórios reais: ControlId.Net (16 jobs, 39 tarefas), capataz (9, 8), pf-motion (9, 8), AlphadigiServidorLPR (1, 2), CID_Standalone (1, 1) [Q13].
- Terminais de tarefa: 67 `task.completed` aprovadas, 4 `task.completed` com `approved=false`, 16 `task.failed`, 1 `task.cancelled`; aprovação bruta 67/88 = 76,1% [Q4].
- Conferência com `reports\Assertividade e troca de modelos e providers.md` seção 2.1 (mesmo período): 940 eventos, 88 tarefas, 43 jobs, contagens por worker e por rung de reparo coincidem. Uma diferença de classificação: o relatório conta 3 falhas "sem alteração de arquivo"; uma delas é `Worker exited with code 3 … Third-party quota reached` (cota do Antigravity) [Q9].

#### Por worker e modelo

Execuções, sucesso e duração (`worker.finished.durationMs`); "rótulo" = regra do `WorkerHistory` (seção b) [Q4], [Q5b], [Q0+py]:

| worker | tarefas | aprovadas | `approved=false` | `task.failed` | cancelada | aprovação bruta | rótulo ok/falha | execuções medidas | mediana | p90 | p99 | máx. |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| dsh | 51 | 38 | 1 | 12 | 0 | 74,5% | 34/13 (72,3%) | 48 | 155,8 s | 368,4 s | 600,6 s | 648,6 s |
| antigravity | 24 | 19 | 1 | 4 | 0 | 79,2% | 15/7 (68,2%) | 24 | 39,8 s | 99,0 s | 200,1 s | 229,0 s |
| codex | 12 | 9 | 2 | 0 | 1 | 75,0% | 8/2 (80,0%) | 12 | 112,3 s | 242,0 s | 293,9 s | 300,2 s |
| claude | 1 | 1 | 0 | 0 | 0 | 1/1 | 0/0 (não contada: `noChanges` + `partial`) | 1 | 18,2 s | — | — | 18,2 s |
| todos | 88 | 67 | 4 | 16 | 1 | 76,1% | 57/22 (72,2%) | 85 | 101,1 s | 294,3 s | 562,8 s | 648,6 s |

Tokens nos quatro baldes e custo estimado, por worker (só execuções que reportaram uso) [Q5]:

| worker | execuções com tokens | entrada não-cacheada | escrita de cache | leitura de cache | saída | custo estimado (nº com custo) |
|---|---|---|---|---|---|---|
| dsh | 45 de 48 | 2.790.922 | 0 | 109.964.928 | 1.256.988 | US$ 1,5027 (45) |
| codex | 11 de 12 | 507.979 | 0 | 4.936.192 | 30.235 (mais 5.341 de raciocínio) | US$ 1,6306 (9) |
| antigravity | 1 de 24 | 16.181 | 0 | 29.915 | 344 | sem custo registrado (0) |
| claude | 1 de 1 | 6 | 22.163 | 17.128 | 1.915 | US$ 0,1095 (1) |

- Convenção dos baldes: `InputTokens` gravado inclui a leitura de cache em todos os workers e, no Claude, também a escrita; "não-cacheada" = `inputTokens − cachedInputTokens` (menos `cacheWriteInputTokens` no Claude) — [ClaudeWorker.cs:136-142](../../src/Capataz.Core/Workers/ClaudeWorker.cs#L136-L142), [DshWorker.cs:53-56](../../src/Capataz.Core/Workers/DshWorker.cs#L53-L56), [CodexWorker.cs:52-57](../../src/Capataz.Core/Workers/CodexWorker.cs#L52-L57), [AntigravityStream.cs:96-99](../../src/Capataz.Core/Workers/AntigravityStream.cs#L96-L99).
- Natureza do custo: dsh é dinheiro real por token; Claude é o `total_cost_usd` que o CLI reporta (equivalente de API, plano de assinatura); Codex é estimado por `CodexPrice`, cujo comentário diz "not confirmed" — [CapatazOptions.cs:55-67](../../src/Capataz.Core/CapatazOptions.cs#L55-L67).
- Por execução do dsh (n=45): entrada mediana 2.130.191 tokens, p90 4.951.087, máx. 10.502.783; 97,5% da entrada é leitura de cache; custo mediano US$ 0,0336, p90 US$ 0,0619, máx. US$ 0,0940. Codex (n=11): entrada mediana 326.248; 90,7% leitura de cache; custo mediano US$ 0,1753 [Q0+py].
- Custo por tarefa aprovada (com mudança ou resposta): dsh US$ 0,0417 (36 aprovadas), codex US$ 0,1812 (9) [Q0+py].
- Por modelo/esforço gravado em `task.created`: antigravity sem modelo 22 tarefas (18 aprovadas), `gemini-4-carbon-low` 1 (aprovada), `gemini-4-carbon-medium` 1 (falhou); codex sem esforço 8 (5 aprovadas, 2 `approved=false`, 1 cancelada), `medium` 3 (3 aprovadas), `high` 1 (aprovada); claude `sonnet`/`medium` 1; dsh sem modelo 51 [Q0+py].
- Por tipo: dsh mudança 43 tarefas (33 aprovadas; rótulo 29/10; mediana 183,3 s), dsh pergunta 8 (5 aprovadas; rótulo 5/3; mediana 104,8 s); codex mudança 9 (6 aprovadas; rótulo 5/2; mediana 140,4 s), codex pergunta 3 (3; rótulo 3/0; mediana 33,0 s); antigravity mudança 24; claude mudança 1 [Q0+py].
- Só repositórios reais: dsh 42 tarefas (34 aprovadas, 8 falhas; rótulo 30/8), antigravity 8 (7; 5/3), codex 7 (6 aprovadas, 1 cancelada; 5/0), claude 1 [Q0+py].

#### Participação por papel

Tokens (quatro baldes somados) e custo estimado, total 137.011.403 tokens e US$ 8,7940 [Q5], [Q6], [Q7], [Q8]:

| papel | chamadas | tokens | % dos tokens | % sem leitura de cache | custo | % do custo | duração somada |
|---|---|---|---|---|---|---|---|
| worker (todos) | 85 | 119.574.896 | 87,27% | 74,15% | US$ 3,2428 | 36,88% | 11.722 s |
| — dsh | 48 | 114.012.838 | 83,21% | 64,87% | US$ 1,5027 | 17,09% | 8.970 s |
| — codex | 12 | 5.474.406 | 4,00% | 8,63% | US$ 1,6306 | 18,54% | 1.588 s |
| — antigravity | 24 | 46.440 | 0,03% | 0,26% | — | — | 1.145 s |
| — claude | 1 | 41.212 | 0,03% | 0,39% | US$ 0,1095 | 1,25% | 18 s |
| reparo degrau 1 | 11 | 13.050.103 | 9,52% | 8,72% | US$ 0,1717 | 1,95% | 1.934 s |
| lead (Claude) | 13 | 2.904.096 | 2,12% | 12,54% | US$ 4,0876 | 46,48% | 779 s |
| reparo degrau 2 (Claude) | 6 | 1.400.703 | 1,02% | 3,77% | US$ 1,2793 | 14,55% | 327 s |
| roteador (Haiku) | 15 | 81.605 | 0,06% | 0,82% | US$ 0,0127 | 0,14% | 45 s |
| crítico, scout, juiz, revisor de onda | 0 | 0 | 0 | 0 | 0 | 0 | 0 |

- Baldes no total: não-cacheada 3.743.026 (2,7%), escrita de cache 960.944 (0,7%), leitura de cache 130.771.411 (95,4%), saída 1.536.022 (1,1%) [Q0+py].
- Lead por modelo: `claude-sonnet-5-5` 11 chamadas, US$ 3,6895; `claude-opus-5-5` 2 chamadas, US$ 0,3981 [Q7]. Roteador: 15 chamadas `claude-haiku-5-5`, 2 turnos cada, duração mediana 2.888 ms, p90 3.937 ms, máx. 3.999 ms [Q6], [Q0+py].
- 41 `plan.created`: 28 sintéticos (sem chamada de lead) e 13 feitos pelo lead; dos 13, 8 têm 1 subtarefa, 3 têm 2, 1 tem 10 e 1 tem 14 [Q7b].
- Só o lado Claude (equivalente de API US$ 5,4891): lead 74,5%, reparo degrau 2 23,3%, worker 2,0%, roteador 0,2%. Chamadas Claude: 35 (roteador 15, lead 13, degrau 2 6, worker 1); por dia UTC: 2, 14, 6, 2, 5, 6, contra o limite configurado de 40 por dia [Q0+py].
- Dinheiro real (dsh, workers + reparos): US$ 1,6744 no período; US$ 1,3783 em novembro e US$ 0,2961 em dezembro, contra `MonthlyMoneyUsd = 10` [Q0+py].
- Antigravity: 23 de 24 execuções e 4 de 4 reparos sem tokens e sem custo gravados [Q5], [Q8].

#### Falhas, reparos, escalonamento
- 16 `task.failed`: `max_steps` 5 (limite 40 três vezes, limite 80 duas; todas dsh); cota 3 (dsh `QUOTA (402): Insufficient Balance` duas vezes; antigravity `Third-party quota reached`/429 uma); `Worker finished without changing any file` 2 (antigravity); `DSH executable 'dsh' was not found on PATH` 2; `interrupted` 2; `worker_denied` 1 (antigravity); `Worker exited with code 1 without an answer` 1 (dsh) [Q9].
- 4 `task.completed` com `approved=false` (verificação reprovou), todas nos repositórios de bench; 5 aprovadas com aviso `no files changed`; 2 com `partial` [Q0+py].
- `worker.finished`: 0 de 85 com `timedOut`; 5 com `stepLimitHit`; 1 cancelada; códigos de saída diferentes de zero sem limite de passos: 4 [Q15].
- 9 eventos `job.failed`: subtarefa falhou por executável ausente (1); `interrupted` (2, um depois retomado); `needs_human` (3); erro interno de git (2: `git worktree remove` com timeout e `git rev-parse …@{upstream}`); subtarefa falhou por `Worker exited with code 1 without an answer` (1) [Q0+py].
- Verificação: `verify.finished` 39 passou e 6 falhou; `job.verify.finished` 17 passou e 7 falhou [Q14]; `timedOut` é falso nos 69 eventos [Q0+py].
- Reparos: 18 `repair.started` (12 no degrau 1, 6 no degrau 2) em 12 cadeias (5 de subtarefa, 7 de integração); 17 `repair.finished` (uma cadeia ficou sem fim por cancelamento) [Q8], [Q8b].
- Degrau 1: dsh 5 sucessos em 7 (integração 4/4, subtarefa 1/3); antigravity 0 em 4 (integração 0/2, subtarefa 0/2). Degrau 2: claude 3 em 6 (subtarefa 3/4, integração 0/2) [Q8], [Q0+py].
- Gatilhos do degrau 1: `test_failed` 7, `max_steps` 3, `no_changes` 2. Motivos de falha: degrau 1 `max_steps` 2, `no changes` 2, `verification failed (exit 2)` 2; degrau 2 `no changes` 1, `verification failed (exit 1)` 2 [Q8b], [Q0+py].
- Custo dos reparos: degrau 1 dsh US$ 0,1717 (7 execuções; US$ 0,0581 nas 2 que falharam); degrau 2 claude US$ 1,2793 (US$ 0,2276 nas 3 que falharam). Durações do degrau 1: 15 a 632 s; do degrau 2: 14 a 168 s [Q8], [Q0+py].
- Taxa de escalonamento degrau 1 → 2: 6 `escalation.started`; 6 de 6 falhas do degrau 1 escalaram; 6 de 11 tentativas concluídas do degrau 1 (54,5%); 6 de 12 cadeias (50%). Resultado final das 11 cadeias concluídas: 8 reparadas (5 no degrau 1, 3 no degrau 2), 3 não [Q8c], [Q0+py].
- Escalonamento de job (direto → novo job via lead): 2 `job.escalated`; 19 jobs tinham `escalateOnFailure=true`, 3 deles falharam; os 2 jobs escalados falharam de novo (um por erro interno de git, outro `needs_human`) [Q3], [Q0+py].
- Kills por loop travado (`stuck_loop`): 0 ocorrências em qualquer payload [Q0+py]; `StuckDetector.cs` entrou em 2026-12-08 12:16 −03 (`git log --diff-filter=A`), e só 7 tarefas foram criadas em 08/12 [Q12b].
- Falhas de cota: as 3 `task.failed` acima; 0 eventos `budget.*` [Q2]. As 2 falhas 402 do dsh ocorreram 5 s depois do agendamento e foram seguidas de failover para codex (`route.reason = "worker_fallback"`, 2 ocorrências); os dois jobs concluíram [Q10], [Q0+py].
- Corridas: 0 eventos `race.*` [Q2].

#### Rotas, assessor, cota
- Divergências de rota: 48 rotas gravadas, 0 com `diverged=true`. Por motivo: `plan` 37 (6 de lead, 31 de subtarefa), `repair` 9, `worker_fallback` 2. Outros 50 eventos (34 `subtask.scheduled`, 7 `plan.requested`, 9 `repair.started`) são anteriores ao campo `route` [Q10].
- Assessor (`advice`) gravado em 22 jobs; 11 deles têm `decision`. Nos 9 roteados pelo Haiku com workers automáticos: worker igual em 9 de 9; saída (`answer`/`direct`/`plan`) igual em 6 de 9. Nos 5 com `confidence = "high"`: saída igual em 3 de 5. Nos 2 com worker explícito, o assessor sugeria `dsh` e o pedido era `antigravity` [Q11], [Q11b].
- As 3 discordâncias de saída (horas em UTC): (26/11 20:00) regra `answer` × Haiku `plan`, pedido "Analise as inconsistencias no repositorio e faça merge de branchs…"; (08/12 16:34) regra `plan` com `high` × Haiku `answer`, pedido "Planege a integração do native AOT e trimming"; (08/12 17:04) regra `direct` com `high` × Haiku `plan`, o mesmo texto enviado de novo [Q11b], [Q0+py].
- Regras do assessor que dispararam nesses 11 casos: `direct.single+worker.cheapest` 4, `answer.verbs+worker.cheapest` 3, `direct.single+worker.affinity` 3, `direct.default+worker.cheapest` 1 [Q0+py].
- O relatório do assessor exige `MinDecisions = 20` e `MinRate = 0.8`; a amostra comparável tem 9 — [AdvisorReport.cs:30-31](../../src/Capataz.Core/Stats/AdvisorReport.cs#L30-L31).
- Decisões do Haiku (15): worker dsh 10, codex 4, claude 1; saída `answer` 6, `plan` 6, `direct` 3; 5 com esforço e 1 com modelo preenchidos [Q0+py].
- Leituras de cota ao longo do tempo: não existem no banco (seção c). As 5 menções com número em `decision.reason` são o único registro [Q16].

#### Calendário
- Jobs por hora local (UTC−3): 10h 10; 11h 7; 12h 3; 13h 4; 14h 5; 15h 1; 16h 4; 17h 9. Nenhum job fora de 10:00–17:59 [Q12].
- Jobs por dia: ter 24/11 2; qua 25/11 17; qui 26/11 4; sex 27/11 1; ter 01/12 13; ter 08/12 6. Por dia da semana: terça 21, quarta 17, quinta 4, sexta 1; segunda, sábado e domingo 0. Tarefas por dia: 4, 30, 3, 10, 33, 1 (seg 07/12, tarefa avulsa), 7 [Q12b].
- Dos 15 dias do intervalo, 6 têm jobs e 9 não têm nenhum [Q12b].

#### Células worker × tipo × repositório
Formato: tarefas [rótulo ok, rótulo falha, não contadas]. 29 células; 9 com 3 ou mais desfechos rotulados; 1 com 10 ou mais [Q0+py]:

- Repositórios reais: dsh/mudança/ControlId.Net 27 [24, 1, 2]; dsh/pergunta/ControlId.Net 4 [1, 3, 0]; dsh/mudança/pf-motion 4 [0, 4, 0]; dsh/pergunta/pf-motion 4 [4, 0, 0]; dsh/mudança/AlphadigiServidorLPR 2 [1, 0, 1]; dsh/mudança/CID_Standalone 1 [0, 0, 1]; antigravity/mudança/capataz 8 [5, 3, 0]; codex/mudança/ControlId.Net 4 [2, 0, 2]; codex/pergunta/ControlId.Net 3 [3, 0, 0]; claude/mudança/ControlId.Net 1 [0, 0, 1].
- Repositórios de teste: dsh/mudança/repo 4 [2, 2, 0]; dsh/mudança t1 1 [1, 0, 0], t2 1 [1, 0, 0], t3 1 [0, 1, 0], t4 1 [0, 1, 0], t5 1 [0, 1, 0]; codex/mudança t1 1 [1, 0, 0], t2 1 [0, 1, 0], t3 1 [1, 0, 0], t4 1 [1, 0, 0], t5 1 [0, 1, 0]; antigravity/mudança e2e 3 [2, 1, 0], e2e2 4 [3, 1, 0], agy-teste 1 [1, 0, 0], t1 1 [1, 0, 0], t2 1 [0, 1, 0], t3 1 [1, 0, 0], t4 4 [1, 1, 2], t5 1 [1, 0, 0].
- Com o modelo na chave (como o bandit faz): 31 células, 8 com 3 ou mais rótulos [Q0+py].

#### Distribuição de duração
- Por worker (segundos; mín., p25, mediana, média, p75, p90, p99, máx.): dsh n=48: 4,2 / 91,3 / 155,8 / 186,9 / 258,9 / 368,4 / 600,6 / 648,6; antigravity n=24: 7,1 / 15,3 / 39,8 / 47,7 / 60,8 / 99,0 / 200,1 / 229,0; codex n=12: 25,5 / 56,9 / 112,3 / 132,4 / 221,8 / 242,0 / 293,9 / 300,2; claude n=1: 18,2 [Q5b], [Q0+py].
- Razões: máx./mediana dsh 4,2, antigravity 5,7, codex 2,7; p90/mediana 2,4, 2,5, 2,2; média/mediana 1,20, 1,20, 1,18 [Q0+py].
- Nenhuma execução chegou ao timeout de 900 s (maior: 648,6 s); todas as 88 tarefas tinham `timeoutSeconds = 900` [Q15], [Q0+py].
- Lead (n=13): mediana 20,9 s, p90 205,6 s, máx. 250,8 s (máx./mediana 12,0) [Q0+py].
- Tempo de parede do job (criação → terminal, n=43): mediana 103 s, p90 780 s, p99 2.419 s, máx. 2.729 s, média 321 s (máx./mediana 26,5). Mudanças: mediana 114 s, p90 1.131 s; perguntas: mediana 44 s, p90 170 s, máx. 258 s [Q0+py].

#### Consultas (SQL) e scripts
Rodadas com `python -I scripts/sql.py real/capataz.db` (módulo `sqlite3`; `sqlite3` não está no PATH). Colunas da tabela `events`: `id, taskId, seq, type, occurredAt, payload, jobId, subtaskId`.

- Q1: `select count(*), min(occurredAt), max(occurredAt), count(distinct substr(occurredAt,1,10)) from events`
- Q2: `select type, count(*) from events group by type order by 2 desc`
- Q3: `select type, count(*) from events where type in ('job.created','job.completed','job.failed','job.cancelled','job.escalated','job.resumed') group by type`
- Q3b: `select coalesce(json_extract(c.payload,'$.question'),0), t.type, count(*) from events c join events t on coalesce(t.jobId,t.taskId)=c.taskId and t.type in ('job.completed','job.failed','job.cancelled') where c.type='job.created' group by 1,2`
- Q3c: `select sum(type='job.completed' and coalesce(json_extract(payload,'$.planOnly'),0)=0), sum(type='job.failed') from events where type in ('job.completed','job.failed')`
- Q4: `select json_extract(c.payload,'$.worker'), t.type, coalesce(json_extract(t.payload,'$.approved'),''), count(*) from events c join events t on t.taskId=c.taskId and t.type in ('task.completed','task.failed','task.cancelled') where c.type='task.created' group by 1,2,3`
- Q4b: `select sum(instr(json_extract(payload,'$.prompt'),'<instruction: read-only task;')>0), count(*) from events where type='task.created'`
- Q4c: `select sum(jobId is not null), sum(jobId is null), sum(json_extract(payload,'$.repoPath') like '%\Temp\%') from events where type='task.created'`
- Q5: por worker, sobre `worker.finished f join task.created c on c.taskId=f.taskId`: `count(*)`, `sum(f.tokens is not null)`, `sum(inputTokens − cachedInputTokens − [cacheWriteInputTokens se worker='claude'])`, `sum(cacheWriteInputTokens)`, `sum(cachedInputTokens)`, `sum(outputTokens)`, `sum(estimatedCostUsd)`, `sum(durationMs)`, todos via `json_extract(f.payload,'$.tokens.…')`
- Q5b: `select json_extract(c.payload,'$.worker'), json_extract(f.payload,'$.durationMs') from events f join events c on c.taskId=f.taskId and c.type='task.created' where f.type='worker.finished' order by 1,2` (percentis em Python)
- Q6: mesmos agregados de Q5 sobre `json_extract(payload,'$.decision.usage.…')` em `type='job.created'` com `decision.usage` não nulo
- Q7: `… from events e, json_each(e.payload,'$.attempts') a where e.type='plan.created' group by json_extract(a.value,'$.model')` com os agregados de tokens, `costUsd` e `durationMs` de `a.value`
- Q7b: `select json_array_length(payload,'$.plan.subtasks'), json_array_length(payload,'$.attempts')>0, count(*), round(sum((select sum(json_extract(a.value,'$.costUsd')) from json_each(payload,'$.attempts') a)),4) from events where type='plan.created' group by 1,2`
- Q8: `select json_extract(payload,'$.rung'), json_extract(payload,'$.worker'), json_extract(payload,'$.succeeded'), count(*), <agregados de tokens>, sum(costUsd), sum(durationMs) from events where type='repair.finished' group by 1,2,3`
- Q8b: `select json_extract(payload,'$.rung'), json_extract(payload,'$.trigger'), count(*) from events where type='repair.started' group by 1,2`
- Q8c: `select json_extract(payload,'$.fromRung'), json_extract(payload,'$.toRung'), json_extract(payload,'$.worker'), count(*) from events where type='escalation.started' group by 1,2,3`
- Q9: `select substr(json_extract(payload,'$.reason'),1,60), count(*) from events where type='task.failed' group by 1 order by 2 desc`
- Q10: `select type, json_extract(payload,'$.route.role'), json_extract(payload,'$.route.reason'), json_extract(payload,'$.route.diverged'), count(*) from events where type in ('subtask.scheduled','plan.requested','repair.started') group by 1,2,3,4`
- Q11: `select coalesce(json_extract(payload,'$.decision.source'),'(sem decision)'), json_extract(payload,'$.advice') is not null, json_extract(payload,'$.decision.bandit') is not null, count(*) from events where type='job.created' group by 1,2,3`
- Q11b: `select json_extract(payload,'$.advice.confidence'), '$.advice.exit', '$.advice.worker', '$.decision.source', '$.decision.exit', '$.decision.worker', '$.decision.autoWorkers' … from events where type='job.created' and advice e decision não nulos order by id`
- Q12: `select strftime('%H', datetime(substr(occurredAt,1,19), '-3 hours')), count(*) from events where type='job.created' group by 1`
- Q12b: `select strftime('%Y-%m-%d', datetime(substr(occurredAt,1,19), '-3 hours')), strftime('%w', …), sum(type='job.created'), sum(type='task.created') from events where type in ('job.created','task.created') group by 1,2`
- Q13: `select json_extract(payload,'$.repoPath'), sum(type='job.created'), sum(type='task.created') from events where type in ('job.created','task.created') group by 1`
- Q14: `select json_extract(payload,'$.passed'), type, count(*) from events where type in ('verify.finished','job.verify.finished') group by 1,2`
- Q15: `select json_extract(payload,'$.exitCode'), '$.timedOut', '$.cancelled', '$.stepLimitHit', count(*) from events where type='worker.finished' group by 1,2,3,4`
- Q16: `select occurredAt, json_extract(payload,'$.decision.reason') from events where type='job.created' and (json_extract(payload,'$.decision.reason') like '%cota%' or … like '%quota%')`
- Q0+py: scripts em `C:\Users\davil\AppData\Local\Temp\claude\s\223460796968\scratchpad\scripts\` (`a2.py` jobs; `a3.py` tarefas, rótulos, células; `a4.py` papéis; `a5.py` decisões, rotas, calendário, durações; `a6.py` `server.log`; `a7.py` planos do lead; `a8.py` reparos e participações; `sql.py` as consultas acima). O scratchpad é temporário.

### Inferences
- A distribuição de duração por execução de worker é assimétrica à direita mas limitada: o máximo fica entre 2,7 e 5,7 vezes a mediana, a média só 1,2 vez acima da mediana e nada bateu no teto de 900 s. Com n de 48, 24 e 12, isso não sustenta "cauda pesada" no nível da execução. A cauda aparece no tempo de parede do job (máx. 26,5 vezes a mediana) e na duração do lead (12 vezes), puxada por planos de 10 e 14 subtarefas e por cadeias de reparo.
- O custo em dólar está concentrado onde há menos tokens: as 19 chamadas Claude de lead e degrau 2 são 3,1% dos tokens e 61,0% do custo estimado; as 48 execuções do dsh são 83,2% dos tokens e 17,1% do custo.
- O número "US$ 8,79" mistura três naturezas de custo (dinheiro real do dsh, equivalente de API do Claude, preço não confirmado do Codex) e omite o Antigravity; serve para comparar papéis, não como gasto real.
- Parte das taxas por worker vem de execuções de bench e e2e em repositórios temporários (30 de 88 tarefas); todas as 4 reprovações por verificação estão lá. O `WorkerHistory` não separa esses repositórios no escopo global.
- O uso é em rajadas em horário comercial, com 9 dias sem nenhum job em 15: qualquer janela de 5 horas ou semanal de assinatura passou a maior parte do período sem consumo vindo do Capataz.
- O `antigravity` no degrau 1 de reparo (0 em 4) e o `dsh` em mudanças no pf-motion (0 em 4) são as duas células com desfecho unânime negativo e n ≥ 4.

### Gaps
- Sucesso por modelo não é obtível: `task.created.model` existe em 3 de 88 tarefas. O modelo efetivo das 22 execuções do Antigravity sem modelo gravado não é recuperável: o `config.json` atual define `claude-sonnet-5-5-low` para esse worker, os backups `config.json.bak-2026-11-27` e `config.json.bak-2026-11-30-antigravity` não têm o worker, e o valor vigente em cada execução não foi gravado.
- Tokens e custo do Antigravity não são obtíveis (1 de 24 execuções com uso; nenhum custo).
- Leituras de cota no tempo, exclusões por cota, bloqueios de orçamento, kills por loop, corridas, crítico, scout e revisor de onda: zero eventos; nada a medir.
- Não é possível separar tokens "de decisão" de tokens "de exploração" dentro de uma chamada de lead.
- A causa de `Worker exited with code 1 without an answer` (dsh, 08/12 15:50 UTC) não está no banco; pela proximidade com os dois 402 pode ser a mesma falta de saldo, mas não há prova.
- Custo real cobrado pelos provedores de assinatura não está no banco.

## (e) Quais são os cinco pontos de decisão em que um LLM é pago por uma decisão que parece mecânica, e qual a participação medida?

### Takeaway
Os cinco são: a escolha de worker/modelo/esforço pelo roteador, a classificação da saída pelo roteador, o plano de uma única subtarefa feito pelo lead, a atribuição de worker por subtarefa feita pelo lead, e o juiz de desempate da corrida. Em dinheiro, o peso está todo no lead (46,5% do custo estimado; 16,6% só nos planos de uma subtarefa); o roteador inteiro é 0,14%, e o juiz não tem nenhum evento.

### Cited Findings

1. Roteador: escolha de worker, modelo e esforço (chamada Haiku).
   - Por que parece mecânica: o prompt manda "worker: the cheapest one able to do the work" ([ClaudeRouter.cs:476](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L476)); o limiar de cota é calculado em código e entregue como frase pronta ([ClaudeRouter.cs:559-560](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L559-L560)); a afinidade de thread é outra frase pronta ([ClaudeRouter.cs:494-499](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L494-L499)); `RuleAdvisor.PickWorker` já calcula a mesma escolha com as mesmas entradas ([RuleAdvisor.cs:95-119](../../src/Capataz.Core/Jobs/RuleAdvisor.cs#L95-L119)).
   - Medida: worker do Haiku igual ao do `RuleAdvisor` em 9 de 9 decisões comparáveis [Q11b]. Em 5 das 15 decisões do Haiku a justificativa cita porcentagem de cota [Q16].
   - Participação (a chamada inteira, não separável do item 2): 15 chamadas, 81.605 tokens = 0,06% de todos os tokens (0,82% sem leitura de cache), US$ 0,0127 = 0,14% do custo estimado (0,23% do lado Claude), 15 das 35 chamadas Claude (42,9%), mediana 2,9 s por job roteado [Q6], [Q0+py].

2. Roteador: classificação da saída `answer` / `direct` / `plan` (mesma chamada Haiku).
   - Por que parece mecânica: existe a versão por regex (`RuleAdvisor.PickExit`, [RuleAdvisor.cs:67-92](../../src/Capataz.Core/Jobs/RuleAdvisor.cs#L67-L92)); parte da resposta do LLM é sobrescrita por regra — dúvida vira pergunta, worker `Direct` nunca planeja, mudança para `dsh` sempre recebe plano ([ClaudeRouter.cs:410-415](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L410-L415), [ClaudeRouter.cs:343-347](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L343-L347)).
   - Medida contrária à aparência: a saída coincidiu em 6 de 9 casos, e em 3 de 5 quando a regra declarou confiança `high`; a amostra (9) está abaixo do mínimo de 20 do próprio relatório do assessor [Q11b], [AdvisorReport.cs:30-31](../../src/Capataz.Core/Stats/AdvisorReport.cs#L30-L31).
   - Das 15 decisões do Haiku, 5 são mudança para `dsh` com `plan=true`, caso em que a regra força o plano qualquer que seja a resposta do LLM [Q0+py].
   - Participação: a mesma do item 1 (uma única chamada paga os dois).

3. Lead: plano de uma única subtarefa para job pequeno (Claude Sonnet, até 15 turnos).
   - Por que parece mecânica: o prompt manda "a small request is 1 subtask" e "If the job is small, return exactly ONE subtask", nas duas variantes (só `dsh` e demais) ([LeadPrompt.cs:39](../../src/Capataz.Core/Jobs/LeadPrompt.cs#L39), [LeadPrompt.cs:64-76](../../src/Capataz.Core/Jobs/LeadPrompt.cs#L64-L76)); já existe o plano sintético de uma subtarefa sem lead ([JobRunner.cs:606](../../src/Capataz.Core/Jobs/JobRunner.cs#L606)); duas regras mandam job pequeno ao lead: `PlanForCheapWorkers` ([ClaudeRouter.cs:343-347](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L343-L347)) e a reescalada de job direto que falhou ([JobRunner.cs:1018-1034](../../src/Capataz.Core/Jobs/JobRunner.cs#L1018-L1034)).
   - Medida: 8 dos 13 planos feitos pelo lead têm exatamente 1 subtarefa [Q7b]. Esses 8 custaram US$ 1,4605 = 16,6% do custo estimado total (35,7% do custo de lead; 26,6% do lado Claude), 846.619 tokens = 0,62% de todos os tokens (5,15% sem leitura de cache), 158 s [Q7b], [Q0+py].
   - Origem dos 8 [Q0+py]: 3 são jobs roteados pelo Haiku para `dsh` com plano forçado pela regra (US$ 0,4090); 2 são jobs reescalados depois de falha direta (US$ 0,3801); 1 é job roteado pelo Haiku para `codex` com `plan=true` (US$ 0,3034); 1 é job sem decisão de roteador que passou pelo lead (US$ 0,2708); 1 é o job `planOnly` de prompt "teste" (US$ 0,0971), que existe só para produzir plano.
   - Dois desses oito foram "faça pull" (9 caracteres; US$ 0,0648, 2 turnos) e "faça pull e push" (16 caracteres; US$ 0,0906, 3 turnos), em 26/11; hoje esse tipo de pedido é resolvido por regra antes do roteador ([JobService.cs:280-297](../../src/Capataz.Core/Jobs/JobService.cs#L280-L297)) e 2 jobs posteriores já têm `gitSync` [Q0+py].
   - Ressalva registrada no código: o comentário diz que, "measured on 25/11/2026", o worker barato sozinho "did the literal minimum" e o lead "wrote one precise subtask" ([ClaudeRouter.cs:337-342](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L337-L342)); o plano de uma subtarefa carrega descrição, arquivos, critério de aceite e decisões, não só a contagem.

4. Lead: atribuição de worker por subtarefa (mesma chamada de lead).
   - Por que parece mecânica: o prompt diz "The list is ordered from the cheapest to the most expensive worker; prefer the cheapest one that can do the subtask" ([LeadPrompt.cs:77](../../src/Capataz.Core/Jobs/LeadPrompt.cs#L77)); a lista já chega filtrada por cota e com o worker roteado em primeiro ([JobRunner.cs:405-411](../../src/Capataz.Core/Jobs/JobRunner.cs#L405-L411)).
   - Medida: 35 de 38 subtarefas dos 13 planos receberam o primeiro worker de `allowedWorkers`. As 3 exceções foram `codex`: 2 num job roteado para `dsh` (25/11) e 1 num job cujo worker roteado era `codex`, que a regra põe em primeiro na lista do lead. `addedDependencies` = 0 nos 13 planos; `atomic = false` em 11 e ausente em 2 [Q0+py].
   - Participação: não separável da chamada de lead, que no total é 2.904.096 tokens (2,12%; 12,54% sem leitura de cache) e US$ 4,0876 (46,5% do custo estimado; 74,5% do lado Claude) [Q7].

5. Corrida: juiz de desempate (`RaceTieJudge`, LLM de outra família).
   - Por que parece mecânica: ele só é chamado depois de uma ordenação inteiramente por regra (testes existentes intocados, reprodução, testes novos, linhas, arquivos, custo, ordem) e apenas para o grupo dentro de 20% de diferença de tamanho; sem veredito, "the arbiter then falls back to its own order" ([RaceJudge.cs:16-45](../../src/Capataz.Core/Jobs/RaceJudge.cs#L16-L45), [RaceArbiter.cs:124-148](../../src/Capataz.Core/Jobs/RaceArbiter.cs#L124-L148), [RaceTieJudge.cs:28-31](../../src/Capataz.Core/Jobs/RaceTieJudge.cs#L28-L31)).
   - Medida: 0 eventos `race.*`; participação medida em tokens e custo = 0; custo por chamada não mensurável [Q2]. `RaceTieJudge.cs` entrou em 2026-12-09 10:44 −03, depois do último evento do banco (`git log --diff-filter=A`).

Fora da lista, por não serem decisão paga a LLM ou por não parecerem mecânicas:
- Escalonamento para Claude no degrau 2 (US$ 1,2793; 14,55%): quem decide é regra; o LLM executa o reparo — [RepairEngine.cs:111-129](../../src/Capataz.Core/Jobs/RepairEngine.cs#L111-L129), [Q8].
- Crítico, revisor de onda e scout: julgamento ou exploração de código, e 0 eventos [Q2].

### Inferences
- Somando o que é mensurável, o teto do que as cinco decisões custaram no período é o roteador inteiro mais o lead inteiro: US$ 4,1003, 46,6% do custo estimado; a parte com evidência direta de trabalho de baixo conteúdo decisório (planos de 1 subtarefa) é US$ 1,4605, 16,6%.
- Para o roteador, a economia possível em dinheiro é desprezível (0,14%); o que ele consome de relevante é contagem de chamadas Claude (15 de 35) e 2,9 s de latência por job.
- A escolha de worker é a parte do roteador com evidência de ser mecânica (9 de 9); a classificação da saída não tem essa evidência (6 de 9, com 2 erros de regra em confiança alta), e a amostra é pequena demais para concluir em qualquer direção.
- Em 5 dos 8 planos de uma subtarefa (US$ 0,7891), quem mandou o job ao lead foi uma regra (`PlanForCheapWorkers` em 3, reescalada em 2), não uma escolha do LLM roteador; só 1 veio de `plan=true` decidido pelo Haiku.

### Gaps
- Não há experimento A/B no banco que compare o resultado do worker barato com e sem o plano de 1 subtarefa do lead; a única evidência a favor do lead é o comentário de código datado de 25/11/2026.
- A lista exata de workers entregue ao lead em cada chamada não é gravada (só `job.created.allowedWorkers`), então "35 de 38 = primeiro da lista" usa uma aproximação da lista real.
- A participação interna de cada decisão dentro de uma mesma chamada (itens 1 e 2; itens 3 e 4) não é separável.
- Item 5 e os fallbacks do roteador por outro LLM ([ClaudeRouter.cs:109-150](../../src/Capataz.Core/Jobs/ClaudeRouter.cs#L109-L150)) não têm nenhuma ocorrência no banco: 15 de 15 decisões roteadas têm fonte `"haiku"` [Q11].
