# Otimização conjunta (nível de sistema) e escalonamento para um orquestrador multi-modelo de agentes de código

Notas de pesquisa, 09/12/2026. Escala assumida: usuário único, poucas centenas de tarefas/mês, 1–6 subtarefas por job, 4–8 workers, .NET/C# no Windows. Convenções: "preprint" = arXiv sem revisão por pares confirmada; "vendor" = número do próprio fornecedor; "só resumo" = li apenas o abstract ou o resumo devolvido pela busca, não o texto integral. Quase toda a evidência de 2026 abaixo é preprint não replicado, em benchmarks públicos; serve como ordem de grandeza. Não repito o que os relatórios locais já cobrem (routers aprendidos, bandits, cascatas por timeout, orchestrator-workers, RepoMap/PageRank, TIA, mergiraf, advisor como ideia, golden set, replay gap).

## 1. Otimização de sistemas compostos: qual módulo merece o modelo mais forte, e quanto rende a alocação não uniforme

### Takeaway
A alocação não uniforme por papel é o resultado mais consistente da literatura 2025–2026: em código, o papel que mais rende ao receber o modelo forte é o planejador, enquanto o executor consome ~4x mais custo e tolera modelo barato; o crítico rende mais por ser de outra família do que por ser mais forte. O gargalo, porém, muda por domínio e há casos em que planejador forte piora, então a alocação tem de ser medida no próprio workload — e isso cabe num fatorial 2x2 de ~120 execuções, sem AFlow/MaAS/MasRouter.

### Cited Findings
- **AgentCARD (preprint, mai/2026)** decompõe o time em planner-executor e mede, com Shapley por papel, onde está o gargalo. No SWE-bench Lite o gargalo é o planejador: par open-weight ϕP = 20,0 vs ϕE = −0,5; par de fronteira via API ϕP = 25,3 vs ϕE = 22,6 (os dois importam). Outros domínios são gargalo de executor (FinanceBench ϕE 34,3 / ϕP −5,7; IMO-AnswerBench; MCP-Atlas). — [arXiv 2606.20629](https://arxiv.org/html/2606.20629)
- No mesmo paper, SWE-bench Lite: planejador forte + executor barato (GPT-5.4 → MiniMax-M2.7) = 76,2%; uniforme forte (GPT-5.4 nos dois) = 68,2%; planejador barato + executor forte (MiniMax → GPT-5.4) = 48,1%; uniforme barato = 20,2%. O paper reporta US$ 0,021/tarefa para a configuração de 76,2% (valor que parece baixo para SWE-bench; conferir no PDF antes de citar). — [arXiv 2606.20629](https://arxiv.org/html/2606.20629)
- Assimetria de custo: o executor custa, na mediana, 6,3x o planejador por tarefa (4,3x no SWE-bench; 13,8x no IMO-AnswerBench). Times heterogêneos melhoram a acurácia em até 44% sobre times homogêneos de custo equivalente. O papel de verificador só foi testado como piloto (fora de código). Limitações declaradas: retrato de uma geração de modelos; só pipelines plan-execute; sem enxames nem laços de crítico. — [arXiv 2606.20629](https://arxiv.org/html/2606.20629)
- **AgentOpt (relatório técnico, abr/2026)** mostra o contraexemplo: no HotpotQA (planner→solver), Claude Opus 4.6 como planejador ficou nas posições 71–81 de 81 combinações, porque respondia direto em vez de delegar; Ministral 8B (planner) + Opus (solver) = 74,27% contra 31,71% de Opus nos dois papéis. No MathQA (answerer→critic), com answerer forte os nove críticos ficaram dentro de 2,9 pontos. A diferença de custo entre melhor e pior combinação de acurácia comparável foi de 13–32x. — [arXiv 2604.06296](https://arxiv.org/html/2604.06296v2)
- Custo da busca no AgentOpt: força bruta = 81 combinações × 199 exemplos; Matrix UCB-E (bandit sobre a grade combinação×exemplo) economizou 62–76% das avaliações; eliminação de braços, hill climbing e otimização Bayesiana precisaram de ~3.356–4.635 avaliações de exemplo. Hill climbing achou o ótimo em só 52% das execuções no HotpotQA. Escala: milhares de avaliações baratas, não dezenas de jobs reais. — [arXiv 2604.06296](https://arxiv.org/html/2604.06296v2)
- **LLMSelector (ICML 2025)**: descida coordenada por módulo guiada por um "diagnosticador" LLM que estima o desempenho do módulo, em vez de medir só o fim a fim. Ganhos de 5–70% sobre "o mesmo LLM em todos os módulos"; no LiveCodeBench (self-refine) 89% → 95% com Claude 3.5 Sonnet como gerador e refinador e GPT-4o como crítico (o crítico de outra família pegou erros que o crítico da mesma família deixava passar por concordar consigo mesmo). No estudo de caso (25 alocações) achou o ótimo em ~10 avaliações; busca gulosa pelo fim a fim ficou presa em ótimo local. Limitações: supõe monotonicidade (melhor módulo → melhor sistema), sistemas estáticos, datasets sintéticos pequenos em dois dos seis casos, treina com 50% de cada dataset. — [arXiv 2502.14815](https://arxiv.org/html/2502.14815v1); [ICML 2025](https://icml.cc/virtual/2025/47988)
- **SCOPE (relatório técnico de paper KDD 2026; só resumo)** inverte o objetivo: escolher um LLM por módulo para minimizar o custo médio sujeito a um piso de qualidade, usando limites de confiança por consulta para podar combinações; reporta até 20x menos custo durante a busca e até 6x menos custo na solução final contra o melhor concorrente, em três tarefas de processamento de dados (não código). — [arXiv 2606.00774](https://arxiv.org/abs/2606.00774)
- **Optimas (ICLR 2026; só resumo)** mantém uma função de recompensa local por componente, treinada para correlacionar com o desempenho global, de modo que cada componente é otimizado sem rodar o sistema inteiro; +11,92% em média sobre baselines em cinco sistemas. — [arXiv 2507.03041](https://arxiv.org/html/2507.03041v4); [ICLR 2026](https://iclr.cc/virtual/2026/poster/10011068)
- **GEPA (ICLR 2026, oral)** otimiza prompts de sistemas compostos por reflexão sobre trajetórias: +6% em média (até +20%) sobre GRPO com até 35x menos rollouts, e >10% sobre MIPROv2; o abstract afirma que "poucos rollouts" já rendem ganho. É otimização de prompt, não de alocação de modelo. — [arXiv 2507.19457](https://arxiv.org/abs/2507.19457)
- **MasRouter (preprint, fev/2025)** treina uma rede controladora em cascata que decide modo de colaboração, papéis e LLM por agente: +1,8% a +8,2% no MBPP, até −52,07% de overhead no HumanEval. Exige treinar um controlador. — [arXiv 2502.11133](https://arxiv.org/abs/2502.11133)
- **Advisor da Anthropic (vendor, 09/04/2026)**: executor Sonnet com Opus como conselheiro sob demanda (400–700 tokens por consulta) ganhou +2,7 pp no SWE-bench Multilingual e custou 11,9% menos por tarefa que Sonnet sozinho (5 trials × 300 problemas); Haiku + conselheiro Opus fez 41,2% contra 19,7% de Haiku sozinho no BrowseComp. As configurações comparadas não são idênticas (thinking ligado numa, desligado na outra). — [Anthropic](https://claude.com/blog/the-advisor-strategy)
- **Delegent (preprint, nov/2026; só resumo)**: o modelo de fronteira continua líder e escritor, e sub-agentes pequenos (27B, ou 2B rodando em laptop) fazem a "legwork" (investigar código, rodar testes, buscar): −67% do custo do modelo de fronteira em código de longo horizonte "sem perda de desempenho"; −66% com o modelo de 2B. — [arXiv 2611.33098](https://arxiv.org/abs/2611.33098)
- **Vendor (Blackbox; só resumo da busca)**: planejador Opus 4.8 + executor GLM-5.2 fez 69,7 no Terminal-Bench 2.0 contra 58,4 do GLM-5.2 sozinho, com custo por tarefa subindo de US$ 0,84 para US$ 2,40. — [Blackbox](https://www.blackbox.ai/blog/orchestrator-executor-multi-agent-system-for-swe-tasks)
- **Estudo de harness (preprint, set/2026; só resumo)**, 176 configurações pareadas em SWE-bench Verified e Terminal-Bench 2.1: planejamento funciona como andaime de acurácia para modelos fracos e como redutor de custo para modelos fortes, com pouca mudança de acurácia nestes. Não mede mistura de modelos por papel. — [arXiv 2609.20804](https://arxiv.org/abs/2609.20804)

### Inferences
- **Regra de partida sustentada pela evidência (hipótese a validar)**: modelo mais forte no lead/planejador e nos momentos de conselho; modelo barato no grosso da execução (onde está 4–6x do custo); crítico e juiz de família diferente da do escritor, sem precisar ser o mais forte; scout/roteador/legwork no modelo mais barato. Três fontes independentes (AgentCARD, Advisor, Delegent) convergem em "inteligência cara em poucos tokens de direção, tokens baratos no volume". O contraexemplo do AgentOpt (planejador forte que não delega) é um risco de prompt/harness, não de alocação: o lead precisa ser impedido de resolver sozinho.
- **Tamanho do ganho**: no único dado de código com as quatro células (AgentCARD), forte→barato (76,2%) supera uniforme forte (68,2%) em 8 pp e uniforme barato (20,2%) em 56 pp. É um preprint, um par de modelos, SWE-bench Lite. Para modelos de fronteira próximos entre si (o caso do pool de assinaturas), o próprio paper mostra ϕP ≈ ϕE; espere ganho de custo, não de acurácia.
- **Os papéis de decisão única podem ser otimizados offline, sem jobs reais**: roteador, crítico de diff, juiz de desempate e scout recebem uma entrada e devolvem uma saída; têm "recompensa local" natural (ideia do Optimas/LLMSelector): acerto do roteador contra o desfecho real, TPR/TNR do crítico contra reparos posteriores, concordância do juiz com os testes. Basta reexecutar o papel sobre ~50 entradas logadas por modelo candidato. Só lead e writers exigem execução ao vivo.
- **Overkill nesta escala**: MasRouter (treinar controlador), AFlow/MaAS/Archon (busca de topologia), Optimas (treinar funções de recompensa), SCOPE e os bandits de matriz do AgentOpt (milhares de avaliações de exemplo). Com 7 papéis × ~6 modelos há 6^7 ≈ 280 mil combinações e orçamento para ~100–300 execuções reais: só cabe descida coordenada com priors da literatura.

#### Ficha 1A — Fatorial 2x2 de papéis (Shapley de papéis no golden set)
```
papéis = {lead, writer}; níveis = {F = forte, B = barato}
para cada tarefa t do golden set (n ≈ 30) e cada config c ∈ {FF, FB, BF, BB}:   # lead,writer
    y[t,c] = resolveu?; q[t,c] = cota gasta
φ_lead   = ½·[(y_FB − y_BB) + (y_FF − y_BF)]        # média sobre t
φ_writer = ½·[(y_BF − y_BB) + (y_FF − y_FB)]
IC por bootstrap pareado sobre tarefas
se IC(φ_lead) > 0 e φ_writer ≈ 0 → forte no lead, barato no writer; simétrico no caso oposto
se ambos ≈ 0 → barato nos dois (ganho é só de cota)
```
- Dados: 4 × 30 = 120 execuções reais (um mês a ~25–40% do volume, ou dois a 15%). Substitui: a config estática independente por papel. Evidência: AgentCARD (ϕP 20,0 vs ϕE −0,5 no SWE-bench Lite). Risco: com 30 tarefas só se detectam diferenças ≥ 10–15 pp (ver seção 5); o veredito envelhece a cada geração de modelo.

#### Ficha 1B — Descida coordenada por papel com piso de qualidade (LLMSelector/SCOPE enxuto)
```
aloc = config atual; δ = margem de não-inferioridade (ex.: 10 pp)
ordena papéis por fração da cota mensal consumida (maior primeiro)
para cada papel r:
    para cada modelo m mais barato em cota que aloc[r]:
        se r é de decisão única: avalia m offline em ~50 entradas logadas (métrica local)
        senão: roda golden set pareado aloc vs aloc[r←m]
        se não-inferior em qualidade e cota/tarefa resolvida menor: aloc[r] = m; próximo papel
repete a varredura até nada mudar (1–2 passadas)
```
- Dados: ~50 entradas logadas por papel de decisão única; 30 tarefas × 2 braços por candidato nos papéis ao vivo. Substitui: escolha manual de modelo por papel. Evidência: LLMSelector achou o ótimo com ~40% das avaliações do exaustivo; SCOPE formaliza custo mínimo sob piso de qualidade. Risco: a hipótese de monotonicidade falha quando papéis interagem (escritor fraco esconde o valor do crítico); por isso reavaliar o crítico depois de trocar o escritor.

### Gaps
- Não encontrei estudo com custo por tarefa resolvida para "escritor barato + revisor forte" em código; o papel de verificador do AgentCARD é piloto fora de código, e o resultado do crítico no AgentOpt é em MathQA.
- Não verifiquei AFlow, MaAS e Archon nesta rodada (número de avaliações da busca); a afirmação de que são overkill apoia-se na escala das buscas análogas que li (AgentOpt: milhares de avaliações) e em conhecimento prévio não reconfirmado.
- Nenhuma fonte mede alocação por papel em CLIs de assinatura, onde o custo é % de cota e não dólar; a razão executor/planejador de 4,3x pode não se manter com cache de prompt e cota por janela.
- O número de tarefas por benchmark e de seeds do AgentCARD não aparece no trecho lido; os ICs são bootstrap sobre tarefas.

## 2. Atribuição N subtarefas × M workers como problema de otimização

### Takeaway
Existe literatura de roteamento que resolve o lote em conjunto sob capacidade e orçamento (ILP, decomposição Lagrangiana, pesos duais aprendidos), e o ganho sobre decisão por consulta é pequeno em lotes aleatórios (1,7–4%) e grande só quando a ordem de chegada é adversa ou a capacidade aperta (16–24%). Com N ≤ 6 e M ≤ 8 a enumeração exaustiva (8^6 = 262.144 atribuições) é exata e instantânea; OR-Tools funciona em .NET mas é dispensável, e transporte ótimo é overkill.

### Cited Findings
- **Roteamento robusto em lote (preprint, mar/2026)** formula o lote como ILP: x_ij ∈ {0,1}; maximizar (1/N)·Σ a_ij·x_ij; orçamento (1/N)·Σ c_j·x_ij ≤ C; capacidade Σ_i x_ij ≤ l_j·I_j por modelo; cada consulta em exatamente um modelo. Resolvido com SCIP em ~0,09 s para lote de 50 e < 0,4 s para 400. — [arXiv 2603.26796](https://arxiv.org/html/2603.26796)
- No mesmo paper, lote conjunto vs decisão por consulta: até +4% (dataset 1) e +1,7% (dataset 2) com lotes aleatórios; até +24% e +15,8% com lotes adversos. A versão robusta troca a estimativa pontual de desempenho pelo quantil inferior (10% de 100 reamostragens bootstrap) e melhora a acurácia em 1–14% conforme o estimador. Limitações declaradas: lotes fixos, distribuição estacionária, consultas independentes, sem custo de troca de contexto entre modelos. — [arXiv 2603.26796](https://arxiv.org/html/2603.26796)
- **OmniRouter (preprint, 2025)** minimiza custo total sujeito a qualidade média ≥ α e a um teto de concorrência L_j por modelo, por decomposição Lagrangiana: com multiplicadores fixos, cada consulta escolhe o modelo que minimiza c_ij − λ1·a_ij/N + λ2_j. Reporta 75,19% de acurácia a US$ 0,0515 contra 68,71–73,89% e US$ 0,0585–0,0896 de roteadores por consulta (2,7 mil questões de QA/matemática, 10 LLMs, tráfego simulado; parte do ganho vem do preditor, não só do otimizador). — [arXiv 2502.20576](https://arxiv.org/html/2502.20576v5)
- **Wu e Silwal (preprint, 2025; só resumo da busca)** argumentam que o MILP global é inviável online e resolvem o dual sobre uma amostra pequena de consultas, roteando as seguintes com os pesos duais aprendidos (preço-sombra por restrição). — [arXiv 2509.02718](https://arxiv.org/html/2509.02718v3)
- **RoBatch (preprint, 2026; só resumo da busca)** resolve o problema conjunto de forma gulosa: sobe modelo e tamanho de lote ao longo da fronteira de Pareto custo-utilidade até esgotar o orçamento. — [arXiv 2605.28268](https://arxiv.org/pdf/2605.28268)
- **OR-Tools em .NET**: a documentação oficial traz exemplos em C# de atribuição com restrição de capacidade por equipe tanto em CP-SAT (`Google.OrTools.Sat`: `CpModel`, `CpSolver`, `BoolVar`, `LinearExpr`) quanto em MIP (`Google.OrTools.LinearSolver`, backend SCIP). — [Google OR-Tools](https://developers.google.com/optimization/assignment/assignment_teams)
- **FATE (preprint, mai/2026; só resumo)** usa um planejador CP-SAT sobre a fronteira de tarefas prontas de um DAG de workflow multi-LLM, pontuando a atribuição pelo custo imediato mais o estado futuro que ela induz (reuso de prefixo, localidade da saída do pai): −32,5% de makespan contra round-robin e −8,9% contra o melhor baseline não-FATE. — [arXiv 2605.07238](https://arxiv.org/abs/2605.07238)

### Inferences
- **Enumeração basta, e é exata.** M^N = 8^6 = 262.144 folhas no pior caso; com poda por slots, cota e janela de contexto, muito menos. Cada folha custa O(N); o total fica em milissegundos em C#. A enumeração aceita qualquer restrição e qualquer objetivo não linear (probabilidade de o job inteiro passar = produto dos p_ij; makespan esperado), coisas que ILP/fluxo de custo mínimo só aceitam linearizadas. Húngaro/fluxo de custo mínimo exigem "uma tarefa por slot" e objetivo aditivo; CP-SAT só passa a valer se o espaço crescer (ex.: permitir corrida de 2 workers por subtarefa em todas elas: 36^6 ≈ 2,2 bilhões). Transporte ótimo é relaxação para milhares de consultas: sem uso aqui.
- **Onde o conjunto bate o guloso**: só quando uma restrição está ativa (slots de um CLI esgotados, assinatura acima de 75–90%, subtarefa que só cabe na janela de um modelo) e as subtarefas diferem em quanto ganham com o worker escasso. O caso "adverso" da literatura corresponde, no orquestrador, à ordem do plano: se as subtarefas fáceis vêm primeiro, o guloso gasta com elas o último slot ou a última fatia de cota do melhor worker. Expectativa honesta: ganho nulo em jobs de 1–2 subtarefas e em dias de cota folgada; ganho concentrado em jobs de 4–6 subtarefas com cota apertada. Não há medição pública disso em orquestradores de CLI.
- **O limite é a estimativa de p_ij, não o solver.** Com poucas centenas de tarefas/mês, 6–8 workers e algumas classes de tarefa, cada célula (classe, worker) tem 10–30 observações por mês. O achado do paper de lote robusto (usar limite inferior da estimativa rende +1–14%) sugere atribuir pelo quantil inferior da posterior, e deixar a exploração para um mecanismo separado e explícito; é o oposto do otimismo de um bandit e os dois não devem ser misturados na mesma decisão.
- **O preço-sombra da cota liga o job ao mês.** A decomposição Lagrangiana do OmniRouter e os pesos duais de Wu e Silwal dizem a mesma coisa: a restrição de orçamento vira um preço λ por unidade de cota de cada provedor, e a decisão por job continua local. Os limiares fixos de 75%/90% são uma aproximação em degraus desse preço; um λ contínuo (função de cota usada versus tempo até o reset) elimina o degrau.

#### Ficha 2 — Atribuição conjunta por enumeração com preço-sombra de cota
```
entrada: subtarefas i=1..N (≤6), workers j=1..M (≤8), DAG de dependências
  p[i,j]  = quantil 10–20% da posterior de sucesso (Beta hierárquica por classe×worker)
  q[i,j]  = cota esperada (% da janela do provedor); dur[i,j] = amostras de duração
  slots[j], cotaRestante[prov], contexto[j], V_i = valor de acertar de primeira
  λ[prov] = preço-sombra: cresce quando (cota usada / tempo decorrido da janela) > 1
melhor = −∞
DFS sobre x ∈ M^N, podando ramo que viola slots, cota ou contexto:
    U(x) = Σ_i p[i,x_i]·V_i − Σ_i λ[prov(x_i)]·q[i,x_i] − μ·E[makespan(x)]
    guarda o melhor x
devolve x*                                   # pior caso 262.144 folhas
```
- Dados: taxa de sucesso, cota e duração por (classe de tarefa, worker) do log; ~10+ observações por célula com encolhimento hierárquico para as vazias. Substitui: a atribuição subtarefa a subtarefa e os limiares 75%/90%. Evidência: +1,7–4% (lotes aleatórios) e +16–24% (adversos) sobre decisão por consulta; +1–14% com estimativa robusta. Risco: p_ij ruidoso faz o "ótimo" ser arbitrário entre opções quase empatadas; mitigar com empate → regra atual, e registrar a propensão da escolha para avaliação posterior.

### Gaps
- Nenhuma fonte avalia atribuição conjunta com N ≤ 10; os lotes da literatura têm 50–400 consultas independentes de QA, sem dependências, sem escrita em arquivos.
- Nenhuma fonte trata cota de assinatura (janelas de 5 h e semanal) como restrição do otimizador; os preços-sombra propostos são transposição minha.
- Não confirmei na página lida o nome do pacote NuGet (`Google.OrTools`) nem o suporte a Windows x64; a documentação lida confirma apenas os exemplos em C#.

## 3. Escalonamento de um DAG pequeno em workers heterogêneos com durações estocásticas

### Takeaway
Nesta escala o escalonamento em si quase não tem o que otimizar: com 1–6 nós e 4–8 workers, "despachar assim que as dependências terminam, maior caminho restante primeiro" é praticamente ótimo, e HEFT completo, CP-SAT e escalonadores de estado futuro são overkill. O que ainda rende é (a) não esperar a onda inteira (despacho por eventos), (b) pôr o worker mais rápido e confiável no caminho crítico já na atribuição conjunta, e (c) hedge da tarefa crítica quando ela passa do p90–p95 da própria duração.

### Cited Findings
- **HEFT** (Topcuoglu, Hariri e Wu, IEEE TPDS 2002): fase 1 calcula o rank ascendente de cada tarefa (custo médio de computação + máximo, sobre os sucessores, de custo de comunicação + rank do sucessor); fase 2 percorre as tarefas por rank e põe cada uma no worker que dá o menor tempo de término, com inserção em lacunas. É guloso: não faz sacrifício de curto prazo por ganho de longo prazo e pode errar o ótimo em casos complexos. — [Wikipedia: HEFT](https://en.wikipedia.org/wiki/Heterogeneous_earliest_finish_time)
- A qualidade do HEFT depende de como se agregam os custos heterogêneos no rank (média, mediana, pior caso); os pesos "não podem ser tomados pelo valor de face" em ambiente heterogêneo. — [Zhao e Sakellariou, Euro-Par 2003](https://staff.cs.manchester.ac.uk/~rizos/papers/europar03.pdf) (só resumo da busca)
- **Co-Coder (preprint, mai/2026)** usa escalonamento em lista guloso sem barreiras globais: um arquivo fica pronto quando seus upstreams terminam, sem esperar o resto do grupo; e encurta o caminho crítico na própria partição ("leaf lifting": folhas sem dependentes internos viram tarefas avulsas). Resultado agregado do método: 1,81x a 2,10x mais rápido que o sequencial. — [arXiv 2606.00953](https://arxiv.org/html/2606.00953v1)
- **FATE (preprint, 2026; só resumo)**: planejar a fronteira pronta com CP-SAT considerando estado futuro rende −8,9% de makespan sobre o melhor baseline clássico e −32,5% sobre round-robin, em DAGs de workflow LLM cujo tamanho o resumo não informa. — [arXiv 2605.07238](https://arxiv.org/abs/2605.07238)
- **Execução especulativa com custo (preprint de autor único, jun/2026; só resumo)**: regra de valor esperado com termo de custo ponderado pela falha, probabilidade de sucesso por posterior Beta-Binomial, especulação permitida só em arestas sem efeito colateral, idempotentes ou "encenáveis" atrás de uma barreira de commit; validação apenas sintética; a regra se autolimita quando o upstream ramifica. — [arXiv 2606.07846](https://arxiv.org/abs/2606.07846)
- **B-PASTE (preprint, 2026; só resumo da busca)** propõe como objetivo a "redução esperada do caminho crítico" para decidir o que especular sob recursos limitados, partindo do HEFT. — [arXiv 2604.16469](https://arxiv.org/html/2604.16469)
- **Hedged requests ("The Tail at Scale", Dean e Barroso, 2013; fonte secundária)**: enviar a segunda cópia só depois que a primeira passa do percentil 95 da latência esperada limita a carga extra a ~5%; no exemplo do BigTable, o p99,9 caiu de 1.800 ms para 74 ms com ~2% mais requisições. — [The Morning Paper](https://blog.acolyer.org/2015/01/15/the-tail-at-scale/)
- **"Done, But Still Working" (preprint, nov/2026; só resumo)**, ~6.000 execuções de oito modelos abertos no SWE-bench Verified: a economia possível, em retrospecto, por parar quando os autotestes passam vai de < 1% a 57% conforme modelo e scaffold; a regra "parar quando o mesmo patch passa duas vezes" economizou 23% numa replicação pré-registrada, sem que a não-inferioridade de qualidade fosse estabelecida. — [arXiv 2611.22901](https://arxiv.org/abs/2611.22901)

### Inferences
- **Por que o escalonamento clássico não rende aqui**: HEFT e afins resolvem contenção (mais tarefas prontas que processadores) e custo de comunicação entre processadores. Com workers ≥ tarefas prontas na maior parte do tempo, toda tarefa pronta começa na hora e a ordem não importa; o makespan é determinado pela forma do DAG e por quem pegou o caminho crítico. As duas alavancas reais ficam fora do escalonador: a forma do DAG (seção 4) e a atribuição (seção 2, termo de makespan).
- **Durações de agentes têm cauda longa**, então o caminho crítico calculado por médias subestima: o fim de uma onda é E[max], não max de E. Isso é resolvido avaliando o makespan por amostragem das durações logadas dentro da enumeração da Ficha 2 (100 amostras só para os melhores candidatos), não por um algoritmo de escalonamento estocástico.
- **Barreira de onda é desperdício mensurável**: se hoje a onda k+1 só começa quando toda a onda k termina, uma subtarefa cujas dependências reais já concluíram espera pela mais lenta da onda. O despacho por eventos é uma mudança de controle, não de algoritmo. Complementa (não repete) o pipelining de plano em streaming já proposto no relatório local.
- **Hedge é o análogo útil de especulação**: só para a tarefa de maior rank em execução, só depois do p90–p95 da duração da classe, de preferência em outra família (erros e lentidões menos correlacionados), e só se o preço-sombra da cota permitir. É admissível porque cada tentativa roda em worktree isolado (aresta "encenável").

#### Ficha 3 — Despacho por eventos, prioridade por caminho restante, hedge do caminho crítico
```
rank[i] = E[dur_i] + max_{s ∈ succ(i)} rank[s]            # rank ascendente (fase 1 do HEFT)
ao concluir qualquer subtarefa (sem esperar a onda):
    prontos = {i : deps concluídas e write-set disjunto das tarefas em execução}
    despacha prontos em ordem decrescente de rank enquanto houver slot e cota
para a tarefa em execução de maior rank, c:
    se decorrido(c) > p90_dur(classe(c), worker(c)) e ainda sem hedge:
        ganho = redução esperada do makespan · valor do tempo
        se ganho > λ[prov]·q_hedge: lança cópia em outra família, worktree próprio
        primeiro que passa na verificação vence; o outro recebe interrupção graciosa
```
- Dados: duração por (classe, worker) com percentis (dezenas de observações por célula bastam para p90 grosseiro); o DAG do plano. Substitui: execução por ondas com barreira e timeouts fixos. Evidência: Co-Coder (lista gulosa sem barreiras, 1,8–2,1x no pacote inteiro); hedge após p95 com ~2–5% de carga extra. Risco: hedge dobra o gasto de cota da tarefa hedgeada; com percentis mal estimados dispara demais. Limite prático: no máximo um hedge por job.

### Gaps
- Não achei comparação de HEFT (ou qualquer heurística) contra o ótimo exato em DAGs de ≤ 6 nós com durações estocásticas; a afirmação de que "maior caminho primeiro" basta é raciocínio, não medição.
- A comparação de 20 heurísticas de DAG em que o HEFT aparece entre os melhores em makespan e robustez (Canon, Jeannot e coautores, 2008) apareceu só no resumo da busca, sem URL primária confirmada.
- Nenhuma fonte mede hedge em agentes de código (custo em cota vs ganho de tempo); os números de "Tail at Scale" são de RPCs de milissegundos e vêm de fonte secundária.
- Os tamanhos de DAG e de pool de workers do FATE não constam do resumo lido; não sei se o ganho de 8,9% sobrevive a DAGs pequenos.

## 4. Decomposição algorítmica a partir do grafo de código e do histórico de co-mudança

### Takeaway
Prever, sem LLM, o conjunto de arquivos que uma mudança vai tocar ainda não é confiável o bastante para dispensar o planejador: recuperação textual acerta o arquivo certo no top-5 em 62–85% dos casos (top-1 em 39–53%) em issues de um único arquivo, co-mudança prevê ~26% dos arquivos adicionais, e o grafo de dependência quase não acrescenta nada à localização. O que dá para tirar do LLM é a partição: ele (ou o scout) nomeia os alvos, e o agrupamento em write-sets disjuntos, a ordem das ondas e o isolamento de arquivos-hub são calculados; com 5–30 arquivos-alvo, componentes conexas e ordenação topológica bastam, e Infomap, min-cut e coloração são overkill.

### Cited Findings
- **Co-Coder (preprint, UT Austin/Oxford, mai/2026)** é o trabalho mais próximo de "partição calculada". Grafo dirigido de arquivos; peso de vértice = custo de computação (proxy: tamanho da interface); peso de aresta = custo de comunicação (γ × similaridade de cosseno de vetores esparsos de símbolos; símbolo definido pesa 2, tipo referenciado pesa 1). Objetivo T(P) = W(P) + α·C(P) (caminho crítico + arestas cortadas). Algoritmo: (1) isola hubs: arquivos com razão de grau de entrada > 0,4 viram tarefas avulsas e os de grau de saída > 0,4 vão para um grupo de integração; (2) Infomap no resto; (3) "leaf lifting". O número de agentes sai da partição. — [arXiv 2606.00953](https://arxiv.org/html/2606.00953v1)
- Resultados do Co-Coder (gpt-5-mini, média de 3 execuções): DevEval (10 projetos, ~3 arquivos) 68,1% de testes passando contra 56,8% do sequencial, 0,55x do tempo e 0,72x do custo; CodeProjectEval (18 projetos, ~12 arquivos) 34,1% contra 20,1%, 0,48x do tempo, 0,65x do custo. "Um agente por arquivo" custou 1,44–1,60x o sequencial por +0,9 a +3,2 pp. Claude Code com Agent Teams foi o mais rápido e barato no CodeProjectEval mas com a menor taxa (16,3%, abaixo do sequencial). A densidade de arestas correlaciona com o ganho (Pearson r = 0,65). — [arXiv 2606.00953](https://arxiv.org/html/2606.00953v1)
- Limites do Co-Coder: o LLM ainda produz o "blueprint" (dependências entre arquivos, assinaturas) em uma chamada, com juiz e até 3 rodadas de refino; as tarefas são geração de repositório a partir de requisitos, não manutenção de código existente; só Python, um modelo; em projetos pouco acoplados todos os métodos empatam; com acoplamento quase total a partição colapsa em um grupo; o tempo medido exclui testes; α não é informado e o Infomap é substituto do objetivo, não seu minimizador. — [arXiv 2606.00953](https://arxiv.org/html/2606.00953v1)
- **Colaboração paralela como otimização por blocos (preprint, out/2026; só resumo)**: com grafo de dependência conhecido, conjuntos independentes certificam edições compatíveis (os ganhos verificados somam exatamente); uma coloração fracionária ótima dá um merge que preserva a fração 1/χ_f(G) da melhoria local verificada, limite justo entre mergers que escolhem subconjuntos das mesmas propostas; há um LP para atribuição de agentes. Resultados em reparo de código descritos só qualitativamente. — [arXiv 2610.30074](https://arxiv.org/abs/2610.30074)
- **CodePlan (Microsoft Research, preprint de 2023)** deriva o plano de edições por análise, não por LLM: análise incremental de dependências + análise de "may-impact" + planejamento adaptativo geram a cadeia de passos, e o LLM é chamado por local de código. Avaliado em migração de pacotes em C# e edições temporais em Python, com 2 a 97 arquivos por repositório: 5 de 6 repositórios passaram nas checagens de validade, contra 0 dos baselines sem planejamento. — [arXiv 2309.12499](https://arxiv.org/abs/2309.12499)
- **Localização em nível de arquivo, SWE-bench Lite (LocAgent, ACL 2025, Tabela 4)**, sem LLM: BM25 Acc@1 38,69 / Acc@5 61,68; E5-base-v2 49,64 / 80,29; Jina-Code-v2 43,43 / 80,29; CodeRankEmbed 52,55 / 84,67. Com LLM: Agentless (Claude 3.5) 72,63 / 79,56; OpenHands (Claude 3.5) 76,28 / 90,15; LocAgent (Claude 3.5) 77,74 / 94,16; LocAgent com Qwen2.5-32B afinado 75,91 / 92,70. Em nível de função, Acc@5: BM25 31,75; CodeRankEmbed 51,82; LocAgent 73,36. — [arXiv 2503.09089](https://arxiv.org/html/2503.09089)
- Custo por instância da localização com LLM: US$ 0,46–0,83 nos agentes com modelos comerciais, US$ 0,66 no LocAgent com Claude 3.5, US$ 0,05–0,09 no LocAgent com Qwen afinado. No Loc-Bench (mais variado), a recuperação sem LLM cai: CodeRankEmbed Acc@5 de arquivo 74,29; LocAgent (Claude 3.5) 83,39. O grafo do LocAgent tem nós diretório/arquivo/classe/função e arestas contém/importa/invoca/herda. — [arXiv 2503.09089](https://arxiv.org/html/2503.09089)
- **Piloto graphloc (repositório GitHub, não revisado; 90 issues de teste do SWE-bench Lite)**: BM25 Acc@5 0,633; só menções do texto da issue (caminhos, símbolos, linhas de stack trace) 0,622; BM25 + menções 0,756 (+0,122, p = 0,003); BM25 + PageRank personalizado no grafo de dependência 0,656 (não significativo); com menções, o grafo não acrescentou nada e o peso ótimo dele ficou em 5%. O passeio no grafo às vezes puxa o ranking para a vizinhança do sintoma em vez da causa. — [graphloc](https://github.com/iam-agyenim/graphloc)
- A qualidade da consulta pesa mais que o recuperador: num acompanhamento público no SWE-bench Lite, o BM25 teria ~60% de Acc@5 com o texto integral da issue e ~89% quando um agente escreve a consulta (só resumo da busca; issue de um projeto comercial). — [Travsr, issue 998](https://github.com/Travsr-com/travsr/issues/998)
- **Co-mudança (ROSE, ICSE 2004)**: depois de uma mudança inicial, regras mineradas do histórico preveem corretamente 26% dos demais arquivos a alterar e 15% das funções/variáveis exatas; as três primeiras sugestões contêm um local correto em 64% dos casos. — [Zimmermann et al., ICSE 2004](https://www.st.cs.uni-saarland.de/papers/icse2004/?lang=en)
- Uma replicação externa de preditores de co-mudança com informação contextual encontrou, na granularidade de commit, recall 20% e precisão 45% menores que nos resultados agregados por par de arquivos (só resumo da busca). — [Tosun e Romero](https://dergipark.org.tr/tr/pub/cbayarfbe/issue/46535/489291)
- **CooperBench (preprint, jan/2026; só resumo da busca)**: dois agentes com features compatíveis que exigem tocar código sobreposto chegam a ~25% de sucesso, cerca de metade do agente solo; comunicar reduz conflitos de merge mas não as falhas, e consome até 20% do orçamento. — [arXiv 2601.13295](https://arxiv.org/html/2601.13295)

### Inferences
- **Resposta direta à pergunta de acurácia**: antes de qualquer LLM, o arquivo-alvo de uma issue de um arquivo aparece no top-5 em 62% (BM25), 76% (BM25 + identificadores citados no pedido) ou 80–85% (embeddings de código), e no top-1 em 39–53%. Para mudanças de vários arquivos não há número medido; compondo 85% por arquivo de forma independente, um write-set de 3 arquivos estaria totalmente coberto em ~61% dos casos, e isso carregando ~5 candidatos por arquivo real. Co-mudança sozinha recupera um quarto dos arquivos adicionais. Conclusão: o algoritmo entrega superconjuntos candidatos e a estrutura de conflito, não o write-set exato.
- **O planejador pode ser reduzido, não eliminado.** A divisão de trabalho que a evidência sustenta é: LLM (o scout barato já previsto, ou o lead) nomeia alvos e intenção por alvo (localização a 90–94% por US$ 0,05–0,66); o algoritmo agrupa, ordena e detecta hubs. Isso tira do LLM justamente a parte em que o relatório local e o CooperBench apontam os erros caros (write-sets que se sobrepõem, arquivos de registro tocados por todos).
- **O grafo serve para particionar, não para localizar.** O piloto mostra que o grafo de dependência não melhora a localização; o Co-Coder mostra que ele melhora a partição (+11 a +14 pp e ~2x de velocidade, em geração de repositório). São usos diferentes do mesmo índice (Roslyn para C#, tree-sitter para o resto).
- **Regra do hub é a peça mais transferível do Co-Coder**: arquivos de alto grau de entrada (registro de DI, opções, barrel files, manifestos) saem de todos os write-sets e vão para uma tarefa de integração serial no fim. Ataca o mesmo sintoma que o merge estrutural já recomendado, mas na origem.
- **Tamanho certo**: com 5–30 arquivos-alvo e no máximo 6 subtarefas, componentes conexas do grafo de conflito + níveis topológicos resolvem em microssegundos. Infomap/Louvain e min-cut balanceado só agregam com centenas de nós; coloração de grafo só é necessária se a política permitir write-sets sobrepostos em ondas diferentes (cores = ondas), e com ≤ 6 nós sai por força bruta.
- **Esta decisão é de passo único e pode ser validada por replay offline**: para cada job passado, comparar a partição calculada com os arquivos realmente tocados por subtarefa. Métricas: cobertura (tocados ⊆ declarados), taxa de sobreposição entre subtarefas, e quantos `integration.conflict` históricos teriam sido evitados.

#### Ficha 4 — LLM nomeia alvos; o algoritmo particiona (grafo de conflito)
```
T = {(arquivo ou símbolo, intenção)}  ← scout/lead; sem agrupar, sem ondas
para cada alvo a:
    W[a] = {arquivo(a)} ∪ arquivos com referência estática afetada por a      # Roslyn/tree-sitter
           ∪ {f : confiança_co-mudança(arquivo(a) → f) ≥ θ e suporte ≥ s}     # git log
H = arquivos com grau de entrada/|arquivos| > 0,4 ou presentes em > k write-sets
remove H de todo W[a]; cria tarefa final de integração serial com H
G: aresta a–b se W[a] ∩ W[b] ≠ ∅
subtarefas = componentes conexas de G                     # disjuntas por construção
C1 → C2 se C2 consome símbolo público que C1 altera; ondas = níveis topológicos
se nº de componentes > slots: funde as menores pela maior afinidade (refs + co-mudança)
se uma componente concentra quase tudo: um worker só, sem paralelismo
```
- Dados: índice de referências (Roslyn `FindReferences` para C#; grafo de imports via tree-sitter para o resto); `git log --name-only` de 12–24 meses, descartando commits gigantes; repositório novo (poucas centenas de commits) dá sinal fraco de co-mudança. Substitui: o agrupamento em subtarefas, os write-sets declarados e a ordem das ondas que hoje o lead LLM produz; o lead passa a devolver só alvos e intenções. Evidência: Co-Coder (+11,3 e +14,0 pp, 1,8–2,1x, −28% a −35% de custo, em geração de repositórios Python); CodePlan (5/6 contra 0/6 em edições multi-arquivo, incluindo C#). Risco: alvo esquecido na localização vira escrita fora do write-set (precisa de guarda em tempo de execução e replanejamento); expansão por co-mudança com θ baixo funde tudo numa componente e mata o paralelismo; os limiares θ, s e k não têm valor validado na literatura lida e precisam de calibração por replay.

### Gaps
- Não encontrei medição de acurácia de predição do write-set completo (todos os arquivos) antes de qualquer LLM; os benchmarks de localização são dominados por correções de um arquivo.
- O Co-Coder não foi avaliado em manutenção de repositórios existentes nem em linguagens tipadas; a transferência para C# é suposição. O paper não reporta taxa de conflito.
- Não achei trabalho de 2025–2026 que combine co-mudança com grafo estático para planejar agentes paralelos; os números de co-mudança são de 2004 e de replicações lidas só em resumo. Um valor de ~30% de F-measure para regras de associação apareceu no resumo da busca sem fonte primária identificada.
- O paper de otimização por blocos (2610.30074) foi lido só no abstract; não sei como o grafo sobre blocos de código é construído nem os números de reparo de código.

## 5. Ajuste dos knobs do orquestrador com avaliações caras e ruidosas

### Takeaway
Com dezenas a poucas centenas de execuções reais, não dá para otimizar dezenas de knobs por otimização Bayesiana, SMAC ou irace: um conjunto de 60 tarefas pareadas só detecta diferenças de 10 pp em sucesso, e detectar 5 pp pede ~157. O realista é separar os knobs: os que são função pura de sinais já logados (timeouts, limiares de cota, limiares do detector de travamento) calibram-se offline no log, de graça; os que exigem execução real (esforço, modelo por papel, prompts) entram um por vez em teste pareado, medindo custo (contínuo, sensível) com guarda de não-inferioridade em sucesso.

### Cited Findings
- **Poder estatístico**: num desenho pareado com 60 tarefas, um teste exato pareado a α = 0,05 precisa de 6 pares discordantes na mesma direção, o que equivale a efeito mínimo detectável de 10 pp; o poder para um efeito de 5 pp é 0,079, e são necessárias 157 tarefas para 80% de poder nesse tamanho de efeito. — [arXiv 2611.21651](https://arxiv.org/html/2611.21651) (preprint de autor único, out/2026)
- **Ruído entre execuções em agentes de código**: na campanha de esforço com 25 tarefas do SWE-bench Verified, 7 resgates e 0 regressões deram p = 0,016, mas 6 resgates e 1 regressão deram p = 0,125; das dez tarefas discordantes do Sonnet 5, seis foram resolvidas por ambos os níveis de esforço ao repetir. — [arXiv 2608.01347](https://arxiv.org/html/2608.01347v6)
- **Parear reduz o erro**: o erro padrão do estimador pareado é menor que o do independente sempre que a correlação entre braços na mesma semente/tarefa é positiva, com ganho maior em orçamentos pequenos (só resumo da busca; simulação econômica multiagente, não código). — [arXiv 2512.24145](https://arxiv.org/pdf/2512.24145)
- A variância da média de uma avaliação agêntica depende do número de tarefas e do número de trials por tarefa; com poucas tarefas não se cobre a faixa de dificuldade (só resumo da busca). — [arXiv 2512.06710](https://arxiv.org/pdf/2512.06710)
- **Miller (Anthropic, 2024; só abstract)** trata as questões de uma avaliação como amostra de uma superpopulação e fornece fórmulas para comparar dois modelos e para planejar o experimento. — [arXiv 2411.00640](https://arxiv.org/abs/2411.00640)
- **Comparar políticas sobre execuções gravadas**: reexecutar trajetórias gravadas e pontuar patches intermediários permite comparar políticas de parada de forma pareada sem gerar trajetórias novas, desde que o replay preserve os estados relevantes (~6.000 execuções). — [arXiv 2611.22901](https://arxiv.org/abs/2611.22901) (só resumo)
- **BoLT (ICML 2026; só resumos secundários)**, benchmark de otimização caixa-preta para tarefas caras de LLM: BO com processo gaussiano em geral supera estratégias evolutivas e busca aleatória em hiperparâmetros e mistura de dados, mas nenhum método vence em todas as tarefas; em espaços discretos de alta dimensão e em otimização de prompt, funções de aquisição padrão (EI, UCB) estagnam e ficam indistinguíveis da busca aleatória. — [arXiv 2605.17000](https://arxiv.org/html/2605.17000v1); [ICML 2026](https://icml.cc/virtual/2026/83687)
- Escala real de buscas "eficientes" em pipelines de agentes: no AgentOpt, BO, hill climbing e eliminação de braços usaram ~3.400–4.600 avaliações de exemplo para escolher entre 81 combinações. — [arXiv 2604.06296](https://arxiv.org/html/2604.06296v2)
- **Inferência sempre válida**: p-valores e intervalos derivados do mSPRT mantêm o erro tipo I sob parada em momento dependente dos dados (pode-se olhar a qualquer instante); os resultados de otimalidade são para dados normais. — [Johari, Pekelis e Walsh, arXiv 1512.04922](https://arxiv.org/abs/1512.04922)
- **CUPED**: redução de variância ajustando a métrica por uma covariável pré-experimento via regressão linear; a covariável original de Deng et al. (2013) é a própria métrica no período anterior. — [LaunchDarkly, metodologia](https://launchdarkly.com/docs/guides/statistical-methodology/cuped); [arXiv 2312.02935](https://arxiv.org/html/2312.02935v1)
- **Switchback** (Bojinov, Simchi-Levi e Zhao, Management Science 2023): alterna o tratamento ao longo do tempo numa única unidade, com desenho minimax robusto, tratamento explícito de efeito de carryover (inclusive procedimento para identificar sua ordem) e p-valores exatos por randomização. — [arXiv 2009.00148](https://arxiv.org/abs/2009.00148v4)
- **GEPA** afirma obter ganhos grandes de qualidade de prompt com "poucos rollouts" e usar até 35x menos rollouts que RL. — [arXiv 2507.19457](https://arxiv.org/abs/2507.19457)

### Inferences
- **O que é realista com 60–300 execuções**: (a) decidir uma troca binária de grande efeito em sucesso (≥ 10–15 pp) com 30–60 tarefas pareadas; (b) decidir uma troca de efeito moderado em custo ou tempo com 20–40 pares, porque custo e duração são contínuos e fortemente correlacionados dentro da mesma tarefa; (c) triar até ~7 knobs binários com um fatorial fracionado de 8 configurações. Não é realista: superfície de resposta em dezenas de dimensões, nem distinguir 2–5 pp de sucesso.
- **Consequência de desenho**: a métrica primária de qualquer experimento de knob deve ser contínua (log da cota por tarefa, tempo até verde), com sucesso como guarda de não-inferioridade. Isso muda a pergunta de "B é melhor?" (indetectável) para "B é mais barato sem piora grosseira?" (detectável).
- **A maior economia é não rodar nada**: muitos dos "dezenas de limiares" são regras puras sobre sinais já gravados. Para um timeout, o log já contém a distribuição de durações das execuções que terminaram bem e mal; a curva P(sucesso depois de t | ainda rodando em t) dá o corte ótimo analiticamente. O mesmo vale para os limiares de cota 75%/90% (simular a política sobre a série de uso) e para o detector de travamento (quantas execuções saudáveis cada limiar teria matado). É a mesma lógica do replay de políticas de parada do paper 2611.22901, e é válida porque a decisão é de passo único (consistente com o alerta do relatório local de que replay não vale para troca de modelo).
- **BO/SMAC/irace/Optuna**: fazem sentido apenas sobre o simulador de log do item anterior, onde uma avaliação custa milissegundos; aí até busca em grade resolve. Sobre jobs reais, o resultado do BoLT (BO ≈ aleatório em espaços discretos de alta dimensão) e a escala do AgentOpt indicam que o orçamento disponível é uma a duas ordens de grandeza menor que o necessário.
- **Experimento online com usuário único**: randomizar por job é o padrão; o switchback só se justifica para knobs cujo efeito "vaza" entre jobs pela cota compartilhada (uma config gastona prejudica os jobs seguintes da mesma janela). Para esses, a unidade de alternância natural é a janela de cota (5 h ou a semana), e o carryover é exatamente o saldo de cota herdado. Poucas janelas ativas por mês significam pouco poder; usar só para knobs de política de cota.
- **Análogo de CUPED**: a covariável é o custo/dificuldade histórica da mesma tarefa do golden set sob a config de referência; parear na mesma tarefa é a forma mais forte. Análogo de interleaving: a corrida entre duas configs no mesmo job real (já apontada no relatório local como fonte de contrafactuais), amostrada em 5–10% dos jobs.
- **mSPRT nesta escala**: permite olhar o resultado a cada tarefa sem inflar falso positivo, o que combina com um fluxo lento de jobs; mas com n na casa das dezenas o teste só para cedo com efeitos enormes. Vale como regra de parada antecipada, não como multiplicador de poder.

#### Ficha 5A — Calibração offline de knobs reexecutáveis sobre o log
```
para cada knob k cuja decisão é função pura de sinais logados
        (timeout por worker/classe, limiares de cota, limiares do detector de travamento):
    para cada valor candidato v numa grade:
        reaplica a regra com v sobre as linhas do tempo gravadas dos jobs
        perda(v) = cota gasta em execuções que v cortaria tarde demais
                 + V · (sucessos que v teria cortado cedo demais)
    v* = argmin perda(v) nas semanas antigas; confirma nas semanas recentes (hold-out temporal)
exemplo, timeout: menor t tal que P(sucesso após t | rodando em t)·V < custo marginal de esperar
```
- Dados: eventos com timestamp por tentativa (já existem), ~100+ tentativas por (worker, classe) para percentis estáveis; zero execuções novas. Substitui: timeouts e limiares definidos à mão. Evidência: comparação pareada de políticas por replay de execuções gravadas (2611.22901); economia de 23% com uma regra simples de parada naquele estudo. Risco: censura — o log só mostra o que aconteceu sob o timeout antigo (execuções cortadas não revelam se teriam passado); afrouxar um limiar exige um período de coleta com o limiar relaxado.

#### Ficha 5B — Teste pareado sequencial para knobs que exigem execução real
```
hipótese: config B reduz cota por tarefa sem perder sucesso além de δ = 10 pp
para cada tarefa t do golden set, em ordem aleatória (A e B em worktrees limpos):
    d_t = log(cota_B) − log(cota_A);  s_t = sucesso_B − sucesso_A ∈ {−1, 0, +1}
    atualiza a sequência de confiança (sempre válida) da média de d
    perdas = #{s_t = −1}; ganhos = #{s_t = +1}
    se IC(d) inteiro < 0 e perdas − ganhos < 6 em 60 (proporcional): adota B, para
    se IC(d) inteiro > 0 ou perdas − ganhos ≥ 6: descarta B, para
teto: n = 50 tarefas; sem decisão → mantém A
triagem de vários knobs: fatorial fracionado 2^(7−4) = 8 configs × ~10 tarefas antes do teste pareado
```
- Dados: golden set de 30–50 tarefas; 60–100 execuções por knob testado. Substitui: ajuste manual por impressão. Evidência: MDE de 10 pp com 60 pares e 157 tarefas para 5 pp; seis de dez discordâncias desaparecendo na repetição. Risco: múltiplos testes em sequência inflacionam falsos positivos (corrigir ou exigir replicação antes de adotar); golden set pequeno superajusta.

### Gaps
- Não encontrei evidência direta de BO, SMAC, irace ou Optuna aplicados a um orquestrador de agentes com dezenas de avaliações reais; a conclusão de inviabilidade é por analogia (BoLT, AgentOpt) e pelos números de poder.
- Não encontrei fonte sobre inferência sempre válida para desfechos binários pareados em amostras pequenas (teste de sinal sequencial / e-values); a busca devolveu só o caso normal.
- A afirmação de que comparações não pareadas exigem 6,5–16,5x mais tarefas (atribuída pela busca ao paper 2611.22901) não aparece no abstract e não foi confirmada.
- Fatorial fracionado e a regra prática de "~10 avaliações por dimensão" para BO são conhecimento de livro-texto que não reconfirmei em fonte nesta rodada.
- O pacote `paired-eval` (PyPI), que traria McNemar, permutação e cálculo de tamanho amostral, apareceu na busca mas não foi verificado.

## 6. Esforço de raciocínio como knob contínuo

### Takeaway
A curva esforço→sucesso em agentes de código é côncava e satura cedo: o modelo mais forte já está na fronteira custo-sucesso em esforço baixo, o intermediário ganha de baixo para alto, e xhigh costuma ser dominado (2,4–4,5x o custo, mais timeouts e patches vazios, sem mais resolvidos). "Esforço baixo com retry" só vence "alto de uma vez" quando c_baixo < p_baixo × c_alto e há verificador confiável; nos números disponíveis isso vale para o modelo forte e dá empate no intermediário, e a única regra de escalonamento por evidência testada não melhorou a fronteira.

### Cited Findings
- **Campanha SWE-Effort (preprint, ago–set/2026, Apêndice N)**: 25 instâncias difíceis do SWE-bench Verified (patch de referência com ≥ 2 arquivos e ≥ 40 linhas), Claude Code 2.1.220, avaliador Docker oficial. Opus 5: 17/25 em low (US$ 0,75 por tarefa resolvida), 18/25 em high (US$ 1,89), 16/25 em xhigh (US$ 3,62). Sonnet 5: 12/25 em low (US$ 1,76), 19/25 em high (US$ 2,32), 17/25 em xhigh (US$ 3,00). — [arXiv 2608.01347](https://arxiv.org/html/2608.01347v6)
- No mesmo apêndice: xhigh contra low aumentou o custo faturado em 2,4–4,5x; para o Opus 5, low está na fronteira observada e xhigh vs low deu McNemar p = 1,0; para o Sonnet 5, high vs low teve 7 resgates e 0 regressões (p = 0,016) e xhigh é dominado por high; todos os seis timeouts e os quatro patches vazios ocorreram em high ou xhigh; a regra de escalonamento disparada por evidência não melhorou a fronteira (≈ sempre-xhigh no Sonnet 5; pior que sempre-low no Opus 5). Limitações: 25 tarefas, forte variação entre repetições, só Claude Code, só três níveis. — [arXiv 2608.01347](https://arxiv.org/html/2608.01347v6)
- No corpo do mesmo paper: num harness próprio (Sonnet 5, 5 tarefas fáceis, 15 execuções pareadas por braço), um controlador de esforço reduziu o custo médio por execução de US$ 0,2753 para US$ 0,0696 (−74,7%) com 15/15 de sucesso em todos os braços; sob o Claude Code o mesmo controlador cortou ~19%. Os autores tratam prompt, esforço e harness como fatores que interagem e definem eficiência como custo por tarefa bem-sucedida. — [arXiv 2608.01347](https://arxiv.org/html/2608.01347v6)
- **Sonar (vendor de análise estática, set/2025), GPT-5, > 4.400 tarefas Java**: taxa de aprovação funcional 75,37% (minimal), 80,50% (low), 81,96% (medium), 81,78% (high); custo por rodada do benchmark US$ 22 / 47 / 64 / 189; linhas de código 490 mil → 727 mil; issues por tarefa aprovada 3,90 / 3,88 / 4,57 / 5,50. O post chama medium de "sweet spot". Tarefas de função isolada, não agênticas. — [Sonar](https://www.sonarsource.com/blog/how-reasoning-impacts-llm-coding-models/)
- **Contraponto observacional (preprint de autor único, jul/2026; só resumo)**: 90 execuções construindo uma única aplicação a partir de uma especificação; subir de high para xhigh elevou as execuções "perfeitas de primeira" de 28% para 89% e cortou ~5x os prompts corretivos, por 9–29% a mais de custo. Uma aplicação, desenho observacional, modelos não nomeados no resumo. — [arXiv 2607.02436](https://arxiv.org/abs/2607.02436)
- **SlopCodeBench, out/2026 (texto secundário; só resumo da busca)**: xhigh custou entre 2,11x e 4,22x o medium sem passar de forma confiável em mais verificações estritas. — [Developers Digest](https://www.developersdigest.tech/blog/slopcodebench-october-2026-effort-xhigh-medium-opus-5-5)
- **Parar cedo**: parar quando o mesmo patch passa duas vezes economizou 23% em replicação pré-registrada, sem não-inferioridade de qualidade demonstrada; a economia possível em retrospecto varia de < 1% a 57% conforme modelo e scaffold. — [arXiv 2611.22901](https://arxiv.org/abs/2611.22901) (só resumo)
- **TokenEconomizer (preprint, out/2026; só resumo)** obtém −18,4% a −30,9% de custo de tokens em Claude Code, Codex e Copilot CLI com sucesso "comparável", sem mexer em esforço: injeta micro-habilidades operacionais, poda ferramentas irrelevantes e intervém em laços de falha improdutivos. — [arXiv 2610.22732](https://arxiv.org/abs/2610.22732)

### Inferences
- **Custo médio por execução implícito nos números do SWE-Effort** (derivação minha: custo por resolvida × resolvidas / 25): Opus 5 ≈ US$ 0,51 (low), 1,36 (high), 2,32 (xhigh); Sonnet 5 ≈ US$ 0,85 (low), 1,76 (high), 2,04 (xhigh). O par mais barato por tarefa resolvida é o modelo forte em esforço baixo (US$ 0,75), abaixo do modelo intermediário em qualquer esforço (US$ 1,76–3,00): nesse recorte, "modelo forte com pouco esforço" domina "modelo médio com muito esforço". Em cota de assinatura a conta pode inverter, porque o peso do modelo forte na cota não segue o preço de API.
- **Regra de cascata**: custo da cascata = c_lo + (1 − p_lo)·c_hi; ela é mais barata que alto-direto se e só se c_lo < p_lo·c_hi (supondo detecção perfeita de falha e que o alto resgata o que resgataria sozinho). Sonnet 5: 0,85 contra 0,48 × 1,76 = 0,85 → empate (custo esperado US$ 1,76 nos dois caminhos). Opus 5: 0,51 contra 0,68 × 1,36 = 0,92 → cascata custa ≈ US$ 0,95 contra US$ 1,36, para chegar no máximo a 18/25. Ou seja: a cascata paga quando o esforço baixo já acerta a maioria; quando acerta menos da metade, vá direto ao alto. Isso bate com o resultado empírico de que a regra de escalonamento do paper não melhorou a fronteira.
- **Onde o esforço extra parece valer**: tarefas longas de construção com custo alto de correção humana (o estudo observacional de 28% → 89% de acerto de primeira) e modelo intermediário em tarefa multi-arquivo. Onde não vale: modelo mais forte em tarefa de reparo, e xhigh como padrão em qualquer caso.
- **Efeitos colaterais do esforço alto que afetam o orquestrador**: mais código e mais issues por tarefa aprovada (Sonar), mais timeouts e patches vazios (SWE-Effort). Timeouts e limiares de travamento precisam escalar com o esforço, ou o orquestrador mata justamente as execuções em que pagou mais.
- **Esforço é o knob mais barato de testar**: é um parâmetro de uma linha por worker, e o efeito em custo é grande (2–4x), então cabe no teste pareado da Ficha 5B com 20–30 tarefas. Trocar o esforço no meio de uma sessão invalida o cache de prompt (ponto já registrado no relatório local), então o esforço deve ser fixado por tentativa, não ajustado por turno.

#### Ficha 6 — Política de esforço por (modelo, classe de tarefa) com regra de cascata
```
por (modelo m, classe k): estima p_lo, c_lo, p_hi, c_hi em pares no golden set (20–30 tarefas)
padrão(m, k) = menor esforço e tal que p_e está a ≤ δ do melhor p observado
cascata lo→hi só se  c_lo < p_lo · c_hi  e a falha é detectável pelo verificador
nunca xhigh como padrão; xhigh só por pedido explícito ou classe em que foi medido ganho
em falha verificada: trocar de família antes de subir esforço no mesmo modelo
timeout(m, k, e) = percentil 95 da duração medida naquele esforço   # não um valor único
fixar esforço por tentativa (mudar no meio invalida cache)
reavaliar a cada versão nova de modelo ou de CLI
```
- Dados: 20–30 tarefas pareadas × 2–3 níveis por modelo relevante (≈ 60–90 execuções por modelo); custo em cota e sucesso por nível. Substitui: níveis de esforço fixados à mão por worker. Evidência: SWE-Effort (low na fronteira para o modelo forte; high > low com p = 0,016 no intermediário; xhigh dominado; custo 2,4–4,5x); Sonar (medium ≈ high em sucesso a um terço do custo). Risco: amostras de 25 tarefas com alta variância entre repetições; semântica de "effort" difere entre fornecedores e versões; em assinatura, o custo relevante é % de cota e não foi medido por nenhuma fonte.

### Gaps
- Um resumo de busca citou um estudo em que "medium captura quase todo o ganho, high acrescenta 1,2 pp e multiplica o custo médio de reparo por 2,47"; não localizei a fonte (não está no abstract do TokenEconomizer nem no trecho lido do 2608.01347). Tratar como não verificado.
- Um resumo de busca atribuiu à Anthropic uma varredura de esforço no SWE-bench Pro para um modelo "Opus 5.5" (87,4% em low a US$ 0,11 por tarefa até 96,7% em xhigh a US$ 0,74, execução única); não achei a fonte primária. Tratar como alegação de vendor não verificada.
- Não há evidência sobre esforço por papel (planejador vs escritor vs crítico), nem sobre esforço em Codex CLI ou modelos Gemini em tarefas agênticas com custo por tarefa resolvida.
- Não há medição de "esforço baixo + retry em outra família" contra "esforço alto uma vez"; a única política adaptativa testada (escalonamento por evidência, mesmo modelo) falhou em melhorar a fronteira, com n = 25.
- Nenhuma fonte mede o custo de esforço em % de cota de assinatura; todas usam dólar de API.
