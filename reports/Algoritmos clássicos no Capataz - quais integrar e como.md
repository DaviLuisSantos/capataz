# Algoritmos clássicos no Capataz: quais integrar e como

Data: 15/12/2026. Código lido em `feat/timeline-atividade`, com mudanças ainda não commitadas de outra sessão.

## Resumo

**O Capataz já usa quase todos os algoritmos clássicos que fazem sentido para escolher modelos. O ganho que resta está em recuperar contexto, escolher testes e achar o culpado de uma integração quebrada.** A maioria dos nomes famosos (MCTS por token, beam search, HNSW, A\*) não se aplica aqui.

| Ordem | O que fazer | Algoritmo | Por quê | Evidência |
|---|---|---|---|---|
| **1 (feito)** | Corrigir o *fast gate* que podia passar sem rodar teste nenhum | Verificação antes do filtro | 43% dos arquivos C# de `src` não casam com nenhum teste pelo nome, e o filtro vazio sai com código 0 | **Medido aqui** |
| **2** | Indicar ao lead os arquivos mais prováveis | BM25 + menções, unidos por RRF | Arquivo certo entre os 5 primeiros: de 42,5% para 64,4% | **Medido aqui** |
| **3** | Escolher testes por referência, com orçamento | Grafo reverso + guloso | Cobre 93% dos testes que o commit alterou, contra 58,5% do filtro por nome | **Medido aqui**, com custo maior |
| **4** | Achar qual subtarefa quebrou a integração | Busca binária nos merges | Reparo recebe o culpado, não o conjunto todo | Literatura; só vale com 3 ou mais subtarefas |
| **5** | Comparar candidatos da corrida pelos testes uns dos outros | Execução cruzada | Desempate por comportamento, antes do tamanho do diff | Literatura, fora de agentes de repositório |
| **6** | Avaliar e só então ligar o que já existe | k-NN exato, bandit, preço-sombra | Estão prontos e desligados ou em sombra | Depende do banco local |

O item 1 foi corrigido em 15/12. O item 2 é o próximo que recomendo. Os demais têm uma condição de entrada, descrita em cada seção.

## Como cheguei aqui

- **Código:** li os pontos de decisão em `Capataz.Core` e conferi onde cada algoritmo está ligado.
- **Medições:** repeti o histórico git deste repositório com dois scripts, guardados em [`research_notes/Algoritmos clássicos no Capataz`](../research_notes/Algoritmos%20cl%C3%A1ssicos%20no%20Capataz).
- **Literatura:** buscas novas, mais as notas dos relatórios anteriores, em especial [Decisão algorítmica e economia de cota](Decis%C3%A3o%20algor%C3%ADtmica%20e%20economia%20de%20cota.md).
- **O que não vi:** o banco `capataz.db` não existe neste perfil do Windows. Números de uso real vêm dos relatórios de 08 e 09/12 e podem estar velhos.

## O que já existe

Nada desta tabela precisa ser construído.

| Algoritmo | Onde | Estado padrão |
|---|---|---|
| Thompson sampling Beta hierárquico | [BanditSelector.cs](../src/Capataz.Core/Jobs/BanditSelector.cs) | Registra a sugestão; só decide com `Advisor = "bandit"` (padrão `hybrid`) |
| k-NN com TF-IDF por hash | [KnnPrior.cs](../src/Capataz.Core/Stats/KnnPrior.cs) | Desligado (`KnnPrior = false`) |
| Preço-sombra de cota (relaxação lagrangiana) | [ShadowPriceCalculator.cs](../src/Capataz.Core/Routing/ShadowPriceCalculator.cs) | Em sombra (`Mode = shadow`) |
| Bradley-Terry sobre duelos | [BradleyTerry.cs](../src/Capataz.Core/Stats/BradleyTerry.cs) | Desligado (`Duel.Enabled = false`) |
| Caminho crítico e ordenação topológica | [JobScheduler.cs:913](../src/Capataz.Core/Jobs/JobScheduler.cs#L913) | Ligado |
| Detecção de ciclo e de arquivos em comum no plano | [PlanValidator.cs](../src/Capataz.Core/Jobs/PlanValidator.cs) | Ligado |
| Cascata de reparo por custo por sucesso | [RepairEngine.cs](../src/Capataz.Core/Jobs/RepairEngine.cs) | Ligado |
| Best-of-N com árbitro em camadas | [RaceArbiter.cs](../src/Capataz.Core/Jobs/RaceArbiter.cs) | Sob demanda |
| Cache exato de planos | [PlanCache.cs](../src/Capataz.Core/Jobs/PlanCache.cs) | Ligado no fluxo do lead |
| Avaliação off-policy (SNIPS, duplamente robusta) | [OffPolicy.cs](../src/Capataz.Core/Stats/OffPolicy.cs) | Relatório |

## Onde cada peça nova entra

```mermaid
flowchart TD
    P[Pedido] --> R["2. BM25 + menções + RRF<br/>arquivos prováveis"]
    R --> L[Lead faz o plano]
    L --> E["Caminho crítico (já existe)<br/>workers em worktrees"]
    E --> G["1 e 3. Fast gate<br/>teste certo, nunca vazio"]
    G --> I[Integração]
    I -->|passou| F[Concluído]
    I -->|falhou, 3+ subtarefas| B["4. Busca binária<br/>acha o culpado"]
    B --> X[Reparo dirigido]
    X --> I
    E -->|corrida| C["5. Testes cruzados"]
    C --> I
```

---

## 1. *Fast gate* que nunca passa vazio

### O problema

`TestImpact.NarrowDotnet` ([TestImpact.cs](../src/Capataz.Core/Verification/TestImpact.cs)) troca `dotnet test` por `dotnet test --filter "FullyQualifiedName~NomeDoArquivo"`. O `FastGate` vem **ligado** por padrão. Se nenhum teste tem aquele nome:

- O VSTest avisa "No test matches the given testcase filter" e **sai com código 0**. Reproduzi isso com a DLL de testes do projeto.
- O orquestrador não tratava esse caso: usava o comando filtrado sempre que existia um ([TaskOrchestrator.cs](../src/Capataz.Core/Orchestration/TaskOrchestrator.cs#L395)).
- A subtarefa era aprovada só porque compilou.

Quanto isso acontece neste repositório:

| Medida | Valor |
|---|---|
| Arquivos C# de `src` sem nenhum teste casado pelo nome | 116 de 270 (43%) |
| Commits com C# em `src` em que o filtro inteiro ficaria vazio | 17 de 226 (7,5%) |

**O dano é limitado.** A integração roda o comando completo, então o erro não chega calado ao fim. O custo é descobrir tarde: a falha vira reparo de integração, com o worker padrão, em vez de reparo da subtarefa que errou. Além disso, a aprovação vazia alimenta o histórico usado pelo bandit.

### O que foi feito em 15/12/2026

**Corrigido.** O gate só aceita um comando filtrado que passou se a saída mostrar que algum teste rodou. Caso contrário, o comando completo roda em seguida e decide.

- **Verificação pela saída, não pelo nome.** Conferir antes se o nome existe nos arquivos de teste daria falso positivo quando ele aparece só no corpo de um teste.
- **Reconhece os resumos de** VSTest (em qualquer idioma, pelo formato da linha), vitest e pytest.
- **Na dúvida, roda tudo.** Um formato desconhecido custa uma execução a mais, mas nunca aprova sem teste.
- **O `vitest related` tinha o mesmo defeito** e ficou coberto.

**O que continua igual:** se parte dos arquivos alterados casa com testes e parte não, o gate aceita os que rodaram. O item 3 trata disso.

---

## 2. Arquivos prováveis para o lead: BM25 + menções + RRF

### O problema

O `RepoMap` ordena por menção exata no pedido e depois por número de citações. Há três limites:

- **Sem busca por conteúdo.** Se o pedido não cita nome de arquivo ou símbolo, a ordem não depende dele.
- **Os símbolos somem em repositório médio.** Eles só são coletados quando a lista de arquivos cabe em 12.000 caracteres ([RepoMap.cs:121](../src/Capataz.Core/Jobs/RepoMap.cs#L121)). A deste repositório tem cerca de 18.460, portanto **hoje o lead não recebe nenhuma assinatura do próprio Capataz**.
- **Teto de 300 símbolos em ordem alfabética de caminho** ([RepoMap.cs:26](../src/Capataz.Core/Jobs/RepoMap.cs#L26)). O repositório passou disso em 170 dos 174 commits medidos.

Os nomes dos arquivos alterados apareciam no mapa em todos os casos medidos. O que falta é **dizer quais importam** e mostrar suas assinaturas.

### O que medi

Para 174 commits, usei a mensagem como pedido, a árvore do commit pai como repositório e os arquivos de produção modificados como resposta certa. Cada commit tinha de 1 a 8 arquivos certos, entre uma mediana de 245 candidatos.

| Método | Algum certo no top 5 | Certos no top 10 | Certos no top 20 |
|---|---|---|---|
| Atual (menções + citações) | 42,5% | 31,6% | 35,9% |
| Atual, sem o teto de 300 símbolos | 36,2% | 30,2% | 36,3% |
| BM25 | 59,2% | 47,4% | 66,2% |
| **BM25 + menções (RRF)** | **64,4%** | **51,1%** | **67,6%** |
| + PageRank personalizado | 63,8% | 50,3% | 63,9% |
| + arquivos mais alterados no histórico | 66,1% | 53,2% | 66,8% |
| + co-mudança | 64,4% | 47,0% | 66,1% |

- **BM25 + menções vence com folga:** +21,8 pontos no top 5 (IC 95%: 13,8 a 29,9).
- **PageRank não ajudou** e piorou o top 20 em 3,7 pontos (IC 95%: 0,7 a 6,9). Um [piloto independente](https://github.com/iam-agyenim/graphloc) chegou a resultado parecido. Isso contraria a sugestão de PageRank do relatório "v2 - pós-Onda 3".
- **Histórico e co-mudança** não se distinguem de zero. Ficam fora.

**Limites da medida:** mensagem de commit é escrita depois do trabalho e tende a ser mais precisa que um pedido real. É um só repositório, e o script aproxima o `RepoMap` em vez de executá-lo. Use a diferença entre métodos, não o valor absoluto. Mais importante: localizar melhor **não prova** que mais jobs serão aprovados.

### Por que não embeddings

- No SWE-bench Verified, agentes com grep e com BM25 resolveram os mesmos 59,0%; com busca densa, 58,2% e custo maior ([Agentic-Grep](https://arxiv.org/html/2612.13150)).
- Indexar arquivos inteiros no BM25 reduz a vantagem dos embeddings de 0,121 para 0,034 ([Embeddings vs. Grep](https://arxiv.org/html/2611.20455)).

O primeiro dado também é um alerta: **um agente que já pesquisa bem ganha pouco com o BM25**. O ganho provável aqui está no lead, que recebe o mapa justamente para não explorar com ferramentas, e nos modelos gratuitos, mais fracos.

### Como integrar

Criar `src/Capataz.Core/Retrieval/`, sem dependência nova:

```csharp
public sealed class Bm25Index
{
    // k1 = 1.2, b = 0.75. Tokeniza identificadores: "JobScheduler" -> jobscheduler, job, scheduler.
    public static Bm25Index Build(IEnumerable<(string Id, string Text)> documents);
    public IReadOnlyList<string> Rank(string query, int max);
}

public static class RankFusion
{
    // RRF: score(d) = soma de 1 / (60 + posição)
    public static IReadOnlyList<string> Fuse(params IReadOnlyList<string>[] rankings);
}
```

1. **Documento:** conteúdo do arquivo de produção, mais o caminho repetido 3 vezes (o que foi medido).
2. **Leitura:** `git cat-file --batch` no commit base. Guardar os tokens por hash do blob, pois a maioria não muda entre commits.
3. **Saída:** seção separada "Arquivos prováveis", com até 20 caminhos. Incluir assinaturas enquanto couberem em cerca de 4.000 caracteres.
4. **Posição no prompt:** depois do prefixo estável, como já faz o "Explorer handoff", para não invalidar o cache.
5. **Texto:** apresentar como pista ("podem faltar arquivos"). No teste, um terço dos certos ficou fora do top 20.
6. **Opção:** `Lead:FileHints = off | shadow | on`. Em sombra, grava a lista e compara com os arquivos que o job alterou.

**Ligar quando:** em 30 jobs em sombra, os certos no top 20 superarem o método atual. Depois, acompanhar tokens e turnos do lead.

**Reaproveitamento:** o mesmo índice pode substituir a contagem de palavras da memória do repositório ([SqliteRepoMemoryStore.cs:122](../src/Capataz.Core/Memory/SqliteRepoMemoryStore.cs#L122)), que dá o mesmo peso a termos raros e comuns. Esse ganho não foi medido.

---

## 3. Seleção de testes por referência

### A ideia

Montar o grafo "arquivo usa símbolo declarado em outro", inverter as arestas e selecionar os testes que alcançam o arquivo alterado.

| Seleção | Arquivos sem teste | Testes alterados pelo commit que seriam selecionados | Parte da suíte, em média por commit |
|---|---|---|---|
| Por nome (hoje) | 43% | 58,5% | 5% |
| **Referência direta** | **12%** | **93%** | **37%** |
| Até 2 saltos | 4% | 99,6% | 70% |
| Transitiva | 0% | não medido | perto de 100% |

A coluna do meio é uma aproximação: supõe que um teste alterado junto com o código é relevante para ele. O grafo foi montado na árvore atual, com expressões regulares, não na de cada commit.

**A troca é clara:** a referência direta acha muito mais, mas roda cerca de 7 vezes mais testes. Por isso não deve substituir o filtro por nome sem um limite.

### Como integrar

Seleção gulosa com orçamento:

1. Entram primeiro os testes casados pelo nome.
2. Depois, os que referenciam o arquivo diretamente. Para cada arquivo alterado ainda descoberto, escolher o teste que cobre mais arquivos descobertos por segundo de execução.
3. Com todos cobertos, completar até o orçamento, por exemplo 20% do tempo da suíte.
4. Se algum arquivo continuar descoberto, rodar o comando completo.

Para começar, `git grep` basta. Roslyn seria mais preciso, mas traz dependência e tempo de carga.

### O que a literatura diz

- O Ekstazi# reduziu o tempo de teste em 43,7% em 11 projetos .NET abertos ([artigo](https://users.ece.utexas.edu/~gligoric/papers/VasicETAL17EkstaziSharp.pdf)). Ele usa dependências dinâmicas, não este método.
- A seleção estática por classe, em Java, deixou escapar testes em 0,2% das revisões; por método, em 10,6% ([Legunsen et al.](https://mir.cs.illinois.edu/~marinov/publications/LegunsenETAL16StaticRTS.pdf)). Esse resultado é da versão **transitiva**. A referência direta proposta aqui é menos segura.

Reflexão e injeção de dependência escapam da análise estática. **O comando completo na integração precisa continuar obrigatório.**

**Entrar quando:** o item 1 estiver pronto e os eventos mostrarem quanto tempo o comando completo custa no gate.

---

## 4. Achar a subtarefa culpada na integração

### O problema

Quando os testes da integração falham, o reparo recebe a lista de arquivos alterados vazia, nenhuma indicação de subtarefa e o worker padrão ([JobRunner.cs:1118](../src/Capataz.Core/Jobs/JobRunner.cs#L1118)). O modelo precisa descobrir sozinho qual parte quebrou.

### Como integrar

O `JobIntegrator` já cria um commit por merge, em ordem. Esses commits são pontos de busca prontos:

```text
base ── merge A ── merge B ── merge C ── merge D (falhou)
                      │
             testa B: passou ──> culpado é C ou D ──> testa C
```

1. Rodar **só os testes que falharam**, nunca a suíte toda.
2. Confirmar que passam na base. Se falham lá, o defeito é anterior e não há culpado.
3. Repetir a falha uma vez no final. Se passar, é teste instável: parar e registrar.
4. Busca binária: até 2 execuções para 4 subtarefas e 3 para 6, além das duas de controle.
5. Entregar ao reparo a subtarefa encontrada, seu diff, seus arquivos e seu worker.

```csharp
public sealed record Culprit(string SubtaskId, string GoodCommit, string BadCommit, IReadOnlyList<string> Files);
```

**Atenção ao significado:** o resultado é o merge em que a falha **apareceu**. Se C só quebra por causa de A, a busca aponta C. O prompt deve dizer "a falha surge ao juntar C" e listar também o que veio antes. Isolar combinações exige *delta debugging* ([Zeller](https://www.cs.purdue.edu/homes/xyzhang/fall07/Papers/p253-zeller.pdf)), exagero para até 6 ramos.

**Entrar quando:** houver volume. No último levantamento, 11 de 13 planos tinham uma ou duas subtarefas, caso em que isto quase não ajuda. Contar primeiro quantas integrações falham com 3 ou mais.

---

## 5. Corrida: testes cruzados entre candidatos

Hoje os candidatos aprovados são ordenados por: não tocar testes existentes, reprodução do bug, ter adicionado testes, tamanho do diff e, no empate, um juiz LLM. Ter adicionado testes conta, mas **o que esses testes dizem sobre os outros candidatos não é usado**.

**Proposta:** aplicar os testes novos do candidato A sobre o código de B, e vice-versa.

| Resultado | Interpretação | Ação |
|---|---|---|
| Todos passam em todos | Comportamento equivalente no que foi testado | Manter a ordem atual |
| B falha no teste de A | Divergência real, ou teste de A ruim | Enviar ao juiz com o teste que separa os dois |
| Teste de A não compila em B | Interfaces diferentes | Ignorar; não é falha de B |

**Nunca eliminar automaticamente:** o teste também foi escrito por um modelo e pode estar errado.

A base é o [CodeT](https://arxiv.org/abs/2207.10397) (HumanEval de 47,0% para 65,8%) e o [S\*](https://arxiv.org/abs/2502.14382), que gera entradas para distinguir candidatos. Ambos usam problemas isolados; não encontrei medição em agentes de repositório.

**Entrar quando:** houver cerca de 20 corridas com dois ou mais aprovados.

---

## 6. Ligar o que já está pronto

1. **k-NN:** rodar `capataz stats --advisor`, que já compara o bandit com e sem ele. Ligar só se a amostra efetiva passar de 30, mínimo que o próprio código adota. Um k-NN simples ficou entre os dois melhores de 21 métodos em cinco benchmarks de roteamento ([Routing Plateau](https://arxiv.org/abs/2606.07587)).
2. **Roteador por preço-sombra:** ativar uma ação de cada vez com `ActiveActions`, começando pela de menor risco.
3. **Corrigir antes a propensão:** o `UnifiedRouteSelector` sempre escolhe o primeiro colocado, mas registra probabilidades de um *softmax* ([linhas 213-216](../src/Capataz.Core/Routing/UnifiedRouteSelector.cs#L213)). A probabilidade real é 1 para o escolhido e 0 para os outros. Hoje isso não contamina o relatório, que usa a do bandit. Se for usada em avaliação off-policy, o resultado sairá errado. Opções: sortear de fato ou registrar 1 e 0.

---

## O que não integrar

| Algoritmo | Motivo |
|---|---|
| **Guloso, beam search ou MCTS por token** | As CLIs e APIs usadas não dão controle sobre a decodificação |
| **MCTS sobre tentativas de código** | No SWE-Search, o GPT-4o foi de 25,7% para 31,0%, com custo de US$ 41 para US$ 576. Com o GPT-4o-mini, a busca resolveu 17,0%, o mesmo que a chance de ao menos uma de 5 execuções independentes acertar ([artigo](https://ar5iv.labs.arxiv.org/html/2410.20285)) |
| **AB-MCTS** | Ganho de 1 a 3 pontos no CodeContest com 128 chamadas por problema ([artigo](https://arxiv.org/html/2503.04412v5)). Um job do Capataz faz poucas tentativas, cada uma de minutos |
| **HNSW, IVF, k-means** | Até 100 mil documentos a diferença para a busca exata é desprezível ([estudo](https://arxiv.org/abs/2409.06464)). O Capataz tem centenas de tarefas |
| **kNN-LM** | Exige as probabilidades internas do modelo a cada token |
| **A\*, com ou sem rede** | Não há espaço de estados com custo conhecido. Heurística aprendida também costuma perder a garantia de ótimo ([artigo](https://arxiv.org/abs/2509.22626)) |
| **Programação inteira e solvers** | Planos de até 6 subtarefas. O caminho crítico atual basta |
| **PageRank e co-mudança no mapa** | Medidos aqui, sem ganho |
| **Cache de planos por semelhança** | Pedido parecido pode exigir plano diferente. Manter o cache exato |

**A versão de "busca em árvore" que cabe no Capataz já existe:** tentar, verificar, voltar ao ponto limpo ao trocar de família e, no fim, correr dois candidatos. A corrida do terceiro degrau está desligada (`RaceAfterRung2`). Ligá-la é um experimento mais barato que construir MCTS.

### Para depois

- **Loops mais longos:** o `StuckDetector` pega A→A e A↔B, mas não A→B→C→A. Generalizar para período até 6 é simples. Porém, no levantamento de 09/12 ele nunca havia disparado.
- **Fila por tarefa mais curta:** só importa se houver fila de verdade. Hoje é FIFO com prioridade para o interativo.
- **Localização de falhas por cobertura (Ochiai):** exige coletar cobertura por teste. Só reavaliar se os reparos errarem muito de arquivo.

---

## Plano de execução

| Etapa | Entrega | Arquivos principais | Depende de |
|---|---|---|---|
| **A (feita)** | *Fast gate* nunca vazio | `TestImpact.cs`, `TaskOrchestrator.cs`, testes | Nada |
| **B** | BM25 + RRF em sombra | `Retrieval/` (novo), `JobRunner.cs`, `LeadPrompt.cs`, `CapatazOptions.cs` | Nada |
| **C** | Propensão correta no roteador | `UnifiedRouteSelector.cs` | Nada |
| **D** | Ligar as pistas de arquivo | Configuração | 30 jobs de B |
| **E** | Testes por referência | `TestImpact.cs` | A |
| **F** | Culpado da integração | `CulpritFinder.cs` (novo), `JobRunner.cs`, `RepairPrompt.cs` | Volume de planos com 3+ subtarefas |
| **G** | Testes cruzados | `RaceArbiter.cs` | Cerca de 20 corridas |

B e C podem ser feitas em paralelo, pois quase não dividem arquivos.

### Como saber se funcionou

| Etapa | Medida principal | Não pode piorar |
|---|---|---|
| A | Gates com zero testes executados: 0 | Tempo mediano por subtarefa |
| B e D | Certos no top 20; tokens e turnos do lead | Aprovação dos jobs |
| E | Falhas descobertas só na integração | Tempo do gate |
| F | Integrações reparadas na primeira tentativa | Tempo total do reparo |
| G | Vencedor confirmado em revisão manual | Custo por corrida |

Com poucas centenas de tarefas por mês, diferenças pequenas na aprovação não serão detectáveis. Por isso as medidas principais são mecânicas e aparecem em cada job.

## Confiança e lacunas

- **Alta:** filtro vazio saindo com código 0, símbolos ausentes do mapa deste repositório e propensão incoerente. São fatos do código ou reproduzidos.
- **Média:** BM25 melhor que a ordem atual. A diferença é grande, mas vem de um repositório e de mensagens de commit.
- **Baixa:** efeito dos itens 4 e 5 na aprovação final. Ninguém mediu em condição parecida.
- **Leitura dos artigos:** parte foi lida só no resumo ou por extração automática, incluindo as tabelas do SWE-Search, do AB-MCTS e do Agentic-Grep. Confira a fonte antes de citar esses números fora daqui.

### Repetir as medições

Na raiz do repositório:

```powershell
python "research_notes/Algoritmos clássicos no Capataz/medir_localizacao.py" .
```

```powershell
python "research_notes/Algoritmos clássicos no Capataz/medir_selecao_de_testes.py" .
```

Os valores mudam conforme entram commits novos.
