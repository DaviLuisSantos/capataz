# Painel Equipe: plano, dependências e time (design curto)

## Intenção
Quem pede um job precisa entender, antes e durante a execução, o que o plano faz: quantos executores entram, quem depende de
quem, o que já andou. Hoje a aba Equipe (`panel/TeamTab.tsx`) só lista cards de subtarefas e as dependências aparecem como texto.
Referência: o painel "Team workspace" do DeepSeek Harness (janela da direita).

## Metas
- Tudo no painel lateral direito, aba Equipe. Didático: cada bloco tem título e uma linha que explica o que ele mostra.
- Usa só dados que o `JobState` já tem (`plan.subtasks`, `subtasks`, `routes`, `status`). Sem mudança no backend.

## Fora de escopo
- Captain, caixa de entrada, mensagens entre agentes, edição do plano no painel (adicionar tarefa).
- Mexer em `PlanBar`, `job/Plan.tsx` ou no chat.

## Blocos (de cima para baixo)
1. **Resumo.** Quatro cartões: Progresso `n/total` com anel; Executores (`ativos/total`, quantos rodando); Em andamento e
   aguardando; Entregues. Embaixo, barra segmentada com um trecho por tarefa, colorido pelo estado.
2. **Revisão do plano** (só com o job em `planned`). Passos "Revisar plano → Executar", aviso "Os executores só começam depois
   da aprovação" e a lista de tarefas. Barra fixa no rodapé do painel: **Aprovar e executar** (`executePlan`),
   **Voltar ao chat para revisar** (foca o composer) e **Descartar plano** (`discardJob`, com confirmação dupla: o diálogo
   existente e um segundo passo). Aprovar não pergunta de novo.
   Rótulos de estado em português: pending/queued = Aguardando, running/verifying = Em andamento, succeeded = Entregue,
   failed = Falhou, skipped/cancelled = Ignorada/Cancelada. Plano ainda não executado = "Plano em revisão".

Referência da pesquisa: plugin AgentTeams do DeepSeek Harness (NanmiCoder/dsh-agent-teams), sem Captain/inbox.
3. **Dependências.** Grafo em colunas: nível = 1 + maior nível dos pré-requisitos, calculado de `dependsOn`. Setas em SVG.
   Nó: id, título, executor, estado. Legenda "Esquerda → direita: pré-requisitos liberam o que vem depois". Clicar no nó abre
   a atividade da subtarefa (comportamento atual). Passar o mouse ou focar destaca a cadeia anterior e a seguinte; clicar fixa
   a seleção e `Esc` solta. O nó selecionado mostra um detalhe: executor, pré-requisitos ainda pendentes, o que ele libera e modelo.
4. **Executores.** Árvore que dá para recolher, um item por worker do plano: nome, modelo (`routes`), estado atual (parado,
   rodando), contagem `feitas/total` e chips com os ids das tarefas dele.
5. **Progresso geral.** Lista rolável: id, título, estado, duração e custo.

Antes do plano existir: mensagem "o lead ainda está planejando". Plano de 1 tarefa: sem grafo, só a lista.

## Abordagens consideradas
- **A (escolhida):** componentes Preact novos em `panel/team/`, com a lógica de níveis e métricas em funções puras testáveis; SVG feito à mão.
- B: biblioteca de grafos (dagre, React Flow). Rejeitada: dependência pesada para um DAG pequeno, e o projeto não usa lib de gráfico.
- C: remendar o `TeamTab` atual. Rejeitada: o arquivo viraria um bloco só, difícil de testar.

## Testes
Funções puras (níveis, contagens, estado agregado) com testes em `src/Capataz.Web` (`npm test`): DAG linear, diamante, tarefa sem
dependência, dependência inexistente (ignorada). Sem teste de renderização por variação.

## A cargo de quem constrói
CSS novo em `src/css/` seguindo os tokens existentes; textos em português; verificar em 960x720 e 1440x900.
