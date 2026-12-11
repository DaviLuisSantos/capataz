# Roteamento de IA por Provider, Modelo, Esforço, Ação e Cota Atual

Data: 11/12/2026

> Síntese técnica sobre o estado da arte em roteamento multi-provedor de IA (2025–2026), conectando literatura empírica, padrões de gateways de produção e a realidade operacional do Capataz.

---

## Resumo Executivo

Em produção e em agentes de código multi-turno, o roteamento moderno deixou de ser um classificador binário de prompt (*"fácil → modelo barato, difícil → modelo forte"*) e passou a ser modelado como um **problema de alocação online sob restrições** (*Constrained Contextual Bandits* / Control Plane).

A unidade real de decisão não é mais apenas o `modelo`, mas a tupla:

$$u = (\text{provider},\ \text{modelo},\ \text{esforço})$$

escolhida dinamicamente em função do contexto:

$$x = (\text{ação},\ \text{cota atual},\ \text{saúde do provedor},\ \text{afinidade de sessão/cache})$$

Os principais achados desta pesquisa convergem em cinco pontos:
1. **Ação manda mais do que classificação textual de dificuldade:** estudos recentes (*LLMRouterBench*, *TwinRouterBench*, *SWE-Router*, *Scrouting*) mostram que roteadores aprendidos sobre texto puro atingem um platô rápido e, em código, raramente aumentam a acurácia final sozinhos — o ganho real vem de rotear por **ação/estágio do pipeline**, usar exploração barata (*scout* com handoff estruturado) e escalar por sinais pós-início.
2. **Esforço (`effort` / `reasoning_effort` / `thinking_budget`) é a principal alavanca intra-modelo:** ajustar o orçamento de raciocínio economiza tokens faturados na tarifa de saída sem quebrar continuidade de ferramentas ou identidade do modelo, desde que não oscile a cada turno (o que invalida o Prompt Cache).
3. **Provider e Cota Atual exigem tratamento distinto entre Assinatura e Pay-per-use:** cota de assinatura em janela rolante é **recurso perecível** (o que sobra no reset é perdido), enquanto API pay-per-use consome saldo financeiro real. Ambos exigem **reserva prévia + reconciliação** e **burn-rate pacing** com **preço-sombra ($\lambda_p$)**.
4. **Taxonomia estrita de falhas e circuito fechado:** erros de cota/saldo (`429`, `402`, `billing_error`, `account_on_hold`) devem alimentar a saúde do provedor e disparar **failover**, nunca acionar reparo de código nem re-elegibilizar um circuito aberto quando a lista esvazia.
5. **Simplicidade mensurável vence complexidade prematura:** para volumes na casa de centenas a poucos milhares de tarefas por mês, política determinística por ação + pontuação Lagrangiana de cota + bandit simples com decaimento empata ou supera roteadores neurais pesados.

---

## 1. As 5 Dimensões do Roteamento

### 1.1 Ação (Tipo de tarefa e estágio do pipeline)

Prever se um prompt arbitrário vai passar ou falhar antes da execução é ruidoso. Em contrapartida, saber **qual ação** o orquestrador está executando agora é um sinal determinístico, sem custo de inferência e altamente preditivo do risco, do uso de ferramentas e do impacto de erro.

| Ação / Estágio | Perfil de risco e contexto | Prioridade de roteamento |
|---|---|---|
| **Triage / Router** | Classificação JSON curta, sem tools | Latência mínima (<1s), custo zero/mínimo (modelo local ou flash/mini) |
| **Scout (Exploração)** | Read-only, leitura ampla de repositório | Janela de contexto grande, baixo custo, boa síntese de handoff |
| **Answer (Resposta direta)** | Consulta sem escrita no repositório | Custo mínimo compatível com a profundidade pedida |
| **Plan / Lead (Planejamento)** | Poucas chamadas, alto impacto em cascata | Qualidade de raciocínio, aderência a restrições, esforço médio/alto |
| **Direct / Subtask (Execução)** | Multi-turno com tools e edição de código | Confiabilidade em tool-calling, estabilidade de prompt cache, custo sustentável |
| **Review / Critic (Revisão)** | Read-only sobre diff isolado (contexto limpo) | **Família de modelo distinta** do autor (reduz viés de auto-preferência e correlação de erros) |
| **Repair (Debug pós-falha)** | Acionado após falha real de build/teste | Escalonamento progressivo (`effort` ↑ → `model` ↑ → outra `ModelFamily`) |

> **Regra de ouro:** roteie primeiro por **ação** (regras claras de piso de qualidade, ferramentas exigidas e proteção de cota) e só aplique otimização por custo/histórico **dentro** dos candidatos válidos para aquela ação.

---

### 1.2 Esforço (`effort` / `reasoning_effort` / `thinking_budget`)

Modelos híbridos de raciocínio faturam tokens ocultos de cadeia de pensamento na tarifa cheia de saída (e consomem janela de contexto e cota de assinatura). Controlar explicitamente o esforço permite modular custo e latência **sem trocar de modelo nem de provider**.

#### Matriz comparativa entre provedores

| Provedor | Parâmetro principal | Tipo de controle | Valores / Faixas comuns |
|---|---|---|---|
| **OpenAI** | `reasoning_effort` (Chat Completions) / `reasoning.effort` (Responses API) | Faixa qualitativa | `none`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max` |
| **Anthropic** | `effort` ou `thinking: { type: "enabled", budget_tokens: N }` | Faixa qualitativa ou orçamento explícito de tokens | `low`, `medium`, `high`, `xhigh`, `max` ou inteiro (`1024+`) |
| **Google Gemini** | `thinking_config.thinking_level` (`GenerateContentConfig`) | Nível qualitativo de deliberação | `minimal`, `low`, `medium`, `high` |

#### Diretrizes operacionais para roteamento de esforço
1. **Nunca usar `high`/`max` como padrão global:** reservar para `Plan`, `Repair` após falha real e auditorias críticas.
2. **Escalonar esforço antes de trocar de família:** em `Direct`/`Subtask`/`Repair`, subir `low → medium → high` dentro do mesmo modelo preserva contexto e comportamento de tool-use melhor do que saltar aleatoriamente entre provedores.
3. **Preservar o Prompt Cache:** na Anthropic, alterar `effort`, a configuração de `thinking` ou a lista de ferramentas **invalida o prefixo de cache** a partir daquele ponto. Em sessões multi-turno (`--resume`), defina o esforço por *fase* ou tentativa, evitando alternar o nível de esforço turno a turno dentro da mesma sessão.
4. **Registrar tokens de raciocínio separadamente:** tokens de `reasoning` devem compor o cálculo real de custo e consumo de janela de cota.

---

### 1.3 Modelo (Capacidade, família e não-estacionariedade)

O modelo define a fronteira **Qualidade × Custo × Janela de Contexto × Confiabilidade em Ferramentas**:

- **Separar modelo lógico de provider físico:** um mesmo modelo (ou equivalente de mesma família) pode estar disponível em assinatura CLI, API direta, agregador ou host local.
- **Diversidade de família reduz erros correlacionados:** corridas paralelas (`--race`) e revisores (`DiffCritic`) ganham mais quando combinam famílias disjuntas (ex.: `anthropic`, `openai`, `google`, `deepseek`) do que quando repetem amostras do mesmo modelo.
- **Não-estacionariedade:** provedores ajustam pesos, limites e preços sem aviso prévio. Histórico de qualidade por `(modelo, ação, repositório)` deve usar **decaimento temporal** (ex.: decaimento exponencial ou janela deslizante curta) e **piso mínimo de exploração**, evitando "espirais de banimento" em que um modelo fica bloqueado por 30 dias devido a uma sequência temporária de falhas de infraestrutura.

---

### 1.4 Provider (Infraestrutura, billing, saúde e cache)

O provider determina o modelo de cobrança, a confiabilidade operacional e a política de cache.

#### Dois regimes econômicos opostos
1. **Assinatura / Cota em janela rolante** (ex.: Claude Code, Codex, Antigravity):
   - Custo marginal monetário é **US$ 0** até o limite da janela (ex.: 5 horas / diária / semanal).
   - **Cota não utilizada até o reset é perdida** — trata-se de um recurso perecível. Sob cota ociosa, o roteador deve *atrair* carga para a assinatura.
2. **Pay-per-use / Saldo** (ex.: DeepSeek, Gemini API, Copilot, OpenRouter):
   - Cada token custa dinheiro real, sujeito a multiplicadores de horário de pico e teto mensal.
   - Se um worker barato exige planejamento prévio de um Lead caro (`NeedsPlan = true`), o **custo total induzido** (`worker + lead`) frequentemente supera o de um worker de assinatura capaz de executar direto (`NeedsPlan = false`).

#### Taxonomia estrita de falhas e Circuit Breaker
- **Throttle transitório (`429` com `retry-after`, `rate_limit`):** backoff curto e redistribuição temporária; não invalida o provedor para toda a semana.
- **Exaustão real / bloqueio financeiro (`402`, `billing_error`, `account_on_hold`, `429` sem `retry-after`, `AGY_ERROR` com `Resets in ...`):** abrir circuito **até o instante real de reset** (`ResetsAt`), sem truncar resets longos (ex.: 123h) para janelas curtas fixas (ex.: 5h).
- **Falha de infraestrutura (`5xx`, timeout, TTFT anômalo):** circuit breaker com janela deslizante e sondagem *half-open* (canário) antes de reabrir o tráfego.
- **Regra inegociável:** erro de provedor/cota/configuração **nunca** deve ser classificado como erro de código nem enviado ao motor de reparo.

#### Afinidade de sessão e Prompt Cache
- Leituras de cache na Anthropic chegam a `0.1x` do custo de entrada (e na Anthropic não consomem ITPM); escritas custam `1.25x`. Na OpenAI, leituras cacheadas também reduzem custo, embora contem no TPM.
- Trocar de conta/provider no meio de uma sessão multi-turno (`--resume`) destrói o prefixo cacheado e força reescrita a `1.25x`. Por isso, o roteador deve aplicar **bônus de afinidade de cache** para evitar *flapping* entre provedores saudáveis.

---

### 1.5 Cota Atual (Quota-Aware Routing + Pacing + Preço-Sombra)

Contar apenas "requisições por minuto" falha em LLMs porque uma chamada varia de 50 tokens a 200.000 tokens. O controle de cota em produção combina três mecanismos:

1. **Monitoramento multidimensional:**
   - APIs: **RPM**, **TPM**, **RPD** e saldo/teto mensal.
   - Assinaturas: percentual usado $u_p \in [0, 100]$ por janela (`5h`, `7d`, `scope`), fração de tempo decorrido $t_p \in [0, 1]$ e data exata de `ResetsAt`.
2. **Reserva prévia + reconciliação (Anti-estampida):**
   - Ao despachar workers em paralelo (ondas ou `--race`), o roteador **reserva** uma estimativa conservadora de custo/pontos de janela antes da execução para impedir que $N$ tarefas simultâneas passem no mesmo saldo restante.
   - Ao concluir, libera a reserva e reconcilia com os 4 buckets reais: `Input` (não-cacheado), `CacheWrite`, `CacheRead` e `Output + Reasoning`.
3. **Burn-Rate Pacing (Ritmo de queima):**
   - O ritmo relativo da janela é dado por:
     $$\text{pace}_p = \frac{u_p}{\max(100 \cdot t_p,\ \epsilon)}$$
   - **Sub-ritmo ($\text{pace}_p < 0.85$ e $u_p < 100\cdot t_p - \text{IdleMargin}$):** há cota ociosa perecível → reduzir o preço-sombra $\lambda_p$ para aproveitar a janela.
   - **Sobre-ritmo ($\text{pace}_p > 1.25$ ou uso acima da curva segura):** risco de exaustão precoce → elevar $\lambda_p$ exponencialmente para desviar ações simples (`Triage`, `Scout`, `Answer`, `Direct`) e preservar cota para ações críticas (`Plan`, `Repair`).

---

## 2. Arquitetura de Decisão em 5 Camadas

```text
[ Entrada: Ação + Prompt/Contexto + Sessão Anterior + Restrições ]
                                │
                                ▼
  1. HARD ELIGIBILITY GATES (Eliminatório — nunca flexibilizar)
     • Worker registrado, habilitado e com executável/API key presente
     • Saldo > 0 (quando Money) e janela de contexto >= tokens estimados
     • Circuito NÃO aberto (CircuitOpen / QuotaExhausted até ResetsAt real)
                                │
                                ▼
  2. POLÍTICA BASE POR AÇÃO (Action → Esforço inicial + Requisitos)
     • Define esforço padrão, piso de qualidade, proteção de cota e
       restrição de família (ex.: Review exige família != autor)
                                │
                                ▼
  3. PONTUAÇÃO MULTI-OBJETIVO COM PREÇO-SOMBRA DE COTA
     • Expande candidatos válidos u = (provider, modelo, esforço)
     • Calcula Score(a, u) unificando qualidade, λ_p * custo, cache e latência
                                │
                                ▼
  4. RESERVA DE COTA + EXECUÇÃO (com Afinidade de Sessão)
     • Registra reserva prévia em IQuotaReservations (USD ou pontos 5h/7d)
     • Executa com parsing em tempo real de eventos de cota/heartbeat
                                │
                                ▼
  5. RECONCILIAÇÃO + CIRCUIT BREAKER + ESCALONAMENTO POR TRAJETÓRIA
     • Erro de infra/cota  -> atualiza saúde/ResetsAt + FAILOVER
     • Erro de build/teste -> trilha de Repair (sobe esforço → modelo → família)
     • Fim da tentativa    -> libera reserva, reconcilia 4 buckets e grava propensidades
```

---

## 3. Formulação Matemática (Relaxação Lagrangiana)

Inspirada em *Contextual Bandits with Knapsacks* e no padrão *ParetoBandit*, a restrição global de orçamento/cota é trazida para o objetivo por meio de um multiplicador Lagrangiano $\lambda_p$ (**preço-sombra** da cota do provider $p$).

Para cada candidato elegível $u = (p, m, e)$ e ação $a$:

$$\text{Score}(a, u) = \hat{Q}(a, m, e) - \lambda_p(u_p, t_p)\cdot \hat{C}(a, u) + \beta_{\text{cache}}\cdot \mathbb{I}_{\text{cache\_hit}}(p, m, e) - \gamma_{\text{lat}}(a)\cdot \hat{L}(u)$$

Onde:
- **$\hat{Q}(a, m, e) \in [0, 1]$:** qualidade esperada do par `(modelo, esforço)` na ação `a` (prior inicial calibrado + atualização bayesiana/exponencial com decaimento temporal).
- **$\hat{C}(a, u)$:** custo efetivo normalizado da chamada:
  $$\hat{C}(a, u) = \left(C_{\text{base}}(p, m) \cdot M_{\text{effort}}(e) \cdot M_{\text{pico}}(p, t)\right) + C_{\text{lead\_induzido}}(p, a)$$
  incluindo o multiplicador de esforço $M_{\text{effort}}(e)$ e o custo induzido quando `NeedsPlan = true` exige acionar um `Lead` separado.
- **$\lambda_p(u_p, t_p) \ge 0$:** preço-sombra dinâmico do provider $p$:
  - Baixo ($\approx 0.05\text{–}0.20$) quando a assinatura está ociosa (*UnderPace*).
  - Moderado ($\approx 0.50$) em ritmo nominal.
  - Crescimento exponencial sob pressão de janela/orçamento, com bloqueio suave para ações não-protegidas acima do teto de reserva crítica (ex.: $\ge 92\%$), reservando os últimos pontos percentuais para `Plan` e `Repair`.
- **$\beta_{\text{cache}} \cdot \mathbb{I}_{\text{cache\_hit}}(p, m, e)$:** bônus de continuidade quando `(provider, modelo, esforço)` mantém o prefixo de cache da sessão ativa (anulado se o provider entrar em zona crítica de cota).
- **$\gamma_{\text{lat}}(a) \cdot \hat{L}(u)$:** penalidade de latência ponderada pela sensibilidade da ação (`alta` em `Triage`/`Answer`, `baixa` em `Plan`/`Repair`).

---

## 4. Tabela de Referência: Ação × Esforço × Escalonamento × Pressão de Cota

| Ação | Esforço inicial | Escalonamento em falha real de tarefa | Comportamento sob pressão de cota ($\lambda_p$ alto) |
|---|---|---|---|
| **Triage / Router** | `none` / `minimal` | Local (`qwen3:8b`) → Flash/Mini → `RuleAdvisor` | **Nunca** usa assinatura premium |
| **Scout (Leitura)** | `low` | Mesmo modelo com `medium` | Migra cedo para modelo barato de contexto longo |
| **Answer** | `low` (ou `medium` se técnica) | Sobe para `medium` | Prefere assinatura ociosa ou pay-per-use barato |
| **Direct / Subtask** | `low` ou `medium` | 1) Sobe `effort` → 2) Sobe `model` → 3) Failover/família | Reduz `medium → low` antes de trocar modelo/provider |
| **Plan / Lead** | `medium` / `high` | Escala modelo (`sonnet → opus`) ou `EscalationProvider` | **Protegido:** preserva reserva crítica até 92–95% |
| **Review / Critic** | `medium` | — | Escolhe 2ª família disjunta com menor $\lambda_p$ |
| **Repair** | Tent. 1: `medium` / Tent. 2+: `high` | Após tent. 1 ou erro estrutural, troca `ModelFamily` | **Protegido:** evita escalar erro barato para intervenção humana |

---

## 5. Armadilhas Clássicas (Anti-Patterns)

1. **Múltiplos ordenadores descoordenados:** quando o roteador inicial, o `ModelPolicy`, o failover e o reparo usam critérios conflitantes (ex.: apenas `CostRank` no failover), decisões anteriores são desfeitas de forma incoerente e provedores inadequados furam a fila.
2. **Re-elegibilizar circuito aberto:** devolver workers com `CircuitOpen` apenas porque a lista de elegíveis ficou vazia provoca tempestades de falha repetida. O comportamento correto quando nenhum saudável resta é aplicar **backpressure** (fila até o próximo `ResetsAt`) ou retornar `no_available_worker`.
3. **Mascarar falha de cota/provedor como falha de código:** prefixos genéricos (como `worker_denied:`) que interceptam `402`/`429`/`quota` antes da classificação de infra desviam falhas de provedor para o motor de reparo.
4. **Routing Collapse e banimento permanente sem decaimento:** sem decaimento temporal nem piso mínimo de exploração, uma janela ruim bane um worker por semanas ou faz o roteador colapsar sempre para o arm mais caro.
5. **Avaliar troca de modelo/roteamento via replay estático (*Replay Gap*):** em agentes multi-turno, bifurcar logs gravados reescreve 61% a 94% das ações seguintes. Toda política nova precisa registrar **propensidades** online (para avaliação *off-policy* de single-shot) e ser validada em **golden set ao vivo** em worktrees limpos.
6. **Roteador neural pesado prematuro:** encoders grandes treinados para classificar prompts exigem alto volume de dados contrafactuais e envelhecem sempre que um modelo novo é lançado.

---

## 6. Referências e Base no Repositório

### Literatura e benchmarks citados
- **LLMRouterBench** (`arXiv:2601.07206`) — platô de acurácia e análise de roteadores em tarefas gerais e de código.
- **TwinRouterBench** (`arXiv:2605.18859`) — custo do erro de roteamento em trajetórias SWE multi-turno.
- **SWE-Router** (`arXiv:2607.00053`) — decisão condicionada em trajetória parcial após turnos exploratórios.
- **Scrouting** (`arXiv:2608.04804`) — ganho do handoff estruturado de um scout barato vs roteamento puro.
- **ParetoBandit** (`arXiv:2604.00136`) — LinUCB com pacer de orçamento, custo-sombra e esquecimento geométrico.
- **RouteLLM** (`LMSYS`, 2024) e **The Replay Gap** (`arXiv:2608.08239`) — economia em pares forte/fraco e invalidade do replay estático multi-turno.
- **Documentação oficial dos provedores:** OpenAI (`reasoning_effort`), Anthropic (`effort`, `thinking.budget_tokens`, Prompt Caching e Rate Limits), Google Gemini (`thinking_level`).

### Documentos relacionados neste repositório
- [Orquestrador e roteador de IAs.md](./Orquestrador%20e%20roteador%20de%20IAs.md)
- [Análise do fluxo de decisão e ordem de provedores.md](./Análise%20do%20fluxo%20de%20decisão%20e%20ordem%20de%20provedores.md)
- [Especificação Técnica e Plano de Implementação (Roteamento Multidimensional)](../docs/roteamento-multidimensional-spec.md)
