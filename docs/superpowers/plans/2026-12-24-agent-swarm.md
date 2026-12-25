# Plano de Implementação — Agent swarm no Capataz

## Estado atual: comece por aqui

Atualizado em 24/12/2026. Ao retomar, leia esta seção, faça o próximo passo da lista e atualize aqui o que mudou.

| Parte | Situação |
|---|---|
| Fase 1 (1.1 a 1.3) e tarefa 6.1 | Feitas (`aa5cace`) |
| Fase 5 (5.1 a 5.3) | Feita (`85077e6`), atrás de `Swarm:Mode`, desligado. Confirmada num job real |
| Fase 2 (2.1 a 2.3) | Feita (`f043051`), atrás de `Swarm:Mode`. Vista num job real |
| Fase 3 (3.1 a 3.4) | Feita, atrás de `Swarm:Mode`. Emenda vista num job real |
| Fase 4 (4.1 a 4.3) | Feita (`e98f8a8`), atrás de `Swarm:Mode`. Conflito resolvido num job real |
| Tarefa 6.2 | Feita (`3bc7815`): grafo, MCP e "Emendas úteis" em `/stats` |
| Tarefa 6.3 | Pausada em 25/12/2026 a pedido do dono, para poupar a cota do Antigravity: 30 dos 108 jobs terminaram e 78 estão pausados. No lugar, roda uma rodada de 36 só com modelos gratuitos (`docs/B5-swarm/relatorio.md`) |

**Próximos passos, nesta ordem**

1. **Preparar a máquina:** `git pull`, conferir em `http://127.0.0.1:5317/health` que `runningJobs` é 0 e rodar `.\scripts\Update-Capataz.ps1` no painel de terminal do usuário. O shell do agente no app do Claude enxerga uma cópia separada do `%LOCALAPPDATA%`: servidor iniciado por ele abre com o banco vazio.
2. **Tarefa 6.3, a última: ler a medição quando os jobs acabarem.** Rodar `capataz paired report` nos três conjuntos (`docs/B5-swarm/rodada-1.json` a `rodada-3.json`), conferir os diffs nos pontos que a aceitação não cobre, completar `docs/B5-swarm/relatorio.md` e decidir o padrão de `Swarm:Mode` pelo critério escrito lá. Depois, tirar `Admission.MaxWaitHours` da configuração da máquina.

**O que já se sabe e não aparece no código**

- Leads sem ferramentas confirmados em 24/12/2026: 4 jobs só de plano (2 Gemini `gemini-3.8-flash`, 2 OpenRouter), todos aceitos na primeira tentativa, em 17 a 30 s. O defeito é adivinhar arquivos. Por isso a lista deles vai marcada (`Subtask.FilesGuessed`) e o worker pode editar o que a parte precisar. Com `Lead:StreamPlan` (desligado), a parte adiantada ainda sai sem a marca.
- Emenda e conflito vistos em jobs reais, num repositório de brinquedo de 3 partes. Emenda: o worker pediu `shop/core.py`, `plan.amended` (`free_file`) refez a parte e ela integrou. Conflito: duas partes trocaram a mesma linha do `CHANGELOG.md`; o reparo ficou com as duas entradas em 33 s e o teste do job passou. O reparo foi do `opencode`, o mesmo worker das partes, porque era o único permitido: o agente neutro de outro modelo ainda não foi visto.
- Defeitos achados nesses jobs e corrigidos: braço pareado trocava de worker quando o provedor falhava (contaminaria a 6.3); três `opencode` abrindo juntos um banco novo derrubavam dois; `opencode` não passava ao modelo seguinte quando o provedor tirava o modelo do ar.

- Swarm só com modelos gratuitos, 25/12/2026, 5 partes independentes, plano escrito por quem chamou: antes, as 5 partes rodavam no mesmo modelo e o Capataz contava 0 requisições do opencode. Agora cada parte começa num modelo diferente, e cada requisição ao OpenRouter passa por um endereço local (`OpenRouterGateway`) que conta e espera a vaga do minuto. A cota do Gemini por minuto é por modelo. `openrouter/free` sorteia até modelo de 1,7B: só entra quando nenhum outro da lista serve.
- Swarm gratuito do plano à verificação, 25/12/2026, `swarm: on`, as mesmas 5 partes, agora planejadas pelo lead Gemini
  (`gemini-4-hydrogen`): plano aceito na primeira tentativa, 62 s até começar as partes (31 s deles à espera do terceiro explorador, um
  opencode que foi cortado), job inteiro em 217 s, 28 testes passando e aceitação externa sem falha. 30 requisições contadas, dois 429.
  As 5 partes foram para o worker `gemini`: o rodízio foi entre modelos, não entre provedores. Uma parte perdeu 120 s num modelo que não respondeu.
- O lead escreve o mesmo worker (o mais barato) em todas as partes. Desde 25/12/2026, num job dividido, as partes de worker gratuito são
  repartidas entre os gratuitos do job, pela cota que menos partes em andamento usam (`FreeSpread`, motivo `spread`). Repetição do teste acima:
  o lead pediu 5 no `opencode`, rodaram 3 nele e 2 no `gemini`; partes prontas em 130 s (antes 155 s), 30 testes e aceitação externa sem falha.
  O job levou 602 s, porque o plano só saiu aos 470 s: a cota diária do `gemini-4-hydrogen` tinha acabado, os exploradores foram até o corte de
  240 s e o plano veio do OpenRouter em mais 229 s. O gargalo do swarm gratuito é o que vem antes das partes.
- Espera antes das partes, 25/12/2026, mesmo pedido, com a cota diária dos modelos Gemini cheios esgotada: de cerca de 470 s para 50 s (job em
  117 s, antes 602 s). Um explorador que termina já encurta a espera dos outros (`ExplorerPace`); sem cota no modelo principal, o lead Gemini tenta
  os outros modelos cheios e, só quando o reserva é o OpenRouter gratuito, também o leve, que planejou em 7 s; no OpenRouter, um modelo lento
  ganha um segundo ao lado depois de 45 s. Uma execução só: as 5 partes integraram e os 35 testes passaram, mas a aceitação externa achou uma falha
  (`parse_duration("1h\n")` aceito). Sem o modelo leve, o OpenRouter falhou num job (321 s) e, em outro, levou 149 s para um plano recusado.
  Nesta conta o `nemotron-3-ultra:free` responde 404 e o `muse-ember:free` deixou de ser gratuito (saiu do `base.json`).
- Qualidade do plano do modelo leve (`gemini-3.5-flash-lite`), 25/12/2026, 3 pedidos seguidos com os modelos cheios bloqueados: partes
  independentes, partes dependentes e mudança em código existente. Os 3 planos foram aceitos de primeira; partes em 50 a 71 s, fim em 130 a 197 s.
  Aceitação externa: nenhum erro claro de código; uma função (`percent_off`) devolve o desconto em vez do total, e o pedido não dizia qual. Erros
  do plano: uma parte a mais que mudou `kit/__init__.py` contra "não mude arquivos existentes", e uma dependência sem necessidade (README depois
  do relatório). Uma das verificações falhou antes por um teste errado do worker, e o reparo resolveu.
- Achado na medição: com os outros modelos sem cota do dia, um 503 do modelo que sobrava era relatado como cota esgotada e fechava o Gemini
  inteiro por horas; agora o worker relata a falha real.
- Trocar de modelo no meio de uma parte recomeça a conversa do opencode (os arquivos ficam). Os limites do OpenCode Zen não são conhecidos: lá o Capataz só reage à recusa.

- Os jobs da 6.3 só existem no computador onde foram criados. Enquanto houver algum na fila, não mover nem apagar `D:/Projetos/_b5-swarm` nem `docs/B5-swarm`: o teste de aceitação roda dali. `Admission.MaxWaitHours` está em 1 nessa máquina desde 25/12/2026: a fila não espera mais cota ociosa, só para perto do limite do agy.

- Primeiro job real dividido (24/12/2026, 4 partes independentes, workers opencode): `split: true`, 4 ao mesmo tempo, todas prontas, 913 s de trabalho em 340 s (2,7x de 4x possível), 11 minutos do pedido ao fim. Planejado pelo agy, porque a cota diária do Gemini tinha acabado. Um explorador lento segurou o plano até os 240 s; agora, quando a maioria já respondeu, os outros têm só mais metade daquele tempo (mínimo de 30 s).
- Segundo job real (4 partes, uma dependente, já com a Fase 4): as 4 partes integradas durante o job, a dependente só começou depois do merge da que esperava e partiu dele, sem conflito nem emenda. 593 s de trabalho em 480 s (1,2x de 2x possível): uma parte pequena levou 416 s num worker gratuito.
- A exploração é o maior custo fixo: 242 s dos 787 s desse job. Dos três exploradores, um deu 503, outro estourou os 240 s e o terceiro terminou aos 237 s. O corte por maioria (`GraceAfter`) não ajuda quando quase nenhum responde.
- O campo `swarm` dos braços pareados, de que a 6.3 precisa, já existe (`docs/orchestration-additions.md`).
- Com chave gratuita, a busca do Google no lead Gemini dá 429 mesmo com cota: agora ele tenta de novo sem a busca (`0bb7ae4`). Em 8 jobs só de plano em 24/12/2026 nenhum plano do Gemini chegou (503 ou primeiro token fora do tempo): o prompt sem ferramentas continua sem confirmação.
- O planejamento gratuito é o maior gargalo: de 58 jobs com lead gratuito até 23/12/2026, 27 acabaram sem plano (19 com plano recusado ou erro do modelo, 7 sem cota, 1 por tempo). Quando o Gemini respondeu, 17 de 25 planos foram recusados.
- Linha de base (`swarm` em `/stats`, de outubro a 24/12/2026, num só computador): 21 jobs divididos, aceleração de 1,69x para 1,72x possível, 19 de 65 subtarefas prontas perdidas, 43 de 164 arquivos fora do escopo.
- De 22 planos reais divididos, `auto` manteria 8 em paralelo. Dos 14 que iriam para a fila, 13 têm só duas subtarefas. Se parecer conservador, o primeiro ponto a rever é o mínimo de 3 (`SwarmGate.MinSubtasks`).
- Banco, configuração e histórico de jobs são de cada computador: os jobs de teste citados aqui não aparecem em outro.
- Nos testes, um `--filter` explícito inclui os `Slow`. Não rodar `npm test` junto da suíte .NET: a carga faz testes da web estourarem o tempo.

**Decisões ainda abertas:** as duas da seção "Decisões suas" (quem lidera um job dividido e quando ligar a entrega parcial). Perguntar antes de mudar um padrão.

## Resumo

O Capataz já tem a base de um swarm: lead que planeja, grafo de subtarefas, worktree por worker, testes como juiz e reparo. Faltam quatro coisas:

1. **Falha isolada:** hoje a primeira subtarefa que falha de vez cancela todas as pendentes, e nada do que ficou pronto é integrado.
2. **Plano vivo:** o plano é fixo do início ao fim. O que o worker descobre no caminho não vira trabalho novo.
3. **Integração durante o job:** os conflitos só aparecem no fim.
4. **Exploração em grupo:** é o uso de swarm com melhor evidência para modelos baratos, e hoje só há um explorador, desligado.

O alvo **não** é "mais agentes escrevendo ao mesmo tempo". As medições publicadas mostram que isso costuma piorar código acoplado. O alvo é um orquestrador determinístico que decide quando vale dividir, isola falhas, replaneja por regra e integra cedo. Workers não conversam entre si: entregam um relatório estruturado, e o Capataz decide o que fazer com ele.

O modo entra desligado (`Capataz:Swarm:Mode = off`). Ele só passa a `auto` se a medição da Fase 6 mostrar ganho.

## O que a pesquisa diz

Síntese completa em `reports/Agent swarm no Capataz.md` e notas em `research_notes/Agent swarm no Capataz/`. As duas pastas estão no `.gitignore`, então só existem neste PC; as fontes que sustentam decisões estão aqui.

| Achado | Fonte | Consequência no plano |
|---|---|---|
| Dividir ajuda ou atrapalha conforme a tarefa: de +80,8% a −70%. Em SWE-bench Verified, todas as formas de multiagente ficaram de 2% a 15% abaixo do agente único | [arXiv 2512.08296](https://arxiv.org/abs/2512.08296) | Portão de decisão (5.3) |
| Subagentes ligados por padrão: 1,41 a 3,31x os tokens e tempo médio maior em 14 de 15 combinações | [arXiv 2610.10263](https://arxiv.org/html/2610.10263) | Desligado por padrão; `auto` seletivo |
| Dois agentes em paralelo em tarefas contraditórias: de 62% para 16% de sucesso. Em sequência: 54% | [arXiv 2611.00314](https://arxiv.org/html/2611.00314) | Partes acopladas viram uma só ou entram em cadeia (5.2) |
| Conversa entre agentes muda o sucesso em −0,5 ponto | [arXiv 2601.13295](https://arxiv.org/html/2601.13295) | Sem chat entre workers |
| Planejador que não codifica, worker isolado, uma entrega estruturada e replanejamento a cada entrega | [Cursor, 02/2026](https://cursor.com/blog/self-driving-codebases) | Fase 3 |
| Vinte agentes com trava compartilhada renderam como dois ou três | [Cursor, 01/2026](https://cursor.com/blog/scaling-agents) | Só o servidor escreve no quadro (1.1) |
| Conflito resolvido por agente neutro, não pelo autor | [Cursor, 07/2026](https://cursor.com/blog/agent-swarm-model-economics) | 4.2 |
| Numa missão, 21 de 61 funcionalidades foram correções criadas durante a execução | [Factory, 04/2026](https://factory.com/news/missions-architecture) | O plano precisa crescer (Fase 3) |
| Separar pelo grafo de dependências e isolar arquivos centrais: 34,1% contra 20,1% de aprovação, 2,1x mais rápido e 35% mais barato | [arXiv 2606.00953](https://arxiv.org/html/2606.00953) | 5.1 e 5.2 |
| Modelo barato rende explorando e planejando, não implementando tarefa longa. Implementadores saturam em 4; exploradores melhoram até 16 | [arXiv 2610.17471](https://arxiv.org/html/2610.17471) | Fase 2; teto de 4 implementadores |
| Gerente fraco com worker fraco (42%) perde para o fraco sozinho (44%); gerente forte com worker fraco chega a 62% | [arXiv 2603.26458](https://arxiv.org/abs/2603.26458) | Lead forte no swarm (Decisão A) |
| O tempo nunca fica abaixo do caminho crítico: `T ≥ max(W/n, L)` | [arXiv 2612.30721](https://arxiv.org/html/2612.30721) | Métrica W/L decide o número de workers |

**Limite dessa evidência:** quase tudo é preprint ou número do próprio fornecedor. Ninguém mediu swarm com modelos gratuitos nem com provedores misturados. Por isso a Fase 6 mede aqui antes de ligar.

## Onde o Capataz está

Medido no servidor deste PC, com 155 jobs de mudança de 11 a 23/12/2026. Muitos são de teste, então os números mostram onde dói, não uma taxa geral.

| Medida | Valor |
|---|---|
| Jobs que chegaram a ter mais de uma subtarefa | 22 (9 com três ou mais) |
| Paralelismo do grafo (trabalho ÷ caminho crítico) nesses jobs | mediana 1,7; máximo 2,67 |
| Jobs divididos que falharam com subtarefas prontas | 6, somando 19 subtarefas não integradas |
| Jobs que terminaram sem nenhuma subtarefa | 30: 27 por plano recusado (15 deles por cota ou 503 do lead gratuito; 5 por só propor exploração) |

Comparação com as práticas que se repetem em sistemas independentes:

| Prática | Capataz hoje | Situação |
|---|---|---|
| Quem planeja não implementa | `ILead` separado de `IWorker` | Tem |
| Cópia isolada por worker | Worktree por subtarefa | Tem |
| Quem implementa não julga | Testes, `ContractGuard`, `DiffCritic` | Tem |
| Troca de worker, espera de cota, retomada | `JobScheduler`, `JobResumer` | Tem, acima da média do mercado |
| Estado fora do modelo | Eventos e também `tasklist.json` | Duplicado |
| Falha isolada | A primeira falha derruba as pendentes | Falta |
| Plano cresce durante a execução | `Plan` fixo em `JobScheduler.RunAsync` | Falta |
| Entrega estruturada | Só `STATUS:` e `MEMORY:` | Parcial |
| Conflito e falha viram trabalho | Só no fim, em `IntegrationMerger` | Parcial |
| Divisão pelo acoplamento do código | O lead decide; o validador compara só os arquivos declarados | Falta |
| Decidir se vale dividir | `PlanHeuristic` só pula o plano em pedido simples | Parcial |
| Exploração em paralelo | `Lead:Explorer` roda um, desligado | Parcial |

**Defeito confirmado:** em `JobScheduler.RunAsync`, quando `ClaimSubtaskAsync` devolve `false`, o laço ignora a subtarefa. Se nada mais estiver rodando, o job termina com `Succeeded = true` e ela some, sem evento. Reproduzi com um teste temporário: `succeeded=True completed=[A] skipped=0` num plano com A e B. Isso exige `tasklist.json` perdido ou corrompido no meio do job, então é raro, mas entrega trabalho incompleto como completo. A tarefa 1.1 corrige.

## Premissas e restrições

- **Eventos:** tipos e campos gravados não se renomeiam; campo novo é opcional e vai no fim. `plan.created` continua único por plano, porque muitos leitores substituem a lista de subtarefas ao vê-lo. Emenda usa evento novo.
- **Camadas:** `Contracts`, `Events` e `Workers` não dependem de `Jobs` (`ArchitectureTests`).
- **Container:** serviço registrado é parâmetro obrigatório de construtor, com montagem em `tests/Capataz.Tests/Support/Build.cs`.
- **Qualquer worker serve:** o protocolo é texto no fim da mensagem, como `STATUS:`. `codex`, `opencode`, `dsh`, `gemini` e `copilot` não recebem MCP do Capataz.
- **Decisão no código, julgamento no modelo:** gatilhos, limites e parada são C#. O modelo só escreve subtarefas.
- **Opção nova:** `Options/`, `CapatazOptions`, `ConfigSchema.cs`, `settings/meta/{,en/}` e `docs/config.md`.
- **Texto visível:** sempre em português e inglês, nos catálogos.
- **Testes:** 1 a 3 por tarefa, chamando a classe direto. Git real leva `[Trait("Category", "Slow")]`.
- **Fim de cada fase:** `dotnet test tests/Capataz.Tests`, `npm test` se a web mudou, e sistema recompilado.

### Opções novas (`src/Capataz.Core/Options/SwarmOptions.cs`)

| Chave em `Capataz:Swarm` | Padrão | Para quê |
|---|---|---|
| `Mode` | `off` | `off`, `auto` (o portão decide) ou `on` |
| `MaxImplementers` | 4 | Subtarefas do mesmo job escrevendo ao mesmo tempo |
| `Explorers` | 3 | Exploradores antes do lead, de 1 a 8 |
| `MinSpeedup` | 1.5 | W/L mínimo para dividir. Valor inicial meu; a Fase 6 calibra |
| `MaxAmendments` | 3 | Emendas por job |
| `MaxAddedSubtasks` | 8 | Subtarefas criadas por emenda, somadas, dentro de `PlanSchema.MaxSubtasks` (24) |
| `PartialDelivery` | `false` | Entregar o que passou quando algo falhou |

---

## Fase 1 — Falha isolada e um só dono do estado

**Objetivo:** uma subtarefa que falha só derruba quem depende dela. Vale para todos os jobs, com ou sem swarm. **Tamanho: médio.**

### Tarefa 1.1 — Quadro em memória no lugar de `tasklist.json`
- **Arquivos:** `src/Capataz.Core/Jobs/Swarm/SwarmBoard.cs` (novo), `Jobs/JobScheduler.cs`, `Jobs/JobRunner.cs`, `src/Capataz.Server/ServiceCollectionExtensions.Jobs.cs`, `tests/Capataz.Tests/Support/Build.cs`, `JobFinisherChecksTests.cs`. Apagar `Jobs/IWorkerTaskList.cs` e `Jobs/JobTaskList.cs`; antes, mover o que os eventos usam (`SubtaskExecutionStatus`).
- **Mudanças:**
  - `SwarmBoard` é uma classe pura, uma por job, com o plano atual e o estado de cada subtarefa. Métodos: `Ready()`, `Start(id)`, `Succeed(id)`, `Fail(id)`, `Block(id, motivo)`, `Unfinished()`.
  - O laço do `JobScheduler` passa a usar o quadro no lugar de `pending`, `succeeded` e `firstFailed`. É o único que escreve nele, então não há trava nem reivindicação que possa falhar.
  - O agendador continua gravando `subtask.claimed`, `subtask.progress`, `subtask.completed` e `subtask.failed`, com o mesmo conteúdo, porque a CLI os lê.
  - Ao sair do laço, se `Unfinished()` não estiver vazio e o job não foi cancelado, o resultado é falha com a lista. Nunca sucesso.
  - Arquivos `tasks/*/tasklist.json` antigos são ignorados.
- **Teste:** `SwarmBoardTests`: `Ready` respeita dependências; subtarefa esquecida nunca vira sucesso.

### Tarefa 1.2 — Isolar a falha
- **Arquivos:** `Jobs/JobScheduler.cs`, `Jobs/Swarm/SwarmBoard.cs`, `JobSchedulerTests.cs`, `docs/jobs.md`.
- **Mudanças:**
  - Falha definitiva pula só os dependentes diretos e indiretos, com `dependency X failed`. As outras continuam.
  - Param o job inteiro, como hoje: cancelamento, `BudgetExceeded`, `OutOfCredit`, falha do contrato, falha de onda e plano `Atomic`.
  - `JobStops.Failing`, que encerra as esperas por cota, passa a disparar só nesses casos.
  - `ScheduleResult` ganha no fim `Failed` (id, motivo e tipo). `FailureReason` segue com a primeira falha, para não mudar quem já lê.
- **Teste:** A falha, B depende de A, C é independente: C termina, B é pulada, e o resultado lista as duas.

### Tarefa 1.3 — Entrega parcial explícita
- **Arquivos:** `Events/JobEvents.cs` (`JobCompleted` ganha `Missing` opcional no fim), `Jobs/JobRunner.cs`, `Jobs/JobRunner/JobFinisher.cs`, `Jobs/JobRunner/JobAutoMerger.cs`, `Jobs/JobState.cs`, `Jobs/JobService/JobResumer.cs`, `src/Capataz.Cli/McpJobView.cs`.
- **Mudanças:**
  - Com `PartialDelivery` ligado, plano não atômico e pelo menos uma subtarefa pronta, `IntegrateAndFinishAsync` roda com as que passaram.
  - Se a verificação passar, o job termina `completed`, com `Missing` e `partial` preenchidos. Se não passar, falha como hoje: o reparo não tenta escrever o que faltou.
  - Entrega parcial nunca faz merge automático, e aparece como parcial na web, na CLI e no MCP.
  - `IsResumable` aceita job completo com `Missing`: retomar executa só o que faltou.
- **Teste:** projeção de `JobCompleted` com `Missing` mostra parcial, impede merge automático e é retomável.

**Verificação da fase:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~SwarmBoard|JobScheduler|Resume|JobFinisher"`.

**Feito em 24/12/2026 (1.1 a 1.3).** O que ficou diferente do texto acima:
- Uma pergunta também para inteira na primeira falha: resposta pela metade não serve.
- Se uma falha que para o job vem depois de uma isolada, é ela que aparece como motivo.
- `ScheduleResult` ganhou só `Missing` (ids), que cobre as que falharam e as puladas. `subtask.failed` segue sem ser gravado, como antes; quem lê usa `task.failed`.
- Entrega parcial conta como não aprovada em `/stats` e fica fora do conjunto golden. Kind com contrato nunca entrega parte.

---

## Fase 2 — Swarm de exploração

**Objetivo:** usar modelos baratos onde a evidência é melhor: ler em paralelo antes de planejar. **Tamanho: pequeno a médio.** Não depende da Fase 1.

### Tarefa 2.1 — Vários exploradores com focos diferentes
- **Arquivos:** `Jobs/Scout.cs` (`ILeadExplorer`), `Jobs/Swarm/ExplorerSwarm.cs` (novo), `Jobs/JobRunner/LeadPreparation.cs`, `Jobs/JobRunner/JobPlanner.cs`, `ScoutTests.cs`.
- **Mudanças:**
  - `ExplorerSwarm` roda até `Explorers` leituras em paralelo, cada uma com um foco: onde a mudança acontece; quem usa o que vai mudar; testes e comandos; riscos e arquivos centrais.
  - Workers de provedores ou cotas diferentes quando houver. Cada execução ocupa uma vaga de `ProcessSlots`.
  - O tempo é o de `Lead:ExplorerTimeoutSeconds`. Quem não terminar é descartado, e o lead planeja com o que chegou.
  - Cada um grava seu `scout.finished`, com ids `explorer`, `explorer-2` e assim por diante.

### Tarefa 2.2 — Juntar sem modelo e conferir os fatos
- **Arquivos:** `Jobs/Swarm/HandoffMerger.cs` (novo), `ExplorerHandoffFormat` em `Jobs/Scout.cs`.
- **Mudanças:**
  - União dos `ExplorerHandoff`: arquivo que não existe no commit base sai; o que foi citado por mais exploradores vem primeiro; comandos de teste repetidos saem.
  - O texto respeita `ExplorerMaxHandoffChars`, com os riscos por último.
- **Teste:** três relatórios, com um arquivo inventado e um repetido, viram uma lista conferida e ordenada.

### Tarefa 2.3 — Plano só de exploração não derruba o job
- **Arquivos:** `Jobs/PlanValidator.cs`, `Jobs/JobRunner/JobPlanner.cs`, `PlanValidatorTests.cs`.
- **Mudanças:** hoje o validador tira a exploração quando ela vem junto de trabalho real, mas recusa o plano que só tem exploração. Nesse caso, as subtarefas viram focos do `ExplorerSwarm`, e o lead planeja de novo com o resultado, uma única vez.
- **Teste:** o plano só de leitura produz focos em vez de `plan.rejected`; na segunda vez, é recusado.

**Verificação da fase:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~Scout|PlanValidator|LeadPlanning|HandoffMerger"`.

---

## Fase 3 — Plano vivo

**Objetivo:** o que o worker descobre vira trabalho, com limites. Depende da Fase 1. **Tamanho: grande; é o centro do plano.**

### Tarefa 3.1 — Entrega estruturada do worker
- **Arquivos:** `Workers/WorkerHandoff.cs` (novo), `Workers/WorkerStatus.cs`, `Jobs/SubtaskPrompt.cs`, `Jobs/ISubtaskRunner.cs`, `Jobs/QueuedSubtaskRunner.cs`, `WorkerStatusTests.cs`.
- **Mudanças:** linhas opcionais logo antes de `STATUS:`, lidas por código:

  | Linha | Significado |
  |---|---|
  | `NEEDS: caminho - motivo` | Precisa editar um arquivo fora da lista |
  | `TASK: descrição` | Falta um trabalho que não é desta subtarefa |
  | `CHANGED: símbolo - o que mudou` | Mudou uma interface que outros usam |
  | `FOUND: caminho:linha - fato` | Descoberta útil para os próximos |

  - No máximo 5 linhas de cada tipo e 200 caracteres por linha. Linha fora do formato continua como texto comum e nunca reprova a entrega.
  - `SubtaskOutcome` ganha `Handoff` e `Partial`, opcionais no fim. Hoje `partial` conta como sucesso no agendador e ninguém completa o que faltou.
  - O pedido só entra no prompt em job de swarm.
- **Teste:** as quatro linhas são lidas com markdown em volta; prosa parecida fica no texto.

### Tarefa 3.2 — Evento `plan.amended`
- **Arquivos:** `Contracts/JobContracts.cs` (`PlanAmendment`), `Events/JobEvents.cs`, `Jobs/Swarm/PlanAmender.cs` (novo), `Jobs/JobState.cs`, `Jobs/RepairEngine.cs`, `Orchestration/TaskOrchestrator.cs` (`DeclaredFilesAsync`), `Stats/JobTiming.cs`, `src/Capataz.Web/src/{derive,store,agents,threadRows}.ts`, `src/Capataz.Cli/{LiveRenderer,EventRenderer,McpServer}.cs`, `docs/api.md`.
- **Mudanças:**
  - `PlanAmendment(Number, Trigger, Added, Replaced, Dropped, Reason, Usage)`. `PlanAmender.Apply(plan, emenda)` é uma função pura.
  - Id de subtarefa nunca é reaproveitado, porque dá nome à branch. Subtarefa concluída nunca muda; corrigi-la é criar outra que depende dela.
  - `JobProjection` aplica as emendas em ordem, então `state.Plan` já é o plano atual, e a retomada funciona sem mudança própria.
  - Quem lê `plan.created` direto dos eventos passa a usar um único `EffectivePlan.From(events)`. `PlanCache` continua guardando só o plano original.
- **Teste:** eventos com duas emendas dão o plano certo e preservam o estado das concluídas.

### Tarefa 3.3 — Replanejador por regra
- **Arquivos:** `Jobs/Swarm/Replanner.cs` (novo), `Jobs/Swarm/AmendmentPrompt.cs` (novo), `Jobs/JobScheduler.cs`, `Jobs/PlanValidator.cs`, `Jobs/JobRunner/LeadCaller.cs`.
- **Mudanças:** o agendador consulta o `Replanner` quando uma subtarefa termina. A decisão segue esta tabela:

  | Situação | Ação | Usa modelo? |
  |---|---|---|
  | `NEEDS` de arquivo sem dono | Amplia `Files` e continua o trabalho parcial (`PriorAttempt`) | Não |
  | `NEEDS` de arquivo de outra subtarefa | Continua depois dela, com dependência nova | Não |
  | `NEEDS` que criaria ciclo | Junta o que falta das duas numa subtarefa nova | Não |
  | `partial` ou `TASK` | Lead escreve de 1 a 3 subtarefas | Sim |
  | Falha definitiva com dependentes esperando | Lead troca a abordagem ou divide a subtarefa | Sim |
  | Pedido repetido, limite atingido ou orçamento curto | `Block` com o motivo | Não |

  - Toda emenda passa pelo `PlanValidator`. Emenda inválida não é tentada de novo: a subtarefa fica bloqueada.
  - O lead recebe o plano atual, o estado, o diff e a saída do teste. Não recebe a conversa do worker: passar a conversa inteira a um modelo mais forte piora o resultado ([arXiv 2608.24358](https://arxiv.org/html/2608.24358)).
  - Subtarefa criada por emenda de modelo não pede outra emenda de modelo. Isso impede criação sem fim.
  - Bloqueado é estado final, com motivo visível. Nunca cria outro agente.
- **Teste:** um por linha da tabela sem modelo, em forma de tabela (`Theory`), e um para a parada por limite.

### Tarefa 3.4 — Fatos conferidos para quem vem depois
- **Arquivos:** `Jobs/Swarm/SwarmFacts.cs` (novo), `Jobs/SubtaskPrompt.cs`.
- **Mudanças:** `FOUND` e `CHANGED` só entram se o caminho existir no commit do worker e, em `CHANGED`, se o símbolo aparecer no diff. O próximo worker recebe até 1.500 caracteres, dando preferência aos arquivos dele, com o aviso de que são notas e não instruções.
- **Teste:** fato com caminho inexistente não entra.

**Verificação da fase:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~WorkerHandoff|WorkerStatus|PlanAmender|Replanner|SwarmFacts|JobScheduler"` e `npm test`.

**Feito em 24/12/2026 (3.1 a 3.4)**, atrás de `Swarm:Mode`. O que ficou diferente do texto acima:
- Uma subtarefa cujo trabalho passou e cujo pedido foi recusado continua concluída: o evento `subtask.blocked` registra o pedido com `kept: true`. Worker fraco diz `partial` com frequência, e os testes do fim é que julgam. Só a que falhou termina como falha.
- `NEEDS` de arquivo de CI protegido é recusado (`protected`); de arquivo que o worker já mudou, ignorado.
- O lead pode responder que não falta nada (`nothing-missing`). O formato do plano não aceita lista vazia.
- Sem lead com cota, o pedido é recusado (`no_lead`) em vez de parar o job para esperar.
- Plano com contrato, atômico ou com checagem por onda não muda. Pedido de arquivo não passa pelo reparo de "terminou sem mudar nada".
- Job retomado no meio de uma emenda refaz do zero a subtarefa que ia continuar.

---

## Fase 4 — Integração contínua dentro do job

**Objetivo:** descobrir o conflito quando a subtarefa termina, não no fim. Depende da Fase 1; combina com a 3. **Tamanho: grande.**

### Tarefa 4.1 — Fila de merge do job
- **Arquivos:** `Jobs/Swarm/MergeLane.cs` (novo), `Jobs/JobIntegrator.cs`, `Jobs/JobRunner/IntegrationMerger.cs`, `Jobs/JobScheduler.cs`.
- **Mudanças:**
  - Em swarm, cada subtarefa que passa entra na branch de integração na hora, uma por vez.
  - Depois do merge roda `CompileCheck.CommandFor`. Se três merges chegarem durante uma checagem, a próxima cobre os três. Respeita `MaxConcurrentVerifications`.
  - A fila guarda o último commit que compilou. Subtarefa que ainda não começou parte dele, e não da base original.
  - Se a checagem quebrar, a fila testa os merges do lote um a um para achar o culpado. O lote é pequeno, então não precisa de busca binária.
  - A suíte completa continua no fim, em `IntegrationVerifier`. A fila só antecipa conflito e erro de compilação.
  - `IntegrationMerger` passa a receber a branch pronta. Sem swarm, segue igual.
- **Teste:** com git real (`Slow`), um só: duas subtarefas em conflito são detectadas antes de a terceira começar.

### Tarefa 4.2 — Conflito resolvido por agente neutro
- **Arquivos:** `Jobs/ModelPolicy.cs`, `Jobs/RepairEngine.cs`.
- **Mudanças:** no reparo `IntegrationConflict` de um swarm, o worker não é nenhum dos dois autores quando houver outro disponível. O prompt leva o objetivo das duas subtarefas. Conflito não resolvido bloqueia a subtarefa que chegou depois, e o resto continua.
- **Teste:** a escolha evita os dois autores e volta a um deles se não houver mais ninguém.

### Tarefa 4.3 — Aviso de base desatualizada e de escopo
- **Arquivos:** `Jobs/Swarm/ScopeWatch.cs` (novo), `Jobs/SubtaskSteerer.cs`, `Events/JobEvents.cs` (`swarm.notice`).
- **Mudanças:**
  - Ao fechar uma subtarefa, compara os arquivos mudados com `Files`. Hoje isso é só um pedido no prompt. Fora da lista e sem dono: aceita e registra. De outra subtarefa em andamento: quem terminar depois é integrado sobre o primeiro e checado.
  - Quando um merge altera arquivo que uma subtarefa em andamento edita ou lê, e o worker aceita correção ao vivo (Claude, Codex app-server e ACP), o Capataz manda uma frase com o que mudou. Os outros não são reiniciados: a fila de merge pega o problema.
- **Teste:** a classificação de escopo nos três casos.

**Verificação da fase:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~MergeLane|ScopeWatch|IntegrationTests|Repair"`.

**Feito em 24/12/2026 (4.1 a 4.3).** O que ficou diferente do texto acima:
- Quando a compilação quebra no meio do job, há só o aviso, sem reparo na hora: a causa pode ser uma parte que ainda não entrou. O reparo continua no fim.
- Com o reparo por outro modelo desligado, ou sem outro worker, o conflito fica com um dos autores.
- Cada merge grava `subtask.integrated`. Uma subtarefa dependente só começa depois do merge da que ela espera.
- Subtarefa barrada por conflito aparece como falha e, ao retomar, recomeça do que já foi integrado.

---

## Fase 5 — Dividir bem, ou não dividir

**Objetivo:** só abrir swarm quando o código permite. **Tamanho: médio.** A 5.1 pode ser feita a qualquer momento.

### Tarefa 5.1 — Mapa de acoplamento
- **Arquivos:** `Jobs/Swarm/CouplingMap.cs` (novo), reaproveitando a leitura de símbolos de `Jobs/RepoMap.cs`.
- **Mudanças:** duas fontes, sem modelo: quem cita os símbolos de quem, e quais arquivos mudaram juntos nos últimos 500 commits. Arquivo ligado a muitos outros é central. Resultado guardado por repositório e commit.
- **Teste:** com referências e histórico dados em memória, acha o arquivo central e o par acoplado.

### Tarefa 5.2 — Conferir a divisão do lead
- **Arquivos:** `Jobs/Swarm/PartitionCheck.cs` (novo), `Jobs/JobRunner/JobPlanner.cs`, `Jobs/LeadPrompt.cs`.
- **Mudanças:**
  - Subtarefas sem ordem entre si e muito acopladas ganham dependência, como `PlanValidator` já faz para arquivo igual. O registro usa `AddedDependency`.
  - Arquivo central tem um só dono. Se duas subtarefas o declaram, a edição vai para a primeira ou para uma final de registro.
  - As regras de onda 0 (contratos) e de registro, hoje só em `AppendPlanExecutionRules`, passam a valer também para swarm.
  - Os arquivos centrais entram no prompt do lead.
- **Teste:** duas subtarefas acopladas saem em cadeia; duas independentes ficam em paralelo.

### Tarefa 5.3 — Portão de decisão
- **Arquivos:** `Jobs/Swarm/SwarmGate.cs` (novo), `Contracts/JobContracts.cs` (`Swarm` opcional em `CreateJobRequest`), `Events/JobEvents.cs` (`swarm.decided`), `Cli/McpTools.cs`, `Cli/McpServer.cs`, `docs/jobs.md`.
- **Mudanças:**
  - Calcula W/L com a duração histórica de subtarefas parecidas (`WorkerHistory`) ou, sem histórico, com pesos iguais.
  - Em `auto`, divide só com W/L ≥ `MinSpeedup`, pelo menos 3 subtarefas, plano não atômico, comando de teste e pelo menos dois workers com cota. Fora disso, junta as subtarefas numa cadeia com o mesmo worker.
  - Número de workers: `min(MaxImplementers, ceil(W/L), vagas do ConcurrencyPlanner)`.
  - Não se aplica a pergunta, conversa, corrida e job pareado de outro braço.
  - Grava o motivo em `swarm.decided`, inclusive quando decide não dividir.
- **Teste:** tabela com cinco casos: divide, W/L baixo, atômico, sem teste e um só worker.

**Verificação da fase:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~SwarmPlan|PlanValidator"`.

**Feito em 24/12/2026 (5.1 a 5.3)**, atrás de `Swarm:Mode`, desligado por padrão. O que ficou diferente do texto acima, depois de medir em 9 planos reais com três subtarefas ou mais:
- O mapa usa só o histórico. "Quem cita os símbolos de quem" marcava 17 de 49 pares num plano que não teve conflito nenhum: poria em fila o que podia correr junto.
- Dois arquivos só contam como acoplados com pelo menos 4 commits juntos e metade dos commits de qualquer um deles.
- Arquivo central com dois donos já era ordenado pelo `PlanValidator`; o que entrou é a lista de centrais no prompt do lead, que pede um só dono.
- Sem ganho, as subtarefas vão em fila com o worker que o lead escolheu para cada uma, não com um só: ele escolheu pela dificuldade.
- "Pelo menos dois workers" virou "duas vagas ao mesmo tempo" (`ConcurrencyPlanner`): o mesmo worker roda várias subtarefas, e com os gratuitos primeiro quase sempre há um só na lista. Achado no primeiro job real.
- Um plano atômico tem uma subtarefa só, então não precisa de motivo próprio. Plano escrito por quem chamou não passa pelo portão.
- O prompt do lead agora manda declarar os testes e os arquivos que usam o que muda, também com o modo desligado: eram 41 dos 43 arquivos fora do escopo.

---

## Fase 6 — Enxergar, medir e ligar

**Tamanho: médio.** A 6.1 deve ser feita junto com a Fase 1, para existir uma linha de base.

### Tarefa 6.1 — Métricas
- **Arquivos:** `Stats/SwarmStats.cs` (novo), `Stats/StatsService.cs`, `docs/api.md`.
- **Mudanças:** calculadas só dos eventos, então valem para jobs antigos:

  | Métrica | Conta |
  |---|---|
  | Teto de aceleração | W ÷ L |
  | Aceleração obtida | W ÷ tempo da fase dos workers |
  | Trabalho perdido | Subtarefas prontas que não entraram ÷ prontas |
  | Falha só na junção | Jobs com todas as subtarefas ok que falharam na integração |
  | Fora do escopo | Arquivos mudados fora de `Files` ÷ mudados |
  | Emendas úteis | Subtarefas de emenda integradas ÷ criadas |
  | Custo por entrega aceita | Custo total, com descartes e reparos ÷ jobs aceitos |

- **Teste:** um job montado em eventos dá os valores esperados.

**Feito em 24/12/2026**, em `swarm` de `/stats` e em `capataz stats`; documentado em `docs/telemetry.md`, onde está o resto de `/stats`. "Emendas úteis" entrou depois da Fase 3 (`amended` e `amendedDelivered`).

### Tarefa 6.2 — Tela, CLI e MCP
- **Arquivos:** `src/Capataz.Web/src/panel/team/TeamGraph.tsx`, `panel/teamGraph.ts`, `AgentMap.tsx`, `PlanBar.tsx`, `i18n/{pt,en}`, `src/Capataz.Client/I18n`, `src/Capataz.Cli/McpJobView.cs`.
- **Mudanças:** o grafo mostra a subtarefa criada por emenda e o porquê, a bloqueada e a já integrada. Uma linha diz por que o job foi ou não dividido. O MCP devolve `swarm` com decisão, emendas e `missing`.

### Tarefa 6.3 — Medir antes de ligar
- **Arquivos:** conjunto pareado novo e relatório em `docs/B5-swarm/relatorio.md`.
- **Método:** 12 tarefas reais com teste, em repositórios existentes: 4 separáveis e grandes, 4 acopladas e 4 com trabalho escondido no meio. Três braços: um worker só, Capataz de hoje, swarm. Três rodadas, porque execuções iguais variam cerca de 7 pontos ([arXiv 2611.33893](https://arxiv.org/html/2611.33893)). São 108 jobs: rodar como `deferrable`, em cota ociosa. `PairedArmSpec` precisa de um campo `Swarm`.
- **Liga `auto` por padrão se, nas separáveis:** a taxa de aceite não cair, o tempo mediano ficar em até 75% do braço de um worker e o custo por entrega aceita em até 2x. **E, nas acopladas:** o portão não dividir, ou não piorar.
- **Se não passar:** `Mode` fica `off`. As Fases 1 e 2 continuam valendo, porque melhoram qualquer job.

---

## Ordem

| Ordem | Entrega | Depende de | Por quê |
|---|---|---|---|
| 1 | Fase 1 e tarefa 6.1 | — | Corrige perda de trabalho e cria a linha de base |
| 2 | Fase 2 | — | Melhor evidência com modelo barato e pouco código |
| 3 | Fase 3 | Fase 1 | O coração do swarm |
| 4 | Tarefas 5.1 a 5.3 | — (5.3 usa 6.1) | Evita dividir o que não deve |
| 5 | Fase 4 | Fases 1 e 3 | A mais cara; só vale com paralelismo real |
| 6 | Tarefas 6.2 e 6.3 | Todas | Decide se liga |

As Fases 1 e 2 mexem em arquivos quase disjuntos e podem ir em paralelo. As Fases 1, 3 e 4 mudam `JobScheduler.cs` (1.675 linhas) e vão em sequência.

## Decisões suas

**A. Quem lidera um swarm.** Recomendo um lead forte (Claude ou agy) só nos jobs que o portão decidir dividir, com workers gratuitos nas subtarefas curtas. Isso segue a sua regra de guardar Claude e agy para o muito complexo. Lead gratuito com workers gratuitos é a combinação de pior resultado publicado, e aqui 15 planos já caíram por cota ou 503 do lead gratuito. Se preferir só gratuitos, o plano continua igual e o portão deve exigir W/L maior.

**B. Entrega parcial.** Recomendo ligar para jobs de swarm quando a Fase 1 estiver estável. O job aparece como completo, mas marcado como parcial e sem merge automático. A alternativa é continuar falhando e deixar a retomada completar.

## Fora do plano

- **Chat livre entre workers:** sem ganho medido e mais caro.
- **Consenso, votação ou debate:** um servidor único já é a autoridade, e os testes decidem melhor.
- **Worker que cria worker:** só o replanejador cria, com limite.
- **Diretório compartilhado no lugar de worktrees:** a evidência é dividida. A Fase 4 ataca a causa, que é descobrir o conflito tarde.
- **Mais de 4 implementadores por job:** sem apoio nos estudos, e a RAM e as cotas daqui limitam antes.
- **Começar sobre rascunho de outra subtarefa:** promissor ([arXiv 2612.30721](https://arxiv.org/html/2612.30721)), mas com amostra pequena. Rever depois da Fase 6.

## Riscos

| Risco | Contenção |
|---|---|
| Emendas em laço gastam cota | Limites por job, emenda de modelo não gera outra, bloqueio é final |
| Worker fraco não usa as linhas do protocolo | São opcionais; escopo e conflito também são vistos pelo diff |
| Leitor de `plan.created` esquecido mostra plano velho | `EffectivePlan.From` único e teste de projeção |
| Compilar a cada merge pesa na máquina | Uma checagem por lote e `MaxConcurrentVerifications` |
| Isolar falha gasta cota num job que já perdeu | O trabalho pronto fica retomável ou entregue; orçamento esgotado para tudo |
| Ganho some com modelos gratuitos | A Fase 6 decide; o padrão é `off` |
