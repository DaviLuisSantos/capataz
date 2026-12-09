# Verificação, seleção e avaliação em orquestradores/roteadores de IA (foco: tarefas de código — contexto Capataz)

Nota de método: números abaixo vêm de abstracts/páginas lidas nesta sessão (arXiv, Anthropic, Hamel Husain) ou de resumos de busca (marcados "[busca]"). Fontes pré-2024 estão sinalizadas. Alguns IDs arXiv de 2026 apareceram só em resultados de busca e não foram verificados em texto completo.

## 1. Verificação de saídas de agentes (testes, LLM-as-judge, verificadores generativos, reparo)

### Takeaway
Para código, verificação por execução (build/testes) é o sinal mais barato e confiável, mas testes fracos inflam o "resolvido" (cerca de 1 em 5 patches "aprovados" pode estar errado em estudos recentes). LLM-judges têm vieses mensuráveis (posição, auto-preferência/perplexidade, leniência) e devem ser calibrados contra rótulos humanos, ser de família diferente do gerador e ser usados como complemento, não substituto, da execução. Reparo (self-repair) só rende se o feedback for bom.

### Cited Findings
- Em domínios verificáveis (código, provas formais) maior cobertura vira desempenho direto; em domínios não verificáveis, votação majoritária e reward models estagnam depois de algumas centenas de amostras — [Large Language Monkeys (2024)](https://arxiv.org/abs/2407.21787)
- Anthropic recomenda graders de código (testes unitários, lint, tipos, checagem de tool calls) como padrão: rápidos, baratos, reproduzíveis, mas frágeis; model-graders para qualidade aberta, não determinísticos e que precisam de calibração humana; humanos para calibrar. Para coding: checar resultado com testes fail-to-pass e pass-to-pass, depois análise estática, rubrica LLM para manutenibilidade e métricas de transcript (turnos, tokens, latência) — [Anthropic, Demystifying evals for AI agents](https://www.anthropic.com/engineering/demystifying-evals-for-ai-agents)
- Anthropic: graders devem avaliar o resultado, não o caminho exato; projete graders que o agente não consiga burlar; se uma tarefa tem 0% em muitos trials, suspeite de tarefa/grader quebrado (CORE-Bench: Opus 4.5 foi de 42% para 95% após corrigir bugs de grading) — [Anthropic](https://www.anthropic.com/engineering/demystifying-evals-for-ai-agents)
- Testes fracos inflam resultados: PatchDiff estima 11,0% de patches "plausíveis" incorretos no SWE-bench Verified (extrapolação, amostra manual pequena); UTBoost achou patches errados marcados como aprovados (92/584 = 15,7% em Verified, em um dos números do paper); SWE-ABS (2026, preprint não verificado independentemente) afirma que 1 em 5 patches "resolvidos" dos 30 melhores agentes é semanticamente incorreto e que o agente líder cai de 78,8% para 62,2% com testes reforçados — [PatchDiff/UTBoost/SWE-ABS, via busca](https://arxiv.org/abs/2506.09289) [busca]; [PatchDiff](https://arxiv.org/pdf/2503.15223); [SWE-ABS](https://arxiv.org/pdf/2603.00520)
- R2E-Gym: verificadores baseados em testes têm baixa "distinguibilidade"; verificadores sem execução são enviesados e usam traços estilísticos; cada tipo satura em ~42-43% no SWE-Bench Verified, e o híbrido chega a 51% (32B open-weights) — [R2E-Gym (2025)](https://arxiv.org/abs/2504.07164)
- Seleção por verificador ajuda, mas ainda há grande distância até o teto pass@K ("selection bottleneck"); no Klear-AgentForge a maioria dos métodos de seleção deu ganhos limitados/inconsistentes — resumo de busca de vários papers 2025-26 [busca](https://arxiv.org/pdf/2604.01496)
- Viés de posição em juízes: 15 juízes, ~40 modelos geradores, >150 mil instâncias; não é acaso, varia por juiz e tarefa, é pouco afetado pelo tamanho do prompt e fortemente afetado pela diferença de qualidade entre soluções — [Judging the Judges: position bias (2024)](https://arxiv.org/abs/2406.07791)
- Auto-preferência: GPT-4 mostra viés significativo; os autores atribuem à perplexidade (juízes preferem textos mais familiares, mesmo não gerados por eles) — [Wataoka et al. 2024](https://arxiv.org/abs/2410.21819)
- "Judging the Judges" (outro paper): 13 juízes, 9 modelos examinados; só os maiores juízes alinham razoavelmente com humanos, ainda abaixo da concordância humano-humano; tendência a leniência; concordância percentual alta esconde grandes diferenças de nota; para ranquear modelos até juízes pequenos dão sinal útil — [arXiv 2406.12624](https://arxiv.org/abs/2406.12624)
- Painel de juízes (PoLL): vários modelos menores de famílias disjuntas superam um único juiz grande em 6 datasets, a custo >7x menor e com menos viés intra-modelo — [Replacing Judges with Juries (2024)](https://arxiv.org/abs/2404.18796)
- Survey de LLM-as-a-judge: separa vieses task-agnostic e específicos de julgamento; estratégias de mitigação: consistência, redução de vieses, adaptação a cenários — [A Survey on LLM-as-a-Judge](https://arxiv.org/pdf/2411.15594)
- Verificadores generativos (GenRM, ICLR 2025): treino por next-token com CoT e votação; best-of-N em GSM8K 73% -> 93,4%, tarefas algorítmicas 5% -> 45,3%; supera verificadores discriminativos e LLM-as-judge (matemática, não código) — [Generative Verifiers](https://arxiv.org/abs/2408.15240)
- Weaver (NeurIPS 2025): ensemble ponderado de verificadores fracos, com pesos estimados por supervisão fraca sem rótulos; com gerador Llama 3.3 70B chega a 87,7% (nível o3-mini); versão destilada (cross-encoder 400M) mantém 98,7% da acurácia com até 99,97% menos compute de verificação; ainda "gap significativo" frente a verificadores oráculo — [Weaver](https://arxiv.org/abs/2506.18203)
- Hamel Husain: um juiz por modo de falha (não um juiz de "qualidade geral"); saída binária pass/fail em vez de Likert; valide com TPR e TNR em split treino 10-20% / dev 40-45% / teste 40-45% (30-50 pass e 30-50 fail em dev e teste); reserve LLM-judge para falhas persistentes e prefira asserções simples; usar o mesmo modelo para tarefa e juiz costuma ser ok se alinhar com rótulos humanos — [Hamel Husain, Evals FAQ](https://hamel.dev/blog/posts/evals-faq/)
- Self-repair (2023, pré-janela; sinalizado): com o custo do reparo contado, ganhos são modestos, variam por subconjunto e às vezes inexistem; amostragem i.i.d. sem reparo iguala ou vence com orçamento pequeno; o gargalo é a qualidade do feedback (feedback de humano experiente deu 1,58x mais programas reparados com GPT-4; modelos mais fortes dando feedback ajudam) — [Is Self-Repair a Silver Bullet? (ICLR 2024, arXiv 2023)](https://arxiv.org/abs/2306.09896)

### Inferences
- Para o Capataz: build/testes são o juiz primário; o "repair engine" deve receber como feedback a saída real do teste/compilador (sinal rico), não uma crítica auto-gerada, que é o ponto fraco documentado do self-repair.
- Aprovação por testes existentes não é prova de correção; vale gerar/reforçar testes (regressão pass-to-pass mais testes novos do próprio diff) e, se o custo permitir, um juiz LLM de outra família só para checar "o patch faz o que a tarefa pede / não burla o teste".
- Em corrida entre famílias, usar como juiz um modelo de uma terceira família (ou painel), nunca a família de um dos competidores, para reduzir auto-preferência. Randomizar a ordem em comparações pareadas (viés de posição) e guardar ambos os resultados.
- Verificar costuma ser mais barato que gerar quando há sinal executável (rodar testes custa CPU, não tokens); com juiz LLM o custo de verificar se aproxima do de gerar, daí o valor de ensembles pequenos ou destilados (Weaver/PoLL).

### Gaps
- Não encontrei números diretos de "custo de verificar vs. gerar" em USD para verificação por execução em código; só indicações indiretas (CodeMonkeys, Weaver).
- Não verifiquei texto completo de RewardBench (só abstract, sem números) nem as taxas de viés por modelo dos papers de juízes (abstracts não trazem números).
- Pouca evidência específica sobre juízes LLM para patches de múltiplos arquivos em repositórios reais (a maioria é matemática/chat).

## 2. Seleção entre N candidatos (best-of-N, votação, torneios, ranking por testes) e escalonamento de compute

### Takeaway
Cobertura (qualquer amostra correta) cresce de forma aproximadamente log-linear com o número de amostras, mas a seleção real fica abaixo do teto de cobertura, e o gargalo passa a ser o verificador. A alocação ótima de compute depende da dificuldade do prompt, não deve ser fixa.

### Cited Findings
- Large Language Monkeys: cobertura cresce por 4 ordens de magnitude de amostras, frequentemente log-linear, modelável por lei de potência exponenciada; SWE-bench Lite com DeepSeek-Coder-V2-Instruct: 15,9% (1 amostra) -> 56% (250 amostras), acima do estado da arte de amostra única na época (43%) — [Large Language Monkeys (2024)](https://arxiv.org/abs/2407.21787)
- Snell et al.: alocar compute de teste de forma adaptativa por prompt melhora a eficiência em mais de 4x sobre best-of-N; um modelo menor com compute de teste pode superar um modelo 14x maior em FLOPs equivalentes (onde a base já tem taxa de sucesso não trivial); a eficácia de cada método depende fortemente da dificuldade do prompt — [Scaling LLM Test-Time Compute Optimally (2024)](https://arxiv.org/abs/2408.03314)
- CodeMonkeys: escala compute serial (iterações) e paralelo (trajetórias); seleciona por votação em testes gerados pelo modelo + trajetória final de seleção; 57,4% no SWE-bench Verified por ~US$ 2.300; selecionar entre patches de submissões top chegou a 66,2%, superando o melhor membro individual — [CodeMonkeys (2025)](https://arxiv.org/abs/2501.14723)
- Resumo de busca: CodeMonkeys tem cobertura de 69,8% vs. 57,4% selecionado (gap de seleção); SWE-Lego com verificador treinado: 42,2->49,6% (8B) e 52,6->58,8% (32B) em TTS@16 — [busca de papers SWE 2025-26](https://arxiv.org/html/2501.14723v1) [busca]
- Hybrid verifiers (execução + sem execução) somam ganhos que nenhum tipo sozinho alcança (42-43% -> 51%) — [R2E-Gym](https://arxiv.org/abs/2504.07164)
- Overoptimization: em best-of-N com reward model imperfeito, o reward "ouro" sobe e depois cai (pico único) conforme aumenta a otimização (Gao et al., 2022 — pré-janela, sinalizado); trabalhos de 2025 argumentam que BoN com N grande sofre reward hacking de forma demonstrável e que avaliadores mais fortes mitigam — [Scaling Laws for Reward Model Overoptimization (2022)](https://arxiv.org/pdf/2210.10760v1.pdf); resumo de busca [busca](https://arxiv.org/pdf/2503.19877)
- Rejection sampling com limiar de score iguala a acurácia do BoN usando menos compute médio (resumo de busca, não verificado em texto completo) — [busca](https://arxiv.org/html/2507.12399v2) [busca]
- pass@k mede "pelo menos um sucesso em k"; pass^k mede "todos k trials têm sucesso" (75% por trial em 3 trials -> pass^3 ≈ 42%): use pass@k quando uma solução boa basta e pass^k quando consistência importa — [Anthropic](https://www.anthropic.com/engineering/demystifying-evals-for-ai-agents)

### Inferences
- Corrida entre famílias (--race) é uma forma de amostragem diversificada: erros menos correlacionados que N amostras do mesmo modelo, então a cobertura por unidade de custo tende a ser maior; o ganho real só aparece se o seletor (testes) discriminar bem.
- Como o teto é cobertura e o verificador principal é executável, "primeiro que passa tudo" (early stopping / rejection sampling) provavelmente domina "gerar N e escolher o melhor" em custo; só vale esperar por mais candidatos quando os testes são fracos e se precisa desempatar.
- Política adaptativa: tarefas fáceis -> 1 modelo barato + repair; difíceis -> corrida/N maior. Estimar dificuldade pelo histórico (taxa de sucesso por tipo de tarefa/repo) é o análogo prático do "compute-optimal" de Snell.
- Desempate quando vários candidatos passam: usar testes gerados por votação (CodeMonkeys), tamanho/escopo do diff, lint, e só então juiz LLM de terceira família.

### Gaps
- Não obtive curvas quantitativas de retorno decrescente específicas para corrida entre famílias de modelos de CLI agents (fora de benchmarks acadêmicos).
- Não verifiquei o texto completo dos papers de 2025-26 citados via busca (SWE-Lego, Agentic Rubrics, Klear-AgentForge); tratar números como indicativos.
- Votação majoritária/self-consistency para código (onde saídas são patches, não respostas curtas) não foi coberta com fonte própria.

## 3. Avaliar o orquestrador/roteador (eval sets, A/B e shadow, métricas, regressão, golden datasets)

### Takeaway
Comece pequeno (20-50 tarefas reais com falhas conhecidas), construa o golden set a partir de traces de produção com análise de erros manual, rode múltiplos trials, separe evals de capacidade e de regressão, e meça custo por tarefa resolvida, não só taxa de sucesso. Replay estático de trajetórias não avalia bem troca de modelo em agentes.

### Cited Findings
- Anthropic: começar com ~20-50 tarefas tiradas de falhas reais; tarefas inequívocas com solução de referência (dois especialistas concordariam no veredito); incluir casos em que o comportamento deve e não deve ocorrer; evals de capacidade (começam baixos) vs. regressão (perto de 100%); promover evals saturados a regressão; ambiente limpo por trial (histórico git de trials anteriores pode vazar respostas); múltiplos trials por tarefa por não determinismo; SWE-bench Verified foi de ~40% a >80% em um ano (saturação) — [Anthropic](https://www.anthropic.com/engineering/demystifying-evals-for-ai-agents)
- Hamel Husain: análise de erros é "a atividade mais importante em evals"; ler ~100 traces diversos (anotar pelo menos 30 manualmente antes de deixar um agente sugerir falhas); open coding -> axial coding (taxonomia de falhas com contagem); não escrever rubrica antes de ver exemplos (criteria drift); conjunto repetível frequentemente 100+ exemplos; métrica agregada "pass all" com drill-down por check — [Hamel Husain, Evals FAQ](https://hamel.dev/blog/posts/evals-faq/)
- RouterBench: benchmark com >405 mil resultados de inferência de LLMs reais, com framework teórico de roteamento para comparar roteadores offline sem reinferir — [RouterBench (2024)](https://arxiv.org/abs/2403.12031)
- RouteLLM: roteadores treinados em dados de preferência decidem entre modelo forte e fraco; reduz custo em mais de 2x em certos casos sem perda de qualidade reportada, e generaliza ao trocar os modelos forte/fraco — [RouteLLM (2024)](https://arxiv.org/abs/2406.18665)
- "Replay Gap" (2026): ao bifurcar runs reais de SWE-bench e continuar com outro modelo (~900 rollouts), a troca de modelo reescreveu 61-94% das ações pós-fork; só 3% dos estados reproduzidos permaneceram válidos; o avaliador por replay errou todos os desfechos relevantes; 0 flips em 359 forks de controle vs. 5 flips só nos braços de troca; determinismo a temperatura 0 dependeu do serving (FP8 divergiu em >90% dos forks, AWQ quase idêntico) — [The Replay Gap](https://arxiv.org/abs/2608.08239)
- Shadow routing na prática (LiteLLM): amostra tráfego vivo, roda o roteador candidato em paralelo sem expor a resposta ao cliente, e um juiz compara com a resposta do modelo atual; aviso: um classificador que bate com seus rótulos de tier não prova que o modelo escolhido responde bem; evidência vendor-reported com apenas 143 turnos julgados — [LiteLLM docs, auto-router evaluate](https://docs.litellm.ai/docs/auto_router/evaluate) [busca]
- Métricas de agente úteis em coding (Anthropic): taxa de sucesso por tarefa (pass@k/pass^k), turnos, tokens, latência, além de checagens de qualidade — [Anthropic](https://www.anthropic.com/engineering/demystifying-evals-for-ai-agents)

### Inferences
- Golden dataset do Capataz: cada tarefa despachada já guarda (repo, prompt, commit base, comando de build/teste, resultado, custo, tentativas de repair, vencedor da corrida). Congelar uma amostra estratificada (por tipo de tarefa/repo/dificuldade) com commit base fixo permite reexecução; marcar tarefas em que o teste é fraco (aprovação suspeita) para revisão humana.
- Métricas sugeridas (derivadas, não de uma fonte única): taxa de resolução (build+testes verdes), custo por tarefa resolvida (soma de todos os workers/tentativas incluindo corridas perdidas e reparos), latência p50/p95 até verde, taxa de escalonamento (tarefas que sobem de modelo), taxa de repair necessário, pass^k de consistência, taxa de falso verde (aprovado pelos testes mas rejeitado em revisão/regressão posterior).
- Como replay estático é inválido para agentes, a regressão quando um modelo muda deve reexecutar tarefas ao vivo em worktrees limpos (cara), complementada por shadow mode (rodar o candidato em paralelo em tarefas reais sem aplicar o resultado) e rollout gradual/canário; offline por replay serve só para decisões de roteamento "single-shot" (classificação de dificuldade), não para trajetórias.
- Fixar versão exata do modelo/CLI/quantização no registro do run; mudanças silenciosas de provider são uma fonte de regressão.

### Gaps
- Não encontrei guias de Braintrust/Langfuse com números aplicáveis a roteadores (não fetchados nesta sessão).
- Sem dados públicos sobre taxas típicas de escalonamento ou custo por tarefa resolvida em orquestradores de CLI agents; as métricas acima são proposta, não prática documentada.
- A evidência de shadow routing é de documentação de vendor (LiteLLM), com amostra pequena.

## 4. Loops de feedback: aprender políticas de roteamento de logs, auto-melhoria, viés de feedback

### Takeaway
Logs de produção só mostram o desfecho do modelo escolhido (feedback parcial), então treinar o roteador direto neles herda o viés da política antiga; é preciso exploração com propensidades registradas, estimadores causais/off-policy ou bandits, e golden set independente da política para detectar deriva.

### Cited Findings
- Causal LLM Routing: aprender políticas de roteamento a partir de logs observacionais (só o desfecho do modelo implantado é visto) minimizando regret ponta a ponta; métodos em duas etapas (prever desempenho/custo e depois escolher) acumulam erro, e exigir que toda query seja pontuada por todos os candidatos é caro — [Causal LLM Routing (2025)](https://arxiv.org/abs/2505.16037)
- Resumo de busca: ParetoBandit descreve o problema do feedback parcial (só custo/recompensa do modelo escolhido) e usa esquecimento geométrico para lidar com deriva de qualidade e preço; OrcaRouter inicia offline com feedback completo e depois opera congelado ou em modo de atualização contínua com feedback de bandit; outro trabalho argumenta que estimadores off-policy padrão falham para LLMs porque a cobertura (suporte) não vale em espaço de ações aberto — [busca](https://arxiv.org/pdf/2605.30736) [busca]
- RouteLLM mostra que roteadores treinados com dados de preferência continuam funcionando ao trocar os modelos forte/fraco (generalização), reduzindo dependência de recoleta a cada mudança — [RouteLLM](https://arxiv.org/abs/2406.18665)
- Weaver: pesos de verificadores estimados por supervisão fraca sem rótulos de verdade, um padrão aplicável a aprender confiabilidade de sinais (testes, juiz, revisão) a partir de logs — [Weaver](https://arxiv.org/abs/2506.18203)
- Em Large Language Monkeys e R2E-Gym, a melhoria vem de combinar sinais complementares, o que sugere usar múltiplos sinais de desfecho (teste, lint, revisão humana, revert posterior) em vez de um único rótulo — [R2E-Gym](https://arxiv.org/abs/2504.07164)

### Inferences
- Reservar uma pequena fração do tráfego (ex.: 5-10%, valor ilustrativo, não de fonte) para roteamento exploratório e registrar a probabilidade de escolha (propensity) permite estimar contrafactuais com IPW/doubly-robust e evita que o roteador só aprenda sobre os modelos que já favorece.
- Corridas (--race) são uma fonte natural de dados contrafactuais completos: vários modelos na mesma tarefa fornecem comparações diretas, ótimas para treinar/calibrar o roteador; usar corridas amostradas em tarefas representativas, não só nas difíceis, para não enviesar.
- Rótulos de sucesso vêm do verificador; se o verificador é fraco, o roteador aprende a otimizar "passar testes fracos" (Goodhart). Misturar sinais de longo prazo (revert/bug posterior, revisão humana) e manter um golden set com testes reforçados fora do loop de treino.
- Reavaliar periodicamente com tarefas congeladas e checar deriva (preço, qualidade do provider, versão do CLI); usar janelas/esquecimento para estatísticas por modelo.
- Auto-melhoria (ex.: propor mudanças ao próprio roteamento/prompt) deve passar pelo mesmo golden set de regressão antes de ser adotada, e com um juiz de outra família que o gerador da mudança.

### Gaps
- Não encontrei fonte que meça diretamente o viés de feedback loop em roteadores de LLM (a própria busca confirmou a ausência); as recomendações de exploração/propensidade são inferência a partir de literatura de bandits/off-policy.
- Papers de 2026 (ParetoBandit, OrcaRouter) só foram vistos em resumos de busca; não fetchados.
- Sem evidência empírica pública sobre auto-melhoria de roteadores de coding agents em produção.
