# Integração com `qwen3:8b` local (Ollama) e plano de ataque ao custo do Lead no Capataz

Data: 10/12/2026.

> Consolidação técnica baseada na leitura direta da base atual do Capataz (`src/Capataz.Core`, `src/Capataz.Server`) e dos dados empíricos registrados em [inventario_interno_decisoes_e_dados.md](../research_notes/Decis%C3%A3o%20algor%C3%ADtmica%20e%20economia%20de%20cota/inventario_interno_decisoes_e_dados.md) e [reduzir_cota_lead.md](../research_notes/Cota%20do%20lead%20e%20velocidade%20do%20Capataz/reduzir_cota_lead.md).

---

## Resumo Executivo

1. **Integração com `qwen3:8b` local (Ollama):** é tecnicamente direta (`ollama.exe` já está no ambiente e [ModelFamilies.cs](../src/Capataz.Core/Workers/ModelFamilies.cs#L14) já mapeia o prefixo `"qwen"`), mas o ganho depende do papel:
   - **Vale muito** como **Roteador** (zera ~43% da contagem de chamadas Claude e corta latência de ~2,9 s para <1,2 s em GPU, com `think: false` e JSON Schema nativo), como **4ª família gratuita no juiz de desempate** ([RaceTieJudge.cs](../src/Capataz.Core/Jobs/RaceTieJudge.cs)) e para **memória/condensação em background**.
   - **Não resolve a fatura em dólares/tokens** se usado apenas aí, e **piora o custo total** se colocado como **Lead** ou **Worker principal**, onde uma falha que escale para reparo Claude (~US\$ 0,21) ou Lead (~US\$ 0,25) anula a economia de 7–10 tarefas.
2. **Ataque ao nervo real (gasto alto com o Lead):** o Lead concentra **46,5% do custo total** do sistema e **74,5% do consumo equivalente da cota Claude** (mediana US\$ 0,25/plano; até 56 turnos e US\$ 0,31 média). O diagnóstico mostra que **8 de 13 planos (62%) tinham apenas 1 subtarefa** e que as principais alavancas de economia **já implementadas no código vêm desligadas por padrão** no [CapatazOptions.cs](../src/Capataz.Core/CapatazOptions.cs). Atacar esse gargalo envolve: (a) ajustes imediatos em `config.json` (zero código) e (b) 5 evoluções cirúrgicas de arquitetura.

### Distribuição real do gasto (baseline empírico)

Dados de 43 jobs / 88 tarefas / US\$ 8,79 estimados ([inventario_interno_decisoes_e_dados.md](../research_notes/Decis%C3%A3o%20algor%C3%ADtmica%20e%20economia%20de%20cota/inventario_interno_decisoes_e_dados.md#L228-L244)):

| Papel | % do custo total | Chamadas Claude | Observação |
|---|---:|---:|---|
| **Lead (Claude Sonnet/Opus)** | **46,5%** | 13 / 35 | Mediana US\$ 0,2518, média US\$ 0,3144; 2–56 turnos (até 250,8 s) |
| **Workers (`dsh`, `codex`, `agy`, `claude`)** | **36,9%** | 1 / 35 | `dsh` mediana US\$ 0,0336/tarefa (~2,1M tokens, 97,5% cache read) |
| **Reparo Degrau 2 (Claude)** | **14,6%** | 6 / 35 | Média US\$ 0,213/chamada quando o degrau 1 falha |
| **Reparo Degrau 1 (`dsh`/outros)** | **2,0%** | 0 | US\$ 0,1717 no `dsh` (5/7 de sucesso) |
| **Roteador (Haiku)** | **0,14%** | **15 / 35 (43%)** | US\$ 0,00069/chamada, mediana 2,9 s, ~5.440 tokens |
| **Crítico de Diff (`DiffCritic`)** | *(novo: ON por padrão)* | varia | `Critic:Enabled = true` desde 10/12/2026: 1 chamada `codex`/`claude` por job |

---

## Parte 1 — Avaliação de Integração com `qwen3:8b` Local (Ollama)

Hoje o Capataz é quase totalmente *CLI-first* (o único `HttpClient` em `Capataz.Core` está em [DeepSeekBalance.cs](../src/Capataz.Core/Budget/DeepSeekBalance.cs)). Como `ollama.exe` já está instalado e a família `"qwen"` já existe em [ModelFamilies.cs](../src/Capataz.Core/Workers/ModelFamilies.cs#L14), chamadas *single-turn* sem ferramentas via `POST http://127.0.0.1:11434/api/chat` têm overhead próximo de zero.

### 1.1 Viabilidade e ganho por papel no sistema

| Papel no Capataz | Viabilidade | Esforço | Ganho esperado | Recomendação |
|---|---|---|---|---|
| **1. Roteador** ([ClaudeRouter.cs](../src/Capataz.Core/Jobs/ClaudeRouter.cs)) | **Alta** — *single-turn*, sem tools, JSON Schema rígido, ~1k–5k tokens | **Baixo** — `OllamaClient` HTTP com `format: schema` e `think: false` | **Alto em cota e latência**: elimina ~43% da contagem de chamadas Claude (`ClaudeCallsPerDay`/`Week`), cai de ~2,9 s para ~0,4–1,2 s (em GPU), funciona offline e é superior ao [RuleRouter.cs](../src/Capataz.Core/Jobs/RuleRouter.cs) em PT-BR/EN | **Sim — melhor candidato** (como `Router:Provider = "ollama"` após A/B, ou `Router:Fallback`) |
| **2. Juiz de desempate em corridas** ([RaceTieJudge.cs](../src/Capataz.Core/Jobs/RaceTieJudge.cs)) | **Média-Alta** — compara diffs sem tools | **Baixo** (reusa o mesmo `OllamaClient`) | **Estrutural**: hoje `KnownProviders` só inclui `codex`, `claude`, `dsh`. Numa `--race 3`, não sobra 4ª família externa para julgar. O `qwen` local preenche essa lacuna a custo zero | **Sim**, como juiz de 4ª família |
| **3. Memória de repo e condensação** ([RepoMemoryConsolidator.cs](../src/Capataz.Core/Memory/RepoMemoryConsolidator.cs), [Conversation.cs](../src/Capataz.Core/Jobs/Conversation.cs)) | **Alta** — roda pós-job em background ou só em threads >60k chars | **Baixo-Médio** | **Qualitativo**: hoje ambos são 100% determinísticos (templates curtos e corte de 140 chars). O `qwen3:8b` pode sintetizar causa raiz de falhas/reparos e resumir turnos intermediários sem gastar cota | **Bom ganho secundário** |
| **4. Crítico de Diff** ([DiffCritic.cs](../src/Capataz.Core/Jobs/DiffCritic.cs)) | **Média** — *single-turn*, mas diffs vão até 24k chars e exigem leitura sutil de requisitos | **Baixo** (mesmo `OllamaClient`) | **Risco de qualidade**: o crítico existe para pegar *falsos verdes* (requisitos omitidos com testes passando). Um 8B tende a gerar falsos `blocking` (disparando reparos caros se `AutoRepairBlocking = true`) ou deixar passar violações sutis | **Apenas como fallback** (sem cota de `codex`/`claude`) ou em modo *shadow* |
| **5. Explorer / Scout** ([Scout.cs](../src/Capataz.Core/Jobs/Scout.cs)) | **Baixa-Média** — exige agente com tools read-only de leitura (Ollama puro não tem) | **Zero código** via CLI/ACP compatível (ex.: `opencode`) | Em tese reduz turnos do Lead, mas `RepoMap` + `RepoMapSymbols` + `Lead:Primer` já cortam exploração e 8B genérico se perde em repos grandes | **Só testar com `Lead:ExplorerTrialRate`** se já tiver harness ACP |
| **6. Worker de edição / Reparo Degrau 1** ([WorkerCatalog.cs](../src/Capataz.Core/Workers/WorkerCatalog.cs), [CommandWorker.cs](../src/Capataz.Core/Workers/CommandWorker.cs)) | **Baixa** — depende de harness externo de tools + precisão em edições multi-arquivo | **Zero código** via `AcpWorkers` ou `CommandWorker` | **Negativo na maioria dos casos**: `dsh` custa US\$ 0,034/tarefa. Uma única falha do 8B que escale para reparo Claude (~US\$ 0,21) ou Lead (~US\$ 0,25) anula a economia de 7–10 tarefas. Só faz sentido para privacidade estrita/offline ou tarefas triviais | **Não recomendado** para uso geral (testar antes com `capataz paired` e `MaxContextTokens: 16000–32000`) |
| **7. Lead / Planejador** ([ILead.cs](../src/Capataz.Core/Jobs/ILead.cs), [LeadPrompt.cs](../src/Capataz.Core/Jobs/LeadPrompt.cs)) | **Inviável** | Alto | **Negativo**: decomposição ruim (arquivos errados, requisitos omitidos, dependências erradas) dispara cascata de falhas e reparos muito mais cara que o plano do Sonnet/Codex | **Não fazer** |
| **8. Embeddings do Bandit kNN** ([TaskEmbedding.cs](../src/Capataz.Core/Stats/TaskEmbedding.cs)) | **Inadequado** | Baixo | Para `ITaskEmbedder`, deve-se usar modelo de embedding dedicado no Ollama (ex.: `qwen3-embedding:0.6b` ou `nomic-embed-text`), não `qwen3:8b` generativo — e só faz diferença com >200 runs rotulados | **Usar modelo de embedding dedicado**, não o 8B |

### 1.2 Armadilhas e restrições operacionais

1. **Desligar `thinking` no Roteador (`think: false`):** o Qwen3 emite `<think>...</think>` longo por padrão. Como com `Router:WorkerByRules = true` ([ClaudeRouter.cs](../src/Capataz.Core/Jobs/ClaudeRouter.cs#L36-L40)) o roteador só classifica `question`, `plan`, `confident`, `model`/`effort` e `reason`, deixar o `thinking` ligado transforma uma chamada de ~0,5 s em 10–30 s.
2. **HTTP direto no Ollama em vez de subprocesso CLI:** usar `http://127.0.0.1:11434/api/chat` com `format: <json_schema>` (decodificação restrita por gramática), `keep_alive: "5m"`, timeout curto e fallback automático para `RuleRouter`/nuvem se o Ollama não estiver rodando.
3. **Contenção de RAM/VRAM com builds concorrentes:**
   - `qwen3:8b` (Q4_K_M) ocupa ~5,2 GB de VRAM + ~1–3 GB de KV cache (conforme `num_ctx`).
   - O Capataz executa até `MaxConcurrentVerifications = 3` (`dotnet build`/`dotnet test` consumindo ~1–2 GB de RAM cada) e calcula `AutoConcurrency` pela RAM livre (`ConcurrencyPerWorkerMb = 1536`).
   - Com GPU dedicada (≥ 8–12 GB VRAM), o impacto sobre CPU/RAM dos builds é baixo; se cair para CPU/RAM compartilhada, compete diretamente com builds e a latência de prompts de 5k–8k tokens degrada.
   - `OLLAMA_NUM_PARALLEL=1` (padrão) serializa requisições — aceitável para roteador/juiz/memória, mas gargala workers paralelos.
4. **Respeitar `ContextRouting`:** qualquer worker/profile baseado em `qwen3:8b` precisa de `MaxContextTokens` explícito (ex.: `16000`–`32000`) para que [ContextFit.cs](../src/Capataz.Core/Jobs/ContextFit.cs) o remova automaticamente em prompts/threads grandes.

### 1.3 Roadmap recomendado para `qwen3:8b`

- **Fase 1 (maior retorno, mínimo código):** criar um `OllamaClient` HTTP simples em `Capataz.Core` (`think: false`, `format` JSON Schema, `keep_alive: "5m"`, fallback seguro) e plugá-lo no **Roteador** (`Router:Provider` / `Router:Fallback`) e no **Juiz de desempate** (`RaceTieJudge`, habilitando `"qwen"` como 4ª família; opcionalmente fallback de `DiffCritic`).
- **Fase 2 (ganho qualitativo em background):** usar o mesmo cliente (opt-in) no [RepoMemoryConsolidator.cs](../src/Capataz.Core/Memory/RepoMemoryConsolidator.cs) para extrair lições de causa raiz após reparos/bloqueios do crítico e no [ConversationBuilder](../src/Capataz.Core/Jobs/Conversation.cs) quando o histórico ultrapassar `ContextMaxChars`.
- **Experimentos sem alterar código:** caso queira testar como worker ou explorer, registrar um agente CLI/ACP compatível com Ollama em `Capataz:AcpWorkers` ou `Capataz:Workers:<nome>:Command` e medir contra `dsh`/`codex` via `capataz paired`.

---

## Parte 2 — Como Atacar o Nervo: Reduzir os Gastos Altos com o Lead (46,5% do Custo)

### 2.1 Diagnóstico dos 3 motivos reais da sangria

1. **Motivo A — Planejar quando NÃO precisava (62% dos planos têm 1 subtarefa):**
   - No histórico real, **8 de 13 chamadas ao Lead (62%) geraram apenas 1 subtarefa** ([inventario_interno_decisoes_e_dados.md](../research_notes/Decis%C3%A3o%20algor%C3%ADtmica%20e%20economia%20de%20cota/inventario_interno_decisoes_e_dados.md#L243)).
   - Causa no código: `RouterOptions.PlanForCheapWorkers` é `true` por padrão com `PlanForWorkers = ["dsh"]` ([CapatazOptions.cs](../src/Capataz.Core/CapatazOptions.cs#L494-L497)), e `dsh` tem `NeedsPlan = true` ([WorkerCatalog.cs](../src/Capataz.Core/Workers/WorkerCatalog.cs#L61)). Assim, [ClaudeRouter.WithPlanForCheapWorker](../src/Capataz.Core/Jobs/ClaudeRouter.cs#L304-L319) força **toda mudança roteada para o `dsh`** a passar pelo Claude Sonnet Lead — pagando **~US\$ 0,25–0,40** de planejamento para gerar **1 única subtarefa de US\$ 0,034**.
2. **Motivo B — O Lead roda no Claude por padrão e todas as alavancas já codificadas vêm DESLIGADAS:**
   - `Lead:Provider` = `"claude"` (Sonnet, com `EscalationModel = "opus"`).
   - `Lead:PlanSkipSignals` = `false` ([CapatazOptions.cs](../src/Capataz.Core/CapatazOptions.cs#L922)).
   - `Lead:Primer` = `false` ([CapatazOptions.cs](../src/Capataz.Core/CapatazOptions.cs#L886)).
   - `Lead:Explorer` = `null` ([CapatazOptions.cs](../src/Capataz.Core/CapatazOptions.cs#L934)).
   - `Router:PlanTrialRate` = `0` ([CapatazOptions.cs](../src/Capataz.Core/CapatazOptions.cs#L504)).
   - `Router:PreferIdleSubscription` = `false` ([CapatazOptions.cs](../src/Capataz.Core/CapatazOptions.cs#L530)).
3. **Motivo C — Explosão quadrática de turnos de exploração + falta de cascata de provedor + conflito de cache no Primer:**
   - Cada turno extra de `Read`/`Grep`/`Glob` do Lead re-envia todo o histórico acumulado; o histórico registrou execuções de até **56 turnos / 250,8 s** (mediana 20,9 s, p90 205,6 s).
   - Mesmo se `Lead:Explorer` estiver ligado, [ClaudeLead.cs](../src/Capataz.Core/Jobs/ClaudeLead.cs#L97-L118) continua abrindo `MaxTurns = 15` com todas as ferramentas de leitura liberadas.
   - `ClaudeLeadOptions.ExcludeDynamicSections` (ou `LeadOptions.ExcludeDynamicSections`) vem `true` por padrão ([CapatazOptions.cs](../src/Capataz.Core/CapatazOptions.cs#L908)), mas segundo a pesquisa de campo ([reduzir_cota_lead.md](../research_notes/Cota%20do%20lead%20e%20velocidade%20do%20Capataz/reduzir_cota_lead.md#L17)), `--exclude-dynamic-system-prompt-sections` derrubou o cache em `--resume` (5/5 colapsos) — conflitando potencialmente com `Lead:Primer = true`.
   - Em [ModelPolicy.cs](../src/Capataz.Core/Jobs/ModelPolicy.cs#L90-L113), `Lead:Fallback` só é acionado quando o orçamento **recusa** o Claude (`BudgetAction.Refuse`), **nunca** quando um Lead barato (`dsh` ou `codex`) falha na tentativa 1 (`escalate` na tentativa 2 só troca modelo dentro do Claude).

---

### 2.2 Ações Imediatas (hoje, só `config.json` — zero código)

Ordenadas do maior para o menor corte imediato de custo/cota:

#### Alavanca 1 — Tirar o Lead do Claude (corta 100% da cota Claude do Lead)
O código já implementa `CodexLead` e `DshLead` ([ServiceCollectionExtensions.cs](../src/Capataz.Server/ServiceCollectionExtensions.cs#L345-L363)):
- **Opção 1A (custo marginal em US\$ = 0, usa assinatura Codex):**
  `"Lead": { "Provider": "codex", "Fallback": "claude" }` (opcionalmente `"CodexModel": "gpt-6-luna"` ou `"gpt-5.6-terra"`).
- **Opção 1B (pay-per-use 5–10x mais barato que Sonnet):**
  `"Lead": { "Provider": "dsh", "DshModel": "deepseek-v4-pro" }` (ou `"deepseek-flash"`, que fora do pico custa US\$ 0,15/0,60 por MTok com cache read a US\$ 0,003).
- **Opção 1C (continuar no Claude, mas 10–20x mais barato na tentativa 1):**
  `"Lead": { "Provider": "claude", "Model": "haiku", "EscalationModel": "sonnet", "Effort": "low" }`. Haiku 5.5 custa US\$ 0,10/0,50 por MTok (vs Sonnet US\$ 2/10) e só sobe para Sonnet se a 1ª tentativa falhar validação.

#### Alavanca 2 — Parar de chamar o Lead em tarefas pequenas de 1 subtarefa
- Ligar **`"Lead": { "PlanSkipSignals": true }`**: quando o prompt for curto (≤ 300 chars, ≤ 2 arquivos, sem palavras amplas), o repositório for conhecido (`KnownProjectMinJobs`: ≥ 5 jobs aprovados nos últimos 90 dias) e não pedir nova dependência, o Capataz **dispensa a regra `PlanForCheapWorkers`** e roda direto no `dsh` sem chamar o Lead ([ClaudeRouter.cs](../src/Capataz.Core/Jobs/ClaudeRouter.cs#L304-L311)). Se o run direto falhar, `EscalateSkipPlanFailures = true` já cria automaticamente um job planejado com o erro anterior!
- Para validar com segurança estatística antes de virar a chave, usar **`"Router": { "PlanTrialRate": 0.5 }`** e acompanhar em `capataz stats --advisor` (`direct+signals` vs `lead+signals`).
- Ligar **`"Router": { "PreferIdleSubscription": true }`**: quando a assinatura do `codex` tiver cota folgada (`UnderPace`), ele é escolhido antes do `dsh` — e como `codex` tem `NeedsPlan = false`, **vai direto sem chamar o Lead**, economizando tanto o Lead quanto dinheiro no `dsh`.

#### Alavanca 3 — Se mantiver Claude no Lead, cortar a cauda de turnos e writes de cache
- Reduzir **`"Lead": { "MaxTurns": 6 }`** (ou `8`): como `ReplanOnMaxTurns = true` já dispara o replanejamento sem tools usando o que o Lead leu até ali (`OutOfTurns = true`), isso corta a cauda cara de 15–56 turnos.
- Ligar **`"Lead": { "Primer": true, "ExcludeDynamicSections": false }`**: persiste o prefixo + `RepoMap` em uma sessão-primer por commit e faz `--resume --fork-session` (economia medida no próprio código em [LeadPrimers.cs](../src/Capataz.Core/Jobs/LeadPrimers.cs#L13): 49.056 tokens lidos do cache e só 22 escritos vs 25.487 escritos do zero).
- Testar **`"Lead": { "Explorer": "codex", "ExplorerTrialRate": 0.5 }`**: coloca o Codex (assinatura) para explorar em modo read-only antes do Lead e entrega o `ExplorerHandoff` ao Claude, medindo o ganho de custo/turnos no `capataz stats --advisor`.

#### Exemplos prontos de `config.json`

**Perfil A — Corte máximo de custo/cota Claude (Codex/DSH no Lead + SkipPlan + cota ociosa):**
```json
{
  "Capataz": {
    "Router": {
      "PreferIdleSubscription": true,
      "PlanTrialRate": 0.5
    },
    "Lead": {
      "Provider": "codex",
      "Fallback": "claude",
      "PlanSkipSignals": true,
      "KnownProjectMinJobs": 3
    }
  }
}
```
*(Se preferir economizar cota do Codex e pagar centavos em API, troque `"Provider": "codex"` por `"Provider": "dsh"` e `"DshModel": "deepseek-v4-pro"`.)*

**Perfil B — Manter Claude no Lead, mas estancar a sangria (Haiku/Sonnet + Explorer + Primer + Teto de turnos):**
```json
{
  "Capataz": {
    "Router": {
      "PreferIdleSubscription": true,
      "PlanTrialRate": 0.5
    },
    "Lead": {
      "Provider": "claude",
      "Model": "haiku",
      "EscalationModel": "sonnet",
      "Effort": "low",
      "MaxTurns": 6,
      "Primer": true,
      "ExcludeDynamicSections": false,
      "PlanSkipSignals": true,
      "Explorer": "codex",
      "ExplorerTrialRate": 0.5
    }
  }
}
```

---

### 2.3 Mudanças Estruturais de Código (próximo salto — corte de 70–90% mantendo qualidade alta)

Se você quiser modificar o Capataz para resolver o problema na raiz arquitetural:

1. **Cascata real de provedores no Lead ([ModelPolicy.cs](../src/Capataz.Core/Jobs/ModelPolicy.cs#L90-L113) + [JobRunner.cs](../src/Capataz.Core/Jobs/JobRunner.cs#L340-L430)):**
   - **Problema hoje:** `Lead:Fallback` só entra em campo se o orçamento bloquear o Claude (`BudgetAction.Refuse`). Se você configurar `Lead:Provider = "dsh"` ou `"codex"`, a tentativa 2 continua no mesmo provedor em vez de escalar para Claude Sonnet.
   - **Mudança:** adicionar `Lead:EscalationProvider` (ex.: `"claude"`): tentativa 1 roda em `dsh`/`codex`/`haiku`; só sobe para Claude Sonnet se a tentativa 1 falhar validação/timeout/max-turns **ou** quando o job já for uma escalação de falha direta (`job.PriorFailure != null`).
2. **Two-Stage verdadeiro: Explorer barato → Lead *single-shot* sem tools ([ClaudeLead.cs](../src/Capataz.Core/Jobs/ClaudeLead.cs) + [Scout.cs](../src/Capataz.Core/Jobs/Scout.cs)):**
   - **Problema hoje:** mesmo quando `Lead:Explorer` entrega `ExplorerHandoff`, o `ClaudeLead` mantém todas as tools de leitura abertas e `MaxTurns = 15`.
   - **Mudança:** enriquecer o `ExplorerHandoff` (ou anexar um *context pack* determinístico com as assinaturas/trechos dos `Files` apontados pelo Explorer) e, quando houver handoff completo na tentativa 1, rodar o `ClaudeLead` com **`--tools ""`** (1 único turno, sem loop agêntico) — caindo para o modo com tools apenas se a validação rejeitar o plano na tentativa 2. Isso elimina o crescimento quadrático de contexto e reduz um plano Sonnet de ~US\$ 0,25–0,40 para algo na faixa de ~US\$ 0,02–0,05.
3. **Eliminar o Claude Lead para o caso "1 subtarefa no `dsh`" (`PlanForCheapWorkers`):**
   - **Problema hoje:** 62% dos planos viram 1 subtarefa porque `PlanForCheapWorkers` usa um planejador caro (Claude Sonnet) apenas para detalhar arquivos e critério de aceite para o `dsh`.
   - **Mudança:** para prompts que caem apenas na regra `PlanForCheapWorkers` (sem sinal de múltiplas subtarefas independentes), trocar a ida ao `ClaudeLead` por: (a) execução direta quando `PlanSkipSignals` disparar, ou (b) um *brief/scout* barato (`codex` read-only ou `dsh` em 1 passo) antes de rodar o `dsh` direto.
4. **Corrigir o conflito `Primer` × `ExcludeDynamicSections` em [ClaudeLead.cs](../src/Capataz.Core/Jobs/ClaudeLead.cs#L109):**
   - Ao usar `Primer = true`, evitar `--exclude-dynamic-system-prompt-sections` (ou torná-lo `false` por padrão quando `Primer` estiver ativo) para prevenir o colapso de cache no `--resume --fork-session` documentado na issue `#78720`.
5. **Medição objetiva antes de fixar defaults (`capataz paired` + `capataz stats`):**
   - Gerar um conjunto pareado real com `capataz paired init <arquivo.json>` (usando seus jobs reais já aprovados no histórico) e rodar `capataz paired run` comparando os braços:
     - `claude` lead (`sonnet`/`low`) — baseline;
     - `codex` lead;
     - `dsh` lead (`deepseek-v4-pro`);
     - `direct` (`skipPlan: true`) no `dsh` e no `codex`.
   - Comparar **taxa de aprovação (com intervalo de Wilson), custo total (incluindo reparos) e tempo de parede** via `capataz paired report` e `capataz stats --advisor`.

---

## Checklist Prático de Execução

1. **Hoje (5 min):** aplicar o **Perfil A** ou **Perfil B** em `%LOCALAPPDATA%\Capataz\config.json` e acompanhar `capataz stats` / `capataz stats --advisor`.
2. **Em seguida (validação empírica):** rodar `capataz paired init` + `capataz paired run` nos repositórios reais para validar `codex` / `dsh` como Lead e o impacto de `PlanSkipSignals`.
3. **Evolução de código (se os números confirmarem):**
   - Implementar `Lead:EscalationProvider` + Two-Stage `--tools ""` no `ClaudeLead` (maior alavanca de custo/qualidade do Lead).
   - Implementar `OllamaClient` HTTP (`think: false`, `format: schema`) para `qwen3:8b` no **Roteador** (economia de ~43% das chamadas Claude) e no **`RaceTieJudge`** (4ª família local).
