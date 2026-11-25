# Modelos candidatos a planner (lead) do Capataz, estado em 24-nov-2026

## 1. Precos atuais (USD por 1M tokens), contexto e cache

### Takeaway
Ha uma ordem de grandeza de queda disponivel: Opus 5.5 custa $4/$20 (cache hit $0.20). DeepSeek V4.1 Flash custa $0.30/$1.20 em horario de pico e metade disso fora do pico. GPT-5.6 Luna custa $0.20/$1.20, Haiku 5.5 $0.10/$0.50. Os modelos de classe media (Sonnet 5.5 a $2/$10, GPT-5.6 Terra, Gemini 3.1 Pro, Kimi K3.1 Pro, GLM-5.3) ficam em $1.4 a $2 de entrada e $4.4 a $12 de saida.

### Cited Findings
Anthropic (tabela oficial, todas as colunas em USD/MTok; formato entrada / cache hit / saida):
- Opus 5.5: $4 / $0.20 / $20 (cache hit = 0.05x). Opus 5 e 4.5 a 4.8: $5 / $0.50 / $25. Contexto de 1M tokens ao preco normal. — [Anthropic pricing](https://platform.claude.com/docs/en/about-claude/pricing)
- Sonnet 5.5: $2 / $0.10 / $10. Sonnet 5: $2 / $0.20 / $10 (o preco "introdutorio" virou padrao; o aumento para $3/$15 em 1-set-2026 foi cancelado). Sonnet 4.6: $3 / $0.30 / $15. — [Anthropic pricing](https://platform.claude.com/docs/en/about-claude/pricing)
- Haiku 5.5: $0.10 / $0.01 / $0.50 para prompts de ate 100k tokens. Acima de 100k: $0.50 / $0.05 / $2.50. Haiku 4.5: $1 / $0.10 / $5. — [Anthropic pricing](https://platform.claude.com/docs/en/about-claude/pricing)
- Fable 5.2 (topo de linha): $8 / $0.20 / $40. Mythos tem disponibilidade limitada. — [Anthropic pricing](https://platform.claude.com/docs/en/about-claude/pricing)
- Batch API da Anthropic: 50% de desconto. Escrita de cache: 1.25x (5 min) ou 2x (1 h). Os descontos se acumulam. O tokenizer do 4.7+ gera cerca de 30% mais tokens para o mesmo texto. — [Anthropic pricing](https://platform.claude.com/docs/en/about-claude/pricing)

DeepSeek (pagina oficial, atualizada em 2026):
- deepseek-flash (V4.1-Flash-1017): pico $0.30 (miss) / $0.006 (hit) / $1.20 de saida. Fora do pico: $0.15 / $0.003 / $0.60. Contexto de 1M. — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)
- deepseek-v4-pro (V4-Pro-0813): pico $1.32 / $0.044 / $3.96. Fora do pico: $0.66 / $0.022 / $1.98. Contexto de 1M. — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)
- Pico: 01-04 e 06-10 UTC, segunda a sexta, exceto feriados chineses. O resto e fora do pico (50% de desconto). Saida maxima de 384K. — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)
- Os nomes antigos deepseek-v4-flash foram aposentados e cobrados como Flash. A busca e o fetch server-side deixam de ser cobrados a parte desde 18-nov-2026. — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)

OpenAI API (formato entrada / cache / saida, contexto curto ate 272K):
- gpt-5.6-sol: $4 / $0.40 / $20. gpt-5.6-terra: $2 / $0.20 / $12. gpt-5.6-luna: $0.20 / $0.02 / $1.20. — [OpenAI pricing](https://developers.openai.com/api/docs/pricing)
- gpt-5.5: $5 / $0.50 / $30. gpt-5.4: $2.50 / $0.25 / $15. gpt-5.4-mini: $0.75 / $0.075 / $4.50. gpt-5.4-nano: $0.20 / $0.02 / $1.25. gpt-5.3-codex: $1.75 / $0.175 / $14. — [OpenAI pricing](https://developers.openai.com/api/docs/pricing)
- gpt-5-mini: $0.25 / $0.025 / $2. gpt-5-nano: $0.05 / $0.005 / $0.40. Os modelos pro ficam em $15 a $30 de entrada e $120 a $180 de saida. Acima de 272K de entrada ha tarifa maior. — [OpenAI pricing](https://developers.openai.com/api/docs/pricing)

Google Gemini (paid standard):
- Gemini 3.1 Pro Preview: $2 (ate 200k) ou $4 de entrada / cache $0.20 / saida $12 ou $18. Sem free tier. — [Google pricing](https://aistudio.google.com/docs/pricing)
- Gemini 3.8 Flash (e 3.6 Flash): $0.75 / $0.075 / $3.75. Sobe para $1.50 / $0.15 / $7.50 em 1-jan-2027. Tem free tier. — [Google pricing](https://aistudio.google.com/docs/pricing)
- Gemini 3.5 Flash-Lite: $0.30 / $0.03 / $2.50. 3.1 Flash-Lite: $0.25 / $0.025 / $1.50. 2.5 Flash-Lite: $0.10 / $0.01 / $0.40. — [Google pricing](https://aistudio.google.com/docs/pricing)
- Gemini 2.5 Pro e 2.5 Flash estao deprecados e serao redirecionados para 3.8 Flash e 3.5 Flash-Lite em 1-dez-2026. Batch custa cerca de metade. A pagina menciona modelos "Gemini 4" que nao pude ler (a pagina foi truncada). — [Google pricing](https://aistudio.google.com/docs/pricing)

Moonshot Kimi (fonte: agregador benchlm, atualizado em 23-nov-2026; nao e a pagina oficial):
- Kimi K3: $3 / $0.30 / $15, contexto 1.05M. K3.1 Pro: $2 / $0.20 / $10. — [BenchLM](https://benchlm.ai/moonshot/api-pricing)
- K2.6 e K2.7 Code: $0.95 / $0.16 a $0.19 / $4, contexto 256K. Deprecados, fechados a novos usuarios em 31-out-2026 e aposentados ate o fim de dez-2026. K2.5: $0.60 / $3. — [BenchLM](https://benchlm.ai/moonshot/api-pricing)

Zhipu / Z.ai (pagina oficial):
- GLM-5.3, 5.2 e 5.1: $1.40 / $0.26 / $4.40. GLM-5: $1 / $0.20 / $3.20. — [Z.ai pricing](https://docs.z.ai/guides/overview/pricing)
- GLM-5.3-Flash: $0.15 / $0.03 / $0.50. GLM-5.3-FlashX: $0.37 / $0.075 / $1.25. — [Z.ai pricing](https://docs.z.ai/guides/overview/pricing)
- GLM-4.7: $0.60 / $0.11 / $2.20. GLM-4.7-Flash e GLM-4.5-Flash sao gratuitos. — [Z.ai pricing](https://docs.z.ai/guides/overview/pricing)

Qwen3-Coder: os valores variam entre fontes. Uma lista $0.18/$0.18 e outra lista o 30B-A3B a $0.07/$0.28. Nao confirmei a pagina oficial da Alibaba. — [WebSearch via anotherwrapper](https://anotherwrapper.com/tools/llm-pricing/kimi-k2.6/qwen3-coder) (nao confiavel)

### Inferences
- Um plano do Capataz de $0.32 a $0.50 com Opus equivale a algumas dezenas de milhares de tokens de saida mais uma leitura grande de repositorio. A mesma carga custaria cerca de 5 a 10 vezes menos em DeepSeek Flash, Haiku 5.5 ou GPT-5.6 Luna. Seria cerca de 2 vezes menos em Sonnet 5.5, ou 2 a 3 vezes menos se o cache do Opus 5.5 ja estiver em uso (e o Opus 5.5 ja e 20% mais barato que o Opus 4.x). Isso e minha estimativa aritmetica sobre os precos, nao um valor medido.
- Se o `claude -p` hoje usa Opus 4.x ($5/$25), o ganho mais barato e imediato e trocar para Opus 5.5 ou Sonnet 5.5 sem mudar de provedor.
- O DeepSeek ja e usado como worker. Usar o mesmo provedor como planner fora do pico (a janela UTC acima, o que cobre a noite e o fim de semana no Brasil) reduz o custo pela metade, em cima da tarifa que ja e a mais baixa da tabela.

### Gaps
- Nao confirmei na pagina oficial os precos de Kimi (so agregador) nem de Qwen3-Coder.
- Os nomes dos modelos (por exemplo "Gemini 3.8 Flash", "GPT-5.6 Sol/Terra/Luna") vieram de fetches de paginas oficiais. A pagina de Codex/ChatGPT cita "GPT-6 Luna/Sol/Terra/Astra", enquanto a pagina de API cita "gpt-5.6-*". Pode ser nomenclatura diferente entre produto e API, e nao consegui conciliar.
- Nao li a ultima parte (18K caracteres) da pagina de precos do Google, que inclui os "Gemini 4".

## 2. Evidencia de qualidade em planejamento e decomposicao

### Takeaway
Nao achei um benchmark que meca diretamente "ler um repo e emitir um plano JSON de subtarefas com arquivos e dependencias". A evidencia disponivel e indireta: benchmarks de planner+executor, benchmarks de agente (SWE-bench, Terminal-Bench) e relatos de um unico autor. Ela e mista: dividir planner e executor corta custo, mas nao esta provado que um planner barato mantem a qualidade.

### Cited Findings
- Morph (vendedor de roteamento; 40 builds de app ponta a ponta, planner so no primeiro turno e apos compactacao). Planner Fable 5 + executor GLM-5.2: 92.6% a $66.20 por build. Fable 5 sozinho: 92.4% a $185. GPT-5.5 Codex + DeepSeek V4 Pro: 87.6% a $32.40. Opus 4.8 + Kimi K2.7 Code: 87.4% a $38.40. Kimi K2.7 Code sozinho: 84.2% a $16.90. O perfil do planner e de cerca de 4M tokens de entrada e 250K de saida por build. Nenhum planner barato (DeepSeek, Gemini, GLM) foi testado como planner; DeepSeek, GLM, Kimi e MiniMax so aparecem como executores. — [Morph multiagent](https://www.morphllm.com/benchmarks/multiagent)
- Akita (autor unico, projeto Rails greenfield simples, abr-2026). Opus 4.7 sozinho no opencode: 97/100 por cerca de $4. Opus como planner + executores: Kimi K2.6 95, GLM 5.1 93 (cerca de $0.50), Qwen 3.6 Plus 92 (cerca de $0.50), Sonnet 4.6 92, Haiku 4.5 90. Nenhuma mistura bateu o Opus sozinho. Na orquestracao manual, o custo do planner ficou escondido e o total foi cerca de 3 vezes o do Opus sozinho. Opus + DeepSeek V4 Pro falhou por incompatibilidade de protocolo com o SDK do opencode. O unico ganho claro foi GPT 5.4 xHigh + executor medium: 80-85% mais barato, com 3 pontos a menos. — [Akita](https://akitaonrails.com/en/2026/04/25/llm-benchmarks-vale-a-pena-misturar-2-modelos/)
- Benchmarks de agente (com mistura de variantes e fontes, a comparacao entre eles nao e limpa). SWE-bench Verified no Vals AI (1-set-2026, mini-SWE-agent): Opus 5 97.0%, DeepSeek V4 Pro 0813 96.4%, GPT-5.6 Sol 96.2%, GLM 5.3 95.4%, Kimi K3 93.4%. Terminal-Bench 2.1 no Vellum: Kimi K3 85.0%, GLM-5.3 83.9%, DeepSeek V4 Pro 0813 78.7%. A Morph reporta valores diferentes para os mesmos modelos (por exemplo DeepSeek V4.1 Flash 90.6%). — [Vals](https://www.vals.ai/benchmarks/swebench), [Vellum](https://www.vellum.ai/open-llm-leaderboard), [Morph](https://www.morphllm.com/best-open-source-coding-model-2026)
- SWE-bench Verified esta saturado (todos entre 93 e 97%), entao discrimina pouco entre os candidatos. Vale mais o Terminal-Bench e os testes proprios. — inferencia a partir de [Vals](https://www.vals.ai/benchmarks/swebench)
- Arize defende medir custo por tarefa concluida e nao preco por token. Seu exemplo: Opus 4.8 atingiu 87% de conclusao a $1.94 por tarefa. — [Arize](https://arize.com/blog/how-cheap-models-changed-multi-agent-economics/) (resumo de busca, nao li a pagina)
- Confiabilidade de JSON/schema e de tool use: nao achei benchmark comparativo confiavel para esses modelos em novembro de 2026. O unico dado concreto e o relato de falha do DeepSeek V4 Pro no protocolo do opencode (Akita acima).

### Inferences
- Os dados sugerem que o planner importa menos quando o executor e capaz e o plano e curto. Mas o unico resultado com planner barato no estilo Capataz ainda e indireto (GPT-5.5 Codex como planner, a $32 contra $66 a $185 por build, com 5 a 6 pontos de acuracia a menos que Fable 5 + GLM).
- Um planner de classe media (Sonnet 5.5, GPT-5.6 Terra, Gemini 3.1 Pro, Kimi K3.1 Pro, GLM-5.3) e a aposta mais segura. Os modelos de $0.10 a $0.30 (Haiku 5.5, Luna, DeepSeek Flash) so devem ser adotados depois de um teste A/B nos jobs reais do Capataz (T2, T3 e T4), medindo a taxa de testes verdes e o custo total por job.
- Como o Capataz usa testes para julgar o resultado, um plano pior e detectado e pode ser refeito, o que reduz o risco de testar planners baratos.

### Gaps
- Nenhum estudo isolou a qualidade de planejamento (decomposicao em subtarefas com arquivos e dependencias) por modelo.
- Nao ha dados de aderencia a JSON schema por modelo.
- A maior parte da evidencia vem de vendedor (Morph) ou de um unico autor (Akita).

## 3. Aider: pares architect/editor

### Takeaway
O Aider mostra que a separacao architect/editor ajuda quando o architect e um modelo de raciocinio, e que o DeepSeek e bom como editor. O leaderboard polyglot esta desatualizado (ultima entrada em out-2025), entao nao ha pares com modelos de 2026.

### Cited Findings
- Resultados originais (set-2024): o1-preview architect + o1-mini ou DeepSeek editor, formato whole: 85.0%. o1-preview + Sonnet 3.5 editor: 82.7%. Sonnet 3.5 sozinho: 77.4%. Os modelos mais fracos tambem melhoraram ao se parearem consigo mesmos. DeepSeek foi um bom editor. — [Aider architect](https://aider.chat/2024/09/26/architect.html)
- No polyglot, o melhor par architect e o3 (high) + gpt-4.1 a 78.2% (cerca de $17.55 por execucao). O melhor resultado geral e gpt-5 (high), com 88.0% sozinho. — [Steel leaderboard mirror](https://leaderboard.steel.dev/leaderboards/aider/) via busca (nao li a pagina)
- A pagina oficial do Aider foi atualizada pela ultima vez em 20-nov-2025 (ultima entrada de 3-out-2025). Uma resenha de jul-2026 diz que o polyglot nao foi atualizado para a geracao atual. Nao consegui abrir o leaderboard oficial. — [codemyspec](https://codemyspec.com/blog/aider-review-2026) via busca
- Resultado citado em busca: o par DeepSeek R1 (planner) + Sonnet (editor) bateu o estado da arte do polyglot em jan-2025, a custo 14 vezes menor que o o1. — [resumo de busca, fonte primaria nao aberta]

### Inferences
- A literatura do Aider favorece planners de raciocinio (R1/o1 em 2024-25). Hoje isso equivale a modelos com thinking: DeepSeek V4 Pro, Kimi K3.1, GLM-5.3, GPT-5.6 Terra/Luna com esforco de raciocinio alto.

### Gaps
- Nao ha tabela architect+editor atualizada para 2026.
- Nao confirmei o resultado de R1 + Sonnet na fonte primaria.

## 4. Assinaturas (sem cobranca por token) usaveis em modo headless

### Takeaway
O Codex CLI no ChatGPT Go e a opcao ja disponivel ao Davi, mas o Go nao publica cotas e so cita o modelo leve. O Gemini CLI gratuito provavelmente foi descontinuado em 18-jun-2026. O Copilot CLI tem modo `-p`, mas o faturamento e opaco.

### Cited Findings
- Codex / ChatGPT: o Go ($8/mes) e descrito para "tarefas leves de codigo" e inclui o GPT-6 Luna em velocidade Standard (sujeito a rollout). Nenhuma contagem de mensagens por 5 h e publicada para o Go. — [Codex pricing](https://learn.chatgpt.com/docs/pricing)
- Plus ($20) e Business: Luna 350 a 3,000 mensagens locais por 5 h, Sol 15 a 180, Astra 5 a 50. Sao estimativas, nao limites fixos. Mensagens locais e chats em nuvem dividem uma so cota, e pode haver limite semanal. Pro (a partir de $100) hoje nao tem limite de 5 h. — [Codex pricing](https://learn.chatgpt.com/docs/pricing)
- `codex exec` e SDK aparecem como superficie suportada. Sessoes com chave de API sao cobradas pelo preco da API, nao pela cota do plano. Codex Cloud nao esta incluso no Go. — [Codex pricing](https://learn.chatgpt.com/docs/pricing)
- Em dez-2026, a cota passa a ser compartilhada entre ChatGPT e Codex (aviso na pagina Business da OpenAI). — [OpenAI Business pricing](https://openai.com/api/pricing/)
- Gemini CLI: a documentacao ainda lista 1,000 requisicoes/dia (login Google) e 250/dia (chave de API gratuita, so Flash). Mas o FAQ do Code Assist diz que o CLI para de atender os planos Individual, AI Pro e AI Ultra a partir de 18-jun-2026, e outras fontes dizem que foi substituido pelo Antigravity CLI, com plano gratuito de limites semanais basicos. Fontes conflitam e nao consegui resolver. — [Gemini CLI quotas](https://geminicli.com/docs/resources/quota-and-pricing), [Google Code Assist FAQ](https://developers.google.cn/gemini-code-assist/resources/faqs?hl=en)
- Copilot CLI: tem modo programatico (`-p`) e esta nos planos Pro, Pro+, Business e Enterprise. Desde 1-jun-2026, a fonte secundaria diz que o faturamento e por uso, com uma franquia de creditos de IA. Nao achei regra oficial para execucao headless. — [GitHub docs](https://docs.github.com/en/copilot/concepts/agents/about-copilot-cli)

### Inferences
- O Capataz ja chama o Codex CLI como worker no Go. Usar a mesma assinatura para o planner gasta a mesma cota. O Luna (barato, mas leve) e o unico modelo que o Go cita, entao so ele e candidato la.
- Opcao a testar: `codex exec` com saida estruturada (JSON schema) como planner, para um custo marginal de zero por plano dentro da cota.

### Gaps
- Limites exatos do Go e se `codex exec` conta como mensagem local: nao encontrados.
- Estado real do Gemini CLI gratuito apos 18-jun-2026: nao resolvido.
- Limites de uso headless do Copilot CLI: nao encontrados.

## Observacoes sobre confiabilidade
- Todas as paginas de preco acima sao oficiais, exceto Kimi (agregador) e Qwen (nao confirmado). Os precos mudam: o Gemini Flash dobra em 1-jan-2027, o Kimi K2.x some em dez-2026 e os modelos 2.5 do Gemini migram em 1-dez-2026.
- Varios resumos de busca (Aider, Arize, Gemini CLI, Copilot) vieram de snippets, nao das paginas completas.
