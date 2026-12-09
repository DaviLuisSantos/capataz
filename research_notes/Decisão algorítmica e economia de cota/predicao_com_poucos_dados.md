# Predição com poucos dados: métodos estatísticos sem LLM para prever sucesso de agente e confiar em patch

> **Convenções destas notas.** [P] = preprint ou resultado não replicado. [S] = li só o resumo ou o trecho devolvido pela busca; o número não foi conferido no texto integral. [F] = fonte fundacional citada de memória, não relida nesta sessão (usada só para o método, nunca para número de efeito). "Conta minha" = aritmética própria a partir de fórmula padrão, não número de fonte.
>
> **Veredito em uma leitura.** Nenhum método pesquisado quebra o platô de roteamento *pré-execução para acurácia* em agentes de código. A evidência de 2026 explica o porquê: 71–82% da variância do desfecho está entre tarefas (não entre execuções), a habilidade dos agentes é quase unidimensional (um modelo de Rasch aditivo explica quase tudo), e features baratas do enunciado dão AUC 0,56–0,60. O que estes métodos entregam é outra coisa: (a) comparar braços com 1,4–4× menos execuções usando corridas pareadas, (b) dar partida a um modelo novo com 10–25 tarefas do golden set, (c) uma probabilidade calibrada por tarefa para a regra de EV da cascata (economia de custo, não de acurácia), (d) um limiar de "aceitar sem revisão" com garantia estatística, cujo gargalo é rótulo e não matemática, e (e) detecção de drift mais rápida que esperar a taxa de sucesso cair.

## 1. Seleção de algoritmo por instância (SATzilla, SUNNY, ASlib): o que transfere para escolher agente por tarefa e o que esse campo aprendeu sobre seletor × melhor único × oráculo

### Takeaway
O campo de seleção de algoritmos mostra que um seletor só paga quando os solvers são fortemente complementares (oráculo 31,8× mais rápido que o melhor único) e as features são informativas; mesmo assim os melhores sistemas fecham só ~62–66% da distância até o oráculo, e em cenários de gap pequeno ou solvers estocásticos ficam *piores* que o melhor único. Agentes de código estão exatamente nesse regime ruim (gap pequeno, solver estocástico, features fracas), então a lição transferível não é "treine um seletor", é "meça o gap SBS–VBS primeiro e use escalonamento estático barato-depois-forte".

### Cited Findings
- A métrica padrão é o *closed gap*: (m_SBS − m_s)/(m_SBS − m_VBS); perto de 1 o seletor encosta no oráculo (VBS), perto de 0 ou negativo não supera o melhor único (SBS) — [sunny-as2, arXiv 2009.03107](https://arxiv.org/abs/2009.03107)
- Competição de 2015: o vencedor (zilla) deixou gap remanescente de 0,366 (todas as métricas) e 0,344 (PAR10), isto é, fechou ~63–66%; todos os sistemas fecharam mais da metade — [The Algorithm Selection Competitions 2015 and 2017, arXiv 1805.01214](https://arxiv.org/abs/1805.01214)
- Competição de 2017: o vencedor (ASAP.v2) deixou 0,38 de gap remanescente; os autores registram "pouco progresso" entre 2015 e 2017 (melhor PAR10 remanescente ~33% em 2015 contra ~38% em 2017) — [arXiv 1805.01214](https://arxiv.org/abs/1805.01214)
- O oráculo é um teto alto: nos cenários de tempo de execução de 2017 o VBS teve speedup médio de 31,8× sobre o SBS — [arXiv 1805.01214](https://arxiv.org/abs/1805.01214)
- Quem venceu: zilla (sucessor do SATzilla) usa random forests pareadas sensíveis a custo combinadas com *pre-solving schedules*; ASAP.v2 treina em conjunto um schedule de pré-solução e a seleção por instância, com hiperparâmetros default; Sunny-fkvar (schedules por kNN) foi o melhor nos cenários de tempo; abordagens de stacking ficaram em último — [arXiv 1805.01214](https://arxiv.org/abs/1805.01214)
- Onde o seletor perde para o melhor único: SAT12-RAND (2015), em que a maioria dos sistemas não superou o SBS apesar de o VBS ser 12× melhor, atribuído a solvers estocásticos de busca local e dados ruidosos de execução única; OPENML-WEKA-2017, em que 6 de 8 submissões ficaram com ≥95% de gap remanescente; mediana de gap remanescente ≥1,00 em SAT11-INDU, SAT12-RAND, OPENML-WEKA-2017 e CSP-Minizinc-Obj-2016 (1,59) — [arXiv 1805.01214](https://arxiv.org/abs/1805.01214)
- Sorte de semente decide ranking: o ASAP.v2 "provavelmente" se beneficiou de uma semente favorável num cenário (com a semente mediana teria ficado em 3º), e nenhuma diferença de 2015 foi estatisticamente significativa — [arXiv 1805.01214](https://arxiv.org/abs/1805.01214)
- Meta-seleção continua aberta: o melhor seletor *por cenário* dentre as submissões teria 29% de gap remanescente; nenhum sistema vai bem em todos os tipos de cenário — [arXiv 1805.01214](https://arxiv.org/abs/1805.01214)
- Custo de feature importa: em instâncias SAT industriais, calcular algumas features pode consumir mais da metade do orçamento de tempo — [arXiv 1805.01214](https://arxiv.org/abs/1805.01214)
- SUNNY é "preguiçoso" (sem treino de modelo): acha os k vizinhos por distância euclidiana nas features, escolhe o menor conjunto de solvers que resolve o máximo de vizinhos, reparte o orçamento de tempo proporcionalmente ao que cada um resolve, ordena por tempo médio e usa o SBS como solver de reserva; k default = √(nº de instâncias de treino) — [arXiv 2009.03107](https://arxiv.org/abs/2009.03107)
- Poucos dados bastam e mais dados não ajudam: no sunny-as2, depois de 200 instâncias de treino o closed gap médio oscila entre ~0,41 e ~0,46; o melhor resultado veio com limite de 5 features e schedule de 3 solvers — [arXiv 2009.03107](https://arxiv.org/abs/2009.03107)
- Mesmo afinado, o seletor fica negativo em cenários de gap pequeno (Mira −0,1891; TSP −0,0343; uma dobra isolada chegou a −9,3722); os autores dizem que isso é "mais provável" quando o gap SBS–VBS é pequeno e que a premissa de similaridade do kNN é "fraca, se não errada" — [arXiv 2009.03107](https://arxiv.org/abs/2009.03107)
- Em roteamento de LLM o gap até o oráculo é de 10–30 pp e o melhor roteador fica abaixo dele em todos os 5 benchmarks; o gargalo declarado é prever acerto por consulta — [arXiv 2606.07587](https://arxiv.org/html/2606.07587) [P][S]
- Um roteador agêntico recente (Switchcraft, Microsoft) relata fechar 37% do gap de acurácia até um oráculo que escolhe o modelo correto mais barato (89,4%) — [Microsoft Research, arXiv 2605.07112](https://www.microsoft.com/en-us/research/wp-content/uploads/2026/05/2605.07112v1.pdf) [P][S]
- Agentes de código são solvers estocásticos: com ~4,8 execuções do mesmo modelo por tarefa, 17,7% das tarefas têm desfechos mistos — [What Makes Software Issue Resolution Tasks Difficult for Agents?, arXiv 2608.18280](https://arxiv.org/abs/2608.18280) [P]
- Reiniciar não bate continuar: em 147.002 execuções, a continuação ininterrupta dominou políticas de restart na fronteira custo×resolução em 216 de 224 configurações; o restart aprendido ganhou no máximo 1,98 pp e perdeu até 0,66 pp contra restart aleatório — [Continue or Restart?, arXiv 2610.35971](https://arxiv.org/abs/2610.35971) [P]

### Inferences
- **Explicação do platô pela ótica de seleção de algoritmos.** O campo fechou ~2/3 do gap quando o oráculo valia 31,8×. Em LLM/agentes o oráculo vale 10–30 pp, os "solvers" são estocásticos (o caso SAT12-RAND, em que quase ninguém bateu o SBS) e parte do gap medido com execução única é sorte, não complementaridade real. O platô não é falta de algoritmo; é a combinação gap pequeno + ruído + features fracas, que a literatura de 2015–2017 já mostrava ser o regime em que seletor perde.
- **Ficha 1A — Medir o gap SBS–VBS local antes de qualquer seletor (novo, barato).**
  ```
  Para cada tarefa j que foi corrida por ≥2 famílias (corridas + golden set):
    VBS_j = 1 se algum braço passou;  SBS = braço com maior taxa nessas tarefas
  gap = média(VBS_j) − taxa(SBS)
  closed_gap(política) = (taxa(política) − taxa(SBS)) / gap
  Correção de ruído: se a tarefa foi repetida, usar P(passa) por braço em vez de 0/1;
    gap_real ≤ gap_observado (execução única infla o oráculo).
  ```
  Dados: só as corridas e o golden set já existentes. Alimenta: `capataz stats` (uma linha "SBS, VBS, gap, closed gap do bandit"). Evidência: métrica padrão das competições. Amostra mínima: ~100–200 tarefas corridas para estimar um gap de 5–10 pp com erro-padrão de ~2–3 pp (conta minha: √(g(1−g)/n)). Risco: corridas concentradas em tarefas difíceis inflam o gap. Veredito: fazer antes de tudo; se o gap corrigido for <5 pp, nenhum seletor por tarefa vale o esforço e o trabalho deve ir para custo e verificação.
- **Ficha 1B — Escalonamento estático no estilo SUNNY/3S ("A por orçamento t, depois B").**
  ```
  Matriz M[tarefa, braço] = (passou?, custo, duração) das corridas e do golden set
  Para cada ordem de ≤3 braços e cada teto c_1 no braço barato (grade de quantis):
    EV = Σ_j [ V·1(algum passo da ordem resolve j dentro do teto) − custo gasto ]
  Escolher (ordem, tetos) de maior EV; braço de reserva = SBS
  Teto por braço: quantil 90–95% da duração/custo das execuções que PASSARAM
  K ≤ 8 → força bruta (≤ 400 ordens × poucos tetos); sem features de instância
  ```
  Dados: matriz completa só existe em corridas e golden set (nas tarefas comuns só se vê o braço escolhido). Alimenta: a regra ex-ante de EV da cascata (seção 4.4 do relatório local) com ordem e tetos estimados dos dados em vez de fixados à mão. Evidência: todos os vencedores de 2015 e 2017 combinam schedule de pré-solução com seleção; no sunny-as2 um schedule de 3 solvers foi o melhor. Amostra mínima: ~100 tarefas com matriz completa. Risco: a evidência de 2026 de que continuar bate reiniciar em 216 de 224 configurações vale contra *abortar cedo*; o teto tem de ser na cauda (quantil alto dos sucessos), não um corte agressivo. Veredito: é a ideia do campo que melhor transfere; substitui parâmetros fixos, não o bandit.
- **Ficha 1C — Classificação pareada sensível a custo (SATzilla 2012/zilla).** Um classificador por par de braços, ponderado pela diferença de desempenho, e votação. Com 4–8 braços são 6–28 modelos, e cada um só aprende de tarefas em que os dois braços rodaram (corridas). Com algumas dezenas de corridas por mês e desfechos discordantes numa fração delas, sobram poucos exemplos informativos por par. Veredito: exagero nesta escala; não vai bater o bandit.
- **Ficha 1D — Predição de custo/duração (linha "algorithm runtime prediction", Hutter et al. [F] [arXiv 1211.0906](https://arxiv.org/abs/1211.0906)).** Regressão ridge em log(duração) e log(custo) por braço com as mesmas features da seção 5. Custo e duração são muito menos ruidosos que passa/falha, então são previsíveis com menos dados; servem para tetos (1B) e para pressão de cota. Veredito: útil e barato, mas não melhora acurácia.
- Lições de dados pequenos que valem para qualquer modelo local: no máximo ~5 features, ~200 instâncias já saturam, validação cruzada aninhada, e desconfiar de qualquer ganho que dependa de uma semente.

### Gaps
- Não encontrei trabalho que aplique o arcabouço ASlib (closed gap, schedules) diretamente a agentes de código ou a CLIs com cota; a ponte acima é inferência minha.
- Não há medida pública do gap SBS–VBS entre Claude Code, Codex CLI e Gemini nas mesmas tarefas com repetição (para separar complementaridade de sorte).
- Os números do 3S e do SATzilla originais não foram relidos; usei o relatório das competições, que os resume.

## 2. Teoria de resposta ao item (IRT) para modelos e tarefas: eficiência amostral, partida a frio por teste adaptativo e evidência em tarefas de código

### Takeaway
IRT é o método com mais evidência nova em código (três preprints de 2026): um modelo de Rasch com habilidade = modelo + scaffold e dificuldade por tarefa prevê desfechos com AUC ~0,92–0,95 quando a tarefa é conhecida, e 10–25 tarefas escolhidas por informação de Fisher recuperam a habilidade de um agente novo com correlação 0,94–0,98. O limite é estrutural: a dificuldade só é identificável em tarefas repetidas (golden set, corridas); numa tarefa nova de produção, IRT vira regressão logística com covariáveis (seção 4) e herda o AUC fraco das features pré-execução.

### Cited Findings
- Modelo (2PL): p(u_ij = 1) = logistic(a_j(θ_i − b_j)); informação de Fisher do item: I = a_j² · p · (1 − p); seleção adaptativa escolhe o item de maior informação na habilidade corrente, com estimação MAP — [Fluid Language Model Benchmarking, arXiv 2509.11106](https://arxiv.org/abs/2509.11106)
- IRT explicativo para agentes de código: logit P(y_aj = 1) = β₀ + (μ_modelo + γ_scaffold + δ_par) − x_jᵀβ − ε_j; ajustado por máxima verossimilhança com aproximação de Laplace (lme4::glmer) — [Model or Scaffold?, arXiv 2611.41619](https://arxiv.org/abs/2611.41619) [P, autor único]
- Partição de variância da habilidade (modelo / scaffold / par): SWE-bench Verified, núcleo conectado, 81% / 14% / 5% (intervalos largos); Terminal-Bench 2.0, 88% / 8% / 4% — [arXiv 2611.41619](https://arxiv.org/abs/2611.41619) [P]
- Teste adaptativo em SWE-bench (execuções retidas): correlação com a habilidade do benchmark inteiro de 0,94 com 10 tarefas adaptativas, 0,98 com 25 (aleatório: 0,95) e 0,99 com 50 (aleatório: 0,97); com 25 tarefas adaptativas a taxa de resolução esperada ficou em média a 3,2 pontos da real — [arXiv 2611.41619](https://arxiv.org/abs/2611.41619) [P; os autores avisam que a checagem reutiliza execuções que também definiram as dificuldades, o que a favorece um pouco]
- Prever par modelo–scaffold nunca visto junto (ambos já vistos separados): erro absoluto médio de 7,4 pontos no SWE-bench contra 13,7 da regra aditiva simples e 19,3 da média geral; 4,1 contra 12,1 e 18,4 no Terminal-Bench — [arXiv 2611.41619](https://arxiv.org/abs/2611.41619) [P]
- A discriminação vem da tarefa, não do agente: AUC dentro da execução de 0,92 no SWE-bench, igual ao da taxa de resolução da tarefa; Rasch ajusta pior que 2PL, mas os rankings quase não mudam — [arXiv 2611.41619](https://arxiv.org/abs/2611.41619) [P]
- Agent Psychometrics: modelo σ(θ_LLM + θ_scaffold − β_j), com β_j previsto por regressão ridge sobre features da tarefa em dois estágios; 38 LLMs e 112 combinações LLM–scaffold; quatro benchmarks — [arXiv 2604.00594](https://arxiv.org/abs/2604.00594) [P, workshop ICLR 2026]
- AUC em tarefas retidas, SWE-bench Verified: baseline (taxa média do agente) 0,718; embeddings 0,824; features de LLM-juiz 0,841; combinado 0,842; oráculo IRT (tarefa conhecida) 0,945. No SWE-bench Pro: 0,657 / 0,753 / 0,742 / 0,759 / 0,918 — [arXiv 2604.00594](https://arxiv.org/abs/2604.00594) [P]
- Agentes retidos (partida a frio de combinação nova): SWE-bench Verified, baseline 0,845, IRT com features de agente 0,936, oráculo 0,949; decompor habilidade em LLM + scaffold custa só 0,0005 de AUC — [arXiv 2604.00594](https://arxiv.org/abs/2604.00594) [P]
- Seleção adaptativa de tarefas bate a aleatória para orçamentos abaixo de 30 tarefas — [arXiv 2604.00594](https://arxiv.org/abs/2604.00594) [P]
- Limite declarado: LLM ou scaffold nunca visto não é tratável (são variáveis categóricas), e a previsão para benchmark fora da distribuição fica muito abaixo do oráculo (0,696 contra 0,909 no SWE-bench Pro) — [arXiv 2604.00594](https://arxiv.org/abs/2604.00594) [P]
- Fluid Benchmarking: com 10 itens, distância de rank 10,1 contra 20,0 da amostragem aleatória e variância 10,7 contra 29,0; com 500 itens o ganho cai para 0,8; parâmetros de item ajustados com 102 modelos; modelos multidimensionais "não trouxeram melhoria consistente de ajuste"; os autores dizem que o modelo IRT "deve ser atualizado regularmente" — [arXiv 2509.11106](https://arxiv.org/abs/2509.11106)
- Em produção (agente de analytics, 519 questões, 574 execuções em 52 dias): com k=100, subconjunto estratificado por dificuldade + estimador IRT deu erro de 2,65 pp contra 2,94 pp da amostragem aleatória; com k=200, teste adaptativo 2PL multidimensional deu 1,03 pp contra 1,79 pp; k-means sobre features IRT ficou *pior* que aleatório a partir de k=200 — [Efficient Benchmarking in Production, arXiv 2609.21267](https://arxiv.org/abs/2609.21267) [P]
- No mesmo estudo, calibrar com 1 dia (14 execuções) deu 1,41 pp contra 1,40 pp com 4 semanas, e subconjuntos calibrados num agente transferiram para cinco outras famílias (melhor que aleatório em 11 de 12 orçamentos) — [arXiv 2609.21267](https://arxiv.org/abs/2609.21267) [P]
- tinyBenchmarks: 100 exemplos por cenário; o melhor estimador IRT estima a acurácia no MMLU (14 mil itens) a ~1,9% do valor real — [arXiv 2402.14992](https://arxiv.org/abs/2402.14992) [S]
- metabench: 858 itens (<3% dos 28.632 originais), erro absoluto médio de 1,08% por benchmark — [arXiv 2407.12844](https://arxiv.org/abs/2407.12844) [S]
- ATLAS relata até 90% de redução de itens com regra de parada por precisão — [arXiv 2511.04689](https://arxiv.org/abs/2511.04689) [P][S]
- IRT-Router (ACL 2025) usa IRT com embeddings de consulta para rotear entre 20 LLMs em 12 datasets; é roteador aprendido sobre embeddings, fora do escopo pedido — [ACL Anthology](https://aclanthology.org/2025.acl-long.761/) [S]

### Inferences
- **Por que isso explica o platô.** Se um Rasch aditivo (uma habilidade por braço, uma dificuldade por tarefa) chega a 0,0005 de AUC do modelo completo e modelos multidimensionais não melhoram o ajuste, então a ordem dos braços é praticamente a mesma em todas as tarefas. Num mundo unidimensional o melhor braço é o melhor em tudo e rotear por acurácia rende zero; o que sobra é rotear por custo (tarefa fácil vai para o barato). Isso bate com o achado do relatório local de que roteamento corta custo e não melhora resolução.
- **Ficha 2A — Rasch conjunto no golden set + corridas (substitui a tabela de taxa por braço do golden set).**
  ```
  P(y_aj = 1) = σ(θ_a − b_j)          a = braço, j = tarefa repetida
  θ_a ~ N(μ_família(a), τ²)            prior de família (partida a frio)
  b_j ~ N(0, σ_b²)
  Ajuste: Newton/IRLS penalizado nos (K + J) parâmetros (ver ficha 4A)
  Saída: θ_a com erro-padrão; b_j; informação I_j(θ) = p(1 − p)
  ```
  Dados: matriz braço × tarefa do golden set e das corridas, com repetições. Alimenta: a raiz global do bandit (média e força do prior por braço) e o relatório de stats. Vantagem sobre taxa por braço: corrige o fato de que o bandit manda tarefas diferentes para braços diferentes (taxa bruta confunde habilidade com dificuldade do que o braço recebeu). Amostra mínima (conta minha): erro-padrão de b_j ≈ 1/√(n_j · p(1−p)); com 12 observações por tarefa dá ~0,58 logit, com 18 dá ~0,47. Serve para classificar em fácil/médio/difícil, não para 2PL: com 4–8 "respondentes" a discriminação a_j não é estimável, ficar em Rasch. Risco: superinterpretar diferenças de θ dentro do erro.
- **Ficha 2B — Teste adaptativo para modelo novo (substitui "20 puxadas forçadas").**
  ```
  θ̂ ← μ_família; prec ← 1/τ²
  repetir até SE(θ̂) ≤ alvo ou m = m_max:
    j* = argmax_j  p_j(1 − p_j),  p_j = σ(θ̂ − b_j)   (tarefas ainda não usadas)
    rodar tarefa j*, observar y
    θ̂ ← MAP (2–3 passos de Newton);  prec ← 1/τ² + Σ p_j(1 − p_j)
  SE(θ̂) = 1/√prec
  ```
  Tamanho do núcleo: ~10–20 linhas de C# além do ajuste da ficha 2A. Evidência: 10 tarefas → r=0,94; 25 → 0,98 (aleatório 0,95); adaptativo bate aleatório abaixo de 30 tarefas. Conta minha: no melhor caso (todas com p≈0,5, informação 0,25) o erro-padrão é 2/√m: 0,63 logit com 10 tarefas, 0,40 com 25; perto de p=0,7 isso é ±8 pp (1 erro-padrão) com 25 tarefas, contra ±9 pp de 25 tarefas aleatórias na contagem Beta. O ganho real do adaptativo vem de não gastar execuções em tarefas com p≈0,95 (informação 0,0475, 5,3× menor que em p=0,5). Na prática: ~15–25 tarefas escolhidas no lugar de ~30–50 aleatórias. Veredito: ganho modesto (da ordem de 1,5–2× em execuções); com golden set de 20–50 tarefas, uma versão mais simples dá quase o mesmo: **podar do golden set as tarefas que todos passam ou todos falham** e rodar um subconjunto fixo estratificado por dificuldade (que foi o recomendado no estudo de produção).
- A decomposição habilidade = modelo + scaffold sugere um prior melhor para braço novo: "Sonnet no CLI X" herda do efeito do modelo em outros CLIs e do efeito do CLI com outros modelos. Com 4–8 braços isso só funciona se houver cruzamento (o mesmo modelo em mais de um CLI, como Claude no Antigravity e no Claude Code).
- IRT multidimensional não se justifica: a evidência em LLMs é de que não melhora o ajuste, e com 4–8 braços não é identificável.

### Gaps
- Nenhuma das fontes de IRT em código usa menos de dezenas de agentes para calibrar itens; o comportamento com 4–8 braços e 30–50 tarefas é extrapolação minha.
- As dificuldades de Rasch estimadas em benchmark público não transferem para um golden set privado; não há fonte sobre quantas repetições por tarefa bastam nesse caso.
- Não li o trecho final do Agent Psychometrics (tamanho exato por benchmark e detalhes do experimento adaptativo).

## 3. Comparações pareadas a partir de corridas (Bradley–Terry, TrueSkill/Glicko, Elo contextual): quanta informação uma corrida de 3 acrescenta e como combinar com sucesso/falha

### Takeaway
Uma corrida verificada por testes não é uma "preferência" entre modelos, é um bloco de 2–3 desfechos binários na mesma tarefa; pelo resultado de Andrich, condicionar nesse bloco transforma o Rasch em Bradley–Terry, então um único modelo logístico com efeito de tarefa absorve corridas e execuções isoladas sem precisar de Elo separado. O valor da corrida é o pareamento: como a maior parte da variância é entre tarefas, comparar braços na mesma tarefa rende de 1,4× a 4× mais informação por execução do que execuções isoladas (conta minha), mas só os desfechos discordantes informam.

### Cited Findings
- Bradley–Terry é a forma condicional do Rasch dicotômico (Andrich, 1978): condicionando em distinguir qual dos dois respondeu melhor ao mesmo item, a probabilidade resultante é a de Bradley–Terry e o parâmetro do item some — [The many routes to the ubiquitous Bradley–Terry model, arXiv 2312.13619](https://arxiv.org/abs/2312.13619)
- Parear respostas do mesmo "usuário" a dois itens gera comparações item–item que seguem Bradley–Terry–Luce, com verossimilhança BTL condicional ao grafo de comparações — [Random pairing MLE for estimation of item parameters in Rasch model, arXiv 2406.13989](https://arxiv.org/abs/2406.13989)
- Empates: a extensão de Davidson–Beaver do Bradley–Terry para empates não permite separar os parâmetros como o Rasch permite — [Rasch Measurement Transactions](https://www.rasch.org/rmt/rmt92d.htm)
- Em arenas de LLM, Elo não trata empates, que são fração notável das comparações; há extensões com modelo de empate, e a conversão usual é R_i = 400·log10(γ_i) — [A Statistical Framework for Ranking LLM-Based Chatbots, arXiv 2412.18407](https://arxiv.org/abs/2412.18407) [S]
- A variância do desfecho está concentrada entre tarefas: correlação intraclasse de 0,713–0,815 em quatro combinações modelo–framework (147.002 execuções) — [Continue or Restart?, arXiv 2610.35971](https://arxiv.org/abs/2610.35971) [P]
- Cerca de 70% da variância do desfecho está entre unidades modelo–tarefa em outro corpus (17 modelos, 134 tarefas) — [Disentangling Task Difficulty from Run-Level Failure, arXiv 2610.05572](https://arxiv.org/abs/2610.05572) [P]
- Com o mesmo modelo repetido ~4,8 vezes, só 17,7% das tarefas têm desfecho misto — [arXiv 2608.18280](https://arxiv.org/abs/2608.18280) [P]
- O Chatbot Arena trocou Elo online por MLE de Bradley–Terry em lote para eliminar dependência de ordem — [arXiv 2403.04132](https://arxiv.org/abs/2403.04132) (via relatório local, não relido)

### Inferences
- **Ficha 3A — Modelo único para corridas e execuções isoladas (substitui o "Bradley–Terry do modo duelo" como modelo à parte).**
  ```
  Toda observação (braço a, tarefa j):  logit P(passou) = θ_a − b_j
  Tarefa isolada:  b_j = x_jᵀβ + r_repo            (sem efeito próprio; 1 obs não identifica)
  Tarefa corrida:  b_j = x_jᵀβ + r_repo + u_j,  u_j ~ N(0, σ_u²)
  Equivalência: dado que exatamente 1 de {A,B} passou na tarefa j,
     P(foi A) = e^θA / (e^θA + e^θB)              (Bradley–Terry; b_j cancela)
  Corrida em que todos passam ou todos falham: não informa θ_A − θ_B,
     só informa b_j (e, por x_j, o modelo de dificuldade)
  ```
  Dados: os eventos de corrida já gravados. Alimenta: o mesmo ajuste da ficha 4A; não é um componente novo (um Bradley–Terry isolado por iterações MM teria ~15 linhas, mas jogaria fora as execuções isoladas). Risco: se o desempate da corrida escolhe entre vários que passaram (tamanho do diff, revisor), essa ordem é sinal extra que este modelo ignora; dá para acrescentar depois um termo ordinal, mas é o primeiro lugar em que eu cortaria complexidade.
- **Quanto uma corrida acrescenta (conta minha, premissas explícitas).** Seja d a fração de tarefas em que dois braços discordam. Variância da diferença de taxas com N execuções repartidas em K braços: desenho isolado = 2p(1−p)K/N; desenho em corrida = (d − Δ²)K/N. Razão ≈ 2p(1−p)/d. Com p=0,7: d=0,30 → 1,4×; d=0,20 → 2,1×; d=0,10 → 4,2×. O valor de d entre famílias diferentes não está na literatura que li; para o mesmo modelo é baixo (17,7% de tarefas mistas em ~4,8 repetições), entre famílias deve ser maior. **Medir d nos logs de corrida existentes é o primeiro passo** e custa uma consulta SQL.
- **Limite de precisão.** Com m pares discordantes e probabilidade p de A vencer, o erro-padrão do log-odds é ≈ 1/√(m·p(1−p)): m=30 → 0,37 logit (±0,73 no IC de 95%, ~±127 pontos de Elo); m=100 → 0,20. Ou seja, com poucas dezenas de corridas discordantes só se detectam diferenças grandes entre braços.
- **Corrida de 3 contra corrida de 2.** A terceira execução acrescenta 2 pares ao custo de 1 execução, mas os três pares não são independentes; o ganho marginal é positivo e decrescente. Vale quando o objetivo é cobertura (alguém passar) e a comparação vem de brinde; como instrumento de medida pura, duas famílias em mais tarefas rende mais que três famílias em menos tarefas (inferência, sem fonte).
- **TrueSkill e Glicko** ([F]: [TrueSkill](https://www.microsoft.com/en-us/research/publication/trueskilltm-a-bayesian-skill-rating-system/), [Glicko](http://www.glicko.net/glicko/glicko.pdf)) acrescentam incerteza por jogador e, no Glicko, um desvio que cresce com o tempo sem jogar. Com K ≤ 8 e reajuste em lote custando milissegundos, não dão nada que a ficha 4A com desconto temporal não dê; a única ideia a copiar é "inflar a incerteza de um braço quando ele muda" (seção 7). Elo contextual com features recai no problema da seção 5 (features fracas). Dueling bandits é estratégia de exploração para feedback só pareado e não se aplica, porque aqui existe desfecho absoluto por braço.

### Gaps
- Não achei fonte que meça a taxa de discordância entre famílias de modelos em tarefas de código com repetição, nem o ganho de eficiência do desenho pareado nesse domínio; as razões acima são derivação minha.
- Não reli TrueSkill, Glicko nem a literatura de dueling bandits nesta sessão.

## 4. Bayes hierárquico / pooling parcial com covariáveis (regressão logística de efeitos mistos) contra braços Beta independentes: ganho esperado com n≈200–1000 e o ajuste mais simples

### Takeaway
A regressão logística de efeitos mistos (efeitos aleatórios cruzados de modelo, família, repositório e tipo, mais poucas covariáveis) é o mesmo modelo do IRT explicativo e cabe em ~150 linhas de C# com IRLS penalizado e Cholesky. O ganho sobre braços Beta *independentes* é grande em teoria (encolhimento corta o erro quadrático a menos de um terço no exemplo clássico), mas o bandit atual já é hierárquico; o ganho incremental realista é probabilidade mais bem calibrada, partida a frio por família e uso coerente das corridas, não um salto de acurácia.

### Cited Findings
- No exemplo clássico de Efron e Morris (18 jogadores, 45 rebatidas cada), o erro quadrático total das médias observadas foi 0,077 — [Efron & Morris 1977](https://gwern.net/doc/statistics/bayes/1977-efron.pdf) [S]; e o do estimador de James–Stein foi menos de um terço disso — [Efron, The Future of Indirect Evidence, arXiv 1012.1161](https://arxiv.org/abs/1012.1161) [S]
- O modelo de efeitos cruzados para agentes de código foi ajustado por Laplace com lme4::glmer; o termo de interação modelo×scaffold é estatisticamente necessário (χ²(1) = 184,9 no núcleo do SWE-bench) mas pequeno (desvio-padrão de 0,31 logit no Terminal-Bench) — [arXiv 2611.41619](https://arxiv.org/abs/2611.41619) [P]
- Pooling parcial com termo de par vence regras simples em combinação não vista: 7,4 contra 13,7 (aditiva) e 19,3 (média geral) pontos de erro no SWE-bench — [arXiv 2611.41619](https://arxiv.org/abs/2611.41619) [P]
- Os intervalos de 95% simulados para pares não vistos cobriram a verdade em 82% a 92% das vezes, abaixo do nominal — [arXiv 2611.41619](https://arxiv.org/abs/2611.41619) [P]
- Prever dificuldade por ridge em dois estágios (IRT congelado, depois regressão nas features) foi suficiente para os resultados do Agent Psychometrics — [arXiv 2604.00594](https://arxiv.org/abs/2604.00594) [P]
- Modelo linear perde para árvore neste problema: com as 54 features estáticas, regressão logística deu AUC 0,750 contra 0,863 do XGBoost — [arXiv 2608.18280](https://arxiv.org/abs/2608.18280) [P]
- Tamanho de amostra para modelo de desfecho binário depende do número de parâmetros candidatos, da proporção do desfecho e do R² esperado; a regra de "10 eventos por variável" é considerada genérica demais, e o tamanho efetivo é aproximadamente o mínimo entre eventos e não-eventos — [Riley et al., BMJ 2020](https://doi.org/10.1136/bmj.m441) [S]
- Os critérios de Riley ficam enviesados para modelos de força preditiva alta, segundo simulação de 2024 — [BMC Medical Research Methodology](https://link.springer.com/article/10.1186/s12874-024-02268-5) [S]
- Em seleção de algoritmos com dados pequenos, limitar a 5 features deu a melhor média — [arXiv 2009.03107](https://arxiv.org/abs/2009.03107)

### Inferences
- **Ficha 4A — GLMM logístico por IRLS penalizado + Laplace (substitui a estimativa por célula Beta; a amostragem de Thompson e o log de propensão continuam como estão).**
  ```
  η_i = μ + a_braço + f_família + r_repo + k_tipo + (a×r)_braço,repo + x_iᵀβ  [+ u_tarefa em corridas]
  p_i = σ(η_i);  peso temporal w_i = 2^(−Δt_i / H)
  Prior: cada bloco g ~ N(0, τ_g²)  ⇒  penalidade ridge Λ = diag(1/τ_g²)
  Newton/IRLS até convergir (5–10 iterações):
    W = diag(w_i · p_i(1 − p_i));   z = Xβ + (y − p)/(p(1 − p))
    β ← (XᵀWX + Λ)⁻¹ XᵀW z                    (Cholesky d×d, d ≈ 30–50)
  Posterior aproximado (Laplace): β ~ N(β̂, Σ),  Σ = (XᵀWX + Λ)⁻¹
  Variâncias (Bayes empírico, passo EM): τ_g² ← (Σ_{j∈g} β̂_j² + Σ_jj) / m_g
  Predição p/ decisão: amostrar β̃ ~ N(β̂, c·Σ), c ≥ 1 (inflar; ver risco)
  ```
  Dados: os mesmos eventos já logados (braço, família, repositório, tipo, features da seção 5, desfecho, data). Alimenta: `m_pai` e a força do prior do bandit hierárquico, ou diretamente o p da regra de EV da cascata. Tamanho do núcleo: ~100–150 linhas de C# (montagem de X esparso, Cholesky denso d ≤ 50, laço de Newton); nenhuma dependência. Referência de comportamento: `lme4::glmer` (Laplace), grande demais para portar, serve para validar os números offline.
- **Ganho esperado, dito com honestidade.** Contra Beta independentes o ganho é o do encolhimento (ordem de 3× em erro quadrático quando há muitas células com poucos dados). Contra o bandit atual, que já encolhe em `global → tipo → repo×tipo`, o que muda é: (1) efeitos cruzados em vez de aninhados (o efeito de um braço num repositório é compartilhado entre tipos de tarefa; célula vazia herda dos dois lados); (2) prior de família para modelo novo; (3) covariáveis contínuas; (4) corridas entram no mesmo ajuste. Com AUC de 0,56–0,60 para features baratas (seção 5), o item (3) rende pouco. Eu esperaria melhora de calibração (Brier) e de partida a frio, e nenhuma mudança visível na taxa de resolução; isso é hipótese a testar offline com os logs.
- **Amostra mínima (conta minha).** Com ~200–300 desfechos por mês e taxa de sucesso de ~70%, há ~60–90 falhas por mês; pela heurística de eventos por parâmetro isso sustenta ~6–9 coeficientes *fixos*; os efeitos aleatórios contam menos porque são encolhidos. Regra prática: até ~300 desfechos, só interceptos aleatórios (braço, família, repositório, tipo) e no máximo 2–3 covariáveis; interação braço×repositório e 5 covariáveis a partir de ~600–1000. Abaixo de ~150 desfechos o modelo devolve essencialmente os priors e não ganha do bandit.
- **Ruído irredutível por braço.** Com 50 tarefas num mês e p=0,7, o erro-padrão da taxa é 6,5 pp (IC de 95% ±12,7 pp) e a diferença entre dois braços tem ±18 pp. Nenhum algoritmo de estimação contorna isso; só o pareamento (seção 3) e covariáveis que expliquem variância entre tarefas reduzem.
- **Risco principal.** Intervalos de Laplace otimistas (cobertura de 82–92% na fonte) levam a exploração de menos; por isso o fator c ≥ 1 e a manutenção do piso de exploração. Segundo risco: efeitos lineares perdem interações que árvores capturam (0,750 contra 0,863), mas árvore com n=300 superajusta.
- Alternativa ainda mais simples que cobre boa parte do valor: manter as células Beta e só trocar a origem do prior (`m_pai`) pela predição de uma regressão logística ridge com 4–6 colunas. É o mesmo encaixe que o relatório local propôs para o kNN, com um modelo de 6 parâmetros no lugar.

### Gaps
- Não achei comparação publicada entre GLMM e bandit Beta hierárquico em roteamento de agentes com n≈200–1000; o "ganho incremental pequeno" é julgamento meu.
- O número exato do erro de James–Stein no exemplo do beisebol não apareceu no trecho lido (só "menos de um terço").
- Não verifiquei as fórmulas de Riley no texto integral; usei só o enquadramento.

## 5. Features baratas e sem LLM de dificuldade da tarefa disponíveis antes da execução: o que as análises de 2025–2026 dizem que prevê sucesso e com que força

### Takeaway
A dificuldade é altamente previsível quando se conhece a tarefa ou o patch correto (AUC 0,85–0,95) e fracamente previsível só com o que existe antes de rodar: contagens do enunciado dão AUC 0,56–0,60, e mesmo features extraídas por LLM do enunciado chegam a ~0,79 partindo de um baseline de 0,72. O sinal forte está em quão fragmentada é a mudança necessária e na escala do repositório, e nada disso foi medido com proxies pré-execução como "número e espalhamento de arquivos candidatos".

### Cited Findings
- Estudo com 45.769 tarefas, 1.553 repositórios e um agente (Qwen3-Coder-480B no OpenHands), 54 features estáticas, AUC por grupo (XGBoost, alvo "algum sucesso"): só patch de referência 0,846; só repositório 0,839; **só prompt 0,599**; patch + repositório 0,861; tudo 0,863 — [arXiv 2608.18280](https://arxiv.org/abs/2608.18280) [P; possivelmente a versão do ESEM 2026, não confirmado]
- As features de prompt explicam R² = 0,025 da taxa de sucesso; a primeira feature de prompt aparece só na 16ª posição de importância — [arXiv 2608.18280](https://arxiv.org/abs/2608.18280) [P]
- As três features mais importantes são do patch de referência (linhas removidas, número de hunks, distância média entre hunks) e somam 29% da importância total; a quarta é a contagem de diretórios de topo do repositório; todas empurram para falha quando altas — [arXiv 2608.18280](https://arxiv.org/abs/2608.18280) [P]
- Limite declarado: as features de patch usam o patch de referência (não existe antes de rodar); um único modelo e scaffold; repositórios majoritariamente Python — [arXiv 2608.18280](https://arxiv.org/abs/2608.18280) [P]
- Em 147.002 execuções, oito contagens do enunciado mais categoria e linguagem dão AUC agrupado de 0,56–0,57; somar contagens comportamentais do início da execução leva a 0,58 (5 mil tokens) e 0,61 (20 mil tokens) — [arXiv 2610.35971](https://arxiv.org/abs/2610.35971) [P]
- Dentro da mesma tarefa, nada separa execução que vai passar da que vai falhar no início: AUC intra-tarefa de 0,50 [0,49–0,51] até 20 mil tokens, 0,52 aos 30 mil, 0,56 aos 60 mil; um oráculo que só conhece a taxa histórica da tarefa tem AUC agrupado de 0,97 — [arXiv 2610.35971](https://arxiv.org/abs/2610.35971) [P]
- Outro estudo decompõe o AUC agrupado em parte intra-unidade e parte entre unidades: mais de 99,93% dos pares positivo–negativo são entre unidades; metadados da tarefa sozinhos dão 0,826 e identidade do modelo sozinha 0,568; preditores de trajetória dão 0,498–0,542 dentro da tarefa — [arXiv 2610.05572](https://arxiv.org/abs/2610.05572) [P]
- Abortar execuções só compensa com AUC intra-tarefa de 0,84–0,93, contra 0,50–0,55 dos monitores iniciais testados; alocar orçamento por tarefa supera abortar — [arXiv 2610.05572](https://arxiv.org/abs/2610.05572) [P]
- O sinal intra-tarefa é maior em modelos fracos (ρ = −0,662 entre AUC intra-tarefa e capacidade; 0,636 para Llama-8B contra 0,569 para Llama-405B em 10 turnos) — [arXiv 2610.05572](https://arxiv.org/abs/2610.05572) [P]
- Com features do enunciado extraídas por LLM-juiz (15 rubricas), AUC em tarefas retidas do SWE-bench Verified: enunciado 0,787 → + repositório 0,798 → + testes 0,834 → + solução 0,848, contra baseline 0,718 e oráculo 0,945; embeddings só do enunciado 0,758 — [arXiv 2604.00594](https://arxiv.org/abs/2604.00594) [P]
- Prever se uma issue vira PR mergeado do Copilot a partir de características da issue: AUC mediano ~0,72 — [What Makes a GitHub Issue Ready for Copilot?, arXiv 2512.21426](https://arxiv.org/abs/2512.21426) [P][S]
- Dificuldades IRT podem ser mapeadas para escala de tempo humano de conclusão (BRIDGE, 2PL) — [arXiv 2602.07267](https://arxiv.org/abs/2602.07267) [P][S]

### Inferences
- **Leitura para o caso local.** O AUC de 0,839 "só repositório" vem de distinguir 1.553 repositórios; com um punhado de repositórios isso é o intercepto de repositório que o bandit já tem. O que resta de pré-execução e barato é o prompt, com AUC ~0,56–0,60. É pouco para mudar qual braço é melhor, mas é suficiente para deslocar a probabilidade em alguns pontos e alimentar a regra de EV (barato primeiro nas tarefas que parecem fáceis).
- **Onde pode haver sinal não medido.** O preditor mais forte é a fragmentação da mudança necessária (hunks, distância entre hunks, linhas). Antes de rodar, os proxies plausíveis são: número de arquivos candidatos devolvidos pela busca lexical/grafo, dispersão deles em diretórios, fan-out de dependências da área, cobertura de testes próxima, churn e densidade histórica de bugs dos arquivos. Nenhuma fonte mediu esses proxies contra sucesso de agente. É a aposta mais razoável de "algo além do que já existe", com custo baixo: logar as features agora e testar depois.
- **Ficha 5A — Triagem de features com poucos dados (alimenta a ficha 4A).**
  ```
  Logar por tarefa, antes de executar (todas baratas, sem LLM):
    log(1+chars do prompt); nº de caminhos/símbolos citados; tem stack trace/teste citado
    nº de arquivos candidatos (top-k lexical/grafo) e nº de diretórios distintos
    fan-out médio (quem importa a área); nº de testes que cobrem os candidatos
    churn 90 dias e nº de commits "fix" nos candidatos (git log --numstat)
  A cada ~300 desfechos: AUC univariado com IC por bootstrap agrupado por tarefa
  Manter no máximo 3–5 features com IC inferior > 0,55; resto fica só no log
  Reportar sempre ganho de Brier/AUC sobre o modelo só com braço+repo+tipo
  ```
  Amostra mínima: ~300 desfechos para distinguir AUC 0,60 de 0,50 com alguma segurança (hipótese de trabalho, não de fonte). Risco: garimpar 10 features em 300 pontos produz falso positivo; por isso o teto de 5 e a comparação com o modelo sem features.
- **O sinal intra-tarefa quase inexistente é o achado mais importante para a ideia de "prever se esta execução vai dar certo".** Depois de saber a tarefa, o início da execução não diz quase nada, e abortar cedo perde para continuar. O que os métodos estatísticos podem prever é a dificuldade da *tarefa* (e daí custo esperado), não o destino de uma *execução*. Uma exceção plausível: o sinal é maior para modelos fracos, então monitorar cedo o braço barato pode valer mais que monitorar o forte.
- Features extraídas por LLM do enunciado valem ~+0,07 de AUC sobre o baseline; isso está fora do pedido "sem LLM", mas é o tamanho do que se abre mão.

### Gaps
- Nenhuma fonte mede features pré-execução de recuperação (arquivos candidatos, fan-out, cobertura, churn) contra sucesso de agente; é lacuna real da literatura que li.
- Os estudos de grande porte usam um modelo aberto por vez (Qwen, Llama, MiniMax) e repositórios Python; a transferência para modelos de fronteira e para .NET não foi testada.
- Não há AUC de "só enunciado, sem LLM" no SWE-bench Verified com vários agentes; os 0,56–0,60 vêm de corpora de modelo único.

## 6. Confiar num patch sem revisor LLM: predição conformal / controle de risco / predição seletiva com n≈200–500, detecção de patch plausível-mas-incorreto e features de defeito just-in-time

### Takeaway
A matemática de "aceitar o resultado barato com garantia" funciona com 200–500 pontos de calibração (a cobertura real fica em torno de ±4 pp do alvo com n=200 e ±3 pp com n=500, conta minha), mas ela só transforma um escore num limiar; os escores sem LLM disponíveis são fracos. Os detectores de patch sobreajustado da literatura de reparo automático não superam a seleção aleatória em 71–96% dos bugs, e a única evidência forte em patches de agentes é que features estruturais de criação (tamanho, arquivos, entropia) preveem *esforço de revisão* (AUC 0,83 entre repositórios), não correção.

### Cited Findings
- Conformal por divisão: usar o quantil ⌈(n+1)(1−α)⌉/n dos escores de calibração garante 1−α ≤ P(cobertura) ≤ 1−α+1/(n+1) — [A Gentle Introduction to Conformal Prediction, arXiv 2107.07511](https://arxiv.org/abs/2107.07511)
- Condicional ao conjunto de calibração, a cobertura segue Beta(n+1−l, l) com l = ⌊(n+1)α⌋; com n=1000 a cobertura fica "tipicamente entre 0,88 e 0,92" para alvo 0,90; n necessário para folga ε (δ=0,1, α=0,1): 22 (ε=0,1), 102 (ε=0,05), 2.491 (ε=0,01) — [arXiv 2107.07511](https://arxiv.org/abs/2107.07511)
- Controle de risco conformal: escolher λ̂ = inf{λ : R̂(λ) ≤ α − (B−α)/n} garante E[perda] ≤ α para perda monótona em λ limitada por B — [arXiv 2107.07511](https://arxiv.org/abs/2107.07511)
- Sob drift, a cobertura degrada no máximo 2·Σ w̃_i·ε_i (ε_i = distância de variação total entre o ponto de calibração i e o de teste); pesos maiores em pontos recentes reduzem a perda ao custo de menor tamanho efetivo de amostra; recomenda-se monitorar a cobertura em divisões aleatórias repetidas — [arXiv 2107.07511](https://arxiv.org/abs/2107.07511)
- Geração seletiva de código com garantia: devolve o código se escore ≥ τ, senão "não sei"; τ é o menor limiar cujo limite superior binomial da taxa de falsos, com confiança δ/⌈log₂|Z|⌉, fica abaixo do alvo; garantia P{risco ≤ Û} ≥ 1−δ — [Selective Code Generation for Functional Guarantees, arXiv 2505.13553](https://arxiv.org/abs/2505.13553) [P]
- Nesse trabalho o escore é a log-probabilidade média dos tokens do gerador e os rótulos vêm de fuzzing; com alvo de 0,3 a taxa de falsos obtida foi 0,224 (APPS) com eficiência de 0,337, e 0,049 (HumanEval) com eficiência de 0,164; com modelo mal calibrado o método pode não achar limiar viável; a premissa i.i.d. "limita a aplicabilidade sob mudança de distribuição" — [arXiv 2505.13553](https://arxiv.org/abs/2505.13553) [P]
- Passar nos testes não basta: no SWE-bench Verified, 7,8% dos patches contados como corretos falham na suíte de testes escrita pelos desenvolvedores, e em média 29,6% dos patches plausíveis diferem em comportamento do patch de referência (suspeitos, não necessariamente errados) — [Are "Solved Issues" in SWE-bench Really Solved Correctly?, arXiv 2503.15223](https://arxiv.org/abs/2503.15223)
- Testes aumentados acharam 176 patches errados aprovados no SWE-bench Lite e 169 no Verified — [UTBoost, arXiv 2506.09289](https://arxiv.org/abs/2506.09289) [S]
- Detectores de sobreajuste de patch (seis ferramentas: estáticas, dinâmicas e aprendidas, incluindo uma baseada em LLM; uma foi excluída de parte da análise por falhar em muitos patches): a seleção aleatória iguala ou supera cada ferramenta em 71% a 96% dos bugs do dataset clássico, conforme a ferramenta; o estudo inclui 170 patches gerados por LLM (RepairLLaMA; 63 corretos e 107 sobreajustados) além de 819 de ferramentas clássicas — [Unveiling Practical Shortcomings of Patch Overfitting Detection Techniques, arXiv 2603.11262](https://arxiv.org/abs/2603.11262) [P]
- Modos de falha: ferramentas aprendidas descartam patches corretos (não acharam nenhum correto em 21 e 29 bugs); ferramentas dinâmicas superestimam correção (recall negativo de 0,35, abaixo do baseline aleatório); o detector por "naturalidade" tende a aprovar demais patches de LLM, possivelmente porque eles são mais "naturais" — [arXiv 2603.11262](https://arxiv.org/abs/2603.11262) [P]
- Trabalho anterior do mesmo grupo: o número de patches plausíveis por bug é baixo (mediana 2), o que torna a seleção aleatória um baseline forte e obrigatório — [The Patch Overfitting Problem in APR, FSE 2024](https://discovery.ucl.ac.uk/id/eprint/10192372/) [S]
- Em 33.707 PRs de agentes (AIDev), 35 features de criação (adições, remoções, arquivos alterados, entropia, tamanho do corpo, "tem plano", linguagem, agente, tipos de arquivo) preveem PR de alto esforço de revisão com AUC 0,957 em divisão temporal e 0,834 em divisão por repositório; só o tamanho dá 0,933 na temporal e cai para 0,65 por repositório; CodeBERT 0,52 e TF-IDF 0,57; revisando 20% dos PRs captura-se 69% dos de alto esforço — [Early-Stage Prediction of Review Effort in AI-Generated Pull Requests, arXiv 2601.00753](https://arxiv.org/abs/2601.00753) [P, MSR '26]
- Prever *aceitação* é bem mais difícil: com features de submissão, AUC de 0,652–0,676 (o F1 de 0,958 é quase igual ao da classe majoritária, 0,957); os autores dizem que os modelos não devem ser usados para aceitar ou rejeitar automaticamente — [Predicting Acceptance and Review Effort in Human and Agent Pull Requests, arXiv 2607.12057](https://arxiv.org/abs/2607.12057) [P]
- Um estudo de competição estudantil relata 82% de acurácia e AUC 0,85 para merge de PRs de agentes, com tamanho, complexidade e tipo de conteúdo como preditores principais e identidade do agente com valor desprezível — [FSE 2026 SRC](https://conf.researchr.org/details/fse-2026/fse-2026-student-research-competition/9/Does-the-Agent-Matter-Predicting-Merge-Outcomes-of-AI-Authored-Pull-Requests) [S; conflita em magnitude com o AUC 0,65–0,68 acima]
- Defeito just-in-time em commits humanos: 14 métricas de mudança em 5 dimensões dão acurácia média de 68% e recall de 64% em 11 projetos — [Kamei et al., TSE 2013](https://sail.cs.queensu.ca/data/pdfs/TSE_ALarge-ScaleEmpiricalStudyOfJust-in-TimeQualityAssurance.pdf) [S]
- Uma regressão logística só com "linhas adicionadas" supera DeepJIT e CC2Vec na maioria dos casos em 310.370 mudanças — [Deep Just-in-Time Defect Prediction: How Far Are We?, ISSTA 2021](https://zhangyuqun.github.io/publications/issta2021.pdf) [S]
- Agentes atuais não se abstêm: geram patch para todo caso mesmo com entrada vaga ou saída errada — [BouncerBench, arXiv 2506.17812](https://arxiv.org/abs/2506.17812) [S]; a política de abstenção do Google que eleva a taxa de acerto de 0,11 para 0,21–0,29 usa LLMs nas duas etapas — [Abstain and Validate, arXiv 2510.03217](https://arxiv.org/abs/2510.03217) [S]

### Inferences
- **O que foi medido em patches de LLM e o que não foi.** Medido: taxa de falso verde (7,8% a ~30% conforme o critério), fracasso dos detectores de sobreajuste (inclui patches de LLM), previsão de esforço de revisão por features estruturais (PRs de agentes). Não medido: features de defeito just-in-time contra *correção* de patches de agentes; não achei estudo. Precisão em recall útil para "patch plausível mas errado" sem LLM: não há número confiável; o que há aponta para pior que aleatório.
- **Ficha 6A — Limiar de aceitação com controle de risco (envolve qualquer escore; alimenta "aceitar barato × mandar para revisão/escalar").**
  ```
  Escore de risco s (maior = pior), ex.: logística sobre as features da ficha 6B
  Calibração: n patches que passaram nos testes E têm rótulo forte (bom/ruim)
  Para cada limiar λ (aceita se s ≤ λ):
     R̂(λ) = fração de calibração com (s ≤ λ e ruim)        (perda 0/1, B = 1)
  λ̂ = maior λ com R̂(λ) ≤ α − (1 − α)/n                      ⇒ E[aceitar ruim] ≤ α
  Versão com alta probabilidade: maior λ cujo limite superior binomial (Clopper–Pearson,
     confiança δ/⌈log₂ n⌉) da taxa de ruins ENTRE os aceitos ≤ α
  Sob drift: pesos 2^(−Δt/H) em R̂; recalcular semanalmente; se nenhum λ é viável → revisar tudo
  ```
  Tamanho do núcleo: ~20–40 linhas de C# (ordenar e varrer); o limite binomial pode reutilizar o amostrador Beta que o bandit já tem. Contas minhas: o desconto (1−α)/n é pequeno (α=0,10: exigir R̂ ≤ 0,0955 com n=200 e ≤ 0,0982 com n=500; α=0,05: ≤ 0,045 com n=200); a dispersão da cobertura real é desvio-padrão ≈ 2,1 pp com n=200 e ≈ 1,3 pp com n=500 (da Beta acima), contra o "0,88–0,92" citado para n=1000. Para certificar com 95% de confiança "no máximo 10% de ruins entre os aceitos" bastam 29 aceitos auditados sem nenhum ruim, ou 46 com um ruim; para 5% são 59 sem nenhum. Risco principal: a garantia vale para a definição de "ruim" usada na calibração e sob permutabilidade; mudança de modelo ou de mistura de tarefas a quebra.
- **O gargalo é o rótulo, não o método.** Todo patch candidato já passou nos testes; "ruim" precisa de um oráculo mais forte: veredito de revisão humana, reversão ou hotfix nos N dias seguintes, ou testes reforçados do golden set. Com algumas centenas de tarefas por mês e taxa de falso verde de 8–30%, auditar tudo daria 15–90 positivos da classe ruim por mês; auditando uma amostra, menos. Sem esse rótulo não há o que calibrar. Sugestão de menor custo: registrar como rótulo fraco qualquer commit posterior que toque as mesmas linhas com mensagem de correção em 14 dias (o equivalente local do SZZ), e tratá-lo como ruidoso.
- **Ficha 6B — Escore estrutural de risco do patch (candidato a escore da 6A; substitui parte do trabalho do revisor LLM na triagem, não no veredito).**
  ```
  Estáticas (diff):   log(1+linhas adicionadas), linhas removidas, arquivos, hunks,
                      dispersão em diretórios, entropia da mudança entre arquivos,
                      toca testes / CI / lockfile / config (0/1), razão teste:código
  Históricas (git):   churn e nº de commits "fix" dos arquivos tocados, idade do arquivo
  Dinâmicas (grátis): linhas alteradas executadas por algum teste que rodou (0–1),
                      nº de testes novos, nº de tentativas de reparo até o verde,
                      custo/duração relativos à mediana do braço
  Corrida:            dois candidatos de famílias distintas concordam em comportamento?
  Modelo: logística ridge (≤ 6 features após triagem) → escore s
  ```
  Evidência: features desse tipo dão AUC 0,83 (entre repositórios) para *esforço de revisão* em PRs de agentes e ~0,65–0,68 para *aceitação*; "linhas adicionadas" sozinha é baseline forte em defeito just-in-time humano; fragmentação do patch é o principal preditor de dificuldade. Não há AUC medido para *correção* de patch de agente. Hipótese de trabalho: AUC 0,60–0,70. Com isso a ficha 6A aceita automaticamente uma fração modesta (os patches pequenos, localizados, cobertos por teste) e manda o resto para revisão; é triagem de onde gastar o revisor, não substituição dele. Risco: penalizar refatorações grandes e legítimas (os próprios autores do estudo de PRs alertam) e virar alvo (o agente aprende a fazer diffs pequenos).
- **O sinal sem LLM mais promissor é comportamental, não estático.** A concordância entre candidatos de famílias diferentes na mesma tarefa (teste diferencial entre os dois patches) é o mecanismo que flagra 29,6% dos patches plausíveis como suspeitos no estudo do SWE-bench, e a cobertura das linhas alteradas pelos testes executados diz diretamente quanto do patch foi de fato verificado. Os dois saem de graça de uma corrida e do runner de testes. Não há medida de precisão desses sinais em patches de agentes.
- **Não portar detectores de sobreajuste de reparo automático** (naturalidade, invariantes, classificadores aprendidos): não superam o acaso em avaliação realista e dependem de Java/Defects4J.
- A log-probabilidade de tokens usada como escore na geração seletiva não está disponível em CLIs de assinatura; o algoritmo de calibração é reaproveitável, o escore não.

### Gaps
- Não encontrei estudo de features de defeito just-in-time aplicado a commits ou patches de agentes com rótulo de correção.
- Não encontrei trabalho de predição conformal ou controle de risco aplicado a patches de agentes de código com escore sem LLM; os trabalhos de 2026 que apareceram na busca (por exemplo [arXiv 2605.12201](https://arxiv.org/html/2605.12201)) não foram lidos na íntegra.
- A página do artigo "When Can Conformal Risk Control Certify LLM Outputs?" (arXiv 2606.29054) não abriu; os limites de impossibilidade que ele promete ficaram sem verificação.
- O estudo sobre juízes LLM para correção de patch (ESEM 2026) foi visto só no resumo.

## 7. Calibração e drift: como esses métodos detectam e se adaptam quando o provedor atualiza o modelo em silêncio

### Takeaway
Degradação silenciosa é fato documentado, e nos dois casos da Anthropic veio de infraestrutura e de mudanças no próprio CLI, não de troca de modelo. Com 40–80 desfechos por braço por mês, detectar pela taxa de sucesso é lento: uma queda de 20 pp leva ~30–45 desfechos e uma de 10 pp mais de 100 (conta minha); a resposta prática é reancorar com o golden set e inflar a incerteza do braço a cada mudança observável de versão.

### Cited Findings
- Três bugs de infraestrutura degradaram respostas do Claude entre agosto e setembro de 2025; cerca de 30% dos usuários do Claude Code no período tiveram ao menos uma mensagem roteada para o tipo errado de servidor; a Anthropic diz que os primeiros relatos eram difíceis de distinguir da variação normal — [Anthropic, A postmortem of three recent issues](https://www.anthropic.com/engineering/a-postmortem-of-three-recent-issues) [S]
- Um segundo postmortem (abril de 2026) atribui queixas de qualidade do Claude Code a três mudanças de camada de produto: rebaixamento do esforço de raciocínio, limite de verbosidade no prompt de sistema e um bug de cache — [InfoQ](https://infoq.com/news/2026/05/anthropic-claude-code-postmortem) [S, fonte secundária]
- Monitorando 189 endpoints de 10 provedores por mais de 4 meses via log-probabilidade de um único token, foram detectadas 37 mudanças, 34 delas em modelos de pesos abertos; só 23% dos endpoints do OpenRouter expõem log-probabilidades — [Log Probability Tracking of LLM APIs, arXiv 2512.03816](https://arxiv.org/abs/2512.03816) [P][S]
- Existem testes de caixa-preta mais baratos (entradas de fronteira; e-valores sequenciais com teste de permutação sobre impressões digitais), voltados a identidade do modelo — [B3IT, arXiv 2602.11083](https://arxiv.org/abs/2602.11083) [P][S]; [Stability Monitor, arXiv 2603.19022](https://arxiv.org/abs/2603.19022) [P][S]
- Em produção, a recomendação é recalibrar após mudança material de modelo, prompt, ferramentas ou sistema de execução, e rodar periodicamente o benchmark inteiro para medir o erro do subconjunto; uma janela de calibração de 1 dia (14 execuções) foi tão boa quanto 4 semanas — [arXiv 2609.21267](https://arxiv.org/abs/2609.21267) [P]
- Parâmetros de item IRT precisam ser atualizados regularmente com evidência nova — [arXiv 2509.11106](https://arxiv.org/abs/2509.11106)
- Sob drift, a garantia conformal perde no máximo 2·Σ w̃_i·ε_i de cobertura, e ponderar por recência troca viés por tamanho efetivo de amostra — [arXiv 2107.07511](https://arxiv.org/abs/2107.07511)
- Modelos de triagem de PRs de agentes "precisam de monitoramento e retreino" contra drift — [arXiv 2601.00753](https://arxiv.org/abs/2601.00753) [P]

### Inferences
- **Três fontes de drift, três respostas.** (1) Mudança anunciada ou observável (versão do CLI, id do modelo no evento de inicialização do stream): não precisa de estatística; é um ponto de mudança conhecido. (2) Mudança silenciosa grande: detecção sequencial. (3) Mudança lenta ou pequena: só o desconto temporal que o bandit já tem dá conta, e mal.
- **Ficha 7A — Inflar a incerteza em mudança conhecida (ideia do Glicko [F]; alimenta o bandit e a ficha 4A).**
  ```
  Ao ver versão nova do CLI ou id de modelo novo para o braço a:
     S_a, F_a ← κ·S_a, κ·F_a        com κ ≈ 0,3–0,5   (mantém a média, alarga o posterior)
     marcar época nova no log; calibração conformal do braço passa a pesar a época nova
  ```
  Custo: uma linha por braço; depende de gravar a versão do CLI e o id do modelo em cada execução. Risco: versões frequentes demais mantêm o braço sempre incerto; aplicar só em mudança de versão menor para cima ou de id de modelo.
- **Ficha 7B — CUSUM de Bernoulli sobre resíduos (detector; alimenta alerta e a ação da 7A).**
  ```
  Por braço: p0 = taxa prevista pelo modelo para cada tarefa; p1 = p0 − Δ (Δ = 0,15–0,20)
  S ← max(0, S + y·ln(p1/p0) + (1 − y)·ln((1 − p1)/(1 − p0)))
  alarme se S > h  (h ≈ 3–4,6);  ao alarmar: aplicar 7A e disparar o golden set
  ```
  Conta minha (aproximação padrão atraso ≈ h / KL(p1‖p0)): de 0,80 para 0,60, KL = 0,105 nats → ~29 desfechos com h=3 e ~44 com h=4,6; de 0,80 para 0,70, KL = 0,028 → ~106 desfechos com h=3. Com 40–80 desfechos por braço por mês, queda de 20 pp é detectada em 2–4 semanas e queda de 10 pp em mais de um mês. Usar o resíduo contra a predição por tarefa (e não a taxa bruta) evita alarme falso quando a mistura de tarefas muda. Alternativa bayesiana equivalente: detecção online de ponto de mudança com comprimento de corrida ([Adams & MacKay, arXiv 0710.3742](https://arxiv.org/abs/0710.3742)) [F], ~40 linhas com Beta–Bernoulli; não é mais rápida, só dá uma probabilidade em vez de um alarme.
- **Ficha 7C — Reancoragem com golden set (o único detector rápido).**
  ```
  Semanal, ou ao alarme da 7B, ou em mudança de versão (7A):
     rodar 15–25 tarefas do golden set escolhidas por informação (ficha 2B) no braço
     comparar com a última rodada do MESMO braço nas MESMAS tarefas (pareado)
     diferença pareada com erro-padrão ≈ √(d/n), d = fração de tarefas que trocaram de desfecho
     reajustar θ_a (ficha 2A) com a rodada nova pesando mais que as antigas
  ```
  Conta minha: com n=20 e d≈0,25, erro-padrão ≈ 0,11; uma queda de 20 pp dá z≈1,8 numa rodada e fica clara em duas. Queda de 10 pp não é detectável com rodadas desse tamanho. Custo em cota: 15–25 execuções por braço por rodada, o motivo para escolher tarefas informativas e baratas.
- **Calibração.** O escore da ficha 6A e as probabilidades da 4A devem ter Brier e curva de confiabilidade recalculados por época; a recomendação do tutorial conformal de checar a cobertura em divisões aleatórias repetidas vira um teste automático barato.
- Testes de identidade por log-probabilidade ou entradas de fronteira não se aplicam a CLIs de assinatura, que não expõem log-probabilidades nem saída de token único; e os dois postmortems mostram que o drift relevante pode estar no harness, que esses testes não enxergam.

### Gaps
- Não achei estudo que meça atraso de detecção de drift em taxa de sucesso de agentes de código com volumes de dezenas de tarefas por mês; os atrasos acima são contas minhas com fórmula padrão.
- Não li os postmortems na íntegra (só o resumo da busca); os detalhes de datas e percentuais devem ser conferidos na fonte primária.
- Não reli Adams & MacKay nem Glicko nesta sessão.
