# Roteamento de LLMs / modelos (estado da arte, dez/2026) com foco em agentes de código

Nota de método: números abaixo vêm dos abstracts/páginas lidos; muitos são preprints (IDs arXiv 26xx) não replicados. Onde fontes divergem, está marcado. Chat/QA = benchmarks tipo MT-Bench/MMLU/RouterBench; Código/agentes = SWE-bench e afins.

## 1. Famílias de roteamento e comparação em benchmarks

### Takeaway
Há seis famílias (por dificuldade, por preferência, por clustering/kNN, RL/bandits, por incerteza, cascatas), mas em benchmarks de chat/QA os routers aprendidos convergem para um "platô": kNN simples empata com os sofisticados e todos ficam 10-30 pp abaixo do oráculo. Em agentes de código, o ganho real é de custo (não de acurácia), e vem de roteamento por trajetória parcial / cascata, não de classificar o prompt.

### Cited Findings
- Taxonomia de survey (2026): difficulty-aware (EmbedLLM, RouterDC, GraphRouter, IRT-Router), preference-aligned (RouteLLM, Arch-Router, Eagle), clustering (UniRoute, Avengers), RL/bandits (Router-R1, MixLLM, PILOT), uncertainty-based (probes/entropia semântica funcionam melhor que confiança autorrelatada), cascatas (FrugalGPT, AutoMix, Self-REF). Eixos de design: quando (pré/pós-geração/multi-estágio), que sinais (query, metadados do modelo, resposta, feedback), como (heurística, supervisionado, bandit, RL). Sistemas práticos costumam ser composicionais. — [Survey 2603.04445](https://arxiv.org/html/2603.04445)
- Avaliação não padronizada; AUC pode refletir a força do modelo grande, não a habilidade do router; "routing collapse" (routers de score escalar escolhem o modelo caro quando o orçamento sobe); prefixos adversariais podem redirecionar para modelos caros; routers com pool fixo ficam obsoletos quando provedores atualizam modelos. — [Survey 2603.04445](https://arxiv.org/html/2603.04445)
- Números reportados pelos próprios autores (chat/QA): RouteLLM recupera 50% do gap de qualidade com 13,4% das queries no GPT-4; BEST-Route -1,59% de qualidade com -60% de custo; MixLLM 97,25% da qualidade do GPT-4 a 24,18% do custo; PILOT 93% a 25%; HybridLLM <=1% de queda a 20% de vantagem de custo, ~4% a 40%. — [Survey 2603.04445](https://arxiv.org/html/2603.04445)
- RouteLLM (LMSYS, 2024): 4 routers (similarity-weighted Elo, matrix factorization, BERT, LLM causal) treinados em preferências do Chatbot Arena. GPT-4 Turbo vs Mixtral 8x7B: >85% de redução de custo no MT-Bench mantendo 95% do GPT-4 (45% no MMLU, 35% no GSM8K). O paper (ICLR 2025) é mais conservador: "mais de 2x". Tabela do blog: MF com Arena+LLM-judge precisa de 14% de chamadas ao GPT-4 para 95% (~75% mais barato que aleatório); só Arena = 26% (~48%). — [LMSYS blog](https://www.lmsys.org/blog/2024-07-01-routellm); [arXiv 2406.18665](https://arxiv.org/html/2406.18665v4)
- Divergência: um terceiro paper (2611.15911) calcula multiplicadores de custo do RouteLLM de ~3,66x (MT-Bench), 1,49x (GSM8K), 1,41x (MMLU), ou seja ~73% e não 85% no MT-Bench; não verifiquei o cálculo. — [arXiv 2611.15911](https://arxiv.org/pdf/2611.15911)
- RouterBench (2024): framework + 405k+ resultados pré-computados de 11 LLMs em 7 tarefas, permite avaliar routers sem inferência. — [RouterBench](https://arxiv.org/abs/2403.12031)
- "Routing plateau" (2026): em 21 métodos x 5 benchmarks, os 5 melhores diferem 0,22 pp; kNN fica entre os 2 primeiros em todos os 5 (76,95% vs 77,01% do melhor, Zooter); melhores routers ficam 10-30 pp abaixo do oráculo; em queries difíceis routers erram 5,3-12,1x mais; com 300K queries, encoder maior e fine-tuning ponta a ponta o ganho é só +1,24 pp médio. Explicação: gargalo de "predição de correção" (aprendem quais modelos são bons em geral, não quais acertam *esta* query); sugerem entradas mais ricas como trajetórias parciais de saída. — [arXiv 2606.07587](https://arxiv.org/html/2606.07587)
- LLMRouterBench (2026; 391k instâncias, 21 datasets, 33 modelos): melhores routers ganham até +4% de acurácia vs Best Single ou cortam até 31,7% do custo igualando-o; vários (HybridLLM, FrugalGPT binários) não superam Best Single; OpenRouter ficou -24,7% vs Best Single; trocar o embedding por um minúsculo (MiniLM 22,7M) não muda o resultado; métodos líderes parecem capturar só estrutura grossa de domínio (matemática vs código); retornos decrescentes ao aumentar o pool; top-k por acurácia média bate seleção aleatória; latência varia muito a custo parecido (Qwen3-Thinking 262 s vs GLM-4.6 32 s). — [LLMRouterBench](https://arxiv.org/html/2601.07206)
- AutoMix (NeurIPS 2024, cascata com autoverificação + roteador POMDP): ">50% de redução de custo para desempenho comparável"; supera FrugalGPT e HybridLLM em tarefas de raciocínio sobre contexto (benchmarks dos autores). — [AutoMix](https://arxiv.org/pdf/2310.12963)
- Arch-Router (Katanemo, 1.5B, base Qwen2.5): mapeia a query a uma política escrita em linguagem natural (domínio + ação) que aponta o modelo; adicionar modelos/rotas sem retreino; autores afirmam +7,71% sobre LLMs proprietários (não verificado); limitação: políticas ambíguas/sobrepostas degradam o roteamento. — [Arch-Router](https://arxiv.org/html/2506.16655v1)
- RouterArena (plataforma aberta com leaderboard; métricas de acurácia, custo, otimalidade de roteamento e latência). Não consegui números de resultados. — [RouterArena](https://arxiv.org/abs/2510.00202)

### Inferences
- Para um router de 3-6 modelos/CLIs, a escolha entre classificadores sofisticados importa pouco; o que importa é qualidade dos rótulos de sucesso e custo/quota reais.
- Números "85% de economia" são de par forte/fraco com gap enorme e benchmark de chat; não extrapolar para pools de modelos de fronteira próximos entre si.

### Gaps
- Números por router do RouterArena, e resultados de FrugalGPT original (não buscados). Não li o paper RouterEval.

## 2. Sinais úteis, dados de treino e generalização

### Takeaway
Sinais só do prompt (embedding, domínio, comprimento) dão pouco além de "qual modelo é bom em geral"; sinais pós-início (trajetória parcial, resultado de testes/verificador, incerteza por probe) agregam mais. Routers de preferência precisam de aumento de dados e falham fora da distribuição.

### Cited Findings
- RouteLLM: sem aumento, routers ficam ~aleatórios no MMLU (OOD); com ~1.500 amostras com gabarito (<2% do treino) o router LLM causal chega a 95% do GPT-4 com 54% de chamadas (~14% mais barato que aleatório). Generalizou sem retreino para Claude 3 Opus / Llama 3 8B no MT-Bench. Só roteamento de 2 modelos foi testado. — [LMSYS blog](https://www.lmsys.org/blog/2024-07-01-routellm)
- Generalização a modelos novos sem retreino: GraphRouter, ICL-Router, UniRoute, CRE-Router; EmbedLLM exige retreino; Router-R1/SCOPE usam descritores/fingerprints; Eagle é training-free; PORT calibra pesos com fatia inicial do stream; há aprendizado de logs observacionais (só o modelo implantado respondeu) com correção causal. — [Survey 2603.04445](https://arxiv.org/html/2603.04445)
- Probes e estimativas por probabilidade funcionam melhor que confiança autorrelatada; autoverificação é ruidosa mas útil como sinal de roteamento (AutoMix). — [Survey](https://arxiv.org/html/2603.04445); [AutoMix](https://arxiv.org/pdf/2310.12963)
- Em agentes de código, um modelo de fronteira (Claude Opus 4.6) usado como LLM-router sinalizou "high" em só 7 de 147 passos SWE-bench que precisavam do tier topo (~4,8%); 0/40 trajetórias passaram. — [TwinRouterBench 2605.18859](https://arxiv.org/html/2605.18859)
- Router treinado nesse benchmark: embedding congelado bge-small + metadados (nº de mensagens, presença de tool-call, nº de mensagens de tool, tamanho, indicadores código/pergunta) + regressão logística multinomial; rótulos verificados por execução (cascata de 3 modelos recuperou 28/33 rótulos "rebaixáveis" vs 15/33 com sonda única). — [TwinRouterBench](https://arxiv.org/html/2605.18859)
- Triage (SWE-bench Lite, 300 tarefas, tiers tipo Haiku/Sonnet/Opus): usa métricas de "code health" para escolher o tier; deriva duas condições de custo-efetividade, com efeito mínimo p>=0,56 para as métricas distinguirem o tier necessário. Abstract, sem resultados finais lidos. — [Triage 2604.07494](https://arxiv.org/abs/2604.07494)
- SWE-Router: modelo barato roda alguns turnos exploratórios; "value head" lê a trajetória parcial e decide continuar/escalar; prova que condicionar na trajetória parcial nunca piora e melhora estritamente quando a exploração é informativa. Abstract sem números. — [SWE-Router 2607.00053](https://arxiv.org/abs/2607.00053)
- SuperScout/"Scrouting": um searcher 7B explora o repo e entrega handoff estruturado (reproduções validadas em sandbox); router usa hidden states + tarefa para escolher entre 4 fixers de fronteira, sem retreino ao adicionar fixer. SWE-bench Pro (266 tarefas Python): 159 resolvidas vs 158 do melhor modelo único, custo por solução ~1/5; porém o ablation "sempre o fixer mais barato + handoff" empatou, ou seja o handoff, não o roteamento, gerou quase todo o ganho. Searcher <0,5 centavo de GPU/tarefa. — [Scrouting 2608.04804](https://arxiv.org/abs/2608.04804)
- Snippet de busca (não confirmado no corpo): replay de routers aprendidos em SWE-bench Verified/Multilingual/Pro não superou "sempre o modelo mais forte" em acurácia. — resultado de busca sobre [2608.04804](https://arxiv.org/pdf/2608.04804)

### Inferences
- Para o Capataz: rótulos devem vir de verificação executável (testes passaram, lint, diff aceito), não de LLM-juiz de prompt; usar o histórico do próprio Capataz (task type x agente x resultado) como "dataset de preferência".
- Um LLM de fronteira como roteador de passos é pouco confiável; preferir classificador barato + sinais de execução.

### Gaps
- Quantos exemplos rotulados um router de código precisa: nenhum paper lido deu uma curva clara (TwinRouterBench tem 970 linhas estáticas; não vi análise de tamanho de amostra).

## 3. Roteadores comerciais/abertos

### Takeaway
Os comerciais atuais combinam classificação de tarefa + sinais de mercado/preço; a evidência independente (LLMRouterBench) é desfavorável ao OpenRouter Auto antigo. LiteLLM é roteamento de infraestrutura (carga, latência, custo), não de qualidade.

### Cited Findings
- OpenRouter Auto original era movido pelo NotDiamond e está sendo descontinuado. O novo Auto: classificador leve em ~30 tipos de tarefa; ranqueia modelos pela participação de gasto real dos últimos 7 dias; `cost_tier` (low a max); fallbacks por uso; sticky em conversas multi-turn (session_id/fingerprint). Números do próprio blog (>55T tokens/semana): MMLU-Pro 85,2% vs 86,6% do antigo a ~$141 vs ~$393; no tier max, SWE-Atlas QnA 60,7% vs 2,4%. Limitações: formato messages, não combina com outro router. — [OpenRouter blog](https://openrouter.ai/blog/announcements/introducing-the-new-auto-router/); [docs](https://openrouter.ai/docs/guides/features/routers/auto-router)
- Crítica de terceiro (vendor concorrente, fonte parcial): o Auto otimiza qualidade e não conhece suas restrições de custo. — [Morph](https://morphllm.com/openrouter-alternative)
- LiteLLM Router: estratégias de latência (menor TTFT recente), custo (tabela de preços interna; uma fonte diz exigir Redis), usage-based v2 (menor TPM abaixo dos limites; uma fonte alerta overhead de Redis), simple-shuffle/weighted; uma estratégia primária por grupo de modelos, sem combinação nativa; fontes divergem sobre o padrão. Existe um "complexity router" no código, sem documentação encontrada. — [LiteLLM docs](https://docs.litellm.ai/docs/routing); [strategies](https://docs.litellm.ai/docs/router/learn/strategies)
- RouteLLM igualou Martian e Unify no MT-Bench sendo >40% mais barato (comparação do próprio LMSYS, só MT-Bench). — [LMSYS blog](https://www.lmsys.org/blog/2024-07-01-routellm)
- NVIDIA Switchyard "stage router": envia turnos do agente para modelo capaz ou barato com base em sinais de progresso, resultados de tools e classificador LLM opcional; limiares calibrados no SWE-Bench Pro (docs de vendor). — [Switchyard docs](https://docs.nvidia.com/nemo/switchyard/routing/stage-router-routing.md)

### Inferences
- Nenhum desses roteia entre CLIs com quota própria; o Capataz precisa de camada própria (quota-aware + failover), usando ideias de Switchyard/OpenRouter (fallback ordenado, sticky por sessão).

### Gaps
- Não encontrei fontes confiáveis sobre Martian e Unify atuais nem sobre archgw além do Arch-Router; NotDiamond só via menção do OpenRouter.

## 4. Roteamento online/adaptativo

### Takeaway
Bandits contextuais (LinUCB + orçamento primal-dual + esquecimento geométrico) lidam com drift de preço/qualidade e onboarding de modelos novos com exploração forçada curta; evidência vem de preprints pequenos.

### Cited Findings
- ParetoBandit (abr/2026): LinUCB, contexto de 26 dims (embedding+PCA), pacer de orçamento, esquecimento γ=0,997, registry de modelos em runtime; 1.824 prompts, 3 modelos, 20 seeds; custo médio dentro de 0,4% do alvo (corpo do texto diz ~4%: inconsistência); a $2,3e-4/req obtém ~92% da qualidade do Gemini-2.5-Pro a ~22% do custo; recupera 96,4% do oráculo sem teto; queda silenciosa de qualidade (Mistral-Large a 0,75): share cai de ~71% para ~50% e recompensa volta a ~97,5%; modelo novo adotado em ~142 passos após 20 puxadas forçadas; novatos ruins são rejeitados; roteamento ~10 ms em CPU (abstract e corpo divergem na fração de overhead: <0,4% vs <1%). — [ParetoBandit](https://arxiv.org/html/2604.00136v1)
- OrcaRouter: LinUCB com ridge por braço, warm-up offline em prompts com recompensa conhecida e adaptação online com feedback parcial; pool ativo fixo dentro de um intervalo. — [OrcaRouter](https://arxiv.org/pdf/2605.30736)
- Dueling bandits (feedback de preferência par a par) em [2510.00841](https://arxiv.org/html/2510.00841); BaRP (bandit multiobjetivo com vetor de preferência do usuário, feedback só do modelo escolhido) em [2510.07429](https://arxiv.org/html/2510.07429v1).
- Baselines sem controle de custo em malha fechada estouraram o teto em até 5,5x-6,9x sob mudança de preço. — [ParetoBandit](https://arxiv.org/html/2604.00136v1)
- OpenRouter Auto novo se adapta em dias via janela de 7 dias de gasto. — [OpenRouter blog](https://openrouter.ai/blog/announcements/introducing-the-new-auto-router/)

### Inferences
- "Orçamento" no Capataz = quota restante por CLI/janela; o pacer primal-dual mapeia bem para isso (custo sombra sobe quando a quota se esgota).
- Modelo novo: exploração forçada de poucas tarefas de baixo risco (com verificação por testes) antes de confiar.

### Gaps
- Sem evidência em tarefas agênticas longas com recompensa atrasada/ruidosa para bandits.

## 5. Armadilhas e quando regras simples vencem

### Takeaway
Ganho de acurácia por roteamento é pequeno ou nulo contra "melhor modelo único"; a economia está em custo. Misroteamento em agentes custa caro (trajetória inteira falha) e overhead de router é desprezível só se for leve.

### Cited Findings
- Vários routers não superam Best Single; OpenRouter antigo -24,7%. — [LLMRouterBench](https://arxiv.org/html/2601.07206)
- Platô: kNN ~ routers treinados; gap de 10-30 pp ao oráculo persiste. — [2606.07587](https://arxiv.org/html/2606.07587)
- Rule-based em agentes de código: ClawRouter 52,76 Combined (CostSave 53,82, mas só 11,75% RowExact); UncommonRoute por regras falhou 39/40 trajetórias SWE e custou $172,56 para 73/100; versão treinada resolveu 75/100 a $25,66 vs Opus sem roteamento 74/100 a $54,73 (-53,1%; 100 instâncias Astropy/Django, não amostra aleatória). — [TwinRouterBench](https://arxiv.org/html/2605.18859)
- Cascata por timeout em agente de código: tentar modelo pequeno primeiro e escalar reduz custo de GPU em até 33% (16,4% no geral) no SWE-bench Verified sem perda de acurácia, em 36 modelos open-weight. — [Timeout cascades 2611.24324](https://arxiv.org/abs/2611.24324)
- Custo de cascata deve contar chamadas intermediárias falhas (RLCascadeRouter/LLMRouterBench). — [2608.15817](https://arxiv.org/pdf/2608.15817)
- Overhead: roteador leve ~10 ms vs LLM-router/ cascata que reexecuta (custo e latência multiplicados). — [ParetoBandit](https://arxiv.org/html/2604.00136v1)
- Latência: custo por token != latência fim a fim e pode inverter decisões. — [Survey](https://arxiv.org/html/2603.04445)
- Robustez: prefixos adversariais e membros maliciosos do pool. — [Survey](https://arxiv.org/html/2603.04445)

### Inferences (diretrizes de design para o Capataz)
1. Começar com regras explícitas (tipo de tarefa, tamanho de contexto/repositório, idioma, quota restante, falhas recentes) e registrar tudo (task type, agente, resultado, tempo, tokens/quota) para treinar depois.
2. Preferir cascata com verificação executável (testes/lint/build) e escalonamento por falha ou por timeout; contar o custo das tentativas falhas e limpar a branch da tentativa anterior.
3. Se houver roteamento pré-execução, usar kNN/regressão logística sobre embedding barato + metadados; não gastar com encoders grandes nem LLM-router.
4. Para tarefas longas, considerar roteamento por trajetória parcial (escalar após N turnos de exploração fraca) e um passo de "scout" barato que gera handoff, que o ganho de Scrouting veio do handoff.
5. Tratar quota como orçamento com custo sombra (pacer) e fallback ordenado; sticky por sessão/tarefa para não perder contexto/cache.
6. Bandit com esquecimento + exploração forçada curta para modelos novos; reavaliar após cada release.
7. Cuidado com validade: benchmarks de chat superestimam economia; resultados de SWE vêm de poucas centenas de instâncias.

### Gaps
- Sem dados públicos de roteamento entre CLIs agentes (Claude Code/Codex/Gemini) com quotas; extrapolação é inferência.
- Não verifiquei Triage/SWE-Router/Scrouting além do abstract (números completos podem divergir).
