# Arquiteturas de orquestração multi-agente para agentes LLM (foco: Capataz, lead + workers CLI em ondas)

Observação de método: ~16 chamadas. Fontes primárias lidas por inteiro via fetch: Anthropic (3 posts), Cognition (2), arXiv MAST, arXiv/Google scaling, ADK blog, docs do OpenAI Agents SDK. Itens só vistos em snippet de busca estão marcados "(snippet)".

## 1. Padrões centrais e o que Anthropic, Cognition, OpenAI e Google recomendam

### Takeaway
Os padrões se reduzem a: workflows determinísticos (chaining, routing, parallelization, evaluator-optimizer) vs. orquestração dinâmica (orchestrator-workers). Todos os fornecedores dizem "comece simples"; Anthropic usa lead+subagentes para pesquisa paralelizável (custo ~15x tokens), Cognition (2025) desaconselhava multi-agente com escritas paralelas e (2026) afirma que funciona se as escritas ficarem single-threaded e os agentes extras contribuírem com "inteligência", não com ações.

### Cited Findings
**Anthropic, "Building effective agents" (dez/2024, anterior ao recorte 2025, sinalizar como mais antigo)**
- Prompt chaining: divide em passos sequenciais com checagens programáticas entre eles; serve para tarefas decomponíveis em subtarefas fixas, trocando latência por acurácia. — [Anthropic](https://www.anthropic.com/engineering/building-effective-agents)
- Routing: classifica a entrada e envia para follow-up especializado (ex.: consultas fáceis para modelo menor, difíceis para o mais capaz). — [Anthropic](https://www.anthropic.com/engineering/building-effective-agents)
- Parallelization tem duas variantes: sectioning (subtarefas independentes simultâneas) e voting (mesma tarefa várias vezes para maior confiança). — [Anthropic](https://www.anthropic.com/engineering/building-effective-agents)
- Orchestrator-workers: LLM central decompõe dinamicamente, delega e sintetiza; indicado quando as subtarefas "can't be predicted" (ex.: mudanças de código em vários arquivos). — [Anthropic](https://www.anthropic.com/engineering/building-effective-agents)
- Evaluator-optimizer: um gera, outro avalia em loop; exige critérios claros de avaliação e ganho mensurável com iteração. — [Anthropic](https://www.anthropic.com/engineering/building-effective-agents)
- Recomenda a solução mais simples possível, só adicionar complexidade quando melhora resultado de forma mensurável; frameworks podem esconder prompts/respostas e dificultar debug; "Incorrect assumptions about what's under the hood are a common source of customer error." — [Anthropic](https://www.anthropic.com/engineering/building-effective-agents)

**Anthropic, "How we built our multi-agent research system" (2025)**
- Arquitetura orchestrator-worker: lead (Claude Opus 4) planeja e cria subagentes (Sonnet 4) que buscam em paralelo; um CitationAgent separado atribui fontes no fim. — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Resultado: sistema multi-agente superou Opus 4 single-agent em 90,2% no eval interno de pesquisa. — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Custo: agentes usam ~4x os tokens de chat; multi-agentes ~15x. No BrowseComp, uso de tokens sozinho explicou 80% da variância de desempenho (tokens + tool calls + escolha de modelo = 95%). — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Só compensa em tarefas de alto valor e muito paralelizáveis; tarefas de código, que exigem contexto compartilhado, são pior encaixe. — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Regras de escala de esforço embutidas no prompt: fato simples = 1 agente, 3-10 tool calls; comparação direta = 2-4 subagentes, 10-15 calls cada; pesquisa complexa = >10 subagentes com responsabilidades bem divididas. — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Briefing de delegação: cada subagente precisa de objetivo, formato de saída, orientação de ferramentas/fontes e limites de tarefa. Instruções vagas geraram trabalho duplicado (um subagente na crise de chips de 2021, outros dois na cadeia de suprimentos de 2025). — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Modos de falha iniciais: 50 subagentes para queries simples, busca sem fim, atualizações de status excessivas. Lead cria 3-5 subagentes em paralelo; subagentes usam 3+ ferramentas em paralelo; tempo cai até 90% em queries complexas. — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Um agente que reescreveu descrições de ferramentas defeituosas reduziu o tempo de conclusão de tarefas em 40%. — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Estado/erros: agentes são stateful e erros se acumulam; retomam do ponto de falha (não reiniciam), combinando adaptação pelo modelo com retry determinístico e checkpoints; subagentes podem gravar saídas em storage externo e devolver só referências (menos perda de informação); rainbow deployments para não quebrar agentes em andamento. — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Execução síncrona (lead espera subagentes) simplifica, mas o lead não consegue guiar subagentes, subagentes não se coordenam e um lento bloqueia o sistema; assíncrono traria paralelismo e dificuldades de consistência de estado/propagação de erro. — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Avaliação: ~20 queries iniciais; LLM-judge com um único prompt (0,0-1,0 + pass/fail) combinou melhor com humanos; humanos pegaram viés de fonte (SEO farms). — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)

**Anthropic, "Multi-agent coordination patterns" (abr/2026) (snippet de busca, não li o texto completo)**
- Cinco padrões: generator-verifier, orchestrator-subagent, agent teams, message bus, shared state. Risco do verifier: sem critérios explícitos "carimba" a saída; recomenda limite de iterações com fallback (ex.: escalar para humano). Orchestrator-subagent: o orquestrador vira gargalo de informação e, se não paralelizado explicitamente, subagentes rodam em sequência. Agent teams: contexto persiste entre atribuições, mas recursos compartilhados geram conflito. — [Anthropic](https://claude.com/blog/multi-agent-coordination-patterns)
- Multi-agente tipicamente consome 3-10x mais tokens que single-agent; times investiram meses em arquiteturas elaboradas para descobrir que melhor prompting de um agente dava resultado equivalente (snippet). — [Anthropic](https://www.claude.com/blog/building-multi-agent-systems-when-and-how-to-use-them)

**Cognition**
- "Don't Build Multi-Agents" (12/jun/2025): princípios "Share context, and share full agent traces, not just individual messages" e "Actions carry implicit decisions, and conflicting decisions carry bad results". Default recomendado: agente linear single-thread; para tarefas longas, um modelo de compressão de histórico. Exemplo Flappy Bird: dois subagentes produziram fundo estilo Mario e pássaro incompatíveis. Subagentes do Claude Code só respondem perguntas bem definidas, não escrevem código em paralelo, e mantêm investigação fora do histórico do agente principal. — [Cognition](https://cognition.com/blog/dont-build-multi-agents)
- "Multi-Agents: What's Actually Working" (22/abr/2026): funciona quando "writes stay single-threaded" e agentes extras contribuem inteligência, não ações; swarms de escritores paralelos tiveram pouca adoção. — [Cognition](https://cognition.com/blog/multi-agents-working)
  - Generator-verifier: Devin Review roda com contexto limpo (só vê o diff); evita context rot e herança de premissas; reporta média de 2 bugs por PR, ~58% graves; funciona melhor sem contexto prévio compartilhado. — [Cognition](https://cognition.com/blog/multi-agents-working)
  - "Smart friend": modelo pequeno/rápido consulta um forte como ferramenta; SWE-1.5 como primário não funcionou bem; funcionou com dois modelos de fronteira (Claude e GPT roteados por força na subtarefa). Passar fork do contexto completo e fazer perguntas amplas. — [Cognition](https://cognition.com/blog/multi-agents-working)
  - Manager/child Devins ("map-reduce-and-manage"): problemas relatados: managers sobre-prescrevem, assumem estado compartilhado com os filhos, filhos não reportam por padrão. — [Cognition](https://cognition.com/blog/multi-agents-working)

**OpenAI**
- Agents SDK: dois estilos, LLM-driven (modelo planeja/escolhe) e code-driven (código define fluxo, mais determinístico em custo/latência/desempenho); "agents as tools" (manager mantém controle e chama especialistas) vs. handoffs (triage transfere a conversa ao especialista que responde direto); code-driven: saída estruturada para rotear, chaining, loop task+evaluator, `asyncio.gather` para paralelo; preferir agentes especializados a um genérico. — [OpenAI Agents SDK docs](https://openai.github.io/openai-agents-python/multi_agent/)

**Google**
- ADK: sequential pipeline, coordinator/dispatcher (roteia pelas `description` dos subagentes), parallel fan-out/gather (cada agente paralelo deve escrever em chave própria do `session.state` para evitar race condition), hierarchical decomposition (quando a tarefa excede o contexto de um agente; subagente envelopado em `AgentTool`), generator-critic, iterative refinement (`max_iterations` como teto), human-in-the-loop, compostos. Dica: começar com cadeia sequencial simples. Estado compartilhado via `session.state`/`output_key`. — [Google Developers Blog](https://developers.googleblog.com/en/developers-guide-to-multi-agent-patterns-in-adk/)

### Inferences
- O Capataz (lead planeja, workers CLI escrevem código em ondas) é exatamente o caso de "escritores paralelos" que Cognition e Anthropic apontam como risco. Mitigações coerentes com as fontes: ondas só com tarefas de escrita em conjuntos de arquivos disjuntos, contratos/decisões compartilhadas explícitos no brief, e uso de agentes de leitura/revisão (read-only, contexto limpo) como padrão de maior segurança.
- O padrão evaluator-optimizer/generator-verifier com contexto limpo (revisor vê só o diff) é validado por Cognition e é barato de adicionar ao fim de cada onda.
- Regras de esforço (nº de workers por complexidade) devem estar no prompt do lead, como na Anthropic, para evitar over-spawn.

### Gaps
- Não consegui ler o "A practical guide to building agents" da OpenAI (PDF retornou binário), então não tenho citações diretas sobre manager vs. decentralized e limiares de quando dividir agentes.
- A2A (protocolo Google), blackboard como padrão formal, handoffs/Swarm (OpenAI) como origem histórica: sem fonte lida.
- O artigo Anthropic de abr/2026 só foi visto em snippet.

## 2. Evidência empírica: quando multi-agente supera single-agent e por que falha

### Takeaway
Ganho existe em tarefas decomponíveis/paralelizáveis (até +80,8%), mas multi-agente degrada fortemente em tarefas sequenciais (-39% a -70%); taxas de falha de MAS open-source ficam entre 41% e 86,7% e a maior parte das falhas é de design de sistema, desalinhamento entre agentes e verificação, não de capacidade do modelo.

### Cited Findings
- "Towards a Science of Scaling Agent Systems" (Google et al., dez/2025): 5 arquiteturas (single, independent, centralized, decentralized, hybrid), 3 famílias de LLM; blog fala em 180 configurações e 4 benchmarks; versão mais recente do abstract fala em 260 configurações e 6 benchmarks (números divergem entre versões). Intervalo relativo vs single-agent: +80,8% (raciocínio financeiro decomponível) a -70,0% (planejamento sequencial). Predição da melhor arquitetura correta em 87% das configurações held-out. — [arXiv 2512.08296](https://arxiv.org/abs/2512.08296); [Google Research blog](https://research.google/blog/towards-a-science-of-scaling-agent-systems-when-and-why-agent-systems-work/)
- Paralelizável: coordenação centralizada +80,9%; sequencial: todas as variantes multi-agente pioram 39-70%; agentes independentes amplificam erros até 17,2x, centralizado contém em 4,4x; overhead de coordenação cresce com o número de ferramentas (exemplo: agente de código com 16+ ferramentas). — [Google Research blog](https://research.google/blog/towards-a-science-of-scaling-agent-systems-when-and-why-agent-systems-work/)
- Saturação: retornos decrescentes quando o baseline single-agent já é alto. Uma busca citou "limiar empírico de 45%", mas o blog e o abstract atual não trazem esse número; tratar como não confirmado (pode estar em v1 do paper). — [arXiv 2512.08296](https://arxiv.org/abs/2512.08296)
- Conclusão dos autores: "architecture-task alignment determines collaborative success". — [arXiv 2512.08296](https://arxiv.org/abs/2512.08296)
- MAST ("Why Do Multi-Agent LLM Systems Fail?", Cemri et al., arXiv 2503.13657, v3 out/2025): 14 modos de falha em 3 categorias; taxonomia de 150 traces (kappa 0,88); MAST-Data com >1.600 traces de 7 frameworks; taxas de falha de 41% a 86,7% nos sistemas open-source. — [arXiv abs](https://arxiv.org/abs/2503.13657); [arXiv HTML](https://arxiv.org/html/2503.13657)
  - FC1 Design de sistema (~44,2%, soma minha): desobedecer especificação da tarefa 11,8%; desobedecer papel 1,5%; repetição de passos 15,7%; perda de histórico 2,8%; desconhecer condição de término 12,4%.
  - FC2 Desalinhamento entre agentes (~32,4%): reset de conversa 2,2%; não pedir esclarecimento 6,8%; desvio de tarefa 7,4%; retenção de informação 0,85%; ignorar input de outro agente 1,9%; descompasso raciocínio-ação 13,2%.
  - FC3 Verificação (~23,5%): término prematuro 6,2%; verificação ausente/incompleta 8,2%; verificação incorreta 9,1%.
  - Intervenções: especificação de papéis melhor no ChatDev +9,4% de sucesso; adicionar verificação de objetivo de alto nível +15,6% no ProgramDev; correções táticas deram resultados inconsistentes e as taxas de conclusão seguiram baixas. — [arXiv HTML](https://arxiv.org/html/2503.13657)
- Debate multi-agente: avaliação de 5 métodos MAD em 9 benchmarks e 4 modelos mostra que não superam de forma confiável baselines como CoT e Self-Consistency; heterogeneidade de modelos ajuda. — [arXiv 2502.08788](https://arxiv.org/abs/2502.08788) (snippet); "Should we be going MAD?" (ICML 2024) em QA múltipla escolha chega a conclusão semelhante — [arXiv 2311.17371](https://arxiv.org/html/2311.17371v3) (snippet)
- "More Agents Is All You Need" (2024, mais antigo): amostragem+votação (Agent Forest) escala com número de agentes e o ganho correlaciona com a dificuldade da tarefa; ortogonal a outros métodos. Isto é voting/ensemble, não colaboração. — [arXiv 2402.05120](https://arxiv.org/abs/2402.05120)

### Inferences
- Fases do Capataz com dependência sequencial forte (ex.: refatoração encadeada) devem ir para um único worker; só decompor quando as tarefas são realmente independentes.
- As falhas mais frequentes do MAST (repetição de passos, desconhecer término, desobedecer spec, verificação fraca) mapeiam para: critérios de término explícitos no brief, limite de iterações/timeouts por worker, e verificação independente (testes/build rodados pelo lead, não autodeclarados pelo worker). Verificação do lead centralizada é consistente com o dado de contenção de erro 4,4x vs 17,2x.
- Correr "famílias de modelo" em paralelo (voting/race) se alinha com a evidência de que heterogeneidade de modelos ajuda debate/ensemble, mas custa tokens lineares.

### Gaps
- Não achei estudo de custo/benefício específico para agentes de código CLI em paralelo (ex.: SWE-bench com N workers); a evidência de código é principalmente a opinião da Cognition e Anthropic.
- Percentuais de MAST por categoria são somas minhas dos modos; o paper não os declara na parte lida. Segunda metade do HTML (apêndice) não lida.
- MetaGPT, ChatDev, AgentVerse: sem leitura direta (só ChatDev via MAST).

## 3. Decomposição e delegação: briefs, granularidade, ondas, merge, contexto

### Takeaway
Briefs devem conter objetivo, formato de saída, ferramentas/fontes e fronteiras; decisões implícitas são a principal fonte de conflito entre workers; devolver resumos condensados (1-2k tokens) ou referências a artefatos mantém o contexto do lead limpo.

### Cited Findings
- Brief de subagente: objetivo, formato de saída, orientação de ferramentas/fontes e limites; vago = trabalho duplicado. — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Escalar quantidade de workers por complexidade da consulta, no prompt do lead. — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Subagentes gravam saída em storage externo e retornam referência leve ao lead (menos perda e menos tokens). — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Subagente explora com "tens of thousands of tokens or more" e retorna resumo condensado, geralmente 1.000-2.000 tokens. — [Anthropic](https://www.anthropic.com/engineering/effective-context-engineering-for-ai-agents)
- Parallel fan-out: cada agente grava em chave de estado própria; sintetizador por último. — [Google Developers Blog](https://developers.googleblog.com/en/developers-guide-to-multi-agent-patterns-in-adk/)
- Problemas de manager/child: manager sobre-prescreve; assume estado compartilhado; filhos não reportam por padrão; estrutura recomendada: manager divide, filhos executam, manager sintetiza ("map-reduce-and-manage"). — [Cognition](https://cognition.com/blog/multi-agents-working)
- Subagentes do Claude Code: perguntas bem definidas, não escrevem código em paralelo. — [Cognition](https://cognition.com/blog/dont-build-multi-agents)
- Orchestrator-subagent: orquestrador é gargalo de informação; execução sequencial salvo paralelização explícita (snippet). — [Anthropic](https://claude.com/blog/multi-agent-coordination-patterns)
- Isolamento vs compartilhamento: Cognition defende compartilhar traces completos para escritores; mas para revisores o contexto limpo é melhor (Devin Review). — [Cognition](https://cognition.com/blog/dont-build-multi-agents); [Cognition](https://cognition.com/blog/multi-agents-working)

### Inferences
- Para o Capataz: brief por task deve incluir decisões já tomadas (convenções, nomes, interfaces), lista fechada de arquivos permitidos, comando de verificação, e formato do relatório final curto (diff/resumo, não log). Isso ataca "actions carry implicit decisions".
- Ondas = dependency graph com barreira: tarefas da mesma onda sem dependência de dados e sem arquivos em comum; o lead mescla resultados entre ondas e repassa decisões novas (handoff state) nos briefs da onda seguinte.
- Granularidade: falta fonte específica; heurística coerente com ADK/Anthropic é "uma tarefa por subagente com saída verificável" e evitar tarefas triviais (overhead de ~15x tokens).

### Gaps
- Nenhuma fonte lida com números sobre granularidade ótima de tarefas de código nem estratégias de merge de branches/conflitos.
- Estudo de dependency graphs/waves: não encontrado nesta rodada.

## 4. Frameworks e execução durável

### Takeaway
Fontes são majoritariamente vendors e comparativos de blog (evidência fraca); consenso direcional: LangGraph tem melhor persistência/recuperação, mas custo maior de implantação; checkpoint não é execução durável; padrão recomendado é framework dentro de um workflow engine (Temporal etc.).

### Cited Findings
- Anthropic alerta que frameworks (incl. o próprio Claude Agent SDK) adicionam camadas que escondem prompts e dificultam debug. — [Anthropic](https://www.anthropic.com/engineering/building-effective-agents)
- OpenAI Agents SDK: leve, com agents-as-tools, handoffs e orquestração em código. — [OpenAI Agents SDK docs](https://openai.github.io/openai-agents-python/multi_agent/)
- Diagrid (vendor da Dapr, fev/2026): checkpoint exige que o desenvolvedor detecte falha e retome ("I saved your state. You take it from here"); LangGraph: checkpoint por superstep por thread ID, sem detecção de falha, retomada automática nem prevenção de execução duplicada, open-source em processo único; CrewAI: replay guarda só o último kickoff, `@persist` não retoma sozinho, sem locking; ADK: sessions event-sourced retomáveis por invocation ID, mas o chamador precisa reinvocar. Afirmações do vendor, sem teste independente. — [Diagrid](https://www.diagrid.io/blog/checkpoints-are-not-durable-execution-why-langgraph-crewai-google-adk-and-others-fall-short-for-production-agent-workflows)
- Comparativos (opinião, sem benchmark): LangGraph com melhor recuperação determinística, porém um comparativo cita ~2 meses vs ~2 semanas do CrewAI até produção; AutoGen com loops difíceis de controlar e sucedido pelo Microsoft Agent Framework (1.0 em abr/2026); OpenAI Agents SDK persiste histórico de sessão mas sem recuperação de crash no core; recomendação recorrente de rodar o framework dentro de Temporal/n8n. — resumo de busca, múltiplas fontes de baixa qualidade, ex.: [Splunk](https://www.splunk.com/en_us/blog/learn/agent-frameworks.html), [Diagrid](https://www.diagrid.io/blog/durable-workflows-ai-agents)

### Inferences
- Capataz já tem estado próprio (branches/tentativas, failover); o ganho de Temporal estaria em retomar ondas após crash e evitar re-execução de workers já concluídos (idempotência por task id). Para workers CLI com efeitos colaterais (git, FS), idempotência e limpeza de branches de tentativas falhas são requisitos explícitos.
- Adotar framework pesado é opcional: a Anthropic recomenda começar com APIs diretas.

### Gaps
- Sem fonte primária sobre pain points de AutoGen/AG2, CrewAI e LangGraph (issues, post-mortems); Claude Agent SDK e Temporal (docs oficiais) não lidos.

## 5. Context engineering do orquestrador

### Takeaway
Tratar contexto como recurso finito (context rot): lead delega trabalho volumoso a subagentes de contexto limpo, persiste o plano em memória externa, compacta cedo e mantém só decisões e referências.

### Cited Findings
- "Context, therefore, must be treated as a finite resource with diminishing marginal returns"; recall piora com a janela cheia. — [Anthropic](https://www.anthropic.com/engineering/effective-context-engineering-for-ai-agents)
- Compaction: resumir conversa quase cheia e reiniciar janela; Claude Code preserva decisões arquiteturais, bugs não resolvidos e detalhes de implementação, descarta saídas redundantes de ferramentas, mantém os 5 arquivos mais recentes; ajustar o prompt de compactação primeiro para recall e depois precisão; limpar tool results é a forma mais segura/leve. — [Anthropic](https://www.anthropic.com/engineering/effective-context-engineering-for-ai-agents)
- Structured note-taking (todo/NOTES.md) fora da janela; just-in-time retrieval com identificadores leves (paths, queries) em vez de carregar dados. — [Anthropic](https://www.anthropic.com/engineering/effective-context-engineering-for-ai-agents)
- O lead da pesquisa multi-agente salva o plano em memória porque a janela é truncada acima de 200.000 tokens; subagentes novos assumem quando o contexto acaba. — [Anthropic](https://www.anthropic.com/engineering/multi-agent-research-system)
- Cognition: tarefas longas pedem um modelo de compressão do histórico (difícil de acertar; fine-tune de modelo menor). — [Cognition](https://cognition.com/blog/dont-build-multi-agents)
- Contexto limpo em revisores reduz context rot e herança de premissas. — [Cognition](https://cognition.com/blog/multi-agents-working)

### Inferences
- Para o lead do Capataz: guardar em arquivo (plano, estado por task, decisões) e ler sob demanda; receber dos workers apenas relatório curto + caminho do diff/log; verificar por comando (testes) em vez de ler logs completos.

### Gaps
- Sem números de quanto a compactação reduz qualidade; memória entre sessões (Claude memory tool) só mencionada, não detalhada.
