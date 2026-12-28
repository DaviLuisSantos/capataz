# RAG e memória no Capataz

## Situação em 28/12/2026

- Feito: memória v2 e busca FTS5 (migração `AddMemoryV2`, `Memory/{SqliteMemorySearch,MemoryRecall,MemoryGate,MemoryEvaluator}.cs`),
- ferramenta `capataz_recall`; ver `docs/memory.md`.
- Falta (medição): golden set e comparação com e sem memória (fases 1 e 4 do desenho): não confirmado.
- Embeddings e índice vetorial: não existem, de propósito, até a medição mostrar ganho.

Data: 2026-12-20 · Status: proposta, aguardando aprovação

## Conclusão

O Capataz já tem um RAG pequeno, a memória do repositório, e o problema dele hoje é o que entra, não como se busca. A ordem
recomendada é:

1. Corrigir a memória atual: dois defeitos de escopo e lições que são ruído.
2. Medir com um conjunto dourado tirado do próprio log.
3. Memória v2: fatos com citação, validade e retorno de uso.
4. Busca em SQLite FTS5 sobre memória, histórico de jobs e documentos do projeto, oferecida também como ferramenta.
5. Embeddings só se o conjunto dourado mostrar ganho. Índice vetorial de código fica por último, talvez nunca.

Não entram: banco vetorial externo, grafo de conhecimento, reescrita da memória inteira por LLM.

## O que existe hoje

| Peça | O que faz | Situação |
|---|---|---|
| `events` (SQLite) | Log só de acréscimo de jobs, planos, reparos e commits | Boa base; é a fonte de verdade |
| `RepoMemory` | Até 2 lições por job que teve reparo ou achado bloqueante; validade de 60 dias | Funciona, com os problemas abaixo |
| `RepoMap` | Mapa de arquivos e símbolos no commit base, ordenado pelo pedido | Bom; equivale ao mapa do Aider |
| `WorkspaceContextBuilder` | Instruções, notas e arquivos do projeto até 16 mil caracteres | Corta os arquivos em 4 mil caracteres, sem buscar o trecho certo |
| `ConversationBuilder` e sessão contínua | Histórico da conversa e retomada do agente | Memória curta resolvida |
| `HashedTextEmbedder` | TF-IDF local para o roteador (`KnnPrior`) | Reutilizável como comparação, não é busca |

A nota do vault de 18/12 deixou em aberto se o Capataz já tinha recuperação própria. Tem: a tabela acima.

### Defeitos encontrados no código

Achados por leitura; ainda não reproduzidos em teste.

- **Lição de projeto não volta para os jobs.** O consolidador grava com `WorkspaceId`, mas `LeadPreparation.MemoryAsync` e
  `DirectAnswerer.MemoryAsync` chamam a versão de `RelevantAsync` sem projeto, que só devolve itens com `WorkspaceId` nulo.
  O modo `project_only` também não vale nessas leituras. O teste existente cobre só o store. Ainda sem efeito visível: só 3
  dos 147 jobs do banco têm projeto e nenhuma memória foi gravada com um.
- **As instruções do projeto nunca recebem lições.** `WorkspaceInstructionsSynthesizer` pede "as recentes" com pedido vazio
  e sem arquivos; a pontuação dá 0 e o filtro `Score > 0` descarta tudo.
- **Consolidação perdida se o servidor cair.** `RepoMemoryService` só ouve eventos ao vivo; não há varredura no início.

### Medição no banco desta máquina (leitura, 20/12/2026)

60 memórias, 147 jobs.

- **Cerca de 38 das 60 são falha de operação, não conhecimento do repositório** (classificação minha, lendo uma a uma):
  "falha no_changes", cota esgotada, HTTP 503, "corrigido por opencode". 48 não citam arquivo nenhum.
- **Pelo menos 4 transformam o escopo de um pedido em regra do repositório.** Exemplo: "Não manipular lógica de backend (Core
  e Server); focar exclusivamente no CLI". Isso é falso para o próximo job.
- **A seleção é quase cega.** Aplicando a regra atual aos jobs passados, são 397 inclusões em 121 jobs. "capataz", o nome do
  próprio repositório, foi a palavra que mais casou (121 vezes). Três memórias somam 104 inclusões, e duas delas são só
  "stuck_loop: repeated tool Edit". As regras falsas de escopo de CLI e de core/server entrariam 25 vezes.

É uma simulação com o código de hoje, não o que cada job recebeu na época.

### Linha de base de busca de arquivos

Pergunta: dado o pedido, a busca acha os arquivos que o job alterou? Rótulos tirados de `changes.committed`, 46 jobs, índice
montado no commit base de cada um, sem `docs/`, e sem pedidos quase iguais no histórico.

| Pedido | n | Método | R@5 | R@10 | R@20 |
|---|---|---|---|---|---|
| Cita todos os arquivos | 15 | só o nome citado | 0,89 | 0,91 | 1,00 |
| Cita todos os arquivos | 15 | BM25 | 0,47 | 0,60 | 0,64 |
| Cita parte | 6 | só o nome citado | 0,32 | 0,23 | 0,20 |
| Cita parte | 6 | tudo junto (RRF) | 0,39 | 0,45 | 0,55 |
| Não cita nenhum | 25 | BM25 | 0,04 | 0,11 | 0,15 |
| Não cita nenhum | 25 | arquivos de jobs parecidos | 0,15 | 0,14 | 0,18 |
| Não cita nenhum | 25 | tudo junto (RRF) | 0,12 | 0,15 | 0,23 |

Leitura:

- Quando o pedido cita arquivos, o nome basta e o BM25 sobre código não acrescenta.
- Quando não cita, o BM25 quase não acha. 💭 A causa provável é pedido em português contra código em inglês.
- O histórico de jobs traz sinal que a busca no código não traz, embora fraco.
- A latência é irrelevante: 7 ms na mediana, cerca de 950 arquivos.
- A amostra é pequena e um arquivo alterado não é o único relevante. Serve para ordenar o trabalho, não para provar ganho.

## O que a literatura diz

| Achado | Consequência aqui |
|---|---|
| ReasoningBank: na ablação, 1 memória dá 49,7% de sucesso, 4 dão 44,4% e nenhuma 39,0% ([2509.25140](https://arxiv.org/html/2509.25140)) | `MaxItems` 5 é muito; testar 1 a 3 |
| ACE: reescrever tudo por LLM levou 18.282 tokens a 122 e a acurácia de 66,7 a 57,1, abaixo dos 63,7 sem adaptação ([2510.04618](https://arxiv.org/html/2510.04618)) | Só mudanças por item, aplicadas por código, com contadores de ajudou/atrapalhou |
| AGENTS.md: arquivo de contexto gerado por LLM não melhora o sucesso (−0,5% e −2%, sem significância) e custa perto de 20% a mais; o escrito por gente supera o gerado em 7% (p = 0,038) ([2602.11988](https://arxiv.org/html/2602.11988)) | Nada de resumo genérico do repositório; cuidado com o modo `auto` das instruções |
| SWE-bench: mais contexto de BM25 aumentou a cobertura e baixou a resolução de 1,96% para 1,22% (Claude 2, dado antigo) ([2310.06770](https://arxiv.org/abs/2310.06770)) | Orçamento pequeno; medir o resultado, não só o recall |
| SWE-ContextBench: experiência mal escolhida tem efeito limitado ou negativo ([2602.08316](https://arxiv.org/abs/2602.08316)) | Na dúvida, não incluir nada |
| REM: resumo curto no início e detalhe só quando o agente trava; trajetória crua não ajudou nem com busca perfeita ([2610.27377](https://arxiv.org/abs/2610.27377)) | Guardar episódio curto e soltar o detalhe no reparo |
| Self-RAG e Adaptive-RAG: buscar sempre pode piorar; decidir quando buscar ([2310.11511](https://arxiv.org/abs/2310.11511), [2403.14403](https://arxiv.org/abs/2403.14403)) | Limiar mínimo e resposta vazia como resultado normal |
| BEIR: BM25 é linha de base robusta fora do domínio de treino ([2104.08663](https://arxiv.org/abs/2104.08663)) | FTS5 primeiro |
| cAST e LocAgent: estrutura do código melhora a localização ([2506.15655](https://arxiv.org/abs/2506.15655), [2503.09089](https://arxiv.org/abs/2503.09089)) | Evoluir o `RepoMap` antes de vetorizar código |
| LongMemEval: atualização, tempo e abstenção são os pontos fracos ([2410.10813](https://arxiv.org/abs/2410.10813)) | Categorias do conjunto dourado |
| AgentPoison: mais de 80% de sucesso do ataque com menos de 0,1% da memória envenenada ([2407.12784](https://arxiv.org/abs/2407.12784)) | Origem registrada, quarentena e reversão por job |

De SWE-ContextBench, REM, Self-RAG, Adaptive-RAG, BEIR, cAST, LocAgent, LongMemEval e AgentPoison foi lido só o resumo.
Não achei estudo que compare grep e embeddings em código com o resto igual, nem validade por dias contra validade por evidência.

## Como os grandes fazem

| Produto | O que guarda | Como carrega | Validade e controle |
|---|---|---|---|
| [GitHub Copilot Memory](https://blog.github.com/ai-and-ml/github-copilot/building-an-agentic-memory-system-for-github-copilot/) | Fato, citações (arquivo:linha) e motivo, por repositório | As mais recentes, no início da sessão | Confere a citação no branch atual ao usar; [90 dias](https://docs.github.com/en/copilot/concepts/agents/copilot-memory), renovados por voto, não por leitura |
| [Claude Code](https://code.claude.com/docs/en/memory) | `CLAUDE.md` (pessoa) e memória automática (agente), por repositório e comum às worktrees | Índice até 200 linhas ou 25 KB; o resto sob demanda | Não guarda o que o código já mostra |
| [Claude Dreams](https://platform.claude.com/docs/en/managed-agents/dreams) | Consolidação de memória com sessões passadas | Em segundo plano | Gera um repositório novo; nunca altera o de entrada |
| [Codex](https://learn.chatgpt.com/docs/customization/memories) | Resumo de conversas antigas; `AGENTS.md` até 32 KiB | Em segundo plano, após inatividade | Desligada por padrão; remove segredos |
| [Cursor](https://cursor.com/blog/secure-codebase-indexing) | Índice semântico do código | Árvore de hashes; só refaz o que mudou | Só mostra arquivo que o cliente prova ter |
| [Vertex Memory Bank](https://docs.cloud.google.com/agent-builder/agent-engine/memory-bank/overview) | Fatos extraídos de sessões, isolados por escopo | Busca por similaridade | Prazo de validade, revisões e tratamento de contradição |
| [AgentCore Memory](https://docs.aws.amazon.com/bedrock-agentcore/latest/devguide/memory-strategies.html) | Eventos curtos e registros longos | Extração e consolidação assíncronas | Estratégias configuráveis |
| [LangGraph](https://docs.langchain.com/oss/python/langgraph/persistence) | Checkpoint por conversa e store entre conversas | Por conversa ou por leitura | Definida pela aplicação |

Sobre Vertex e AgentCore li só trechos da documentação em resultado de busca.

O que se repete:

1. Regra escrita por gente separada de nota escrita pelo agente. Regra obrigatória não mora na memória.
2. Pouco conteúdo fixo e o resto sob demanda.
3. Escopo por repositório, com validade e conferência antes do uso.
4. Estado de execução (retomar) separado de memória longa (aprender).

O caso mais próximo é o do GitHub, que relata 90% contra 83% de PRs aceitos com memória (p < 0,00001, número do próprio
fornecedor). Para código, o Claude Code trocou índice vetorial por busca agêntica; o autor diz que foi muito melhor, com
evidência ["mais no sentimento"](https://www.latent.space/p/claude-code) que em números. O Cursor relata ganho com busca
semântica somada ao grep. Os workers do Capataz já trazem a busca deles, então esse debate não é o primeiro problema a resolver.

## Desenho proposto

### Quatro memórias

| Tipo | Conteúdo | Quem escreve | Onde |
|---|---|---|---|
| Trabalho | Conversa e sessão do agente | Capataz | Já existe |
| Episódica | Ficha por job: pedido, arquivos, resultado, teste, reparos | Código, a partir do log | Nova tabela derivada |
| Semântica | Fatos e decisões do repositório, com citação | Fato com evidência: código e LLM. Decisão e preferência: só com aprovação | `repo_memories` estendida |
| Procedimental | `CLAUDE.md`, `AGENTS.md`, instruções do projeto | Pessoa; o Capataz só sugere | Já existe |

### Item de memória

Campos novos em `repo_memories`, opcionais, sem renomear nada: `Kind` (fact, decision, pitfall), `Reason`, `CitationsJson`
(caminho, símbolo, hash do blob), `Status` (candidate, active, superseded, rejected), `SupersededBy`, `Origin`, `Helpful`,
`Harmful`, `LastConfirmedAt`.

**Entrada.** Uma lição só vira candidata se:

- a causa não for de operação (cota, rede, 503, `no_changes`, `max_steps`, cancelamento); isso vai para estatística de worker;
- citar ao menos um arquivo que existe no commit;
- não for restrição do pedido. O sintetizador recebe a regra explícita e devolve nulo quando não há lição;
- não contiver segredo.

Vira ativa quando o reparo que a originou passou no teste do job, ou quando a pessoa aprova.

**Uso.** Antes de incluir, o código confere as citações no commit base:

- arquivo sumiu: não inclui;
- blob igual: inclui;
- blob mudou: inclui com o aviso "o arquivo mudou desde então, confira".

É a ideia do Copilot com a primeira conferência feita por código, sem gastar tokens.

**Retorno.** Evento novo `memory.injected` (ids, pontuação, motivo). Ao fim do job, o agente pode marcar cada item como útil ou
errado. Útil renova a validade; errado duas vezes tira de uso. Aparecer no prompt não renova nada. Sucesso do job sozinho não
conta como prova de que a memória ajudou.

**Consolidação.** Um item por vez, por código: duplicado soma, contraditório marca o antigo como `superseded`. Nunca apaga e
nunca reescreve o conjunto. Uma varredura no início do servidor trata os jobs terminados sem consolidação.

### Busca

Contrato em `Contracts`, o mesmo combinado para o vault-mcp:

```csharp
public sealed record RetrievalResult(
    string Source, string Id, string Text, double Score, string Kind,
    DateTimeOffset At, string Status, string? Commit, string Why);
```

Etapas:

1. Filtro de repositório, projeto, `memory_mode` e status, antes de qualquer ranking.
2. Candidatos: arquivo citado no pedido; FTS5 em texto; FTS5 `trigram` para identificador.
3. Fusão por posição (RRF, [k = 60](https://learn.microsoft.com/en-us/azure/search/hybrid-search-ranking)), com arquivo citado sempre à frente.
4. Limiar mínimo, até 3 itens e orçamento de caracteres. Abaixo do limiar, nada entra.

Detalhes do índice:

- FTS5 já vem no pacote atual: testei com `Microsoft.EntityFrameworkCore.Sqlite` 10.0.15 (SQLite 3.53.3), inclusive
  busca sem acento e por pedaço de identificador.
- `unicode61 remove_diacritics 2`; o radicalizador `porter` é só para inglês. Cada termo vai entre aspas no `MATCH`.
- `camelCase` é separado em C# antes de indexar. O nome do repositório e palavras comuns não contam.
- Tabelas criadas por `migrationBuilder.Sql`. Índice é derivado: pode ser refeito do log e fica fora da verdade.

Entrega em dois caminhos:

- **Empurrado:** até 3 itens no prompt do lead e do worker, como hoje.
- **Puxado:** ferramenta somente leitura `capataz_recall` (consulta, tipo), para o agente buscar quando precisar. No reparo, o
  Capataz inclui o episódio detalhado do job parecido.

Documentos do projeto deixam de ser cortados em 4 mil caracteres: o que não couber é dividido por seção, com o título do
documento em cada trecho, e entra pela busca. Para conteúdo pequeno, incluir inteiro continua sendo o melhor.

### Segurança e privacidade

- Texto recuperado entra como dado: bloco delimitado, com origem, sem autoridade de instrução.
- Origem externa (issue, página, MCP) nunca vira ativa sozinha.
- Reverter um job rejeita as memórias que saíram dele.
- Tela e CLI para ver, editar, aprovar e apagar. `docs/privacy.md` passa a listar o que fica guardado.
- Memória não vai para provider remoto durante a síntese se o repositório não permitir; com Ollama, fica local.

## Fases

| Fase | Entrega | Pronto quando |
|---|---|---|
| 0. Correção | Projeto nas duas leituras; lições recentes nas instruções; barrar falha de operação; ignorar o nome do repositório; tirar de uso as memórias ruins atuais, com backup | Testes dos 2 defeitos; nenhuma das lições de operação selecionada na simulação |
| 1. Avaliação | Comando que monta o conjunto do log (a tabela acima) e 40 a 80 perguntas reais de memória, por categoria: termo exato, conceito, decisão vigente, histórico, vários passos, sem resposta | Linha de base por categoria, repetível |
| 2. Memória v2 | Campos, entrada, conferência de citação, retorno, varredura no início, tela mínima | Precisão de pelo menos 80% numa amostra de 30 memórias ativas, julgada à mão |
| 3. Busca FTS5 | Contrato, índice, episódios, documentos por seção, `capataz_recall` | Melhora em R@5 por categoria, sem piora em termo exato, e resposta vazia correta nas perguntas sem resposta |
| 4. Experimentos | Um de cada vez: traduzir termos do pedido para inglês; embeddings locais; reordenador; grafo no `RepoMap` | Só entra o que ganhar no conjunto dourado |

Na fase 2, comparar jobs com memória e sem memória em sorteio: sucesso de primeira, reparos, tokens e tempo. Com poucas
dezenas de jobs, só diferença grande aparece; resultado empatado mantém a opção mais simples.

### Se os embeddings entrarem

- Local pelo Ollama: `qwen3-embedding:0.6b` (Apache 2.0, 32 mil tokens, aceita código) contra `embeddinggemma` (300M, 2 mil
  tokens, licença Gemma). Nenhum está instalado nesta máquina e os dois pedem prefixo próprio na consulta.
- Vetor em coluna BLOB e produto escalar com `TensorPrimitives`. Até cerca de 50 mil trechos não precisa de extensão. O
  [`sqlite-vec`](https://github.com/asg017/sqlite-vec) ainda é anterior à 1.0 e o pacote NuGet está numa alfa antiga.
- Guardar modelo, dimensão, prefixo e versão do divisor. Mudou um deles, refaz o índice; senão, só o trecho cujo hash mudou.
- O híbrido do vault-mcp piorou com modelo fraco e fusão sem peso. Vale como aviso para medir, não como veto.

## O que muda em relação às notas de 18/12

- **Mantido:** avaliação primeiro, BM25 antes de vetor, filtro de escopo, proveniência, índices separados por produto.
- **Novo:** a fase 0 vem antes da avaliação, porque medir em cima de lições falsas mediria o ruído.
- **Novo:** parte do conjunto dourado sai de graça do log.
- **Rebaixado:** busca de código por BM25 no prompt. Na medição ela ajudou pouco (só quando o pedido cita parte dos arquivos, n = 6), e os workers já têm grep.

## Decisões para aprovar

1. Fato com evidência entra sozinho; decisão e preferência só com aprovação.
2. Memórias atuais: tirar de uso e recomeçar (recomendado) ou revisar as 60 à mão.
