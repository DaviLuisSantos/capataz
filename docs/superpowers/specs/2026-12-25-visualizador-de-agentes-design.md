# Visualizador de agentes (design curto)

Situação: aprovado em 2026-12-25 e implementado. Atualizado em 28/12/2026: a órbita (C) foi removida (`ddc946eb`, junto com
`Orbit.tsx` e `FlowGraph.tsx`); a aba Equipe desenha a árvore (A) ou o fio (B), ver `panel/team/TeamGraph.tsx`.
Mockups animados: <https://claude.ai/artifact/H6JPfQeyzVog3dLRgpffyg> (A, B e C abaixo são os nomes de lá).

## Intenção
Ao mandar um pedido, ver o que o Capataz está fazendo: quem trabalha (provider e modelo), o que cada um faz agora, quem abriu quem
e quem espera quem. O desenho cresce junto com o trabalho.

## O que foi escolhido
- **A, grafo na conversa:** o visual padrão, dentro do pedido no chat.
- **C, órbita:** escolhida para a aba Equipe e depois removida; a aba usa A, com B quando não cabe.
- **B, fio de prumo:** toma o lugar de A quando não cabe.

No mockup, A e C agradaram mais; B entra pela legibilidade em painel estreito e com muitos agentes.

## Comportamento
**Na conversa (A e B)**
- Aparece no pedido assim que o primeiro agente começa, no lugar da faixa acima da caixa de mensagem (`AgentMap` em `PlanBar`).
- B entra sozinho quando as colunas do grafo não cabem na largura do painel, ou com mais de 8 partes. Um botão troca entre os dois, e a
  escolha fica guardada no navegador.
- Ao terminar, encolhe para uma linha ("7 agentes, 4 provedores, 3m31s"), que abre de novo. Pedidos antigos já nascem encolhidos.
- Se o grafo em andamento sair da tela ao rolar a conversa, a faixa de uma linha de hoje aparece acima da caixa de mensagem.
- Em painel estreito, cada linha do B mostra nome, provider e modelo, e embaixo a ação atual; o título e a barra de tempo saem.
- Com a aba Equipe aberta, o grafo da conversa encolhe para uma linha, para o mesmo desenho não aparecer duas vezes.
- Pergunta ou conversa, com um agente só, continua com a linha simples de hoje.
- As ações que a faixa já tem ("Refazer com…", espera de cota, troca de modelo) ficam no rodapé do grafo, para o agente selecionado.

**No painel**
- A árvore (`TreeGraph`) substitui o grafo de dependências da aba Equipe. O resto da aba continua. Clicar num agente mostra o
  detalhe: quem ele espera, o que libera e o botão da atividade.
- Quando a árvore não cabe na largura, ou com mais de 8 partes, a aba usa o B (`PlumbLine`), sem botão de troca.
- O botão de ampliar cobre o painel da conversa com o mesmo desenho (`panel/team/BigOrbit.tsx`, que só guardou o nome).

**Nos dois**
- Cores do tema: azul trabalhando, verde pronto, amarelo esperando ou sem cota, vermelho falhou, tracejado ainda não começou. O estado
  também aparece em sinal ou texto, nunca só na cor.
- Com "reduzir movimento" no sistema, nada anima. Cada agente é um botão, alcançável pelo teclado.

## Quem aparece
- Plano, partes, testes e revisão: os dados já chegam à interface (`agentRows`).
- **Exploradores** (os agentes que leem o repositório antes do plano): são os subagentes de fato. Hoje o servidor só avisa quando terminam
  (`scout.finished`). Falta um evento de início, `scout.started`, com id, worker e o que procura.
- Partes acrescentadas no meio do trabalho (`plan.amended`) nascem ligadas à parte que as pediu.
- Worker Claude não abre subagentes: ele roda só com `Read,Edit,Write,Glob,Grep`. Os subagentes do
  desenho são só os exploradores, ligados ao Plano.

## Metas e limites
- Meta: em até um segundo de olhar, saber quantos agentes trabalham e se algum está parado.
- Fora: arrastar bolinhas, editar o plano pelo grafo, zoom livre, rebobinar um pedido, dar a workers a permissão de abrir subagentes.
- Não pode: travar a conversa enquanto anima, nem empurrar o texto que a pessoa está lendo.

## Abordagens de construção
1. **Visuais sobre a mesma lista de agentes (escolhida, proposta minha).** `agentRows` continua a única fonte; A e B só desenham.
   SVG e HTML próprios, sem dependência nova. Custo: dois desenhos para manter (eram três antes de C sair).
2. Biblioteca de grafos (por exemplo, React Flow): traz zoom e arraste, que estão fora, e pesa num app em Preact.
3. Melhorar só a faixa atual: a mais barata, mas mantém o visual pequeno que motivou o pedido.

## Ordem de entrega
1. A e B na conversa, com os dados atuais.
2. Evento `scout.started` e exploradores no desenho.
3. C na aba Equipe (entregue e depois trocada por A e B).
