# Relatório: como reduzir o custo do planner do Capataz

**Pesquisa feita em 24/11/2026.** Os preços abaixo são da API, em dólares por milhão de tokens. Eles servem para comparar modelos, mas **não permitem converter diretamente** o uso de `claude -p` em assinatura em um custo por job: a Anthropic mede a assinatura por limites de uso, e não por uma tarifa pública simples por token.

## Resumo executivo

O custo atual do planner — **US$ 0,32–0,50 por job** — sugere que o maior ganho está em reduzir o modelo e o contexto antes de trocar toda a arquitetura. Em preços de API, Sonnet custa bem menos que Opus, e modelos como Haiku ou DeepSeek Flash custam muito menos. Isso torna razoável experimentar uma cascata: modelo econômico para a maioria dos planos, com escalonamento para um modelo forte quando a tarefa ou a validação indiquem maior dificuldade.

Para caber no **Claude Pro**, é preciso controlar também o volume de tarefas. O Pro tem limites de uso que se renovam em uma janela de cinco horas e um limite semanal. O uso do Claude e do Claude Code compartilha esses limites; não há uma tabela oficial que garanta um número fixo de jobs. A Anthropic afirma que as mudanças feitas em `claude -p` contam conforme o método de autenticação, mas não publica uma equivalência estável em tokens ou jobs por plano.

As recomendações com maior potencial são:

1. **Pular o planner para tarefas pequenas** e passar o pedido diretamente aos workers.
2. **Substituir Opus por Sonnet ou por um modelo econômico na primeira tentativa**, com escalonamento seletivo.
3. **Reduzir o contexto enviado**, usando mapa do repositório e arquivos relevantes em vez de despejar o repo.
4. **Limitar ferramentas, tentativas e tamanho do JSON**; guardar planos aprovados para reuso.

---

## 1. Modelos para planejar e decompor tarefas

O planner do Capataz lê o repo em modo somente leitura e emite um JSON. Isso é diferente de resolver uma issue de ponta a ponta. Benchmarks de coding agents ajudam a identificar capacidade de engenharia, mas **não medem diretamente a qualidade da decomposição JSON**. A escolha final deve ser validada no próprio Capataz.

### Preços observados

A tabela traz preços publicados por provedores em suas páginas oficiais. A disponibilidade e o nome de modelos podem mudar; confirme o preço vigente antes de fixar um contrato ou orçamento.

| Família / modelo representativo | Entrada / saída (US$/MTok) | Avaliação para o Capataz |
|---|---:|---|
| **Claude Opus 5.5** | **4 / 20** | Forte para tarefas ambíguas e decisões arquiteturais; caro para chamar em todo job. |
| **Claude Sonnet 5.5** | **2 / 10** | Candidato equilibrado para planner padrão. |
| **Claude Haiku 5.5** | **0,10 / 0,50** até 100K no preço publicado | Muito barato; vale testar em tarefas simples e bem especificadas. |
| **DeepSeek V4.1 Flash** | **0,15 / 0,60** fora de cache no horário fora de pico; **0,30 / 1,20** no pico | Custo baixo. A própria documentação publica preço por horário e cache; qualidade de planejamento no repo .NET precisa de avaliação local. |
| **DeepSeek V4 Pro** | **0,66 / 1,98** fora de pico; **1,32 / 3,96** no pico | Mais caro que Flash, ainda abaixo de Sonnet/Opus; opção de escalonamento econômico. |
| **Gemini 3.1 Pro Preview** | **2 / 12** até 200K de prompt | Capaz em tarefas agentic; custo próximo de Sonnet em entrada, maior em saída. |
| **Gemini 3.5 Flash-Lite** | **0,30 / 2,50** | Candidato econômico para classificação, triagem e plano curto. |
| **OpenAI GPT-6.1 Terra** | **0,50 / 2,50** | Alternativa barata para primeira passada e classificação. |
| **OpenAI GPT-6 Luna** | **0,05 / 0,25** | Muito barato na tabela da API; deve ser avaliado cuidadosamente antes de confiar planos de execução. |
| **Qwen3-Coder, Kimi K2, GLM e outros** | Variável por provedor/host | Podem ser alternativas, mas compare a cotação do endpoint específico. Para esses modelos, preço e qualidade podem variar por API e versão. |

Fontes de preço: [Anthropic](https://claude.com/pricing), [DeepSeek](https://api-docs.deepseek.com/quick_start/pricing/), [Google Gemini](https://ai.google.dev/gemini-api/docs/pricing), [OpenAI](https://developers.openai.com/api/docs/pricing).

**Atenção a preços promocionais e versões.** A página da OpenAI destaca preços promocionais com prazo; a do Gemini também diferencia preço por tamanho de prompt e lista modelos em prévia ou com descontinuação anunciada. Não assuma que um preço de hoje se manterá até dezembro.

### O que os benchmarks permitem concluir

No [SWE-bench Verified](https://www.swebench.com/), os sistemas tentam resolver issues reais em repositórios Python sob um harness padronizado. O system card da Anthropic publica, para uma avaliação anterior, **80,9% para Opus 4.5, 77,2% para Sonnet 4.5 e 76,2% para Gemini 3 Pro**. É evidência de desempenho em resolução agentic, não uma comparação direta entre as versões mais recentes nem um teste isolado de planejamento.

O [Aider leaderboard](https://aider.chat/docs/leaderboards/) mede edição de código em exercícios pequenos. O [SWE-bench oficial](https://www.swebench.com/) e avaliações de modelos próprios são úteis como sinais, mas seus resultados dependem do harness, do orçamento de tokens, das ferramentas e da estratégia de tentativas. Para o Capataz, a métrica decisiva deveria ser: **percentual de planos aceitos pelos workers sem reparo manual**, junto com custo total do job e taxa de falha no build/teste.

**Recomendação inicial de modelos:**

- **Padrão:** testar Sonnet e comparar com o custo/qualidade atual do Opus.
- **Tarefas simples:** testar Haiku, DeepSeek Flash ou Gemini Flash-Lite.
- **Tarefas difíceis:** Opus, Sonnet de maior esforço, DeepSeek Pro ou outro modelo forte, acionado por sinais de dificuldade.
- **Evitar eleger pelo benchmark genérico:** medir planos reais, em C#/.NET, com o schema e o executor do Capataz.

---

## 2. Técnicas para reduzir custo do planner

### Reduzir o contexto antes de trocar de modelo

O custo e o consumo de limite crescem com a quantidade de texto enviada. Em vez de passar arquivos inteiros ou o repositório completo:

- Envie um **mapa curto do repo**: projetos, pastas, dependências e pontos de entrada.
- Acrescente somente arquivos relacionados à tarefa e os arquivos de convenções (`AGENTS.md`, README ou equivalente).
- Faça uma busca determinística por símbolos, referências e projetos afetados antes do planner.
- Limite a saída da leitura: por exemplo, trechos relevantes com caminho, assinatura e contexto mínimo.
- Filtre arquivos gerados, dependências, binários e pastas de build.

O [repo map do Aider](https://aider.chat/docs/repomap.html) usa ranking de dependências e um orçamento de tokens ajustável; o padrão documentado é de cerca de 1.000 tokens, embora aumente quando necessário. É um bom modelo conceitual para o Capataz: **mapa compacto, expandido sob demanda**.

### Cache de prompt: útil quando o prefixo se repete

Se várias chamadas compartilham um prefixo — instruções, schema e documentação estável — o cache pode diminuir o custo de entrada. A Anthropic publica preços de leitura e gravação de cache; DeepSeek também lista tarifas de cache hit. O ganho depende de:

- prefixo idêntico entre chamadas;
- contexto repetido dentro do prazo do cache;
- payload suficientemente grande para compensar a gravação;
- cache disponível no modo de autenticação usado.

O cache não reduz a quantidade de informação única do repo. Se cada job tem contexto completamente diferente, o efeito pode ser limitado.

### Limitar ferramentas, turnos e saída

Como o planner só precisa devolver um plano, defina uma fronteira estreita:

- leitura de arquivos e busca; sem edição, shell genérico ou testes no planner;
- número máximo de ciclos de ferramenta e uma condição clara de parada;
- JSON com campos mínimos, como `task`, `files`, `dependencies`, `acceptance` e `risk`;
- limite de subtarefas, tamanho por descrição e tokens de saída;
- validar JSON localmente; uma falha de schema deve disparar reparo curto, não uma nova leitura completa do repo.

A Anthropic recomenda controlar a delegação excessiva de subagentes em tarefas simples. Isso importa mesmo em um planner: mais subagentes e mais chamadas podem melhorar investigação, mas também multiplicam custo.

### Pular o plano para tarefas pequenas

Use regras determinísticas para dispensar o planner em pedidos como alteração textual localizada, ajuste de configuração simples ou mudança de um único arquivo sem dependências. O worker ainda pode receber a tarefa diretamente e o backend pode continuar validando o resultado.

### Roteamento e cascata

Uma estratégia prática:

1. Classificador barato estima escopo e risco usando o pedido e um mapa raso.
2. Para escopo baixo, emite plano mínimo ou pula o planejamento.
3. Para escopo médio, usa Haiku/Flash-Lite/DeepSeek Flash.
4. Se houver ambiguidade, muitos projetos afetados, dependências ou baixa confiança, repete com Sonnet.
5. Reserva Opus para casos difíceis, falhas repetidas de validação ou mudança arquitetural.

A cascata só economiza se o custo da primeira passada for baixo e os sinais de escalonamento forem confiáveis. Se quase toda tarefa escala, a primeira chamada vira custo adicional.

### Reaproveitar planos

Se um plano já foi aprovado para uma tarefa equivalente na mesma revisão do repo, reutilize-o quando a solicitação for idêntica ou repetida. Uma chave conservadora pode incluir hash do pedido normalizado, commit SHA, versão do schema e versão das instruções. Invalide o plano se o commit mudar ou se o executor reportar divergência.

---

## 3. Como outros orquestradores dividem planejamento e execução

| Ferramenta | Divisão de papéis | O que ensina ao Capataz |
|---|---|---|
| **Aider** | O modo architect pede a um modelo uma proposta e envia a proposta a um segundo modelo editor, que gera instruções de edição. A documentação alerta que são duas chamadas e podem custar mais. | Separar planejamento de execução pode ajudar quando os papéis exigem capacidades diferentes, mas não é automaticamente mais barato. O repo map reduz contexto. |
| **OpenHands** | Agente interage com um ambiente e ferramentas ao longo de um fluxo de eventos; o projeto pode delegar tarefas e registra custos/estado. | O plano não precisa ser um grande documento; pode ser estado operacional conciso do agente. |
| **Claude Code** | Oferece plan mode e subagentes. A Anthropic documenta delegação para exploração e recomenda limitar subagentes quando a tarefa for simples. O alias `opusplan` aparece em fontes secundárias, mas confirme suporte e comportamento na versão instalada antes de depender dele. | Usar modelo forte para planejar e mais barato para executar é um padrão plausível; o Capataz já separa esses papéis. |
| **Codex CLI** | Possui modo de plano, configuração de modelo e subagentes. As chamadas autenticadas por ChatGPT e as chamadas por API têm regras de cota/cobrança diferentes. | Um plano visível e revisável pode ser produzido sem obrigatoriamente usar um planner separado. |
| **Cline / Roo Code** | Cline tem modos Plan e Act; a documentação sugere discutir arquitetura e produzir uma lista de tarefas para acompanhar a execução. Roo Code também separa modos como Architect/Code, com detalhes que dependem da versão. | Um modo de planejamento pode ser útil como contrato entre etapas, mas precisa de formato compacto e transição controlada para não duplicar contexto. |
| **SWE-agent / mini-SWE-agent** | Pesquisa e execução acontecem em loop dentro de um agente/harness; o SWE-bench mede o resultado total, não o custo de um planner isolado. | O harness e o orçamento de chamadas influenciam tanto quanto o modelo. Compare custos por tarefa resolvida, não só preço por token. |
| **Devin** | Produto fechado, com agente de engenharia integrado e detalhes de divisão interna/custo por tarefa dependentes do plano comercial. | Serve como referência de produto agentic, mas não fornece uma base pública comparável para custo de planner isolado. |

Fontes: [Aider architect/editor](https://aider.chat/docs/usage/modes.html), [Aider repo map](https://aider.chat/docs/repomap.html), [Cline Plan and Act](https://github.com/cline/cline/blob/main/docs/core-workflows/plan-and-act.mdx), [OpenHands arquitetura](https://github.com/OpenHands/OpenHands/blob/main/docs/architecture.md), [Codex CLI](https://learn.chatgpt.com/docs/cli/reference), [subagentes do Codex](https://learn.chatgpt.com/docs/agent-configuration/subagents), [Claude Code docs](https://code.claude.com/docs/).

**Sobre custo:** essas ferramentas não publicam um custo universal por job comparável ao dado do Capataz. O custo depende do modelo, tokens, tentativas, contexto, cache e harness. No caso do Aider, a própria documentação explica que architect/editor adiciona uma segunda chamada. No caso do Claude Code, a documentação informa variação ampla por modelo, tamanho do repo e paralelismo.

---

## 4. Claude Pro, Max e `claude -p`

### Limites de uso

A documentação atual da Anthropic diz que planos pagos têm:

- uma **janela de sessão de cinco horas**;
- um **limite semanal**;
- limite compartilhado entre Claude e Claude Code;
- consumo influenciado por comprimento e complexidade da conversa, modelo, recursos e nível de esforço.

Os limites podem variar e a Anthropic informa que pode aplicar limites adicionais. O usuário pode ver o consumo e a próxima renovação em **Settings → Usage**. A empresa publicou mudanças que aumentaram limites de cinco horas para Claude Code, reforçando que esses valores não são fixos ao longo do tempo. Fontes: [limites e uso](https://support.claude.com/en/articles/11647753-how-do-usage-and-length-limits-work), [Claude Code com Pro/Max](https://support.claude.com/en/articles/11145838-use-claude-code-with-your-pro-max-or-ultra-plan), [aumento de limites](https://www.anthropic.com/news/higher-limits-spacex).

O preço da assinatura é uma mensalidade, mas **não se traduz em uma quantidade garantida de jobs**. A página de preços descreve Max como múltiplos de uso do Pro, porém a Anthropic não fornece um total universal de tokens que permita converter os jobs do Capataz em “quantos cabem por mês”.

### Uso headless com `claude -p`

A documentação de suporte confirma que autenticação via Claude Code usa o pool de uso incluído no plano; com chave de API, o uso é faturado por token. Portanto, se `claude -p` estiver autenticado pela assinatura Claude, o caminho é o pool da assinatura, não uma cobrança API separada. A documentação pública que encontrei **não especifica uma fórmula de consumo por execução headless**, então não é correto assumir que um job em `-p` consuma exatamente o mesmo que uma interação de terminal com as mesmas entradas.

A página oficial de metering em Claude Code detalha a distinção entre login de assinatura e chave de API: [modelos, uso e limites](https://support.claude.com/en/articles/14552983-models-usage-and-limits-in-claude-code). A Anthropic também informa que chamadas de Claude Code podem continuar até fechar uma etapa em andamento depois de atingir limite; esse pequeno “wrap-up” conta para o limite semanal, conforme [o guia para usar Claude Code em planos pagos](https://support.claude.com/en/articles/11145838-use-claude-code-with-your-pro-max-or-ultra-plan).

### Sonnet consome menos cota que Opus?

**Não há uma relação oficial publicada em tokens ou jobs.** A Anthropic diz que o modelo e o nível de esforço influenciam o uso. Isso permite esperar que Sonnet possa caber melhor que Opus para trabalho equivalente, mas a proporção não é garantida. Não se deve inferir que Sonnet consome, por exemplo, exatamente metade da cota.

Para o Capataz, faça um ensaio medido com a própria conta:

- registrar o percentual de uso antes e depois de cada job;
- agrupar por modelo, tamanho do repo e classe de dificuldade;
- controlar tamanho do contexto e esforço;
- observar uso acumulado em cinco horas e na semana.

O aviso sobre `claude -p` é importante para um orquestrador automático: há relatos públicos de consumo headless diferente do uso interativo, mas são medições de usuários, não uma regra oficial documentada. Trate-as como hipótese para medir.

---

## 5. Recomendações priorizadas para o Capataz

### Prioridade 1: parar de chamar planner em tarefa trivial

Classifique pedidos simples por regras estáticas e passe-os diretamente aos workers. Se uma fração `p` dos jobs puder pular o planner, a economia aproximada no custo atual é `p × US$ 0,32–0,50` por job médio, sem contar eventuais reparos. Por exemplo, pular o planner em 30% dos jobs economiza **cerca de US$ 0,10–0,15 por job médio no conjunto**.

### Prioridade 2: testar Sonnet como padrão de planejamento

Com preços de API atuais listados, Sonnet 5.5 custa metade de Opus 5.5 tanto na entrada quanto na saída. Se o consumo de tokens for semelhante e a taxa de sucesso do plano não piorar, uma migração integral teria potencial de reduzir em torno de **50% o custo de API do planner**. A conta atual de US$ 0,32–0,50 equivaleria, de forma meramente proporcional, a aproximadamente **US$ 0,16–0,25 por job**.

Essa projeção não deve ser confundida com uma previsão de uso no Pro: preço API não é medidor da assinatura.

### Prioridade 3: reservar Opus para casos difíceis

Use sinais observáveis para escalonar: tarefa toca muitos projetos, envolve API pública, migração, mudança transversal, requisito ambíguo ou falha repetida de worker/build. Se Opus for usado em 20% dos jobs e Sonnet nos outros 80%, e o custo por token for o único fator que muda, a média de preço de API fica em torno de **60% do Opus-only**, ou economia teórica de **40%**. A qualidade real depende da taxa de escalonamento e de falhas.

### Prioridade 4: testar planner ultrabarato nos casos simples

Haiku 5.5, DeepSeek Flash e Gemini Flash-Lite têm preços de entrada bastante inferiores aos modelos fortes. Usando como exemplo **100 mil tokens de entrada e 5 mil de saída**:

- Opus 5.5: cerca de **US$ 0,50**;
- Sonnet 5.5: cerca de **US$ 0,25**;
- Haiku 5.5: cerca de **US$ 0,0125** até 100K;
- DeepSeek V4.1 Flash: cerca de **US$ 0,018** fora de pico ou **US$ 0,036** no pico;
- Gemini 3.5 Flash-Lite: cerca de **US$ 0,0425**.

Esses valores são só a aplicação das tarifas publicadas às quantidades do exemplo: não incluem retries, ferramentas, cache, diferenças de tokenizer ou tokens de raciocínio ocultos/contabilizados. Use o cálculo como comparação, não como promessa de custo real. Se o fluxo fosse parecido, substituir um plano Opus por Haiku poderia reduzir o custo do planner em aproximadamente **97%**, mas só se o plano econômico for suficientemente bom para não aumentar falhas e reparos.

### Prioridade 5: reduzir o contexto com mapa e expansão sob demanda

Implemente um mapa breve de projetos, namespaces, referências e convenções. Envie ao planner o mapa e os arquivos selecionados por uma busca local. Peça expansão de contexto somente quando o modelo detectar uma lacuna concreta. O ganho pode ser grande em repositórios extensos, mas precisa ser medido em tokens por job.

### Prioridade 6: JSON mínimo e limites explícitos

Defina schema pequeno, limite de subtarefas e orçamento de saída. Inclua somente dados que os workers realmente usam. Evite texto de justificativa longo dentro do JSON; se for necessário, limite-o a riscos e dependências relevantes.

### Prioridade 7: cache e reuso

Mantenha estáveis os prefixos do prompt e use cache quando o provedor e o endpoint permitirem. Reutilize planos somente quando a tarefa e o commit forem equivalentes. Evite reaproveitar um plano antigo após alterações no repo.

### Plano de avaliação recomendado

Antes de trocar o planner por definitivo, compare numa amostra de jobs reais:

| Medida | Por que importa |
|---|---|
| Custo API estimado e uso de cota Pro por job | Mostra custo monetário e custo de oportunidade na assinatura. |
| JSON válido na primeira tentativa | Mede compatibilidade com o contrato do Capataz. |
| Plano aceito pelo worker sem intervenção | Mede utilidade prática do plano. |
| Build/teste após execução | Detecta planos baratos que geram mais reparo downstream. |
| Custo total até job concluído | Evita “economia” no planner que só transfere custo aos workers e reparos. |
| Tokens/contexto e modelo por classe de tarefa | Fundamenta o roteamento. |

**Estimativa combinada:** pular o planejamento em 30% dos jobs e trocar Opus por Sonnet nos demais daria uma economia teórica aproximada de **65% no custo do planner**, se os tokens e as taxas de sucesso se mantiverem. Com um modelo econômico para os jobs simples e Opus em apenas uma minoria difícil, a economia pode ser maior. Isso deve ser confirmado em piloto, porque retries e reparos podem apagar parte da vantagem.

---

## Fontes

### Preços e produtos

- [Preços de modelos Claude](https://claude.com/pricing)
- [Preços da API DeepSeek](https://api-docs.deepseek.com/quick_start/pricing/)
- [Preços da Gemini API](https://ai.google.dev/gemini-api/docs/pricing)
- [Preços da OpenAI API](https://developers.openai.com/api/docs/pricing)
- [Prompt caching da Anthropic](https://platform.claude.com/docs/en/build-with-claude/prompt-caching)

### Benchmarks

- [SWE-bench oficial e leaderboards](https://www.swebench.com/)
- [System card do Claude Opus 4.5](https://www-cdn.anthropic.com/bf10f64990cfda0ba858290be7b8cc6317685f47.pdf)
- [Aider code editing leaderboard](https://aider.chat/docs/leaderboards/)

### Orquestradores

- [Aider: modos e architect/editor](https://aider.chat/docs/usage/modes.html)
- [Aider: repo map](https://aider.chat/docs/repomap.html)
- [OpenHands: arquitetura](https://github.com/OpenHands/OpenHands/blob/main/docs/architecture.md)
- [Cline: Plan e Act](https://github.com/cline/cline/blob/main/docs/core-workflows/plan-and-act.mdx)
- [Codex CLI: referência](https://learn.chatgpt.com/docs/cli/reference)
- [Codex: subagentes](https://learn.chatgpt.com/docs/agent-configuration/subagents)
- [Claude Code: documentação](https://code.claude.com/docs/)

### Claude Pro, Max e Claude Code

- [Limites de uso e janelas de renovação](https://support.claude.com/en/articles/11647753-how-do-usage-and-length-limits-work)
- [Pro: limites e uso](https://support.claude.com/en/articles/8325606-what-is-the-pro-plan)
- [Claude Code com Pro, Max e Ultra](https://support.claude.com/en/articles/11145838-use-claude-code-with-your-pro-max-or-ultra-plan)
- [Como uso e limites são medidos no Claude Code](https://support.claude.com/en/articles/14552983-models-usage-and-limits-in-claude-code)
- [Aumento publicado dos limites de cinco horas](https://www.anthropic.com/news/higher-limits-spacex)