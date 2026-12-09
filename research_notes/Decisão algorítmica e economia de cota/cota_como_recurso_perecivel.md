# Cota de assinatura como recurso precificado e perecível: algoritmos de pesquisa operacional e mecânica dos planos (estado em 9-dez-2026)

Notas de método. Cerca de 60 buscas e leituras em 9-dez-2026. As páginas foram lidas via WebFetch, que devolve um resumo feito por modelo pequeno e não a transcrição literal; fórmulas de artigos foram conferidas só até onde o resumo as mostrou. Legenda: [PAR] artigo revisado por pares; [PRE] preprint sem revisão; [OF] documentação oficial do provedor; [SEC] imprensa ou blog; [COM] comunidade (fórum, ferramenta aberta); [MEM] resultado clássico citado de memória, com link que considero correto mas que não reabri nesta sessão. Não repito o que já está em `ponderacao_cota.md`, `medir_cota.md`, `cota_claude.md` e na seção "Cota, cache e falhas" do relatório do orquestrador (pesos por tipo de token, canais de leitura da cota Claude, roteadores aprendidos, bandits Thompson/LinUCB, cascatas, failover).

Observação sobre o código atual: `BudgetGuard.CheckSubscriptionWindowAsync` compara `Math.Max(utilização 5h, utilização 7d)` com um único `SubscriptionWindowThreshold` (0,95 no default) e troca ou recusa o worker. Os limiares 75%/90% citados no pedido devem estar em outra camada; não os localizei no código, só o 0,95.

## 1. BwK, programação linear online, pacing primal-dual e bid-price: o que garantem e qual a forma mais simples

### Takeaway
Todas essas linhas chegam ao mesmo mecanismo: um preço-sombra λ por recurso, atualizado online, e a regra "escolha a ação que maximiza valor menos λ vezes consumo". As garantias (arrependimento O(√T), razão 1−O(ε)) exigem orçamento grande em relação ao maior consumo individual e muitos pedidos; com poucas centenas de tarefas por mês e tarefas que gastam 1 a 10% de uma janela, as garantias ficam vazias e o que se aproveita é a forma da regra, não o teorema.

### Cited Findings
- [PAR] Dual mirror descent (Balseiro, Lu e Mirrokni, Operations Research): para cada pedido, decisão primal `x̃_t ∈ argmax { f_t(x) − μ_tᵀ b_t(x) }`; se o consumo não cabe no saldo, toma a ação nula; subgradiente `g_t = −b_t(x̃_t) + ρ`, com `ρ = B/T` (orçamento por período); atualização `μ_{t+1} = argmin_{μ≥0} { g_tᵀμ + (1/η) V_h(μ, μ_t) }`. Casos particulares: multiplicativa `μ_{t+1} = μ_t · exp(−η g_t)` e subgradiente projetado `μ_{t+1} = max(0, μ_t − η g_t)`. — [arXiv 2011.10124 via ar5iv](https://ar5iv.labs.arxiv.org/html/2011.10124)
- [PAR] Garantias do mesmo algoritmo: arrependimento O(√T) com entradas i.i.d. (casa com o limite inferior Ω(√T)); em entradas adversariais garante só a fração `1/α*` do ótimo, com `α* = max(sup b_j/ρ_j, 1)`, e os autores dizem que essa razão é ótima sem hipóteses adicionais; entradas periódicas com ciclo q: O(√(qT)) com η ~ (qT)^(−1/2). Passo recomendado η ~ T^(−1/2). Quando o orçamento não aperta, o subgradiente é positivo, μ cai e a projeção pode levá-lo a zero; aí a decisão vira "maximize só o valor". — [arXiv 2011.10124 via ar5iv](https://ar5iv.labs.arxiv.org/html/2011.10124)
- [PAR] Programação linear online (Agrawal, Wang e Ye): atualiza um vetor de preços-limiar em intervalos geométricos; os preços duais aprendidos com as colunas já reveladas decidem as seguintes; a competitividade vale "sob condições brandas sobre o tamanho do lado direito do LP". O resumo lido não trouxe a condição exata. — [arXiv 0911.2974](https://arxiv.org/abs/0911.2974)
- [MEM] A condição do artigo acima é `B = min_i b_i ≥ Ω(m·log(n/ε)/ε²)` para razão 1−O(ε), com m recursos e n pedidos (lembrança do corpo do artigo, não conferida hoje). — [arXiv 0911.2974](https://arxiv.org/abs/0911.2974)
- [PAR] Bandits with Knapsacks (Badanidiyuru, Kleinberg e Slivkins) é o modelo original de bandit com recursos consumíveis. — [arXiv 1305.2545](https://arxiv.org/pdf/1305.2545)
- [MEM] O arrependimento do BwK é da ordem Õ(√(K·OPT) + OPT·√(K/B)), com K braços e B o menor orçamento medido em unidades do maior consumo por rodada; o segundo termo só é pequeno quando B é grande. Extensões: recompensas côncavas e restrições convexas (Agrawal e Devanur, EC 2014) e programação convexa estocástica online rápida (Agrawal e Devanur, SODA 2015), ambas com atualização multiplicativa de duais. — [arXiv 1305.2545](https://arxiv.org/pdf/1305.2545); [arXiv 1402.5758](https://arxiv.org/abs/1402.5758); [arXiv 1410.7596](https://arxiv.org/abs/1410.7596)
- [PAR] Bid-price de revenue management (Talluri e van Ryzin, Management Science 1998): o bid price funciona como limiar (aceita o pedido se a receita excede o limiar); o controle por bid price não é ótimo em geral, mas é assintoticamente ótimo quando capacidades e volumes de venda são grandes, desde que os preços certos sejam usados. — [INFORMS](https://pubsonline.informs.org/doi/fpi/10.1287/mnsc.44.11.1577)
- [SEC] Regra de Littlewood (dois níveis de tarifa, um recurso): aceitar a classe barata enquanto `R2 ≥ R1 · P(D1 > x)`, com x a capacidade restante; nível de proteção ótimo `y1* = F1⁻¹(1 − R2/R1)`; equivalentemente, bid price `π(x) = R1 · P(D1 > x)`. Hipóteses: um recurso, duas classes, a demanda barata chega antes da cara. EMSR (Belobaba) estende para n classes. — [Wikipedia](https://en.wikipedia.org/wiki/Littlewood%27s_rule)

### Inferences
- Ordem de grandeza para este sistema. Com ~10 a 80 tarefas por janela semanal e consumo máximo de ~5 a 10% por tarefa, `B` (orçamento em unidades do maior consumo) fica entre 10 e 20. O termo √(K/B) do BwK, com K=3, dá ~0,4 a 0,55, ou seja, limite sem conteúdo. A condição de Agrawal-Wang-Ye pediria B na casa das centenas para ε=0,1. A razão adversarial do dual mirror descent, `1/α*`, com ρ = 1/20 da janela por tarefa e consumo máximo de 10%, dá 1/2. Conclusão: nenhum teorema garante ganho nesta escala; o que vale implementar é a regra de decisão por preço-sombra, validada por medição própria.
- Forma mais simples implementável (ficha 1, "linha de ritmo com preço-sombra"). A atualização aditiva sem projeção ativa soma os erros de ritmo, então λ fica proporcional ao excesso acumulado de gasto sobre o alvo. Isso permite uma forma sem estado, que não acumula erro com leitura grosseira e sobrevive a reinício do servidor:

```
# por provedor p e janela w (5h, 7d, grupo de modelo), a cada decisão
e      = 1 - (reset_w - agora) / duracao_w        # fração decorrida; 0 se a janela ainda não abriu
alvo   = teto_w * D_w(e)                          # D = fração acumulada da demanda prevista (linear sem dados)
lam_w  = lam_max_w * clip((u_w + reservas_w - alvo) / banda_w, 0, 1)
# decisão para a tarefa j:
custo(j,p) = soma_w lam_w * a_hat(j,p,w)          # a_hat = consumo esperado da janela (fração)
escolhe p que maximiza V(j,p) - custo(j,p); etapa opcional roda se dV >= custo extra
```

  Dados necessários: `u_w` e `reset_w` por janela (já coletados), consumo histórico por classe de tarefa e modelo (média e p90), reservas em voo. Substitui: os limiares fixos 75%/90% (viram a rampa `banda_w`), mantendo um corte duro (0,95) só como rede de segurança. Evidência: teoria acima mais as ferramentas comunitárias da seção 9, que usam a mesma comparação "usado contra decorrido"; nenhum efeito medido em assinaturas de LLM. Risco principal: alvo mal especificado (previsão de demanda errada) faz o preço subir ou cair na hora errada; a seção 4 trata disso.
- Versão com estado (multiplicativa, `lam *= exp(η·(Δu − Δalvo))`) só compensa se a forma sem estado oscilar. Ela exige escolher η e lidar com leituras atrasadas, e na escala atual não há dados para ajustar η.
- O "void action" do algoritmo (não alocar) corresponde aqui a mandar a tarefa para o worker pago por token ou adiá-la.

### Gaps
- Não reabri os artigos de BwK contextual (Badanidiyuru-Langford-Slivkins 2014; Agrawal-Devanur 2016; Slivkins-Sankararaman-Foster 2022). O julgamento de que são exagero vem da conta de escala acima, não de leitura nova.
- A equivalência formal entre atualização dual e controlador PID (trabalho de Balseiro, Lu, Mirrokni e Sivan sobre mirror descent com momento) foi lembrada, não verificada.

## 2. Reposição, janelas deslizantes e perecibilidade

### Takeaway
A literatura de "orçamento reabastecível" existe (BwK reabastecível, OACP), mas modela reposição que se soma ao saldo. Não encontrei trabalho que modele o caso real: reset integral em horário conhecido, sem transporte de saldo, com janelas aninhadas (5 h dentro da semana, mais limites por grupo de modelo) e janela ancorada no primeiro uso. Esse caso se decompõe em episódios de horizonte finito, um por janela, e o modelo de horizonte finito já trata saldo não usado como perdido.

### Cited Findings
- [PAR] Bandits with Replenishable Knapsacks (Bernasconi, Castiglioni, Celli e Fusco, ICLR 2024): ações podem repor recursos (custo negativo); arcabouço primal-dual "best of both worlds"; arrependimento ~√T no caso estocástico e razão competitiva constante no adversarial quando o orçamento é da ordem de T ou a reposição por rodada é uma constante positiva. — [ICLR 2024](https://proceedings.iclr.cc/paper_files/paper/2024/file/54a1495b06c4ee2f07184afb9a37abda-Paper-Conference.pdf); [arXiv 2306.08470](https://arxiv.org/abs/2306.08470v1)
- [PAR] Kumar e Kleinberg (NeurIPS 2022): BwK com consumo não monotônico (deriva de recurso positiva, negativa ou nula); política MDP com arrependimento constante quando as distribuições são conhecidas e algoritmo de aprendizado com arrependimento logarítmico quando não são, contra a relaxação linear. — [arXiv 2209.12013](https://arxiv.org/abs/2209.12013)
- [PAR/PRE] Online Allocation with Replenishable Budgets (Yang, Li, Islam e Ren): orçamento evolui como `B_{t+1} = B_t + E_t − x_t`, com reposição limitada por `B_max`. O OACP precifica de forma conservadora (referência ρ = B₁/T, como se não houvesse reposição) e usa a reposição de modo oportunista no teste de viabilidade `x̂_t ≤ B_t + E_t`. Os autores afirmam que o dual mirror descent pressupõe orçamento fixo e para de alocar quando um recurso acaba. OACP+ supõe reposição mínima garantida a cada T* rodadas e melhora a razão competitiva; LA-OACP acrescenta predição por ML com garantia de pior caso. Aplicação: inferência de IA alimentada por energia renovável. Os tamanhos de efeito não estavam na parte lida. — [arXiv 2401.04340](https://arxiv.org/html/2401.04340v1)
- [PRE] Online Resource Allocation with Replenishable Budgets (Chiefari, Stradi e Marchesi, 28-set-2026): ações consomem ou repõem; algoritmo dual com Õ(√T) estocástico e α-regret Õ(√T) adversarial; satisfaz as restrições estritamente. O resumo não diz se saldo não usado expira. — [arXiv 2609.35384](https://arxiv.org/abs/2609.35384)
- [PRE] Online Resource Allocation under Horizon Uncertainty (Balseiro, Kroer e Kumar): sem conhecer o número de pedidos, nenhum algoritmo mantém razão competitiva constante independente da incerteza; a correção é generalizar o dual mirror descent para uma sequência de taxas-alvo variáveis no tempo. — [arXiv 2206.13606](https://arxiv.org/abs/2206.13606)
- [SEC] Na regra de Littlewood o bid price é `R1 · P(D1 > x)`: depende da probabilidade de a demanda futura de maior valor exceder a capacidade restante. — [Wikipedia](https://en.wikipedia.org/wiki/Littlewood%27s_rule)
- [OF] Claude: a janela de 5 h "começa quando você envia a primeira mensagem" e zera integralmente 5 h depois; o limite semanal zera "em horário fixo, atribuído à sua conta". — [Support 11647753](https://support.claude.com/en/articles/11647753-how-do-usage-and-length-limits-work)

### Inferences
- Perecibilidade já está no modelo de horizonte finito: orçamento que sobra em T vale zero, e é por isso que o dual cai a zero quando se está atrás do ritmo. Em linguagem de Littlewood, perto do reset `P(D_alta > x)` tende a zero e o bid price também; a conclusão "gastar livremente perto do reset" sai do livro-texto.
- Estrutura recomendada: um dual por janela (5 h, 7 d, grupo de modelo), cada um com seu horizonte e seu alvo; a cada reset o episódio recomeça. Janelas aninhadas são restrições simultâneas do mesmo LP (a mesma tarefa consome todas).
- O relógio resolve metade da incerteza de horizonte: o instante do reset é conhecido, só a demanda até lá é incerta. Daí paçar por tempo (ou por demanda prevista acumulada), não por contagem de pedidos.
- A janela de 5 h só corre depois da primeira mensagem. Antes disso não há `reset_w`; o dual dessa janela deve ser tratado como zero e a decisão relevante é quando abrir a janela. Planejar trabalho real em torno disso é uso comum; enviar mensagens vazias só para deslocar a janela é zona cinzenta para a qual não achei texto de termos, então não recomendo.
- A cota de 5 h "que expira" só é desperdício se a semanal estiver folgada. A nota local registra medição comunitária (fev-mar-2026, Max 5x, Opus) de que encher uma janela de 5 h consome ~8 a 9% da semanal, isto é, a semanal aperta bem antes de se usarem todas as janelas de 5 h. Depois da duplicação do limite de 5 h em maio-2026 (seção 9) essa razão deve ter subido; não há medição nova. Para quem usa muito, a semanal é o recurso escasso e a de 5 h é um limitador de rajada.

### Gaps
- Nenhum artigo encontrado sobre: reset não cumulativo em horário fixo, janelas aninhadas com horizontes diferentes, ou janela ancorada no primeiro uso. Buscas por "non-stationary BwK" e "budget pacing with periodic budgets" não foram lidas em texto integral.
- Não li os resultados empíricos do OACP (página truncada).

## 3. Restless bandits e índice de Whittle

### Takeaway
Exagero para este caso. O índice de Whittle serve a muitos braços com estado estocástico e orçamento de ativações por passo; aqui há três ou quatro provedores, o reset é determinístico e conhecido, e toda tarefa precisa ir para algum lugar. A ideia útil por trás do índice (relaxação lagrangiana com um preço por ativação) é a mesma do preço-sombra da seção 1.

### Cited Findings
- [PRE] Revisão de 2026 sobre restless bandits markovianos: Whittle (1988) propôs uma política de índice heurística baseada em relaxação lagrangiana e decomposição para contornar a intratabilidade; ela só se aplica quando vale a condição técnica de indexabilidade, que não é automática; mesmo quando o índice existe, a regra não recupera necessariamente o ótimo; para restless bandits gerais não há algoritmo eficiente conhecido para calcular o índice exatamente. — [arXiv 2601.13045](https://arxiv.org/html/2601.13045v1)
- [PAR] "Recovering bandits", "rotting bandits" e similares são instâncias especiais estudadas isoladamente; aparecem como benchmark de métodos neurais para aproximar o índice (NeurWIN). — [arXiv 2110.02128](https://arxiv.org/pdf/2110.02128)
- [PAR] Uso típico: carregamento de veículos elétricos em larga escala, ordenando carregadores pelo índice e ativando os M primeiros. — [arXiv 1605.07578](https://arxiv.org/pdf/1605.07578)

### Inferences
- A cota não "se recupera enquanto ociosa" de forma estocástica; ela zera em instante conhecido, independentemente da ação. O estado de cada provedor (usado, tempo até o reset) evolui de forma previsível, então não há o que um índice restless capture além do que o par (percentual usado, tempo até o reset) já dá.
- Custo de implementar: provar indexabilidade, calcular índice por estado, calibrar transições. Benefício esperado nesta escala: nenhum mensurável.

### Gaps
- Não encontrei aplicação de Whittle a cotas de API ou assinatura.

## 4. Horizonte recuante com previsão de demanda: como os sistemas de pacing de anúncios fazem e o que é robusto com poucos dados

### Takeaway
A prática de anúncios converge em três peças: uma curva-alvo de gasto construída da previsão de tráfego, um controlador simples que persegue a curva (throttling ou multiplicador com PID) e uma regra de "fast finish" que solta o freio no fim do período. Com poucos dados, a opção robusta é replanejar a cada passo a taxa permitida como saldo restante dividido por demanda prevista restante, com ganho baixo e histerese, e abrir e fechar camadas de prioridade em vez de sortear.

### Cited Findings
- [PRE] Guia prático de pacing (Yuanlong Chen, 2025). Alvo por faixa de tempo a partir da oferta prevista: `TS(t) = NR(t)/Σ_s NR(s) · B`. Throttling: se gasto real ≤ alvo, multiplica a probabilidade de participação por (1+λ), senão por (1−λ), com passo frequentemente fixo em 10%. PID: `u = Kp·e + Ki·Σe·Δt + Kd·Δe/Δt`, aplicado como `b ← b·exp(u)`. MPC para entrega máxima: taxa-alvo `TS(t) = (B − B_t)/(T − t)` e inversão de uma curva lance-gasto ajustada com dados recentes; aplica só a primeira ação e repete. — [arXiv 2503.06942](https://arxiv.org/html/2503.06942v2)
- [PRE] Mesma fonte, comparação: PID é simples, barato e fácil de implantar, mas ganhos fixos podem dar convergência lenta ou oscilação quando o mercado muda, e "não corrige sozinho um alvo mal especificado" (recomenda atualizar a previsão de oferta restante e reconstruir o alvo). MPC antecipa efeitos e pede menos ajuste de ganhos, mas depende da acurácia do modelo. Sugere híbrido com PID como fallback. — [arXiv 2503.06942](https://arxiv.org/html/2503.06942v2)
- [PAR] Smart Pacing (Xu et al., Yahoo, KDD 2015): pedidos agrupados em camadas por qualidade prevista; ao fim de cada intervalo calcula o resíduo entre gasto desejado e gasto real; se falta gasto, sobe as taxas de cima para baixo; se sobra, corta de baixo para cima; reserva ~1% para uma "taxa de teste" na camada seguinte. Preferem throttling a mexer no lance porque a curva lance-ganho não é suave, muda rápido e esbarra em preço de reserva. Simulação offline contra o método do LinkedIn: desvio médio do plano de 18% contra 96%; teste online: eCPC caiu de 9% a 79% conforme a campanha, com desvio de gasto abaixo de 13,9%. — [arXiv 1506.05851 via ar5iv](https://ar5iv.labs.arxiv.org/html/1506.05851)
- [PRE] Smart Fast Finish (DoorDash, 2025), descrevendo o sistema do LinkedIn (KDD 2014): paça o orçamento para ser gasto em 22 horas e, nas 2 horas finais, remove o pacing se sobrar orçamento. — [arXiv 2509.07929](https://arxiv.org/html/2509.07929v1) (lido só em resumo de busca)
- [PRE] Feedback Control for Small Budget Pacing (Snap, 2025): em orçamentos pequenos, ajustes mínimos no multiplicador causam variações desproporcionais de gasto. Controlador por faixas com histerese: `λ_t = λ_{t−1}(1 + s_k·u_t)`. A versão com ganhos agressivos piorou (erro de pacing +88%, volatilidade +133%); média do sinal observado em 20 ciclos foi a pior (+173%, atraso gera gasto em escada); só a versão com faixas mais lentas melhorou (erro −13%, volatilidade −54%). O artigo não informa tamanho de amostra nem significância. — [arXiv 2509.25429](https://arxiv.org/html/2509.25429v1)
- [PRE] Robust Budget Pacing with a Single Sample (Balseiro, Kumar, Mirrokni, Sivan e Wang; v2 de 30-set-2026): com distribuições que variam no tempo, uma amostra por distribuição basta para arrependimento Õ(√T) quase ótimo, onde trabalhos anteriores pediam T·log T amostras; robusto a ruído nas amostras. Li só o resumo. — [arXiv 2302.02006](https://arxiv.org/abs/2302.02006)
- [PAR] Dual mirror descent com entradas periódicas de ciclo q: arrependimento O(√(qT)). — [arXiv 2011.10124 via ar5iv](https://ar5iv.labs.arxiv.org/html/2011.10124)

### Inferences
- Tradução para o Capataz. "Modificar o lance" equivale a mudar o preço-sombra contínuo no escore do worker; "throttling probabilístico" equivaleria a sortear se a corrida ou o crítico rodam. Com ~10 decisões por janela, sortear só acrescenta variância. A versão em camadas de Xu et al. é determinística e explicável (ficha 2):

```
camadas = [tarefa obrigatória, crítico em tarefa de risco, esforço alto, corrida entre famílias, backlog]
a cada leitura: R = alvo_w(agora) - (u_w + reservas_w)        # folga em relação ao plano
R < -banda : fecha uma camada, de baixo para cima
R > +banda : abre uma camada, de cima para baixo
tempo até o reset < fast_finish_w e semanal folgada: abre todas
```

  Dados: os mesmos da ficha 1. Substitui: o par 75%/90% por uma escada de quatro ou cinco degraus relativa ao plano. Evidência: Xu et al. (anúncios, não LLM). Risco: bandas estreitas demais causam liga-desliga; usar histerese (banda de alguns pontos percentuais) como no resultado da Snap.
- Curva-alvo com poucos dados: usar o perfil da semana anterior (mesma hora e dia) como `D_w`, que é a leitura prática do resultado de amostra única; sem histórico, linear ponderada por horas de trabalho. Reconstruir o alvo a cada leitura a partir do estado atual (`taxa permitida = (teto − u)/(demanda prevista restante)`), que é o MPC mínimo e absorve erro de previsão sem modelo.
- PID completo (com termo derivativo) e MPC com otimizador não se justificam: o sinal chega em degraus de 1% com atraso, e o termo derivativo amplifica exatamente esse ruído (inferência a partir do resultado da Snap sobre atraso e ganho alto).

### Gaps
- Não obtive o texto do artigo do LinkedIn (KDD 2014); o detalhe do ajuste por minuto não foi confirmado.
- A parte do guia de Chen sobre "dual online gradient descent" não apareceu nos trechos lidos.

## 5. Trabalhos de 2025-2026 que aplicam otimização com restrição ou pacing à escolha de modelo

### Takeaway
Há uma linha clara de roteadores com variável dual ou pacer de custo, todos preprints ou artigos recentes medidos em benchmarks de pergunta e resposta com milhares de consultas e orçamento em dólar ou tokens. Nenhum mede janelas de assinatura, nem compara com limiares estáticos de "percentual usado". O achado transferível é qualitativo: controle em malha fechada segura o teto onde penalidade estática estoura, e reservar pelo quantil alto do custo evita que uma chamada longa consuma o resto do orçamento.

### Cited Findings
- [PRE] ParetoBandit (mar-2026). Pacer: média móvel exponencial do custo `c̄_t = 0,95·c̄_{t−1} + 0,05·c_t`; dual `λ_{t+1} = clip(λ_t + η(c̄_t/B − 1), 0, 5)` com η = 0,05; entra no escore UCB como `−(λ_c + λ_t)·c̃_a` e, quando λ_t > 0, um teto duro remove braços com custo acima de `c_max/(1+λ_t)`. Os autores dizem que a restrição é de taxa (custo médio por pedido, sem horizonte), que isso sai do BwK e que os limites formais do BwK não se aplicam. — [arXiv 2604.00136](https://arxiv.org/html/2604.00136v1)
- [PRE] Mesma fonte, números (1.824 prompts de teste, 3 modelos, 20 sementes): com pacer, custo/teto entre 0,95× e 1,04× nas fases de orçamento apertado; mesmo bandit sem pacer: 2,62× a 5,50×; bandit com penalidade estática apenas: 3,07× a 3,26× sob orçamento folgado. Há inconsistência interna (resumo diz desvio de 0,4%, corpo ~4%, tabela 1,04×). — [arXiv 2604.00136](https://arxiv.org/html/2604.00136v1)
- [PRE] PORT, roteamento online sem treino: orçamento de tokens por LLM; regra `argmax_i α·d̂_ij − γ*_i·ĝ_ij`, com um dual por LLM estimado a partir de uma fração inicial das consultas (~250) roteadas ao acaso; razão competitiva 1−O(ε+δ) sob hipóteses. Em 10.000 consultas e 11 a 18 LLMs: +33% de desempenho e +38% de eficiência de custo sobre o melhor baseline (LP por lote); 76 a 85% do oráculo offline. — [arXiv 2509.02718](https://arxiv.org/html/2509.02718v3)
- [PAR] PILOT (EMNLP 2025 Findings): LinUCB com política de custo online modelada como mochila de múltipla escolha. O resumo não traz baselines nem efeitos. — [arXiv 2508.21141](https://arxiv.org/abs/2508.21141)
- [PAR] MESS+ (NeurIPS 2025): roteamento com filas virtuais e predição de satisfação para cumprir um SLA; ~2× de economia de custo sobre roteadores existentes. — [arXiv 2505.19947](https://arxiv.org/abs/2505.19947)
- [PRE] Pathwise-Budgeted LLM Routing (4-nov-2026): o custo de uma chamada só é conhecido depois, e uma resposta longa pode consumir o orçamento restante; a política ADP-HT usa estimativas conservadoras de custo por grade de quantis e ajusta a penalidade ao gasto realizado. Nos orçamentos mais apertados resolve mais que o dobro de tarefas que o melhor baseline em MATH500 e GPQA; melhor em 10 de 14 orçamentos no RouterBench. — [arXiv 2611.05835](https://arxiv.org/abs/2611.05835)
- [PRE] Planning Ahead Under Rate Limits (30-nov-2026): limites por minuto modelados como janela de 60 s, escalonamento por CP-SAT com horizonte recuante; em simulação (20 workflows), 45% menos tempo total e 11% menos custo que HEFT ciente de capacidade; resolver uma vez sem replanejar foi 24,6 s mais rápido que replanejar. — [arXiv 2611.40366](https://arxiv.org/abs/2611.40366)
- [SEC] Ramp Labs relata que agentes de código ignoram contadores passivos de orçamento no prompt; forçar uma decisão explícita de estender ou parar mudou o comportamento. — [Ramp Labs](https://labs.ramp.com/research/coding-agents-ignore-spend/) (só resumo de busca)

### Inferences
- A nota anterior ("o pacer do ParetoBandit mapeia bem para cota") se sustenta só em parte. O pacer controla custo médio por pedido em fluxo sem fim; cota de assinatura é orçamento cumulativo com horizonte conhecido e reset. O mapeamento correto é o dual de horizonte finito por janela (seção 1), com alvo dependente do tempo. O que o ParetoBandit acrescenta de útil é a evidência de que penalidade estática estoura 3× onde a malha fechada fica em ~1×, e o detalhe prático de combinar preço contínuo com teto duro.
- PORT precisa de ~250 consultas só para estimar os duais, o volume mensal inteiro deste sistema. Não vale.
- Do artigo pathwise: reservar no despacho pelo p90 do consumo da classe, não pela média. É a mudança mais barata na reserva atual.
- Do relato da Ramp: o controle de cota deve ficar no orquestrador, não em instrução ao agente.

### Gaps
- Nenhum trabalho encontrado com cota de assinatura (percentual de janela), nem comparação direta com limiares estáticos de utilização. OmniRouter e outros roteadores lagrangianos de 2025 não foram abertos.

## 6. Um único número de custo de oportunidade por provedor; como combinar janelas sobrepostas

### Takeaway
O número é `custo(j,p) = Σ_w λ_{p,w} · consumo esperado de j na janela w`, expresso na mesma unidade do valor da tarefa. Com duais atualizados em conjunto a combinação correta é a soma ponderada pelo consumo, não o máximo; com preços calculados separadamente por janela, o máximo é piso e a soma é teto, e o máximo é a escolha prudente.

### Cited Findings
- [PAR] No dual mirror descent a decisão usa `f_t(x) − μ_tᵀ b_t(x)`: o custo de oportunidade é o produto interno entre o vetor de duais e o vetor de consumo, isto é, a soma sobre recursos. — [arXiv 2011.10124 via ar5iv](https://ar5iv.labs.arxiv.org/html/2011.10124)
- [PAR] Em bid-price de rede, o pedido é aceito se a receita excede o limiar; o controle é assintoticamente ótimo com capacidades grandes e não é ótimo em geral. — [INFORMS](https://pubsonline.informs.org/doi/fpi/10.1287/mnsc.44.11.1577)
- [PAR] Quando o orçamento não aperta, o dual vai a zero e a decisão maximiza só o valor. — [arXiv 2011.10124 via ar5iv](https://ar5iv.labs.arxiv.org/html/2011.10124)
- [PRE] ParetoBandit soma o dual a uma penalidade estática e acrescenta um teto duro de custo quando λ > 0. — [arXiv 2604.00136](https://arxiv.org/html/2604.00136v1)
- [OF] DeepSeek tem preço explícito por token, com tabela de pico e fora de pico. — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)

### Inferences
- Soma ou máximo. Pela dualidade, a restrição folgada tem dual zero, então na maior parte do tempo a soma coincide com o dual da única janela que aperta. Quando duas apertam ao mesmo tempo (fim da janela de 5 h com a semanal atrasada), a soma é a resposta do LP. Já preços heurísticos calculados por janela, cada um supondo que só ela existe (Littlewood por janela, rampa da ficha 1), contam duas vezes a mesma escassez quando somados; o valor marginal verdadeiro fica entre o maior deles e a soma. Recomendação: rampa por janela e `max` como padrão; migrar para soma só se um dia os duais forem atualizados em conjunto. O código atual já faz `max`, mas sobre utilizações, não sobre preços; a mudança é aplicar o `max` depois de converter cada janela em preço relativo ao seu próprio ritmo.
- Unidade comum. O worker pago por token é a opção externa sempre disponível, então dá a escala: o preço de 1% de uma janela nunca deve passar de "quanto eu pagaria para esta tarefa ser feita pelo modelo da assinatura em vez do pago". Isso define `lam_max_w` como parâmetro de preferência (um por provedor), e para o DeepSeek o "dual" é simplesmente o preço de tabela do horário.
- Consumidores do número: escolha de worker (`V − custo`), corrida (roda o segundo competidor se o ganho esperado de cobertura ≥ custo dele), crítico (idem), esforço de raciocínio (custo escala com a saída, que é o que mais pesa na cota Claude segundo as notas anteriores), modo rápido do Codex (multiplica o consumo por 2 a 2,5).
- Ficha 3, proteção de Littlewood para gasto opcional:

```
# D_obr(tau): consumo das tarefas obrigatórias entre agora e o reset (amostras: mesmas horas das últimas N semanas)
y = quantil_{1 - v_opc/v_obr}( D_obr(tau) )          # nível de proteção
roda o opcional se (teto_w - u_w - reservas_w) - a_p90(opcional) >= y, para toda janela w do provedor
```

  Dados: histórico de consumo por hora (4 a 8 semanas bastam para um quantil grosseiro). Substitui: o limiar de "preferir outro worker" para usos opcionais. Evidência: regra clássica, ótima sob as hipóteses de Littlewood; sem medição em LLM. Risco: com menos de ~8 amostras o quantil é ruído; nesse caso usar o máximo observado.

### Gaps
- Não achei fonte que trate explicitamente de restrições aninhadas no tempo (curta dentro de longa) e diga soma ou máximo; a recomendação acima é dedução.
- Limites por grupo de modelo (Fable no Claude, grupos no Antigravity) entram como mais uma janela `w`; não há dado sobre quão frequentemente apertam.

## 7. Trabalho adiável: gastar a cota que venceria

### Takeaway
A literatura aplicável é a de deslocamento temporal de cargas adiáveis (computação ciente de carbono), busca online com limiar e "fast finish" de anúncios. A regra mais simples com respaldo é: manter um backlog de tarefas de baixa prioridade e soltá-las quando a folga projetada até o reset, já descontada a demanda obrigatória prevista em quantil alto, comportar a tarefa; perto do reset, relaxar o quantil. Não há medição publicada em assinaturas de LLM.

### Cited Findings
- [PAR] Let's Wait Awhile (Wiesner et al., Middleware 2021): deslocar cargas tolerantes a atraso para períodos melhores; os fatores que determinam o ganho são as janelas de flexibilidade, a estratégia de escalonamento e a acurácia da previsão. Os números não estavam no resumo. — [arXiv 2110.13234](https://arxiv.org/abs/2110.13234)
- [PAR] Online Pause and Resume (Lechowicz et al., POMACS 2023): achar os k melhores preços de uma sequência revelada online, com custo de troca; algoritmos de duplo limiar com razão competitiva ótima entre os determinísticos; validado com traços reais de carbono. — [arXiv 2303.17551](https://arxiv.org/abs/2303.17551)
- [PAR] Estudo de 2023 (Sukprasert et al.) conclui que deslocamento espaço-temporal "provavelmente não é panaceia"; suspender e retomar pode multiplicar o tempo de conclusão por 7 a 10 em alguns casos, e o ganho cai quando há pouca flexibilidade. — [arXiv 2306.06502 via ar5iv](https://ar5iv.labs.arxiv.org/html/2306.06502) (resumo de busca)
- [PRE] Fast finish (LinkedIn, descrito pela DoorDash): pacing em 22 h e remoção do pacing nas 2 h finais se sobrar orçamento. — [arXiv 2509.07929](https://arxiv.org/html/2509.07929v1) (resumo de busca)
- [COM] ccpool: lê o snapshot do statusline (percentual global da conta), compara percentual usado com a fração esperada da janela de 7 dias, ponderando horas de trabalho (fora do expediente pesa 0,15 por padrão); avisa quando se está mais de 3 pontos à frente e só se faltam mais de 12 h para o reset; a ação é rebaixar subagentes para modelo e esforço mais baratos. Diz que "nunca contorna limite". Não agenda nem adia trabalho. — [ccpool](https://github.com/SeanLF/ccpool)
- [COM] Statusline "por ritmo": `e = (w − (r − n))/w`, `d = u − e`; verde se d ≤ 0, amarelo até 15 pontos, vermelho acima. O autor observa que estar à frente do ritmo na janela de 5 h é "quase sempre aceitável" e acompanha a de 7 dias. — [dev.to mikelane](https://dev.to/mikelane/my-claude-code-status-bar-colors-rate-limit-bars-by-pace-not-fill-2oh9)
- [COM] Outras ferramentas com indicador de ritmo: claude-pace, ccstatusline-usage ("Weekly Pace" com janela fora do expediente), ccburn (grava `rate_limits` do statusline em SQLite e projeta o esgotamento), Claude-Code-Usage-Monitor. — [claude-pace](https://project-awesome.org/r/Astro-Han-claude-pace); [ccstatusline-usage](https://github.com/pcvelz/ccstatusline-usage); [ccburn](https://pypi.org/project/ccburn/); [Usage Monitor](https://cdn.jsdelivr.net/gh/maciek-roboblog/claude-code-usage-monitor@main/README.md)
- [OF] DeepSeek: fora de pico custa metade do pico; pico é 01:00-04:00 e 06:00-10:00 UTC, de segunda a sexta, exceto feriados chineses. — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)

### Inferences
- Ficha 4, dreno de backlog:

```
a cada 10-15 min, para cada provedor p:
  para cada janela w: folga_w = teto_w - u_w - reservas_w - q90( D_obr(tempo até reset_w) )
  se tempo até reset_w < fast_finish_w: usa q50 no lugar de q90
  job = menor a_p90 do backlog elegível a p
  despacha se, para toda w: folga_w >= a_p90(job,w)  e  duração_p90(job) < tempo até reset_w - margem
  # janela de 5 h só é drenada se a semanal estiver abaixo do ritmo (lam_7d == 0)
```

  Dados: backlog rotulado como adiável (refatorações, aumento de cobertura de teste, reexecução do golden set, corridas de exploração que geram contrafactuais), p90 de consumo e de duração por classe. Substitui: nada; hoje a cota que sobra simplesmente vence. Evidência: analogia com fast finish e com a regra de Littlewood; ferramentas comunitárias param no aviso e não medem ganho. Risco: drenar a janela de 5 h quando a semanal é a que aperta só antecipa o esgotamento semanal; por isso a condição da última linha.
- Valores iniciais razoáveis para `fast_finish`: 45 a 60 min na janela de 5 h e 12 a 24 h na semanal (palpite a calibrar; a proporção de 2 h em 24 h do LinkedIn daria ~25 min e ~14 h).
- Para o DeepSeek o "recurso que vence" não existe, mas o preço varia: trabalho adiável deve evitar o pico. Se o usuário está em UTC−3, o pico cai em 22:00-01:00 e 03:00-07:00, de domingo à noite até sexta de manhã; o horário comercial brasileiro e o fim de semana são integralmente fora de pico (conversão minha a partir da tabela oficial).
- O benefício do dreno é limitado pelo estoque de trabalho adiável útil. Se o backlog for pequeno, o ganho é pequeno por construção; vale medir quanta cota venceu sem uso nas últimas semanas antes de investir.

### Gaps
- Não encontrei literatura específica de utilização de instâncias reservadas de nuvem ou de agendamento em spot que desse uma regra transferível; a busca não retornou nada útil.
- Nenhum benefício medido de dreno de backlog em assinaturas de LLM.

## 8. Modos de falha

### Takeaway
Os cinco riscos pedidos têm resposta conhecida na literatura de pacing: trabalhar em frações da janela e reancorar a cada leitura, reservar pelo quantil alto, replanejar em vez de confiar na previsão, usar ganho baixo com histerese e tratar mudança de plano como mudança de regime detectável. O risco que mais muda decisões é a medição: leituras velhas ou compartilhadas com outras superfícies.

### Cited Findings
- [OF] Variação de consumo por tarefa de ~10× é oficial no Codex: mensagens locais estimadas por 5 h no Plus vão de 6 a 50 (GPT-6.2 Astra), 17 a 180 (GPT-6.2 Sol), 350 a 3.000 (GPT-6 Luna), e "uma tarefa típica com GPT-6.2 Sol pode usar 2 a 15 créditos"; a página diz que não são limites fixos. — [Codex pricing](https://learn.chatgpt.com/docs/pricing)
- [PRE] Custo só conhecido depois da chamada exige estimativa conservadora por quantis. — [arXiv 2611.05835](https://arxiv.org/abs/2611.05835)
- [PRE] Sinal esparso e atrasado: média do sinal piora o controle (atraso), ganho alto gera ciclo-limite, amortecimento troca velocidade por estabilidade. — [arXiv 2509.25429](https://arxiv.org/html/2509.25429v1)
- [PRE] Controlador não corrige alvo mal especificado; reconstruir o alvo com a previsão atualizada. — [arXiv 2503.06942](https://arxiv.org/html/2503.06942v2)
- [COM] Antigravity: usuários relatam que `/usage` só atualiza ao iniciar o `agy` e que chegou a mostrar 100% com a cota quase esgotada. — [fórum, dia 1 do CLI](https://discuss.ai.google.dev/t/gemini-cli-antigravity-cli-day-1-impressions-only-updates-usage-after-quit-and-reload/146374); [fórum, /usage não funciona](https://discuss.ai.google.dev/t/the-usage-command-not-working/146647)
- [OF] Antigravity: limites "determinados principalmente pela capacidade disponível". Claude: "podemos ajustar os limites a nosso critério". — [Antigravity plans](https://antigravity.google/docs/plans); [Support 11647753](https://support.claude.com/en/articles/11647753-how-do-usage-and-length-limits-work)
- [OF] Medidores compartilhados: Claude divide o limite entre chat, desktop e Claude Code (notas anteriores); no Codex, "ChatGPT Work e Codex compartilham preço, créditos e limites". — [Codex pricing](https://learn.chatgpt.com/docs/pricing)
- [SEC] Em mar-2026 o Claude passou a consumir a janela de 5 h mais rápido em horário de pico (dias úteis, 5-11 h PT), sem mudar o semanal. — [The Register 26-mar-2026](https://www.theregister.com/2026/03/26/anthropic_tweaks_usage_limits); [gHacks](https://www.ghacks.net/2026/03/27/anthropic-reduces-claude-session-limits-during-peak-hours-for-free-pro-and-max-users/)
- [OF] Estouro silencioso: com créditos de uso ligados, no Claude "o trabalho continua em créditos em vez de parar"; no Antigravity a opção "Always" passa a gastar créditos quando a cota base acaba; no Codex o turno ativo pode terminar depois do limite. — [Support 11647753](https://support.claude.com/en/articles/11647753-how-do-usage-and-length-limits-work); [Antigravity plans](https://antigravity.google/docs/plans); [Codex pricing](https://learn.chatgpt.com/docs/pricing)

### Inferences
- Percentual grosseiro. Com degraus de 1% e tarefas de 0,3 a 3% da semanal, a leitura isolada não distingue tarefas. Usar estimador por tokens entre leituras (pesos calibrados das notas anteriores) e reancorar na leitura do provedor quando ela muda: `u_estimado = última leitura + Σ consumo estimado desde então`. A forma sem estado da ficha 1 tolera isso porque não integra erro.
- Variância de 10×. Reservar pelo p90 da classe; liberar a diferença quando a tarefa termina (a reserva atual já reconcilia). Para tarefas sem histórico, usar o p90 global.
- Erro de previsão. Replanejar a cada leitura a partir do estado real; usar quantis, não a média; o erro pesa menos perto do reset porque o intervalo previsto encolhe.
- Amostras minúsculas. Não aprender λ por classe de tarefa nem por hora; um conjunto de parâmetros por provedor, bandas largas, nenhuma decisão baseada em uma única observação.
- Mudança de plano sem aviso. Só em 2026 houve pelo menos seis mudanças no Claude, três no Codex e quatro no DeepSeek (seção 9). Nunca guardar capacidade em unidades absolutas; trabalhar em fração de janela. Detectar regime: se a razão entre variação lida e consumo estimado por tokens sair de uma faixa (por exemplo 2× para cima ou para baixo) em várias tarefas seguidas, marcar a calibração como vencida, alargar as bandas e avisar. Calibrações devem levar data e hora, porque já existiu multiplicador por horário de pico.
- Consumo exógeno. Chat e outras superfícies movem o mesmo medidor; entram na demanda prevista como qualquer outra demanda obrigatória.
- Estouro pago. Deixar créditos de excedente desligados ou tratá-los como recurso pago com preço explícito no escore.

### Gaps
- Não há estudo sobre erro de medição de cota em nenhum dos provedores; os relatos são de fórum.

## 9. Mecânica dos planos em 9-dez-2026

### Takeaway
Claude, Codex e Antigravity convergiram no mesmo desenho (janela de 5 h mais teto semanal, percentual usado e horário de reset, créditos pagos de excedente), mas divergem em detalhes que o escalonador precisa modelar: Claude Ultra e Codex Pro não têm janela de 5 h; o Antigravity limita por grupo de modelos e, segundo resposta de funcionário do Google de 23-nov-2026, não dá suporte a embrulhar `agy -p` em aplicativos de terceiros nos planos de consumidor; o DeepSeek cobra o dobro em horário de pico. Tudo mudou várias vezes em 2026 e as fontes secundárias se contradizem em pontos específicos.

### Cited Findings

#### Claude (Pro, Max, Ultra)
- [OF] Janela de 5 h começa na primeira mensagem e zera integralmente 5 h depois; contas Ultra verificadas não têm limite de 5 h. Limite semanal zera em horário fixo atribuído à conta, vale para todos os modelos, e alguns planos têm limite semanal separado para Fable. Com créditos de uso ligados o trabalho continua em créditos. A página mostra a data 4-nov-2026 e não menciona horário de pico. — [Support 11647753](https://support.claude.com/en/articles/11647753-how-do-usage-and-length-limits-work)
- [OF] Página de preços lida em 9-dez-2026: Pro US$ 20 (US$ 17 no anual), 1× a cada 5 h e por semana, Fable pago com créditos de uso, sem créditos de API, sem "acesso prioritário em horários de alto tráfego"; Max US$ 100, 5× o Pro a cada 5 h e por semana, Fable até 50% do limite semanal, US$ 100/mês em créditos de API, acesso prioritário; Ultra US$ 200, sem limite de 5 h para contas verificadas, 10× o Pro por semana, US$ 200/mês em créditos de API. — [claude.com/pricing](https://claude.com/pricing)
- [SEC] 26-mar-2026: confirmado ajuste em horário de pico (dias úteis, 5-11 h PT; semanal inalterado; ~7% dos usuários afetados, sobretudo Pro). 13 a 28-mar-2026: promoção de limite dobrado fora de pico. — [PeakClaude timeline](https://pforret.github.io/PeakClaude/timeline); [The Register](https://www.theregister.com/2026/03/26/anthropic_tweaks_usage_limits)
- [SEC] 6-mai-2026: limites de 5 h do Claude Code dobrados para Pro, Max, Team e Enterprise por assento, e remoção da redução em horário de pico para Pro e Max. Conflito: uma fonte diz que o semanal não mudou, outra diz que o semanal do Pro ficou 50% maior até 13-jul. — [9to5Google](https://9to5google.com/2026/05/06/claude-code-is-getting-higher-usage-limits-doubled-for-most-users/); [dev.to tmd01](https://dev.to/tmd01/great-news-for-claude-code-users-2ib); [Appwrite](https://appwrite.io/blog/post/anthropic-doubles-claude-code-rate-limits) contradito por [Verdent](https://www.verdent.ai/guides/claude-code-limits-doubled-may-2026)
- [SEC] 30-out-2026: "Max 5x" virou Max e "Max 20x" virou Ultra; remoção do limite de 5 h só para Ultra verificado; Pro mantém a janela de 5 h. — [The Next Web](https://thenextweb.com/news/claude-ultra-max-plan-rename-five-hour-limit)
- [OF] Preços dependentes de modo, só na API: Batch com 50% de desconto em entrada e saída; escrita de cache 1,25× (5 min) ou 2× (1 h), leitura 0,1× (0,05× em Opus 5.5 e Sonnet 5.5; 0,025× em Fable 5.1 e 5.2); modo rápido a preço premium (Opus 5.5 US$ 8/40 contra US$ 4/20) e indisponível em Batch; nenhuma tarifa por horário. Tabela atual inclui Fable 5.2 a US$ 8/40 e Haiku 5.5 a US$ 0,10/0,50 (prompts até 100 mil tokens; US$ 0,50/2,50 acima). — [Claude API pricing](https://platform.claude.com/docs/en/about-claude/pricing)
- O que é exposto por programa (statusline `rate_limits`, evento `rate_limit_event` do stream-json, endpoint OAuth não documentado) está em `medir_cota.md` e não mudou nas fontes consultadas hoje.

#### ChatGPT e Codex
- [OF] Página de preços do Codex lida em 9-dez-2026: Plus (US$ 20) e Business padrão têm estimativas de mensagens locais por período de 5 h (faixas citadas na seção 8) e "limites semanais também podem se aplicar"; "os planos Pro [US$ 100, 200 ou 500] atualmente não têm limite de 5 horas". Mensagens locais e tarefas na nuvem dividem uma franquia; uso por chave de API é separado. — [Codex pricing](https://learn.chatgpt.com/docs/pricing)
- [OF] Créditos pagam o uso depois da franquia; tarifa em créditos por milhão de tokens (entrada/cache/saída): GPT-6.2 Astra 200/10/1.000, GPT-6.2 Sol 50/2,5/250, GPT-6.1 Terra 25/1,25/125, GPT-6 Luna 2,5/0,25/12,5; não há cobrança de escrita de cache. Modo Fast consome 2× a 2,5× da franquia e Ultrafast 6× a 8×. A página não menciona processamento flex. — [Codex pricing](https://learn.chatgpt.com/docs/pricing)
- [OF] Artigo de ajuda (atualizado ~6-dez-2026): em planos com franquia compartilhada, Codex, ChatGPT Work, ChatGPT para Excel e Workspace Agents usam a mesma franquia e o mesmo saldo de créditos; ao atingir o limite no meio de um turno o Codex pode terminá-lo; depois, as saídas são comprar créditos, aplicar um reset disponível, subir de plano ou esperar. Um "reset bancado" renova as janelas de 5 h e semanal e muda a data do reset semanal. Uso e horário de reset: Settings > Usage, ou `/status` no CLI. — [OpenAI Help 11369540](https://help.openai.com/en/articles/11369540-using-codex-with-your-chatgpt-plan)
- [OF/COM] Leitura por programa: o App Server documenta `account/rateLimits/read` e a notificação `account/rateLimits/updated` ("sempre que os limites do usuário mudam"), além de `account/rateLimitResetCredit/consume`. O esquema detalhado não apareceu no trecho lido; clientes de terceiros leem janelas `primary` (300 min) e `secondary` (10.080 min) com `used_percent`, `window_minutes` e `resets_at`, com variação de nomes entre versões. O endpoint `/wham/usage` devolve o mesmo, mas não é API pública. — [Codex App Server](https://learn.chatgpt.com/docs/app-server); [pi-spark doc](https://cdn.jsdelivr.net/npm/pi-spark@0.21.1/docs/openai-codex-banked-rate-limit-resets.md); [CodexBar usage models](https://www.mintlify.com/steipete/codexbar/api/usage-models)
- [COM] Resets bancados: concedidos por promoção (lançamento em jun-2026, indicações), em geral expiram 30 dias após a concessão; o resgate é irreversível. — [pi-spark doc](https://cdn.jsdelivr.net/npm/pi-spark@0.21.1/docs/openai-codex-banked-rate-limit-resets.md)
- [SEC] Histórico de 2026: o Plus ficou um período só com teto semanal; em 25-ago-2026 a OpenAI restaurou a janela de 5 h no Plus; em 29-out cancelou uma redução do Pro 200 e dobrou franquias de Pro 100, Pro 500 e Business Premium; reportagens do fim de novembro dizem que a partir de dezembro ChatGPT e Codex dividem o limite em Plus, Pro e Business, com chats Instant isentos, sem números publicados. — [9to5Mac](https://9to5mac.com/2026/08/25/openai-restores-5-hour-codex-and-work-limits-for-chatgpt-plus-users/); [TechRepublic](https://www.techrepublic.com/article/chatgpt-codex-shared-usage-limits/) (403 no fetch, só resumo de busca)

#### Google Antigravity CLI
- [OF] Planos: gratuito e Google AI Plus com cota renovada semanalmente; Google AI Pro com cota "renovada a cada cinco horas até atingir o limite semanal"; Ultra com a maior cota, renovada a cada cinco horas, e os maiores limites semanais, com acesso a modelos de terceiros. Limites "determinados principalmente pela capacidade disponível". Excedente por créditos de IA, cobrados "ao preço padrão de consumo do Gemini Enterprise", com chave Never ou Always. A página não dá números. — [Antigravity plans](https://antigravity.google/docs/plans)
- [OF] `/usage` (ou `/quota`) mostra a cota restante por grupo de modelos (Gemini Flash, Gemini Pro, Claude e GPT); "os modelos de um grupo compartilham um limite semanal e um limite de cinco horas". Desde a v1.5.22, `agy usage` imprime uma linha por limite com quanto resta (percentual ou contagem) e quando zera, com `--json`; não funciona com chave de API. — [Antigravity /usage](https://antigravity.google/docs/cli/commands/usage)
- [OF] O modo headless (`agy -p`) é descrito como destinado a scripts e pipelines de CI, usa as credenciais em cache e oferece `--output-format text|json|stream-json`. A página não fala de termos nem de uso por terceiros. — [Antigravity headless](https://antigravity.google/docs/cli/headless.md)
- [COM, resposta de funcionário] Em 23-nov-2026, no fórum de desenvolvedores do Google: "embrulhar agy -p dentro de um aplicativo de terceiros não é suportado nos planos de consumidor", inclusive para comandos de leitura como `/usage` e `/credits`; "não há método ACP nativo nem API pública para expor cota ou créditos de consumidor"; a orientação é manter a integração no protocolo oficial `agy acp`. Clientes ACP de terceiros removeram indicadores de cota para se adequar. O texto do FAQ citado não foi recuperado. — [fórum Google AI, tópico 203283](https://discuss.ai.google.dev/t/tos-clarification-read-only-agy-p-usage-credits-from-acp-clients-or-native-quota-surface/203283)
- [SEC] A renovação de 5 h só funciona enquanto o limite semanal não foi atingido; as cotas de 5 h e semanal aparecem separadas para Gemini e para Claude/GPT; a data do reset semanal do Pro e eventuais pesos por modelo não estão confirmados. — [SmartScope, verificado em 4-out-2026](https://smartscope.blog/en/blog/antigravity-claude-quota-five-hour-weekly-limits-2026/)
- [COM] Relatos de bloqueio de vários dias em vez de renovação de 5 h, e de cota esgotada em poucas trocas com Claude Opus. — [fórum, bloqueio multi-dia](https://discuss.ai.google.dev/t/urgent-google-ai-pro-in-antigravity-multi-day-quota-lockout-instead-of-5-hour-refresh-request-manual-reset-sync/131789); [fórum, cota restritiva](https://discuss.ai.google.dev/t/antigravitys-usage-quota-is-very-restrictive/146716)

#### DeepSeek (API paga por token)
- [OF] Tabela lida em 9-dez-2026, por milhão de tokens, fora de pico / pico: `deepseek-flash` (V4.1-Flash-1017) entrada com cache US$ 0,003 / 0,006, entrada sem cache US$ 0,15 / 0,30, saída US$ 0,60 / 1,20; `deepseek-v4-pro` (V4-Pro-0813) US$ 0,022 / 0,044, US$ 0,66 / 1,32, US$ 1,98 / 3,96. Pico: 01:00-04:00 e 06:00-10:00 UTC, segunda a sexta, exceto feriados chineses; fins de semana e feriados inteiros fora de pico. Contexto de 1M. Desde 18-nov-2026 buscas e web fetch do lado do servidor não são cobrados à parte. — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)
- [OF] Limite só de concorrência por conta: 2.500 (flash) e 500 (v4-pro); acima disso, HTTP 429; sem RPM ou TPM documentado; a conexão é fechada se a inferência não começar em 10 minutos. A página não lista cabeçalhos de capacidade nem saldo. — [DeepSeek rate limit](https://api-docs.deepseek.com/quick_start/rate_limit)
- [SEC] Histórico: desconto fora de pico de até 75% em fev-2025; em 1-jul-2026 anunciou preço dobrado no pico (9-12 h e 14-18 h de Pequim) a partir de meados de julho; em ago-2026 aumento de preços e fim de semana fora de pico; em set-2026 feriados fora de pico. Uma análise nota que o fora de pico atual ainda fica acima do preço anterior a agosto (saída do V4-Flash de US$ 0,28 para US$ 0,66). — [Bloomberg fev-2025](https://www.bloomberg.com/news/articles/2025-02-26/deepseek-slashes-off-peak-prices-to-balance-out-ai-demand); [The Next Web 1-jul-2026](https://thenextweb.com/news/deepseek-peak-hour-api-surcharge-v4-price-war); [InfoWorld](https://www.infoworld.com/article/4209439/deepseek-raises-some-v4-prices-by-more-than-10x-as-ai-demand-strains-capacity.html); [getaiperks](https://www.getaiperks.com/en/ai/deepseek-api-pricing-2026) (os três últimos em resumo de busca)

#### Ferramentas abertas que leem ou paçam a cota
- [COM] Claude: ccpool, claude-pace, ccstatusline-usage, ccburn e o statusline por ritmo leem `rate_limits` do statusline e aplicam "percentual usado contra fração decorrida" (detalhes na seção 7). Codex: CodexBar, burnrate e codexusage leem as janelas `primary`/`secondary`. — [ccpool](https://github.com/SeanLF/ccpool); [burnrate](https://docs.rs/crate/burnrate/0.1.4/source/src/providers/codex.rs)
- [COM] A busca também retornou ferramentas de rotação entre várias contas e balanceadores de contas para Codex e Antigravity. Não as examinei; esse uso viola os termos dos provedores.

### Inferences
- Alerta de conformidade para o Antigravity. A resposta do funcionário do Google trata de aplicativos de terceiros que embrulham `agy -p`, e a documentação do headless o apresenta para scripts e CI. Um orquestrador local de uso próprio fica entre os dois textos. Vale ler o FAQ e os termos antes de continuar dependendo de `agy -p` e, em especial, de ler a cota por `agy usage` de dentro do orquestrador.
- Recursos a modelar por provedor: Claude Pro e Max (5 h, 7 d, e Fable separado no Max); Claude Ultra (só 7 d); Codex Plus (5 h e semanal), Codex Pro (só semanal); Antigravity (5 h e semanal por grupo: Gemini Flash, Gemini Pro, Claude/GPT); DeepSeek (preço por horário, sem janela).
- Segundo recurso perecível no Claude Max e Ultra: os créditos mensais de API (US$ 100 ou 200). Com Batch a 50% e Haiku 5.5 a centavos por milhão de tokens, servem para trabalho adiável como críticos e triagem, fora da cota da assinatura. Se vencem no fim do mês não foi confirmado.
- Alavancas de tempo dentro dos termos: DeepSeek fora de pico (metade do preço), nunca usar Fast do Codex em trabalho de fundo (2× a 2,5× de consumo), Batch e TTL de cache só na API. Não há hoje tarifa por horário confirmada nas assinaturas do Claude; a menção a "acesso prioritário em alto tráfego" só para Max e Ultra indica que o Pro pode ser preterido em pico, sem definição do efeito sobre a cota.
- Resets bancados do Codex são um terceiro tipo de recurso (discreto, expira em ~30 dias). A regra de Littlewood se aplica direto: usar quando a probabilidade de precisar dele mais tarde, antes de expirar, for baixa; perto da expiração, usar no primeiro esgotamento.

### Gaps
- Claude: nenhuma página oficial atual confirma ou nega ajuste por horário de pico; a remoção de 6-mai-2026 vem só de fontes secundárias. Não há anúncio de dezembro de 2026 encontrado.
- Codex: se a janela de 5 h é ancorada no primeiro uso ou deslizante não está nas páginas lidas; números do limite semanal e do pool compartilhado de dezembro não foram publicados; esquema exato de `account/rateLimits/read` não lido; `codex exec --json` emitir ou não limites não foi confirmado.
- Antigravity: números de cota, peso relativo de Claude contra Gemini, horário do reset semanal e texto do FAQ sobre headless em terceiros não foram obtidos; quando o limite semanal foi introduzido não foi datado.
- DeepSeek: endpoint de saldo não verificado nesta sessão; a magnitude exata do aumento de agosto de 2026 vem só de manchetes.
