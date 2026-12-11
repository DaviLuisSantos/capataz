# Análise do fluxo de decisão e ordem de provedores no Capataz

Data: 11/12/2026  
Commit analisado: `d86c27e` (`HEAD` em `D:\Desenvolvimento\capataz`)

> Análise técnica baseada na leitura direta de `src/Capataz.Core`, `src/Capataz.Server`, da configuração ativa em `C:\Users\davil\AppData\Local\Capataz\config.json` e `health.json`, e do histórico real de execução em `C:\Users\davil\AppData\Local\Capataz\capataz.db` e `logs\server.log`.

---

## Veredito Executivo

**Não está da melhor forma.** O fluxo de decisão atual possui **bugs ativos de classificação/failover**, **configuração desalinhada** e **7 pontos independentes** que ordenam provedores por critérios diferentes. Na prática, isso provoca:

1. Erros de **cota, saldo e configuração** sendo tratados como erro de código (indo para `RepairEngine` e escalando para o Claude em vez de fazer failover).
2. Insistência repetida em provedores indisponíveis (`dsh` sem saldo, `antigravity` com cota third-party esgotada por ~123h, e no `HEAD` o `gemini` desabilitado/sem chave).
3. Uma **espiral de bloqueio** no histórico de reparos (`RepairStats`), barrando `antigravity`, `codex` e `claude` simultaneamente.

---

## 1. Como está o fluxo de decisão e a ordem de provedores hoje

Ordem base no catálogo ([WorkerCatalog.cs](../src/Capataz.Core/Workers/WorkerCatalog.cs#L58-L78)) combinada com `C:\Users\davil\AppData\Local\Capataz\config.json`:

| Ordem | Worker | Billing | `CostRank` | `QuotaSource` | `NeedsPlan` | Situação real no ambiente |
|---|---|---|---:|---|---|---|
| 1 | `dsh` | `Money` | 10 | `null` | `true` | **Sem saldo (`QUOTA 402`)**, circuito aberto em `health.json` |
| 2 | `antigravity` *(CommandWorker no `config.json`)* | `Subscription` | 15 | **`null`** | `false` | Modelo `claude-sonnet-5-5-low`; **cota third-party esgotada** (reset ~123h) |
| 3 | `gemini` *(adicionado em `60cbb8f`)* | `Money` | 15 | `null` | `false` | **Registrado incondicionalmente**, mas `Gemini:Enabled = false` e sem `GEMINI_API_KEY` |
| 4 | `codex` | `Subscription` | 20 | `"codex"` | `false` | **Único worker saudável**, assinatura com ~53% de uso |
| 5 | `copilot` | `Money` | 25 | `null` | `false` | Desabilitado (`Copilot:Enabled = false`) |
| 6 | `claude` | `Subscription` | 90 | `"claude"` | `false` (`Direct = true`) | Escalada/direto; limite 40/dia e 150/sem |

### Fluxo atual por etapa

1. **Admissão ([JobAdmission.cs](../src/Capataz.Core/Jobs/JobAdmission.cs#L90-L94)):** segura jobs adiáveis até haver cota ociosa, mas libera na hora (`no_quota`) se todos os workers nomeados tiverem `QuotaSource == null`.
2. **Elegibilidade ([WorkerCatalog.cs](../src/Capataz.Core/Workers/WorkerCatalog.cs#L163-L217)):** remove `CannotRun` (não registrado, desabilitado, sem executável, `dsh` sem saldo) e separa `limited` (`CircuitOpen`, `Quota >= AvoidAtPercent`, `Budget`). Se `eligible` ficar vazio, **devolve todos os `limited` — inclusive `CircuitOpen`** ([L211-L216](../src/Capataz.Core/Workers/WorkerCatalog.cs#L211-L216)).
3. **Seleção ([RuleAdvisor.cs](../src/Capataz.Core/Jobs/RuleAdvisor.cs#L95-L121) + [ClaudeRouter.cs](../src/Capataz.Core/Jobs/ClaudeRouter.cs)):** com `Advisor = "hybrid"` e `WorkerByRules = true`, o `RuleAdvisor` escolhe o worker (priorizando `PreferIdleSubscription`, depois `CostRank`, depois filtro `NearQuota` e `OftenFails`). Se a confiança não for `"high"`, chama `ClaudeRouter` (Haiku, **sem `Fallback` configurado** no `config.json`).
4. **Lead ([JobRunner.cs](../src/Capataz.Core/Jobs/JobRunner.cs) + [ModelPolicy.cs](../src/Capataz.Core/Jobs/ModelPolicy.cs#L92-L135)):** padrão `claude` (Sonnet → Opus na tentativa 2) com `Fallback = "codex"`.
5. **Execução e Failover ([JobScheduler.cs](../src/Capataz.Core/Jobs/JobScheduler.cs#L502-L555)):** até 2 failovers ordenados **só por `CostRank`**, sem considerar cota ociosa ou histórico.
6. **Reparo ([RepairEngine.cs](../src/Capataz.Core/Jobs/RepairEngine.cs) + [RepairStats.cs](../src/Capataz.Core/Stats/RepairStats.cs)):** Degrau 0 (fix determinístico) → Degrau 1 (worker barato + 1 cross-model) → Degrau 2 (`claude`).

---

## 2. Por que está dando erros repetidamente (causas raiz no código e nos logs)

### A. Bug crítico no `HEAD` (`60cbb8f`): `gemini` entra elegível em `CostRank 15` mesmo desabilitado e sem API key

- [ServiceCollectionExtensions.cs](../src/Capataz.Server/ServiceCollectionExtensions.cs#L194-L195) registra `GeminiWorker` **incondicionalmente** (diferente de `CopilotWorkers`, que verifica `o.Enabled`).
- [WorkerCatalog.cs](../src/Capataz.Core/Workers/WorkerCatalog.cs#L63-L65) coloca `gemini` com `Enabled = true` e `CostRank = 15` (na frente de `codex = 20`), e `EligibleAsync` não verifica `Gemini:Enabled` nem `GEMINI_API_KEY`.
- Como `dsh` está sem saldo, **`gemini` fura a fila antes do `codex`** (no roteamento, no failover e no reparo cross-model) e falha imediatamente com `"gemini is not enabled"`.
- Além disso, `gemini` não está em `BudgetOptions.MoneyWorkers` ([CapatazOptions.cs](../src/Capataz.Core/CapatazOptions.cs#L721)), ignorando o teto mensal `MonthlyMoneyUsd`.

### B. Mascaramento de erros de provedor como `worker_denied:` bloqueia o failover e dispara reparo no Claude

Este bug afeta **tanto `GeminiWorker` quanto `AcpWorker.WithQuotaFailure`**:

- Ambos retornam erros de cota/HTTP/configuração no campo `WorkerResult.FailureReason` ([GeminiWorker.cs](../src/Capataz.Core/Workers/GeminiWorker.cs#L42-L48), [L106-L108](../src/Capataz.Core/Workers/GeminiWorker.cs#L106-L108); [AcpWorker.cs](../src/Capataz.Core/Workers/AcpWorker.cs#L682-L706)).
- [TaskOrchestrator.cs](../src/Capataz.Core/Orchestration/TaskOrchestrator.cs#L304-L305) (e [DirectAnswerer.cs](../src/Capataz.Core/Jobs/DirectAnswerer.cs#L333-L334)) prefixa **qualquer** `FailureReason` com `worker_denied: `.
- Em [FailureClass.cs](../src/Capataz.Core/Workers/FailureClass.cs#L135-L136), `Starts(reason, "worker_denied")` retorna **`FailureClass.PermissionDenied` antes de checar HTTP 401/402/403/429/5xx ou quota**.
- Consequência em cadeia:
  1. Em [JobScheduler.cs](../src/Capataz.Core/Jobs/JobScheduler.cs#L303-L326), `worker_denied` é marcado como `IsRepairable = true` e `ShouldFailover = false`.
  2. O sistema **não faz failover** para `codex`; manda o erro de cota/provedor para o `RepairEngine`, que escalona para **Claude** tentar "consertar" um trabalho que nem rodou.
  3. No `DirectAnswerer`, `PermissionDenied` nem sequer grava falha em `IWorkerHealth` ([DirectAnswerer.cs](../src/Capataz.Core/Jobs/DirectAnswerer.cs#L178-L182)).

### C. `antigravity` cego para cota + 8 falhas seguidas no DB + truncamento de reset de 123h para 5h

Nos dados reais de `capataz.db` (10/12, 14:32–14:55 UTC), o `antigravity` falhou **8 vezes seguidas** com:

> `Third-party quota reached. Please switch to Gemini models... Resets in 123h...`

- Em `config.json`, `antigravity` está configurado como `CommandWorker` legado **sem `QuotaSource: "antigravity"`** e **sem `QuotaScope`**. O `AntigravityUsageReader` existe, mas [RouteSignalsProvider.cs](../src/Capataz.Core/Jobs/RouteSignalsProvider.cs#L31) não vincula as leituras ao worker; `JobAdmission` vê `QuotaSource == null` e admite jobs imediatamente (`no_quota`).
- Cada uma dessas falhas escalou para o Claude (Rung 2), onde 4 travaram em `stuck_loop`.
- Mesmo após `60cbb8f`, [WorkerHealth.cs](../src/Capataz.Core/Workers/WorkerHealth.cs#L269-L270) limita o bloqueio de cota a `QuotaExhaustedMaxSeconds = 18000` (5h), **descartando um reset real de 123h** e voltando a bater na parede a cada 5 horas por 5 dias.
- [QuotaSignalParser.cs](../src/Capataz.Core/Workers/QuotaSignalParser.cs#L23-L54) também não interpreta `AGY_ERROR` em tempo real.

### D. Espiral de morte no `RepairStats` (evidenciada no `server.log`)

Em `logs\server.log` (10/12, 14:12–18:47 UTC), **todos** os workers de reparo foram banidos para `test_failed` (`antigravity` 0/4, `claude` 0/6, `codex` 1/9), fazendo dezenas de jobs irem direto para `needs_human` com **zero tentativas de reparo**:

- [RepairStats.cs](../src/Capataz.Core/Stats/RepairStats.cs#L39-L40) usa `MinRunsToJudge = 4` e `WilsonHigh < 0.5` em janela fixa de **30 dias**, **global** (sem separar por repositório), **sem decaimento temporal** e **sem piso de exploração** (nunca retesta enquanto os 30 dias não vencerem).
- Em [RepairStats.cs](../src/Capataz.Core/Stats/RepairStats.cs#L103-L108), só descarta `cancelled` e `SaysOutOfCredit` — falhas de cota/infra/stuck durante reparos poluem a taxa de sucesso do modelo.

### E. Falhas de failover no Lead, Router, `WorkerCatalog` e `DiffCritic`

- **Lead não faz failover em erro real de provedor:** [ModelPolicy.LeadAsync](../src/Capataz.Core/Jobs/ModelPolicy.cs#L120-L134) só troca para `fallbackLead` quando `BudgetGuard` recusa por contagem diária/semanal. Se o Claude (ou outro Lead) falhar por 429/cota/circuito aberto, a tentativa 2 insiste no **mesmo provedor** (e no Claude ainda sobe para `opus`, piorando a cota).
- **Fallback final do Router muda o tipo do pedido:** [ClaudeRouter.cs](../src/Capataz.Core/Jobs/ClaudeRouter.cs#L150-L151) está sem `Router:Fallback` configurado. Se o Haiku falhar, cai em [RuleRouter.cs](../src/Capataz.Core/Jobs/RuleRouter.cs#L24-L25), que **força `Question = true` ("read-only by default")**, transformando silenciosamente um pedido de alteração em pergunta.
- **Pool travado em `allowedWorkers` explícito:** [JobScheduler.TryPickFallbackAsync](../src/Capataz.Core/Jobs/JobScheduler.cs#L508-L510) só expande para `catalog.All` quando `AutoWorkers == true`. Jobs enviados com 1 worker fixo (como o lote de 40 jobs no DB) não fazem failover mesmo com `codex` livre.
- **Reabertura indevida de circuito aberto:** [WorkerCatalog.cs](../src/Capataz.Core/Workers/WorkerCatalog.cs#L214-L216) coloca `CircuitOpen` no mesmo balaio de `Quota`/`Budget` e devolve workers com circuito aberto quando a lista esvazia.
- **`DiffCritic` não alimenta `IWorkerHealth`:** [DiffCritic.cs](../src/Capataz.Core/Jobs/DiffCritic.cs#L122-L165) lê saúde mas nunca reporta falhas/429.
- **Lógica de preço/cota inconsistente no `RuleAdvisor` e `config.json`:**
  - `Router:AvoidAtPercent = 75` com `WarnAtPercent` default `75` empurra `EffectiveWarnAtPercent` para **60%** ([CapatazOptions.cs](../src/Capataz.Core/CapatazOptions.cs#L613-L614)), expulsando `codex` cedo demais.
  - [RuleAdvisor.cs](../src/Capataz.Core/Jobs/RuleAdvisor.cs#L98-L103) aplica o multiplicador de pico do DeepSeek (`Dsh.Price`) a **todos** os workers `Money` (inclusive `gemini` e `copilot`).
  - `dsh` (`CostRank 10`) aparece antes de `codex` (`CostRank 20`), mas `dsh` tem `NeedsPlan = true` — o que dispara o Claude Lead (~US\$ 0,25–0,40), tornando a escolha "mais barata" muito mais cara na prática do que ir direto no `codex` (custo marginal US\$ 0).
- **Detalhe operacional:** o `capataz.exe` em execução (`PID 14068`, iniciado em `10/12 17:43`) ainda está **antes** dos commits `4119ebb`, `60cbb8f` e `d86c27e`. **Não** vale publicar o `HEAD` antes de corrigir o item **A** (`GeminiWorker`), senão o `gemini` começará a falhar em cascata.

---

## 3. Como deveria ser a ordem de provedores e o fluxo de decisão

### Ordem recomendada por papel (custo total real + confiabilidade)

1. **Roteador (classificação JSON, sem tools):**
   - **Primário:** `ollama` local (`qwen3:8b`, `think: false`) — zero cota Claude, <1s.
   - **Fallback LLM:** `codex` (ou `gemini` flash se habilitado) → `claude` (haiku).
   - **Último recurso determinístico:** usar **`RuleAdvisor`** (classifica `answer` vs `direct` vs `plan`), nunca `RuleRouter` que força `question = true`.

2. **Workers de execução (subtarefas / direct):**
   - **Pré-filtro duro (nunca re-elegibilizar):** habilitado + executável/API key presente + saldo > 0 + circuito **não** aberto (`CircuitOpen` fatal/quota não deve voltar quando a lista esvazia; melhor falhar rápido com `no_available_worker` ou enfileirar em `JobAdmission`).
   - **Ordem entre elegíveis saudáveis:**
     1. **Assinatura com cota disponível/ociosa** (`codex`; `antigravity` via `Antigravity:Profiles` usando `agy acp`, **separando perfil Gemini de perfil third-party/Claude**, cada um com `QuotaSource: "antigravity"` e seu `QuotaScope`).
     2. **Pay-per-use barato verificado** (`dsh` se saldo > 0; `gemini` só se `Enabled && GEMINI_API_KEY`). Para `dsh`, habilitar `Lead:PlanSkipSignals = true` para não pagar Lead em tarefas simples.
     3. **`claude` (`Direct = true`)** apenas sob demanda explícita, risco alto ou escalada.

3. **Lead (planejamento):**
   - **Primário:** `codex` (assinatura, custo marginal US\$ 0) ou `dsh` (se com saldo).
   - **Escalada / Fallback:** `claude` (`EscalationProvider: "claude"`), acionado tanto em falha de validação quanto em **erro de provedor/cota/circuito aberto** do primário.

4. **Failover vs Reparo (separação estrita):**
   - **Erro de provedor/infra/cota/config** (`QuotaExhausted`, `RateLimited`, `ProviderAuthOrBilling`, `TransientInfra`, `ContextOverflow`) → **sempre** abre/atualiza `IWorkerHealth` e tenta **failover** no próximo provedor saudável; **nunca** vai para `RepairEngine` nem entra em `RepairStats`.
   - **Erro de código/build/teste** → `RepairEngine`, com `RepairStats` por `(repo, worker, trigger)` com decaimento exponencial e piso mínimo de reteste (nunca banindo 100% dos workers por 30 dias).

---

## 4. Plano de ação sugerido (priorizado)

### P0 — Estancar erros repetidos (código)
- Registrar `GeminiWorker` somente quando `Gemini:Enabled == true`, checar `GEMINI_API_KEY` em `WorkerCatalog` como `CannotRun` e incluir `"gemini"` em `BudgetOptions.MoneyWorkers`.
- Separar erro de permissão negada (`DeniedReason`) de erro de provedor/API/quota no `WorkerResult` (ou parar de prefixar `FailureReason` de `GeminiWorker` e `AcpWorker.WithQuotaFailure` com `worker_denied: `).
- Respeitar `ResetsIn` acima de 5h para cotas semanais (ex.: elevar `QuotaExhaustedMaxSeconds` ou usar teto separado quando há `resetsAt`/`resets in` explícito) e adicionar parsing de `AGY_ERROR` no `QuotaSignalParser`.
- Não re-elegibilizar `CircuitOpen` em `WorkerCatalog.EligibleAsync`.

### P1 — Unificar decisão e consertar espirais (código)
- Extrair um ranqueador único de provedores compartilhado por `RuleAdvisor`, `JobScheduler.TryPickFallbackAsync`, `ModelPolicy` e `BudgetGuard` (corrigindo o multiplicador de pico de `Dsh.Price` aplicado a outros workers `Money` e considerando o custo efetivo quando `NeedsPlan = true`).
- Fazer `ModelPolicy.LeadAsync` e `JobRunner` checarem `IWorkerHealth` e trocarem para `fallbackLead` em falhas de cota/provedor.
- Trocar o fallback final do `ClaudeRouter` de `RuleRouter` para `RuleAdvisor`.
- Filtrar erros de infra/quota/stuck no `RepairStats`, aplicar decaimento temporal e impedir que o último degrau (`claude`) seja bloqueado globalmente por um único lote de falhas.

### P2 — Ajustar `config.json` e republicar o servidor
- Migrar `antigravity` para `Antigravity:Profiles` (`agy acp`) com `QuotaSource: "antigravity"` e `QuotaScope` por família (ex.: `agy-gemini` separado de `agy-claude`).
- Subir `Router:AvoidAtPercent` para `85`–`90` (com `WarnAtPercent: 75`), configurar `Router:Provider` / `Router:Fallback` e `Lead:Provider: "codex"` + `EscalationProvider: "claude"` + `PlanSkipSignals: true`.
- Compilar e atualizar `C:\Users\davil\AppData\Local\Capataz\bin\` somente após aplicar os ajustes P0.
