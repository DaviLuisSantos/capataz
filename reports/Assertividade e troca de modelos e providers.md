# Assertividade e troca automática de modelos e providers no Capataz

Data: 08/12/2026.

## 1. Resumo Executivo

A análise do código-fonte do Capataz e dos dados locais em `%LOCALAPPDATA%\Capataz\capataz.db` (**88 tarefas** e **43 jobs** em ~14 dias, cerca de **6,3 tarefas/dia** ou ~180–200/mês) impõe uma restrição decisiva que invalida grande parte da literatura de roteamento neural: **o volume local é pequeno (centenas de execuções por mês, não dezenas de milhares), o conjunto de braços é reduzido (3–8 combinações `worker/model/effort`) e o ambiente é altamente não-estacionário** (modelos, versões de CLI, cotas e instruções mudam continuamente).

Por outro lado, o Capataz possui uma vantagem rara em relação a roteadores de chat: **um verificador objetivo e determinístico (build + suíte de testes em worktree limpo)**.

Cruzando o código atual com gateways de LLM open-source, orquestradores/agentes de código e a literatura recente de roteamento estatístico, emergem quatro conclusões práticas:

1. **Não treinar roteadores neurais pesados (BERT, GNN, PPO/RL) nesse volume:** eles exigem de 10k a 100k+ pares rotulados. Para 100–1.500 tarefas/mês, o estado da arte prático é **Bandit Bayesiano (*Discounted Beta-Bernoulli Thompson Sampling*)** com **encolhimento hierárquico (*Empirical Bayes*)** (`global → tipo → repo×tipo`), penalidade separada de custo/latência/cota e, numa Fase 2 (~200–300+ tarefas), **kNN simples sobre embeddings locais** alimentando o prior contextual (que empata ou supera MLPs/GNNs em baixo volume).
2. **Troca resiliente de provider exige máquina de estados de gateway, não apenas contador consecutivo:** projetos como LiteLLM, Portkey, Bifrost, Helicone e Envoy AI Gateway separam rigorosamente **taxonomia de erro** (credencial/faturamento, rate limit 429, infra transitória 5xx/timeout, overflow de contexto, recusa de política, falha de código do usuário), **Circuit Breaker de 3 estados** (`Closed`/`Open`/`HalfOpen` com trava de sonda única), **janela deslizante de taxa de falha**, parsing de `Retry-After` e escopo composto por `(Worker, Model)` + `QuotaScope`.
3. **A escolha do modelo sozinha deixa 20–50 pontos percentuais de assertividade na mesa:** nos agentes de código open-source (Aider, OpenHands, Goose, Agentless, CodeMonkeys, Trae Agent, R2E-Gym), os maiores saltos de aprovação vêm de: (a) **teste de reprodução antes do patch**, (b) **separação Scout/Lead vs. Fixer/Editor** com handoff limpo (sem poluir o worker seguinte com commit quebrado), (c) **detecção de loop ping-pong (`A↔B`)**, (d) **diversidade real de família de modelo (`ModelFamily`)** no reparo e no crítico, e (e) **Best-of-N paralelo sob demanda** (acionado após falha ou via flag) com seleção híbrida (testes + crítico).
4. **Avaliar políticas por valor contrafactual, não por imitação:** gravar as probabilidades de escolha (*propensities* $\pi_0(a \mid x)$) em toda decisão permite rodar avaliação off-policy (**SNIPS** e **Doubly Robust**) sobre o histórico do SQLite antes de ativar qualquer nova política — superando a limitação atual do `AdvisorReportService`, que só mede concordância com o Haiku.

```mermaid
flowchart TD
    Req["Pedido do Usuário + Contexto do Repo"] --> Gate["1. Filtro de Admissão (Hard Constraints)"]
    Gate -->|"Ex.: Exe ausente, Budget bloqueado, MaxContextTokens, Circuit Open/HalfOpen"| Filter["Candidatos Elegíveis"]
    Filter --> Bucket["2. Extração de Features & Escopo (Tipo, Repo, Contexto, Linguagem)"]
    Bucket --> Selector["3. Seletor Estatístico (Discounted Hierarchical Beta TS + Custo/Latência/Cota)"]
    Selector -->|"Grava Propensity π0(a|x) + Candidatos"| Exec["4. Execução Monitorada (StuckDetector A→A e Ping-Pong A↔B + Timeout)"]
    Exec --> Verify{"Build / Testes Passaram?"}
    Verify -->|"Sim"| Critic{"Alto Risco / --review?"}
    Critic -->|"Sim"| CrossCritic["DiffCritic (ModelFamily Distinta)"]
    Critic -->|"Não"| Done["Concluído + Atualiza Bandit & Health"]
    CrossCritic --> Done
    Verify -->|"Não"| Classify["5. Taxonomia Estruturada de Erro"]
    Classify -->|"401/402/403, 429, 5xx, ContextOverflow"| Failover["Health Tracker + Failover Imediato / Backoff"]
    Classify -->|"Build/Test/NoChanges/MaxSteps"| EV["6. Cascata por Valor Esperado (EV)"]
    EV -->|"EV(Rung1) > EV(Escalar)"| CrossRepair["Reparo Cross-Family (Handoff Limpo)"]
    EV -->|"Falha Persistente / Alto Valor"| Escalate["Escalada (Claude / Plano / Best-of-N Paralelo)"]
    Failover --> Exec
    CrossRepair --> Verify
    Escalate --> Verify
```

---

## 2. Diagnóstico do Capataz (Código Atual e Banco Local)

### 2.1 Retrato Empírico do Banco Local (`capataz.db`, 24/11/2026 a 08/12/2026)

A consulta direta ao log de eventos (`940` eventos no total) mostra o padrão real de uso e falhas:

* **Volume e cadência:** `88` tarefas concluídas/terminadas (`47` em nov/2026, `41` em dez/2026) e `43` jobs em 14 dias (**~6,3 tarefas/dia**).
* **Distribuição por worker (`task.*`):**
  * `dsh`: `51` tarefas (`38` aprovadas, `12` `task.failed`, `1` rejeitada).
  * `antigravity`: `24` tarefas (`19` aprovadas, `4` `task.failed`, `1` rejeitada).
  * `codex`: `12` tarefas (`9` aprovadas, `2` rejeitadas, `1` cancelada).
  * `claude`: `1` tarefa direta aprovada (além das chamadas de lead/escalonamento).
* **Causas de `task.failed` (`16` ocorrências):**
  * `max_steps` (40 ou 80 passos): `5` vezes.
  * Sem alteração de arquivo (`without changing any file`): `3` vezes.
  * `QUOTA (402): Insufficient Balance`: `2` vezes.
  * `DSH executable 'dsh' was not found on PATH`: `2` vezes.
  * `interrupted`: `2` vezes.
  * `worker_denied` (permissão negada): `1` vez.
  * `Worker exited with code 1 without an answer`: `1` vez.
* **Reparos (`repair.finished`, `17` ocorrências):**
  * Rung 1 `dsh`: `5/7` sucessos (`71%`).
  * Rung 1 `antigravity`: `0/4` sucessos (`0%`).
  * Rung 2 `claude`: `3/6` sucessos (`50%`).

**Implicação direta:** mais da metade das falhas em tarefas reais vem de **estagnação operacional ou conta/ambiente** (`max_steps`, `no_changes`, `402`, `denied`), e há casos claros em que um worker tem taxa muito baixa em um papel específico (ex.: `0/4` em reparo Rung 1) que não deveria continuar recebendo tentativas cegas antes da troca de família ou escalonamento.

### 2.2 Bug Funcional Descoberto no Pré-Swap de Circuit Breaker

> [!CAUTION]
> **Bug silencioso em `JobScheduler.IsCircuitOpenAsync`:** Em [`JobScheduler.cs`](../src/Capataz.Core/Jobs/JobScheduler.cs#L250-L264), antes de iniciar uma subtarefa, `IsCircuitOpenAsync` chama `catalog.EligibleAsync([worker], forceClaude, ct)` passando **apenas 1 candidato** na lista. Porém, em [`WorkerCatalog.cs`](../src/Capataz.Core/Workers/WorkerCatalog.cs#L164-L169), quando `eligible.Count == 0 && limited.Count > 0`, o método **remove `WorkerExclusions.CircuitOpen`, `Quota` e `Budget` de `excluded`** e devolve os `limited` em `eligible` para que nenhuma consulta de seleção fique vazia. Como resultado, `IsCircuitOpenAsync` **sempre retorna `false`**, anulando a troca preventiva antes de rodar a subtarefa quando o circuito do worker já está aberto.

### 2.3 Mapeamento Completo dos Gaps no Código Atual

| Componente / Arquivo | Comportamento Atual | Limitação / Risco Identificado |
| :--- | :--- | :--- |
| **Circuit Breaker**<br>[`WorkerHealth.cs`](../src/Capataz.Core/Workers/WorkerHealth.cs#L24-L150) | Contador `ConsecutiveFailures >= 3` em memória; reabre para todo tráfego de uma vez após `CooldownSeconds` (`300 s`) ou `FatalCooldownSeconds` (`1800 s`); `IsImmediateFailure` usa `.Contains("401"\|"402"\|"403"\|"quota")`. | 1. Sem estado `HalfOpen` com trava de sonda única (risco de *thundering herd* ao expirar cooldown).<br>2. Intermitência de 50% (falha/sucesso alternados) zera o contador e nunca abre o circuito.<br>3. Apenas em memória: reiniciar `capataz serve` apaga bloqueio de `402 Insufficient Balance`.<br>4. Escopo só por `worker`: falha de `gemini-4` no `antigravity` derruba `sonnet` no `antigravity` (e vice-versa), sem separar chave de modelo de `QuotaScope`.<br>5. Substring `.Contains("401"\|"quota")` pode dar falso positivo em erro de código/log de teste.<br>6. Não lê `Retry-After` nem aplica backoff exponencial com jitter. |
| **Histórico de Workers**<br>[`WorkerHistory.cs`](../src/Capataz.Core/Stats/WorkerHistory.cs#L48-L135) | Janela fixa de `30` dias (`HistoryDays`); agrupa apenas por `(Worker, Question)`; calcula taxa bruta e mediana; só vira texto no prompt do [`ClaudeRouter.cs`](../src/Capataz.Core/Jobs/ClaudeRouter.cs#L509-L520). | 1. Efeito penhasco: tarefa de 29 dias pesa 100% e a de 31 dias zera de repente.<br>2. Mistura modelos distintos sob o mesmo worker (`antigravity/sonnet` vs. `antigravity/gemini-4`; `claude/sonnet` vs. `claude/opus`).<br>3. Sem intervalo de confiança (Wilson) nem *shrinkage* entre estatística do repositório e global. |
| **RuleAdvisor & Modo Híbrido**<br>[`RuleAdvisor.cs`](../src/Capataz.Core/Jobs/RuleAdvisor.cs#L95-L135)<br>[`JobService.cs`](../src/Capataz.Core/Jobs/JobService.cs#L185-L246) | Ordena elegíveis por `CostRank` fixo; mantém afinidade de fio; evita quem está em `NearQuota` ou `OftenFails` (`runs >= 3 && ok*2 < runs`). | 1. **Armadilha de exploração zero:** worker com `1/3` no repo fica banido até vencer os 30 dias; worker novo ou de maior `CostRank` nunca recebe tráfego exploratório pelo advisor.<br>2. Razão bruta `1/3` tem IC de Wilson `[0.06, 0.79]` — decisão extremamente ruidosa.<br>3. Não considera custo real por sucesso ($\text{custo}/\hat{p}$) nem latência. |
| **Relatório do Advisor**<br>[`AdvisorReport.cs`](../src/Capataz.Core/Stats/AdvisorReport.cs#L33-L82) | Compara sugestão do `RuleAdvisor` com o que foi escolhido; jobs roteados só entram se completarem com sucesso (`!completed.Contains(e.TaskId)`). | Mede apenas *imitação do Haiku*, com viés de sobrevivência em jobs roteados. Como `RouteDecision` não registra `Propensities` nem `EligibleArms`, não permite avaliação off-policy (SNIPS / Doubly Robust). |
| **Política de Reparo e Failover**<br>[`ModelPolicy.cs`](../src/Capataz.Core/Jobs/ModelPolicy.cs#L142-L226)<br>[`RepairEngine.cs`](../src/Capataz.Core/Jobs/RepairEngine.cs#L67-L113) | Rung 1 (worker que falhou) → `CrossModelRung1` (menor `CostRank` com `CheapRepair`) → Rung 2 (`claude`). Commit parcial falho permanece na branch para a próxima tentativa. | 1. Não conhece `ModelFamily`: pode tentar `antigravity` com Sonnet e escalar para `claude` (mesma família), ou escolher outro CLI usando o mesmo modelo subjacente.<br>2. Não usa valor esperado (EV) nem o tipo da falha para pular Rung 1 quando Rung 1 tem baixa chance (`0/4`, `NoChanges`, `MaxSteps`).<br>3. Branch com código quebrado de tentativa anterior pode enviesar o modelo cross-family. |
| **Crítico Cross-Model**<br>[`DiffCritic.cs`](../src/Capataz.Core/Jobs/DiffCritic.cs#L59-L100) | Escolhe provedor com nome de CLI diferente do `ExecutedWorker` (`codex`/`claude`/`dsh`). | Sem `ModelFamily` no catálogo, pode revisar código feito por Sonnet via `antigravity` usando `claude` Sonnet (mesma família, mesmos pontos cegos). |
| **Detector de Loop**<br>[`StuckDetector.cs`](../src/Capataz.Core/Workers/StuckDetector.cs#L33-L104) | Detecta apenas repetição imediata consecutiva `A → A → A → A` (`RepeatToolThreshold = 4`) ou linha repetida `3x`. | Não detecta oscilação **ping-pong `A → B → A → B`** (ex.: edita arquivo → roda teste/lê erro → desfaz/reedita igual), causa típica de estouro de `max_steps`. |
| **Capacidades do Catálogo**<br>[`WorkerCatalog.cs`](../src/Capataz.Core/Workers/WorkerCatalog.cs#L11-L13) | `WorkerEntry` tem `CostRank`, `QuotaSource`, `QuotaScope`, `Models`, `Efforts`, `Direct`, `CheapRepair`, `NeedsPlan`. | Faltam `ModelFamily` e `MaxContextTokens` para roteamento e fallback determinístico quando prompt + conversa + issues excedem a janela de um modelo. |

---

## 3. Como Projetos Open-Source e a Literatura Resolvem Isso

### 3.1 Gateways de LLM Open-Source (Failover, Health Tracking e Balanceamento)

| Gateway | Repo / Docs | Estratégias de Roteamento | Algoritmo de Health / Circuit Breaker | Latência & Carga | Retry, Backoff & Fallback |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **LiteLLM Router** | [`BerriAI/litellm`](https://github.com/BerriAI/litellm) ([docs](https://docs.litellm.ai/docs/routing)) | `simple-shuffle`, `least-busy`, `latency-based-routing`, `usage-based-routing-v2` (RPM/TPM via Redis em baldes de 1 min), `cost-based-routing`. | **Duplo gatilho (janela deslizante de 1 min):** `allowed_fails` por tipo de exceção **OU** taxa de falha $\ge 50\%$ (`DEFAULT_FAILURE_THRESHOLD_PERCENT = 0.5`) com mínimo de `5` reqs. Cooldown usa `cooldown_time` > `Retry-After` > `5s`. *(Sem trava Half-Open única.)* | Média móvel de **TTFT** (`completionStartTime` no streaming) ou total; `lowest_latency_buffer` (`0.1`) sorteia dentro de 10% do mais rápido para evitar *hot-spotting*. | Força SDK `max_retries=0`. Hop **0 ms** para peer saudável no mesmo grupo; senão `Retry-After` (teto 60 s) ou exp backoff (`0.5–8 s`). Cadeias separadas: `context_window_fallbacks`, `content_policy_fallbacks`, `fallbacks`. |
| **Portkey AI Gateway** | [`Portkey-AI/gateway`](https://github.com/Portkey-AI/gateway) ([docs](https://portkey.ai/docs/product/ai-gateway)) | Árvore JSON recursiva combinando nós `fallback`, `loadbalance` (pesos) e `conditional` (predicados sobre metadados, parâmetros ou path). | **CB de 3 estados (`cb_config`):** contagem absoluta OU `failure_threshold_percentage` (ex.: 20%) com `minimum_requests` (ex.: 10) para `failure_status_codes`. Cooldown $\ge 30\text{s}$ + sonda de recuperação. | Pesos estáticos e regras condicionais. | `attempts <= 5` com agenda fixa `1, 2, 4, 8, 16 s`; `Retry-After` / `Retry-After-ms` sobrepõe backoff com **teto cumulativo rígido de 60 s**. |
| **OpenRouter** | [Provider Routing](https://openrouter.ai/docs/guides/routing/provider-selection) | `sort` por `price`/`throughput`/`latency` (`partition: "model" \| "none"`), atalhos `:nitro` / `:floor`, `order`, `only`, `ignore`, `require_parameters`, `quantizations`, `zdr`. | **Janela real-time de 30 s** detecta quedas/picos e aplica depriorização ou pausa de circuito. | **Janela de 5 min** com percentis `p50/p75/p90/p99` de TTFT e throughput (tok/s); thresholds `preferred_min_*` rebaixam ao fim da fila em vez de excluir. | Failover de provider antes de `models[]`. Separa `402` (créditos), `403` (moderação/região), `408` (timeout), `429` (`limit_source`), `502` (provider fora/saída inválida → failover), `503`. |
| **TensorZero** | [`tensorzero/tensorzero`](https://github.com/tensorzero/tensorzero) ([blog](https://www.tensorzero.com/blog/bandits-in-your-llm-gateway-improve-llm-applications-faster-with-adaptive-experimentation-ab-testing)) *(Apache-2.0, arquivado em 2026)* | **Track-and-Stop Bandit** online ligado ao `/feedback/` (ClickHouse): ajusta pesos ótimo-regret e roda teste **GLRT anytime-valid** (seguro contra *peeking*) para parar e mandar 100% ao vencedor. | Failover por erro/timeout; distingue `timeouts.streaming.ttft_ms` de `timeouts.non_streaming.total_ms`. | TTFT vs. total; métricas de qualidade por episódio. | Cadeias ordenadas (`routing = [...]`) + `num_retries` / `max_delay_s`. Failover de streaming só antes do primeiro token transmitido. |
| **Bifrost (Maxim AI)** | [`maximhq/bifrost`](https://github.com/maximhq/bifrost) | Go (~11 µs overhead). Precedência: regras CEL → Virtual Key → **Adaptive Load Balancing**. | CB de 3 estados + **bulkheads** de concorrência por provider/chave; **429 não abre CB global** (apenas esfria a chave respeitando `Retry-After`). | EWMA de latência, taxa de erro e folga de rate-limit. | **`401/402/403/429` → rotação intra-provider de chave API**; `5xx` → backoff; cross-provider só após esgotar orçamento intra-provider. |
| **Helicone AI Gateway** | [`Helicone/ai-gateway`](https://github.com/Helicone/ai-gateway) | Rust proxy. **Power of Two Choices (P2C) + PeakEWMA** (sorteia 2 candidatos e escolhe o menor escore carga/latência), além de custo e pesos. | Isolamento implícito por penalidade PeakEWMA + tracking de erros. | PeakEWMA (decaimento exponencial que penaliza concorrência ativa e picos recentes). | Classificação por prioridade (`401`/`429`/`5xx`) → failover de chave/billing → fallback secundário. |
| **Envoy AI Gateway** | [`theagentrouter/agent-router`](https://github.com/theagentrouter/agent-router) ([outlier docs](https://www.envoyproxy.io/docs/envoy/latest/intro/arch_overview/upstream/outlier)) | `AIGatewayRoute` + `QuotaPolicy` (cotas TPM/TPD pré-inferência). | **Outlier Detection:** `consecutive_5xx` + ejeção estatística (`success_rate_stdev`) com penalidade linearmente crescente (`base_ejection_time * ejection_count`) e `max_ejection_percent` (ex.: 50%). | Conexões ativas, fila pendente, cotas de tokens. | **Retry Budgets** (`budget_percent`, evita tempestade de retries), **Hedged Requests** (`hedge_on_per_try_timeout`) e bulkheads (`max_connections`, `max_pending_requests`). |
| **Kong AI Proxy Advanced** | [`Kong/kong`](https://github.com/Kong/kong) ([docs](https://docs.konghq.com/hub/kong-inc/ai-proxy-advanced/)) | `lowest-latency` (`tpot` [time/output-token] ou `e2e`), `lowest-usage`, `priority` (tiers), `semantic`, `least-connections`, `consistent-hashing`. | CB passivo: `max_fails` consecutivas em `fail_timeout` (padrão 10 s). | `tpot` (desacopla latência do tamanho da resposta), `e2e`, uso de tokens/custo. | `failover_criteria` explícito (`error`, `timeout`, `http_429`, `http_500..504`, exige opt-in `non_idempotent` para `POST`). |
| **Cloudflare AI Gateway** | [Docs](https://developers.cloudflare.com/ai-gateway/) | Universal Endpoint + Dynamic Routing (DAGs condicionais por metadados, % splits, nós de budget/rate). | Gerenciado por passo (`cf-aig-step`). | `cf-aig-request-timeout` mede até o **primeiro byte/chunk** (deixa streams longos concluírem). | Headers por request: `cf-aig-max-attempts`, `cf-aig-retry-delay`, `cf-aig-backoff` (`constant`/`linear`/`exponential`). |
| **RouteLLM Server** | [`lm-sys/RouteLLM`](https://github.com/lm-sys/RouteLLM) | Roteador binário forte/fraco (`mf`, `sw_ranking`, `bert`, `causal_llm`) sobre threshold $\tau$ calibrado. | Nenhum (delega execução a LiteLLM/OpenAI). | Escore de probabilidade de vitória vs. $\tau$. | Apenas roteamento forte/fraco (camada acima do gateway). |

#### Síntese de Engenharia dos Gateways
1. **Consecutivo vs. Janela Deslizante vs. Peer-Relativo:** contadores consecutivos reagem rápido a queda total, mas falham em *brownouts* parciais (30–50% de erro); janela deslizante com volume mínimo (`>= 4..10` reqs) resolve *brownouts* sem falsos disparos no início; *Half-Open* com trava única (CAS) é obrigatório para evitar que múltiplas tarefas simultâneas derrubem o provider no instante da reabertura.
2. **Invariante de Streaming:** como apontam TensorZero e Cloudflare, **failover só é seguro antes do primeiro token/efeito colateral ser entregue**; no Capataz, equivale a saber quando um worker já produziu commit ou alteração válida no worktree.
3. **Separação de 429 vs. 5xx vs. 401/402 vs. Contexto:**
   * `429`: esfriar a chave/`QuotaScope` via `Retry-After` e saltar com **0 ms** para outro peer elegível, **sem abrir o circuit breaker global** do provider para outros escopos/chaves.
   * `401/402/403` (auth/saldo) e `no_executable`: **0 retries na mesma credencial**, abertura imediata com cooldown longo.
   * `context_length_exceeded`: **0 retries no mesmo modelo**, nunca penalizar saúde do provider, rotear apenas para candidatos com janela maior.
   * `content_policy`: **0 retries e 0 penalidade de saúde**, redirecionar se houver fallback alternativo.
4. **Anti-oscilação de latência:** escolher sempre o menor tempo médio cria efeito manada; Helicone (`P2C + PeakEWMA`) e LiteLLM (`lowest_latency_buffer` de 10%) suavizam carga automaticamente.

---

### 3.2 Agentes e Orquestradores de Código Open-Source

| Projeto / Repo | Mecanismo de Troca de Modelo | Sinais Utilizados | Impacto Empírico Reportado |
| :--- | :--- | :--- | :--- |
| **Aider**<br>[`Aider-AI/aider`](https://github.com/Aider-AI/aider) | **Architect / Editor split** (`--architect` + `--editor-model` + `--weak-model`); `edit_format` por modelo (`diff`, `diff-fenced`, `udiff`, `whole`). *(Repo Map usa Tree-sitter + PageRank, sem LLM.)* | Flag de modo, limite de tokens de histórico (`--max-chat-history-tokens`), família do modelo. | **64,0%** no Polyglot (100% edit-format) com `DeepSeek-R1 + Sonnet 3.5` por **US\$ 13,29** (~14× mais barato que o1 solo); **85%** (`o1-preview + DeepSeek`); trocar `diff` → `udiff` elevou GPT-4 Turbo de **20% → 61%** (3× menos preguiçoso). |
| **OpenHands**<br>[`All-Hands-AI/OpenHands`](https://github.com/All-Hands-AI/OpenHands) | `RouterLLM` / `MultimodalRouter` **dentro do loop** (preserva prompt prefix caching); `LLMSummarizingCondenser`; `StuckDetector`; `openhands-critic-32b-exp`. | Modalidade (imagem), tokens do histórico, **5 assinaturas de loop** (4× obs igual, 3× erro igual, monólogo, **6× ping-pong A↔B**, overflow repetido), score `[0, 1]` do crítico. | Condenser reduz custo por turno em **até 2×** sem queda de acurácia; `openhands-critic-32b-exp` elevou SWE-bench Verified de **60,6% → 66,4%**. |
| **Goose (Block)**<br>[`aaif-goose/goose`](https://github.com/aaif-goose/goose) | **Lead/Worker stateful** na mesma sessão (`GOOSE_LEAD_MODEL` + `GOOSE_MODEL`). | Turnos iniciais (`GOOSE_LEAD_TURNS=3`), falhas consecutivas do worker (`GOOSE_LEAD_FAILURE_THRESHOLD=2`), turnos de resgate (`GOOSE_LEAD_FALLBACK_TURNS=2`). | Paga preço de worker barato em ~70–85% dos turnos rotineiros enquanto o Lead planeja o início e resgata travamentos automaticamente. |
| **claude-code-router**<br>[`musistudio/claude-code-router`](https://github.com/musistudio/claude-code-router) | Proxy HTTP com 5 slots (`default`, `background`, `think`, `longContext`, `webSearch`) + `custom-router.js`. | `tokenCount > longContextThreshold` (50–60k), `req.body.thinking`, prefixo do modelo (`haiku`), tool flags, headers de retry (`x-ccr-retry`). | Desvia subagentes `background` para modelos baratos/locais e chamadas >60k para providers de janela longa (ex.: Gemini). |
| **Plandex**<br>[`plandex-ai/plandex`](https://github.com/plandex-ai/plandex) | **Model Packs** por papel (`planner`, `architect`, `coder`, `builder`, `wholeFileBuilder`, `summarizer`) + fallback tri-eixo por papel. | `largeContextFallback`, `largeOutputFallback`, `errorFallback`, mapas Tree-sitter. | Sustenta refactors multi-arquivo (até 2M contexto efetivo / 20M indexado) sem abortar por contexto ou rate-limit. |
| **Cline / Roo / Kilo Code**<br>[`cline/cline`](https://github.com/cline/cline), [`Kilo-Org/kilocode`](https://github.com/Kilo-Org/kilocode) | Perfis separados por modo (`Plan` vs. `Act`; `Architect`/`Code`/`Debug`/`Orchestrator` Boomerang) + **Virtual Quota Fallback**. | Modo/subagente ativo, HTTP 429 / esgotamento de cota / erros de provider. | Subagentes Boomerang isolam contexto evitando *context rot*; pilha de fallback de cota evita travamentos em 429. |
| **SWE-agent / `mini-swe-agent`**<br>[`SWE-agent/SWE-agent`](https://github.com/SWE-agent/SWE-agent) | `RetryAgent` (YAMLs multi-tentativa com modelos distintos e rollover de budget); `mini-swe-agent` (~100 LOC bash + cap de custo) + `SWE-Review`. | Tetos `--cost-limit` / `MSWEA_GLOBAL_COST_LIMIT`, stderr/lint do bash, revisor. | `mini-swe-agent` atinge **65%–74%+** no SWE-bench Verified, provando que simplicidade + feedback determinístico vence máquinas de estado frágeis. |
| **OpenCode & Continue**<br>[`anomalyco/opencode`](https://github.com/anomalyco/opencode), [`continuedev/continue`](https://github.com/continuedev/continue) | OpenCode: `small_model` para subagentes + `Plan`/`Build`. Continue: `roles` (`chat`, `edit`, `apply`, `autocomplete`, `summarize`, `embed`, `rerank`). | Tipo de operação (FIM autocomplete, apply diff, RAG embed/rerank, exploração). | Descarrega operações frequentes/baixa latência para modelos locais/flash de 1.5B–7B. |
| **Agentless (UIUC)**<br>[`OpenAutoCoder/Agentless`](https://github.com/OpenAutoCoder/Agentless) ([arXiv:2407.01489](https://arxiv.org/abs/2407.01489)) | Pipeline determinístico de 3 fases: localização hierárquica (arquivo → classe/função → linha) → reparo multi-amostra → regressão + **teste de reprodução gerado** + votação por maioria AST. | Testes de regressão, testes de reprodução gerados, frequência de patches normalizados via AST. | **27,3% @ US\$ 0,34** → **32,0% @ US\$ 0,70** no SWE-bench Lite; **50,8%** no SWE-bench Verified (Sonnet 3.5). |
| **Trae Agent (ByteDance)**<br>[`bytedance/trae-agent`](https://github.com/bytedance/trae-agent) ([arXiv:2507.23370](https://arxiv.org/abs/2507.23370)) | Geração paralela multi-modelo → poda por testes de regressão → LLM-as-a-Selector / votação. | Code Knowledge Graph (`ckg_tools`), pass/fail de regressão, revisão de patch/trajetória. | Eleva baselines single-run de **60–70%** para **>75%–78,8%** no SWE-bench Verified. |
| **CodeMonkeys (Stanford)**<br>[`ScalingIntelligence/codemonkeys`](https://github.com/ScalingIntelligence/codemonkeys) ([arXiv:2501.14723](https://arxiv.org/abs/2501.14723)) | Filtro de contexto amortizado (Qwen-2.5-Coder-32B) → rollouts paralelos conjuntos de teste + edição → matriz patch×teste + máquina de seleção. | Relevância de arquivos no repo, matriz de pass/fail dos testes gerados, testes discriminadores. | **92,6%** de recall de arquivos; **57,4%** nativo / **66,2%** ensemble no Verified a **~US\$ 4,60/issue**. |
| **Moatless (`SWE-Search`)**<br>[`aorwall/moatless-tools`](https://github.com/aorwall/moatless-tools) ([arXiv:2410.20285](https://arxiv.org/abs/2410.20285)) | Busca em árvore MCTS com rollback estilo git guiada por um **Value Agent** LLM. | Escores intermediários de observação + justificativa em texto + feedback de testes. | **+23% relativo** sobre trajetórias lineares no Lite; até **70,8%** no Verified (configs otimizadas a ~US\$ 0,63/instância). |
| **AutoCodeRover**<br>[`AutoCodeRoverSG/auto-code-rover`](https://github.com/AutoCodeRoverSG/auto-code-rover) ([arXiv:2404.05427](https://arxiv.org/abs/2404.05427)) | Recuperação AST em dois estágios + *Spectrum-Based Fault Localization* (SBFL) → geração de patch. | ASTs Tree-sitter de classes/métodos, espectros de cobertura de testes (SBFL), execução. | **37,3%** Lite, **46,2%** Verified a **~US\$ 0,70/issue**. |
| **SWE-Gym / SWE-RL / R2E-Gym**<br>[arXiv:2412.21139](https://arxiv.org/abs/2412.21139), [arXiv:2502.18449](https://arxiv.org/abs/2502.18449), [arXiv:2504.07164](https://arxiv.org/abs/2504.07164) | Amostragem Best-of-N ranqueada por verificadores treinados (baseados em execução, sem execução ou **híbridos**). | Trajetória completa, contagem de testes unitários, probabilidade escalar do verificador. | SWE-Gym 32B + BoN: **32,0%** Verified; Llama3-SWE-RL-70B: **41,0%**; **R2E-Gym 32B**: **34,4%** pass@1 → **42–43%** (verificador único) → **51,0%** (**verificador híbrido**). |

---

### 3.3 Roteadores Acadêmicos e Comerciais — O Que Cabe vs. O Que Evitar no Capataz

| Método / Paper | Algoritmo Central | Dados Exigidos | Cold Start | Ganho Reportado | Licença / Repo | Cabe em ~150–300 rótulos/mês? |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **Discounted Beta TS / UCB**<br>([arXiv:1707.09727](https://arxiv.org/abs/1707.09727), [arXiv:1209.3352](https://arxiv.org/abs/1209.3352)) | Posterior Beta por `(braço, escopo)` com decaimento temporal + prior hierárquico. | Apenas online (funciona desde a tarefa #1). | Priors configuráveis. | Limites logarítmicos de *regret*; adapta-se a drift. | Padrão clássico | **Sim — Núcleo ideal (Fase 1/2).** |
| **kNN Router**<br>([arXiv:2505.12601](https://arxiv.org/abs/2505.12601)) | kNN ponderado por similaridade cosseno sobre embeddings da tarefa. | ~100+ exemplos rotulados. | Precisa de histórico mínimo. | Empata ou vence MLP, GNN e atenção em dados limitados. | Paper (trivial implementar) | **Sim — Fase 2** (prior contextual para o Bandit). |
| **Avengers / Avengers-Pro**<br>([arXiv:2508.12631](https://arxiv.org/abs/2508.12631)) | k-means nos embeddings + escore $\alpha\hat{p} - (1-\alpha)\hat{c}$ por cluster (sem treino neural). | Centenas a poucos milhares. | Set de calibração. | **+7%** sobre GPT-5-medium; igual acurácia com **−27% custo** (ou 90% com **−63%**). | `ZhangYiqun018/Avengers` | **Sim** (com poucos clusters). |
| **FrugalGPT**<br>([arXiv:2305.05176](https://arxiv.org/abs/2305.05176)) | Cascata ordenada + scorer DistilBERT $g(q, a)$ + busca de limiar. | Milhares de respostas de todos os modelos. | Nenhum | Até **−98% custo** em QA. | Apache-2.0 (`stanford-futuredata`) | **Parcial** (use a cascata, troque o scorer pelos testes). |
| **AutoMix**<br>([arXiv:2310.12963](https://arxiv.org/abs/2310.12963)) | Auto-verificação + meta-verificador POMDP para aceitar vs. escalar. | **~50+ exemplos.** | Few-shot | **>50% menos custo** mantendo qualidade do grande. | Apache-2.0 (`automix-llm`) | **Sim** (ideia de POMDP/EV, verificador = testes). |
| **Cascade Routing & Conformal**<br>([arXiv:2410.10347](https://arxiv.org/abs/2410.10347), [arXiv:2404.10136](https://arxiv.org/abs/2404.10136)) | Otimiza qualidade esperada − custo; calibração conformal garante erro $\le \alpha$. | ~200–1.000 pontos de calibração. | Calibração leve | Garantia de erro em amostra finita; unifica routing + cascade. | Papers | **Sim** (regra de EV e calibração de limiar). |
| **Arch-Router**<br>([arXiv:2506.16655](https://arxiv.org/abs/2506.16655)) & **semantic-router** | Modelo 1.5B ou similaridade de embeddings mapeia texto → políticas descritas. | Zero (apenas textos/exemplos). | Zero-shot | Latência <200 ms (Arch) ou <5 ms (semantic-router). | `katanemo-research` / MIT (`aurelio-labs`) | **Sim** (camada de bucketing de intenção). |
| **RouteLLM**<br>([arXiv:2406.18665](https://arxiv.org/abs/2406.18665)) | Binário forte/fraco: `SW-ranking` (BT ponderado por similaridade), `MF`, `BERT`, `Causal-LLM` + `calibrate_threshold`. | ~80k batalhas do Chatbot Arena. | Pré-treinado (chat) | −35% a −85% custo a 95% do GPT-4 em chat/QA. | Apache-2.0 (`lm-sys/RouteLLM`) | Só `SW-ranking` e calibração de $\tau$; pesos de chat não servem p/ CLIs. |
| **RouterBench** & **RouterEval** | Benchmarks e metodologia da **envoltoria convexa (Pareto custo×qualidade)** / AIQ. | 405k / 200M registros | n/a | Roteador bem calibrado supera melhor modelo único (*model-level scaling*). | `withmartian/routerbench` ([arXiv:2403.12031](https://arxiv.org/abs/2403.12031)) | **Sim — Adotar a metodologia de avaliação.** |
| **Hybrid LLM**, **GraphRouter**, **RouterDC**, **MixLLM**, **Router-R1** | DeBERTa gap, GNN heterogênea, contrastive learning, bandit neural, PPO multi-round. | Milhares a dezenas de milhares pareados. | Variável | −40% a −75% custo em benchmarks amplos. | MIT / Papers | **Não agora** (excesso de parâmetros para ~200 tarefas/mês). |
| **NotDiamond / RoRF** | Meta-classificador / Random Forest pareado sobre embeddings Jina-v3. | Centenas a milhares. | Pares pré-treinados | Comercial / RoRF open-source. | `Not-Diamond/RoRF` | Fronteiriço (RoRF após >300 tarefas). |
| **PILOT** *(EMNLP 2025 Findings)* | LinUCB pré-inicializado com triplet loss + política knapsack de orçamento. | Prior + online. | Prior de preferência | Menor regret sob orçamentos de US\$ 1 e US\$ 3. | Paper | **Ideia útil** (prior + knapsack/dual $\lambda$). |
| **SWE-Router / SuperScout** *(recentes 2026 — detalhes de arXiv a confirmar)* | Roteia após *scout* barato localizar arquivos e gerar teste reprodutor, ou após $N$ turnos parciais. | Centenas de trajetórias. | Heurística zero-shot | SuperScout: paridade com frontier a **~1/5 do custo** (o handoff faz a maior parte). | [arXiv:2608.04804](https://arxiv.org/abs/2608.04804) *(não verificado na íntegra)* | **Sim como arquitetura:** handoff com localização + teste reprodutor. |

---

## 4. Algoritmos Recomendados e Pseudocódigo C# para o Capataz

### 4.1 Taxonomia Estruturada de Erros → Máquina de Estados de Ação

Em vez de tratar falhas com `.Contains("401" | "quota")` em [`WorkerHealth.cs`](../src/Capataz.Core/Workers/WorkerHealth.cs#L108-L149), cada término de worker deve ser classificado antes de atualizar o health tracker ou decidir retry/failover/reparo:

```csharp
public enum FailureClass
{
    None,
    UserCodeFailure,        // build/teste do usuário falhou (culpa do patch) -> Repair / EV Escalation
    StuckOrMaxSteps,        // loop A->A, ping-pong A<->B ou limite de passos -> Cross-Family Repair
    NoChanges,              // terminou sem editar nem responder -> Cross-Family Repair / Escalar p/ Plano
    PermissionDenied,       // worker_denied (sandbox/ferramenta bloqueada) -> Troca p/ worker c/ Shell
    ContextOverflow,        // prompt/histórico excedeu janela -> Fallback p/ maior MaxContextTokens
    RateLimited,            // HTTP 429 / cota temporária -> Cooldown do QuotaScope (Retry-After), SEM abrir CB global
    TransientInfra,         // 5xx, timeout sem progresso, ECONNRESET -> Janela deslizante + hop 0ms p/ peer saudável
    ProviderAuthOrBilling,  // HTTP 401/402/403 auth ou CLI ausente -> Abre circuito imediato (persistido em SQLite)
    InvalidRequest          // erro determinístico de schema/argumentos -> Fail fast, 0 retries, 0 penalidade
}

public enum SwitchAction
{
    Accept,
    FailFast,
    HopHealthyPeerImmediate,    // 0 ms para outro worker elegível saudável
    RetrySameWithBackoff,       // full-jitter exponential backoff + teto cumulativo (ex.: 60s)
    FallbackLargerContext,      // filtra candidatos com MaxContextTokens > estimatedTokens
    CrossFamilyRepair,          // reparo exigindo ModelFamily != failedWorker.ModelFamily
    EscalateToPlanOrStrong      // escalonamento para Lead/Plano ou Rung 2 (Claude)
}
```

**Regra anti-falso-positivo para classificação de erro:**
* Só classificar `ProviderAuthOrBilling` (`401`/`402`/`403`) ou `RateLimited` (`429`) a partir de `stderr`, código de saída ou eventos estruturados de erro do envelope do worker (ex.: regex `\b(?:HTTP/?[\d.]*\s+|status[:=\s]+|QUOTA\s*\()?(?:401|402|403|429)\b`), **nunca** inspecionando output de testes/build do repositório do usuário.
* Fazer parsing de `Retry-After` (delta em segundos ou timestamp) e `retry-after-ms` quando disponíveis no erro HTTP/CLI.
* **Invariante de efeito colateral (análoga à de streaming):** se o worker já produziu mudanças válidas no worktree que passam na verificação parcial ou se o cancelamento veio do usuário, não repetir às cegas em cima de estado sujo.

---

### 4.2 Circuit Breaker de 3 Estados + Janela Deslizante + Trava de Sonda Única

Evolução do [`WorkerHealthTracker`](../src/Capataz.Core/Workers/WorkerHealth.cs#L24-L150) combinando Portkey (3 estados), LiteLLM (janela deslizante com volume mínimo), Bifrost (429 isolado do CB global) e Envoy (backoff exponencial por aberturas consecutivas):

* **Chave dupla:** verificar disponibilidade tanto para a chave de execução `(Worker, Model)` quanto para a chave compartilhada `quota:<QuotaScope>` (para que erro de saldo/429 em um `QuotaScope` proteja todas as variantes daquela conta, enquanto timeout/bug de um modelo específico como `antigravity:gemini-4` não bloqueie `antigravity:sonnet`).
* **Persistência em SQLite:** salvar aberturas de `ProviderAuthOrBilling` (`OpenUntil`, `LastReason`) para sobreviverem a reinícios do servidor.
* **Correção do bug de `IsCircuitOpenAsync`:** expor `TryAcquire(key)` diretamente em `IWorkerHealth` e consultá-lo sem passar lista de tamanho 1 pelo fallback de "não devolver vazio" do `WorkerCatalog.EligibleAsync`.

```csharp
public enum CircuitState { Closed = 0, Open = 1, HalfOpen = 2 }

public sealed record HealthPolicy(
    TimeSpan WindowDuration,          // ex.: 15 min (compatível com volume ~6-50/dia)
    int BucketCount,                  // ex.: 15 baldes x 1 min
    int MinimumRequests,              // ex.: 4 reqs antes de disparar por taxa
    double FailureRateThreshold,      // ex.: 0.50 (50% de falhas de infra na janela)
    int ConsecutiveFailureThreshold,  // ex.: 3 falhas seguidas abrem direto
    TimeSpan BaseOpenDuration,        // ex.: 120s (escala exponencialmente)
    TimeSpan MaxOpenDuration,         // ex.: 1800s (30 min, ou FatalCooldownSeconds)
    int HalfOpenSuccessesToClose);    // ex.: 1 ou 2 sondas bem-sucedidas

public sealed class AdaptiveHealthTracker(HealthPolicy policy, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public (bool Allowed, bool IsProbe) TryAcquire(string key)
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var e))
                return (true, false);

            if (e.State == CircuitState.Closed)
                return now >= e.BlockedUntil ? (true, false) : (false, false);

            if (e.State == CircuitState.Open)
            {
                if (now < e.BlockedUntil)
                    return (false, false);
                // Cooldown expirou -> HalfOpen com trava de sonda única (anti-thundering-herd)
                e.State = CircuitState.HalfOpen;
                e.HalfOpenSuccesses = 0;
                e.ProbeInFlight = true;
                return (true, true);
            }

            // HalfOpen: apenas 1 tarefa concorrente sonda a recuperação
            if (!e.ProbeInFlight)
            {
                e.ProbeInFlight = true;
                return (true, true);
            }
            return (false, false);
        }
    }

    public void RecordOutcome(string key, FailureClass failure, bool wasProbe, TimeSpan? retryAfter = null)
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            var e = GetOrCreate(key);
            if (failure == FailureClass.None)
            {
                e.RecordBucket(now, isFailure: false);
                e.ConsecutiveFailures = 0;
                if (wasProbe && e.State == CircuitState.HalfOpen)
                {
                    e.ProbeInFlight = false;
                    if (++e.HalfOpenSuccesses >= policy.HalfOpenSuccessesToClose)
                    {
                        e.State = CircuitState.Closed;
                        e.ConsecutiveOpens = 0;
                        e.BlockedUntil = DateTimeOffset.MinValue;
                    }
                }
                return;
            }

            // 429: cooldown via Retry-After sem disparar CB global de infra
            if (failure == FailureClass.RateLimited)
            {
                var wait = Clamp(retryAfter ?? TimeSpan.FromSeconds(60), policy.MaxOpenDuration);
                var until = now + wait;
                if (until > e.BlockedUntil) e.BlockedUntil = until;
                if (wasProbe) e.ProbeInFlight = false;
                return;
            }

            // Erros de código do usuário / contexto / política não punem saúde do provider
            if (failure is not (FailureClass.TransientInfra or FailureClass.ProviderAuthOrBilling))
            {
                if (wasProbe) e.ProbeInFlight = false;
                return;
            }

            e.RecordBucket(now, isFailure: true);
            e.ConsecutiveFailures++;

            if (wasProbe && e.State == CircuitState.HalfOpen)
            {
                e.ProbeInFlight = false;
                TripOpen(e, now, retryAfter, fatal: failure == FailureClass.ProviderAuthOrBilling);
                return;
            }

            var (total, fails) = e.SumWindow(now);
            var rateTripped = total >= policy.MinimumRequests
                && (double)fails / total >= policy.FailureRateThreshold;

            if (failure == FailureClass.ProviderAuthOrBilling
                || e.ConsecutiveFailures >= policy.ConsecutiveFailureThreshold
                || rateTripped)
            {
                TripOpen(e, now, retryAfter, fatal: failure == FailureClass.ProviderAuthOrBilling);
            }
        }
    }

    private void TripOpen(Entry e, DateTimeOffset now, TimeSpan? retryAfter, bool fatal)
    {
        e.State = CircuitState.Open;
        e.HalfOpenSuccesses = 0;
        e.ConsecutiveOpens++;
        var baseSec = fatal ? policy.MaxOpenDuration.TotalSeconds : policy.BaseOpenDuration.TotalSeconds;
        var exp = baseSec * Math.Pow(2, Math.Min(e.ConsecutiveOpens - 1, 5));
        var jitter = 0.8 + Random.Shared.NextDouble() * 0.4; // +/-20%
        var dur = Clamp(TimeSpan.FromSeconds(exp * jitter), policy.MaxOpenDuration);
        if (retryAfter is { } ra && ra > dur)
            dur = Clamp(ra, policy.MaxOpenDuration);
        e.BlockedUntil = now + dur;
    }

    private sealed class Entry
    {
        public CircuitState State = CircuitState.Closed;
        public int ConsecutiveFailures, ConsecutiveOpens, HalfOpenSuccesses;
        public bool ProbeInFlight;
        public DateTimeOffset BlockedUntil = DateTimeOffset.MinValue;
        // Ring buffer O(1) por BucketId = now.UtcTicks / bucketTicks para SumWindow
    }
}
```

---

### 4.3 Seleção Estatística: Discounted Hierarchical Beta Thompson Sampling

Substitui a ordenação estática por `CostRank` e o corte binário `OftenFails` em [`RuleAdvisor.cs`](../src/Capataz.Core/Jobs/RuleAdvisor.cs) (e melhora o sinal entregue ao [`ClaudeRouter.cs`](../src/Capataz.Core/Jobs/ClaudeRouter.cs)) por um **Bandit Bayesiano** calibrado para 6–50 tarefas/dia e 3–8 braços $a = (\text{worker}, \text{model}, \text{effort})$.

#### Fórmulas

1. **Decaimento exponencial por tempo de relógio (não por contagem de passos):**
   Como o tráfego varia por dia, decair por idade $\Delta t$ (em dias) com meia-vida $H$ (ex.: $H = 21$ dias) elimina o efeito penhasco de 30 dias e adapta-se a upgrades de modelo:
   $$S_{\text{eff}} = \sum_{i: y_i = 1} 2^{-\Delta t_i / H}, \qquad F_{\text{eff}} = \sum_{i: y_i = 0} 2^{-\Delta t_i / H}$$
   *(Para crédito parcial $r \in [0,1]$, ex.: proporção de testes ou aceite parcial, somar $r$ a $S$ e $1-r$ a $F$.)*

2. **Encolhimento Hierárquico (*Empirical Bayes* `global → kind → repo×kind`):**
   Em um escopo filho $s$ cujo pai possui média posterior $m_{\text{pai}}$ e força de prior $\kappa$ (em pseudo-observações, ex.: $\kappa = 6\text{–}8$, ou estimada pelo método dos momentos sobre repositórios com $n_r \ge 3$ e limitada em $[2, 50]$):
   $$\alpha_{a,s} = m_{\text{pai}} \cdot \kappa + S_{a,s}, \qquad \beta_{a,s} = (1 - m_{\text{pai}}) \cdot \kappa + F_{a,s}$$
   * **Repositório novo ($n=0$):** herda automaticamente o desempenho global do braço naquele `kind` (`question`, `change_small`, `change_multi`).
   * **Repositório maduro ($n \gg \kappa$):** os dados do repositório dominam a decisão.
   * **Prior inicial (*tier prior*):** na raiz global, braços novos podem começar com $\text{Beta}(1,1)$ ou prior suave baseado em tier (ex.: $m_0 = 0{,}65, \kappa_0 = 4$ para modelos frontier).

3. **Amostragem separada de utilidade (qualidade − custo − latência − pressão de cota):**
   Como custo e duração são muito menos ruidosos que o pass/fail, não misture custo dentro da distribuição Beta. Amostre apenas $\tilde{\theta}_a \sim \text{Beta}(\alpha_a, \beta_a)$ e subtraia médias EWMA de custo $\hat{c}_a$, latência $\hat{\ell}_a$ e pressão de cota:
   $$U_a = \tilde{\theta}_a - \lambda \cdot \hat{c}_a - \mu \cdot \hat{\ell}_a - \rho \cdot \max\!\left(0, \frac{q_a - q_{\text{warn}}}{q_{\text{avoid}} - q_{\text{warn}}}\right)$$
   * $V = 1/\lambda$ tem significado claro para o usuário: **"quanto vale em US\$ uma tarefa aprovada de primeira"** (ex.: $V = \text{US\$ } 0{,}67 \Rightarrow \lambda = 1{,}5$).
   * **Controle de orçamento mensal (*Lagrangian pacing*):** ajuste diário automático de $\lambda$ para cumprir teto mensal $B$: $\lambda \leftarrow \max\!\left(0, \lambda + \eta \cdot \frac{\text{gasto\_dia} - \text{orçamento\_dia}}{\text{orçamento\_dia}}\right)$.

4. **Propensão exata via Monte Carlo + piso de exploração ($\epsilon = 5\%$):**
   Thompson Sampling não tem fórmula fechada para $P(a \text{ vence})$. Em C#, $M = 1000$ sorteios via algoritmo de Marsaglia–Tsang (~20 linhas, sem dependências) levam `< 0.3 ms` para $K \le 8$:
   $$\pi_0(a \mid x) = (1 - \epsilon)\cdot \hat{P}_{\text{MC}}\!\left(a = \arg\max_j U_j\right) + \frac{\epsilon}{K}$$
   **Regra crítica:** sortear a ação final a partir de $\pi_0$, nunca fazer `argmax` e gravar a probabilidade aproximada.

5. **Relatórios com Intervalo de Wilson (nunca razão bruta `3/3 = 100%`):**
   Com $n = n_{\text{eff}} = S_{\text{eff}} + F_{\text{eff}}$ e $z = 1{,}96$:
   $$\text{centro} = \frac{\hat{p} + z^2/(2n)}{1 + z^2/n}, \qquad \text{margem} = \frac{z\sqrt{\hat{p}(1-\hat{p})/n + z^2/(4n^2)}}{1 + z^2/n}$$
   Para `3/3`, o intervalo de Wilson é `[0.44, 1.00]`. Ranqueamentos em `capataz stats` e decisões de fallback devem usar o **limite inferior de Wilson** (ou quantil 5% da Beta).

6. **Quando evoluir para Bandit Contextual Linear (`LinTS` / `LogisticTS`):**
   Apenas após acumular **~500+ decisões logadas** (regra prática: ~20–50 observações por braço × dimensão de feature). Vetor enxuto de $d \le 10$ features: `[1, isChange, log(1+promptChars)/10, log(1+files), lang one-hot, repoPrior]`, trivial com Cholesky $d \times d$ em C#. Antes disso, células hierárquicas (`global → kind → repo×kind`) já funcionam como bandit contextual categórico com variância muito menor.

#### Implementação C# Compacta

```csharp
public sealed record ArmCandidate(
    string ArmId,          // ex.: "dsh", "antigravity:sonnet:low", "codex:medium"
    string Worker,
    string? Model,
    string? Effort,
    double EstimatedCostUsd,
    double EstimatedDurationSec,
    double QuotaPressure); // 0..1 entre WarnAtPercent e AvoidAtPercent

public sealed record BanditSelection(
    ArmCandidate Chosen,
    IReadOnlyDictionary<string, double> Propensities,
    IReadOnlyDictionary<string, (double Mean, double WilsonLow, double EffN)> Diagnostics);

public sealed class HierarchicalBanditSelector(
    double priorKappa = 6.0,
    double lambdaPerUsd = 1.5,
    double muPerSec = 0.0005,
    double quotaPenalty = 0.25,
    double exploreFloor = 0.05)
{
    public BanditSelection Select(
        IReadOnlyList<ArmCandidate> arms,
        Func<string, string, (double S, double F)> statsForScope, // já decaído por 2^(-dt/HalfLifeDays)
        string repoKey,
        string taskKind,
        Random rng)
    {
        var scopes = new[] { "global", $"kind:{taskKind}", $"repo:{repoKey}|kind:{taskKind}" };
        var posteriors = new (double A, double B)[arms.Count];
        var diag = new Dictionary<string, (double, double, double)>();

        for (int i = 0; i < arms.Count; i++)
        {
            double m = 0.5, k = 2.0, a = 1, b = 1, effN = 0;
            foreach (var scope in scopes)
            {
                var (s, f) = statsForScope(arms[i].ArmId, scope);
                a = m * k + s;
                b = (1.0 - m) * k + f;
                m = a / (a + b);
                k = priorKappa;
                effN = s + f;
            }
            posteriors[i] = (a, b);
            diag[arms[i].ArmId] = (m, WilsonLower(m, effN), effN);
        }

        const int M = 1000;
        var wins = new int[arms.Count];
        for (int s = 0; s < M; s++)
        {
            int best = 0;
            double bestScore = double.NegativeInfinity;
            for (int i = 0; i < arms.Count; i++)
            {
                double theta = SampleBeta(posteriors[i].A, posteriors[i].B, rng);
                double score = theta
                    - lambdaPerUsd * arms[i].EstimatedCostUsd
                    - muPerSec * arms[i].EstimatedDurationSec
                    - quotaPenalty * arms[i].QuotaPressure;
                if (score > bestScore) { bestScore = score; best = i; }
            }
            wins[best]++;
        }

        var props = new double[arms.Count];
        var propMap = new Dictionary<string, double>(arms.Count);
        for (int i = 0; i < arms.Count; i++)
        {
            props[i] = (1.0 - exploreFloor) * (wins[i] / (double)M) + exploreFloor / arms.Count;
            propMap[arms[i].ArmId] = props[i];
        }

        int chosenIdx = SampleCategorical(props, rng);
        return new BanditSelection(arms[chosenIdx], propMap, diag);
    }

    private static double SampleBeta(double a, double b, Random rng)
    {
        double x = SampleGamma(a, rng), y = SampleGamma(b, rng);
        return x / (x + y);
    }

    private static double SampleGamma(double shape, Random rng)
    {
        if (shape < 1.0)
            return SampleGamma(shape + 1.0, rng) * Math.Pow(rng.NextDouble(), 1.0 / shape);
        double d = shape - 1.0 / 3.0, c = 1.0 / Math.Sqrt(9.0 * d);
        while (true)
        {
            double z = Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());
            double v = Math.Pow(1.0 + c * z, 3);
            if (v <= 0) continue;
            double u = rng.NextDouble();
            if (u < 1.0 - 0.0331 * z * z * z * z || Math.Log(u) < 0.5 * z * z + d * (1.0 - v + Math.Log(v)))
                return d * v;
        }
    }

    private static int SampleCategorical(double[] probs, Random rng)
    {
        double u = rng.NextDouble(), acc = 0;
        for (int i = 0; i < probs.Length - 1; i++)
            if ((acc += probs[i]) >= u) return i;
        return probs.Length - 1;
    }

    private static double WilsonLower(double p, double n, double z = 1.96)
    {
        if (n <= 0) return 0;
        double z2 = z * z, denom = 1.0 + z2 / n;
        double center = p + z2 / (2.0 * n);
        double half = z * Math.Sqrt(Math.Max(0, p * (1.0 - p) / n + z2 / (4.0 * n * n)));
        return Math.Max(0, (center - half) / denom);
    }
}
```

**Integração com o `ClaudeRouter` (Haiku):** delegue ao Haiku (ou `RuleAdvisor` de alta confiança) apenas a classificação semântica (`question` vs. `change`, `plan` vs. `direct`, necessidade de `shell`), e deixe o `HierarchicalBanditSelector` escolher `(worker, model, effort)` — ou envie as médias e limites de Wilson pré-calculados para restringir a escolha.

---

### 4.4 Cascata e Escalonamento por Valor Esperado (EV) + Diversidade de Família

Baseado em *Cascade Routing* (Dekoninck et al., [arXiv:2410.10347](https://arxiv.org/abs/2410.10347)) e *AutoMix* ([arXiv:2310.12963](https://arxiv.org/abs/2310.12963)), aplicado a [`ModelPolicy.cs`](../src/Capataz.Core/Jobs/ModelPolicy.cs) e [`RepairEngine.cs`](../src/Capataz.Core/Jobs/RepairEngine.cs):

1. **Regra ex-ante (tentar barato + escalar vs. ir direto ao forte):**
   Sejam $V = 1/\lambda$ o valor de um sucesso, $(p_S, c_S)$ probabilidade e custo do barato, $(p_B, c_B)$ do forte, $c_{\text{atraso}}$ a penalidade de latência e $p_{B \mid S\text{ falha}}$ a taxa estimada do forte resolver **condicionada à falha do barato** (estimada das escaladas logadas, pois falhas são positivamente correlacionadas):
   $$EV(\text{direto forte}) = p_B V - c_B$$
   $$EV(\text{cascata}) = p_S V - c_S + (1 - p_S)\bigl(p_{B \mid S\text{ falha}} V - c_B - c_{\text{atraso}}\bigr)$$
   Tentar o barato primeiro só compensa quando $EV(\text{cascata}) > EV(\text{direto forte})$.

2. **Regra ex-post (após falha no Rung 1):**
   Escalar para o próximo degrau se $(p_B(\text{evidência}) - q_S(\text{evidência})) \cdot V > c_B + c_{\text{atraso}}$, onde $q_S$ é a probabilidade calibrada de o barato resolver numa segunda tentativa (próxima de zero se falhou em `NoChanges`, `MaxSteps`, `Stuck` ou se o braço tem histórico ruim de reparo).

3. **Política diferenciada por tipo de falha + Rollback limpo:**
   * `SubtaskBuild` (erro simples de compilação na 1ª tentativa): repetir 1× no mesmo worker se histórico de reparo dele for saudável.
   * `NoChanges`, `MaxSteps`, `Stuck`, `IntegrationTest`: **pular repetição do mesmo worker e ir direto para `CrossModelRung1` exigindo `ModelFamily` distinta** (`candidate.ModelFamily != failed.ModelFamily`).
   * **Branch limpa opcional:** ao trocar de família após falha de build/stuck, iniciar o novo worker a partir do commit pré-falha (entregando o diff anterior apenas como diagnóstico textual), evitando que código corrompido confunda o próximo modelo.

---

### 4.5 Logging de Propensão, Avaliação Off-Policy (SNIPS / DR) e Modo Duelo

Para substituir a avaliação por imitação em [`AdvisorReport.cs`](../src/Capataz.Core/Stats/AdvisorReport.cs):

1. **Estender `RouteDecision` em [`JobEvents.cs`](../src/Capataz.Core/Events/JobEvents.cs)** (campos opcionais retrocompatíveis):
   * `PolicyVersion`, `EligibleArms` (`string[]`), `Propensities` (`Dictionary<string, double>`), `ChosenPropensity` (`double`), e `Features` (`PromptChars`, `Question`, `RepoKey`, `CitedIssuesCount`).
   * Logar sempre recompensas **desagregadas** (`Success`, `CostUsd`, `DurationMs`) — nunca pré-misturadas — para permitir testar novos valores de $\lambda$ ou $\mu$ retroativamente.
   * Nunca descartar tarefas falhas ou com erro de worker (descartá-las introduz viés de seleção).
2. **Estimadores Off-Policy para `capataz stats --advisor`:**
   * **SNIPS** (*Self-Normalized IPS*, menor variância em amostras pequenas):
     $$\hat{V}_{\text{SNIPS}}(\pi) = \frac{\sum_{i=1}^N w_i r_i}{\sum_{i=1}^N w_i}, \qquad w_i = \min\!\left(w_{\max}, \frac{\pi(a_i \mid x_i)}{\pi_0(a_i \mid x_i)}\right) \quad (w_{\max} \approx 10\text{–}20)$$
   * **Doubly Robust (DR):**
     $$\hat{V}_{\text{DR}}(\pi) = \frac{1}{N}\sum_{i=1}^N \left[\sum_{a \in A_i} \pi(a \mid x_i)\hat{r}(x_i, a) + w_i\bigl(r_i - \hat{r}(x_i, a_i)\bigr)\right]$$
     onde $\hat{r}(x_i, a)$ vem do modelo hierárquico Beta da seção 4.3.
   * **Guarda de confiabilidade:** sempre reportar o **Tamanho Efetivo de Amostra** $\text{ESS} = \frac{(\sum w_i)^2}{\sum w_i^2}$ e desconfiar de resultados com $\text{ESS} < 30\text{–}50$.
3. **Calibração da confiança e Modo Duelo (Bradley-Terry MLE):**
   * Quando um roteador LLM emitir probabilidade/confiança, monitorar **Brier Score** $= \text{mean}(p - y)^2$ e calibrar via *Platt scaling* ($\sigma(a \cdot \text{logit}(p) + b)$) antes de usar $p$ em regras de EV.
   * Para comparar um modelo recém-chegado (ex.: Gemini 4 vs. Sonnet 5.5 vs. DeepSeek V4) em condições idênticas, rodar ~5–10% das tarefas ou `--duel` em 2 worktrees paralelos e ajustar escores em lote via **Bradley-Terry MLE** ($P(i \succ j) = \sigma(s_i - s_j)$ por iterações MM), evitando a dependência de ordem do Elo online (como fez o Chatbot Arena, [arXiv:2403.04132](https://arxiv.org/abs/2403.04132)).

---

### 4.6 Fase 2 (>200–300 Tarefas Rotuladas): Prior Contextual via kNN sobre Embeddings

Seguindo *When Simple kNN Beats Complex Learned Routers* ([arXiv:2505.12601](https://arxiv.org/abs/2505.12601)) e *Avengers-Pro* ([arXiv:2508.12631](https://arxiv.org/abs/2508.12631)):

1. Computar embedding local leve (`nomic-embed-text` ou `bge-small` via Ollama/ONNX) de `(prompt + repo/linguagem)` e armazenar no SQLite.
2. Em tempo de roteamento, buscar os $K = 15$ vizinhos mais próximos via `System.Numerics.Tensors.TensorPrimitives.CosineSimilarity` do .NET 10 (`< 1 ms` em 1.000 vetores).
3. Calcular para cada braço $a$ a taxa de sucesso ponderada por $\text{sim}(e, e_n)^2$, encolhida para a média global do braço ($m \approx 3$), e injetar $m_{\text{kNN}}(a, x)$ como prior na raiz do `HierarchicalBanditSelector` — combinando contexto fino semântico com exploração bayesiana e decaimento temporal, sem treinar nenhum modelo neural.

---

## 5. Engenharia de Assertividade Além da Troca de Modelo (Ranqueado por ROI)

| Rank | Técnica | Evidência Empírica | Aplicação Direta no Capataz | Tradeoff Custo / Latência |
| :---: | :--- | :--- | :--- | :--- |
| **1** | **Harness de Edição por Família + Anti-Ping-Pong** | Aider `udiff`: **20% → 61%** no GPT-4 Turbo; *The Harness Problem* (`hashline`): **6,7% → 68,3%** e −60% tokens; OpenHands `StuckDetector` (5 assinaturas). | 1. Adicionar detecção de ciclo **ping-pong `A↔B` (janela de 6 atividades)** em [`StuckDetector.cs`](../src/Capataz.Core/Workers/StuckDetector.cs).<br>2. Manter `Command.Instructions` e formatos de edição afinados por família no catálogo (como já visto no ganho do reteste do `agy` no relatório de 01/12). | **Custo negativo e menor latência** (corta loops desperdiçados). |
| **2** | **Teste de Reprodução Antes do Patch (*Repro-Test-First*)** | Agentless (**50,8%** Verified @ <US\$ 1), CodeMonkeys, SuperScout (~5× mais barato), Huang et al. (ICLR 2024). | Em correções de bug, instruir o Lead a exigir que o worker crie/mostre **um teste que falha antes da correção** e valide o critério de aceite real no verificador do backend (mitigando testes frouxos como o observado na #20). | +10–25% tokens; grande salto de assertividade real. |
| **3** | **Separação Scout/Lead → Fixer com Handoff Limpo** | Aider R1+Sonnet (**64%** Polyglot, ~14× mais barato); Goose Lead/Worker; SuperScout (handoff faz fixer barato empatar com frontier). | O Capataz já usa Lead Sonnet + `dsh`. Aprimorar o handoff exigindo lista explícita de arquivos/símbolos localizados e, no [`RepairEngine.cs`](../src/Capataz.Core/Jobs/RepairEngine.cs), não forçar o worker cross-family a trabalhar sobre commit quebrado anterior. | −30% a −70% custo vs. frontier solo; 1 turno de handoff. |
| **4** | **Best-of-N Paralelo Sob Demanda + Seleção Híbrida** | R2E-Gym: **34,4% → 51,0%** (híbrido exec + LLM); Trae Agent: **60–70% → 78,8%**; CodeMonkeys: **57,4% → 66,2%**. | O Capataz já tem worktrees isolados + concorrência + verificador + `DiffCritic`. Criar `--race N` (ou disparo automático após falha): executa 2–3 famílias em paralelo (`dsh` + `codex` + `antigravity`), filtra pelos testes e usa `DiffCritic` como desempate híbrido entre aprovados. | 2×–3× custo de worker barato, **~1,1× latência** (paralelo). Usar só pós-falha ou em tarefas críticas. |
| **5** | **Roteamento por Tamanho de Contexto (`MaxContextTokens`)** | Plandex (`largeContextFallback`), `claude-code-router` (`longContext > 60k`), LiteLLM (`context_window_fallbacks`). | Estimar tokens de `prompt + conversation + issues` antes de rotear e filtrar/fazer fallback automático para workers com janela suficiente (ex.: Gemini / Claude 200k+). | Zero custo extra; evita truncamentos silenciosos e timeouts. |
| **6** | **Crítico Cross-Family Assimétrico Pós-Testes** | OpenHands Critic (**60,6% → 66,4%**); literatura de auto-crítica mostra assimetria (crítico fraco ou igual gera falsos positivos). | Em [`DiffCritic.cs`](../src/Capataz.Core/Jobs/DiffCritic.cs), escolher revisor com **`ModelFamily` distinta** do executor, rodando apenas **após** testes passarem, focado em requisitos omitidos e bugs reais (não estilo), limitado a 1 rodada de reparo. | +1 chamada read-only; alto ROI em jobs grandes ou cobertura fraca. |

---

## 6. Roadmap Prático de Implementação no Capataz

### Fase 0 — Correções Cirúrgicas & Metadados (risco mínimo)
1. **Corrigir o bug de `IsCircuitOpenAsync`** em [`JobScheduler.cs`](../src/Capataz.Core/Jobs/JobScheduler.cs#L250-L264): consultar `IWorkerHealth` diretamente (ou `EligibleAsync` sobre o pool completo) em vez de passar `[worker]`.
2. **Introduzir `FailureClass` e regex segura** em [`WorkerHealth.cs`](../src/Capataz.Core/Workers/WorkerHealth.cs#L108-L149) para eliminar falsos positivos de substring (`"401"`, `"quota"`) e separar `429`, `401/402/403`, `5xx`, `ContextOverflow` e falhas de código.
3. **Adicionar `ModelFamily` e `MaxContextTokens`** em `WorkerEntry` ([`WorkerCatalog.cs`](../src/Capataz.Core/Workers/WorkerCatalog.cs#L11-L13)) e usá-los em `PickCrossModelAsync` e `DiffCritic`.

### Fase 1 — Resiliência de Gateway & Controle de Loops (maior ROI imediato)
1. **Evoluir `WorkerHealthTracker`** para 3 estados (`Closed` / `Open` / `HalfOpen` com trava de sonda única), ring buffer de janela deslizante (ex.: taxa de falha $\ge 50\%$ com mín. 4 reqs), backoff exponencial com jitter, leitura de `Retry-After`, chave dupla `(Worker, Model)` + `QuotaScope` e persistência SQLite de falhas fatais.
2. **Detecção de ping-pong `A↔B`** em [`StuckDetector.cs`](../src/Capataz.Core/Workers/StuckDetector.cs) (ring buffer de 6 atividades) para abortar/escalar antes de queimar `MaxSteps`.
3. **Reset limpo opcional no [`RepairEngine.cs`](../src/Capataz.Core/Jobs/RepairEngine.cs)** ao acionar `CrossModelRung1` após `NoChanges`/`MaxSteps`/`Stuck`, passando o diff falho apenas como contexto diagnóstico.

### Fase 2 — Roteamento Estatístico & Avaliação Off-Policy
1. **Evoluir [`WorkerHistory.cs`](../src/Capataz.Core/Stats/WorkerHistory.cs)** para agregar por `(Worker, Model, Effort, TaskKind, Repo)` com decaimento temporal ($H = 21$ dias), intervalo de Wilson e médias EWMA de custo/latência.
2. **Implementar `HierarchicalBanditSelector`** (Discounted Beta-TS `global → kind → repo×kind` + custo/latência/cota + piso $\epsilon = 5\%$) integrável ao `RuleAdvisor` (`Advisor = "bandit"` ou `"hybrid"`), deixando ao Haiku apenas a classificação semântica quando necessária.
3. **Registrar `Propensities`, `EligibleArms` e `PolicyVersion`** em `RouteDecision` ([`JobEvents.cs`](../src/Capataz.Core/Events/JobEvents.cs)).
4. **Atualizar [`AdvisorReportService`](../src/Capataz.Core/Stats/AdvisorReport.cs) (`capataz stats --advisor`)** para reportar intervalos de Wilson por braço e estimadores **SNIPS / Doubly Robust** com **ESS** (e comparar políticas na fronteira de Pareto custo × aprovação, estilo RouterBench).

### Fase 3 — Assertividade Avançada & Test-Time Scaling
1. **Regra de escalonamento por Valor Esperado (EV)** em [`ModelPolicy.cs`](../src/Capataz.Core/Jobs/ModelPolicy.cs) para pular Rung 1 automaticamente quando o histórico decaído mostrar $EV(\text{escalar}) > EV(\text{rung 1})$.
2. **Modo `--race N` (Best-of-2/3 paralelo)** aproveitando os worktrees isolados, verificador e `DiffCritic` híbrido para tarefas difíceis ou pós-falha.
3. **Prior kNN local sobre embeddings** (`TensorPrimitives.CosineSimilarity` no .NET 10) quando o histórico ultrapassar ~200–300 tarefas rotuladas.

---

## 7. Referências e Repositórios

### Gateways de LLM Open-Source
* LiteLLM: https://github.com/BerriAI/litellm | https://docs.litellm.ai/docs/routing
* Portkey AI Gateway: https://github.com/Portkey-AI/gateway | https://portkey.ai/docs/product/ai-gateway
* OpenRouter Provider Routing: https://openrouter.ai/docs/guides/routing/provider-selection | https://openrouter.ai/docs/api-reference/errors
* TensorZero: https://github.com/tensorzero/tensorzero | https://www.tensorzero.com/blog/bandits-in-your-llm-gateway-improve-llm-applications-faster-with-adaptive-experimentation-ab-testing
* Bifrost (Maxim AI): https://github.com/maximhq/bifrost | https://docs.getbifrost.ai
* Helicone AI Gateway: https://github.com/Helicone/ai-gateway
* Envoy AI Gateway (Agent Router): https://github.com/theagentrouter/agent-router | https://www.envoyproxy.io/docs/envoy/latest/intro/arch_overview/upstream/outlier
* Kong AI Proxy Advanced: https://github.com/Kong/kong | https://docs.konghq.com/hub/kong-inc/ai-proxy-advanced/
* Cloudflare AI Gateway: https://developers.cloudflare.com/ai-gateway/

### Agentes e Orquestradores de Código Open-Source
* Aider: https://github.com/Aider-AI/aider
* OpenHands: https://github.com/All-Hands-AI/OpenHands
* Goose (Block): https://github.com/aaif-goose/goose
* claude-code-router: https://github.com/musistudio/claude-code-router
* Plandex: https://github.com/plandex-ai/plandex
* Cline / Kilo Code: https://github.com/cline/cline | https://github.com/Kilo-Org/kilocode
* SWE-agent & mini-swe-agent: https://github.com/SWE-agent/SWE-agent | https://github.com/SWE-agent/mini-swe-agent
* OpenCode & Continue: https://github.com/anomalyco/opencode | https://github.com/continuedev/continue
* Agentless (UIUC): https://github.com/OpenAutoCoder/Agentless | https://arxiv.org/abs/2407.01489
* Trae Agent (ByteDance): https://github.com/bytedance/trae-agent | https://arxiv.org/abs/2507.23370
* CodeMonkeys (Stanford): https://github.com/ScalingIntelligence/codemonkeys | https://arxiv.org/abs/2501.14723
* Moatless / SWE-Search: https://github.com/aorwall/moatless-tools | https://arxiv.org/abs/2410.20285
* AutoCodeRover: https://github.com/AutoCodeRoverSG/auto-code-rover | https://arxiv.org/abs/2404.05427
* SWE-Gym / SWE-RL / R2E-Gym: https://arxiv.org/abs/2412.21139 | https://arxiv.org/abs/2502.18449 | https://arxiv.org/abs/2504.07164

### Roteadores de LLM, Bandits, Calibração e Avaliação Off-Policy
* RouteLLM (LMSYS): https://github.com/lm-sys/RouteLLM | https://arxiv.org/abs/2406.18665
* RouterBench: https://github.com/withmartian/routerbench | https://arxiv.org/abs/2403.12031
* RouterEval: https://arxiv.org/abs/2503.10657
* FrugalGPT: https://github.com/stanford-futuredata/FrugalGPT | https://arxiv.org/abs/2305.05176
* AutoMix: https://github.com/automix-llm/automix | https://arxiv.org/abs/2310.12963
* Hybrid LLM (Microsoft): https://arxiv.org/abs/2404.14618
* Cascade Routing: https://arxiv.org/abs/2410.10347
* Token-level Uncertainty Cascades: https://arxiv.org/abs/2404.10136
* When Simple kNN Beats Complex Learned Routers: https://arxiv.org/abs/2505.12601
* Avengers / Avengers-Pro: https://github.com/ZhangYiqun018/Avengers | https://arxiv.org/abs/2508.12631
* Arch-Router (Katanemo): https://arxiv.org/abs/2506.16655 | semantic-router: https://github.com/aurelio-labs/semantic-router
* GraphRouter / RouterDC / LLM-Blender / Router-R1 / RoRF: https://github.com/ulab-uiuc/GraphRouter | https://github.com/shuhao02/RouterDC | https://github.com/yuchenlin/LLM-Blender | https://github.com/ulab-uiuc/Router-R1 | https://github.com/Not-Diamond/RoRF
* Bandits & TS: Discounted TS (https://arxiv.org/abs/1707.09727), Contextual TS (https://arxiv.org/abs/1209.3352), LinUCB (https://arxiv.org/abs/1003.0146), KL-UCB (https://arxiv.org/abs/1102.2490), Track-and-Stop (https://arxiv.org/abs/1602.04589), Bandits with Knapsacks (https://arxiv.org/abs/1305.2545)
* Avaliação & Calibração: Doubly Robust OPE (https://arxiv.org/abs/1103.4601), Open Bandit Pipeline (https://arxiv.org/abs/2008.07146), Calibration (https://arxiv.org/abs/1706.04599), Chatbot Arena Bradley-Terry (https://arxiv.org/abs/2403.04132)
