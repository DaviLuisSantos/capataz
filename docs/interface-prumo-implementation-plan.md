# Plano de implementação: interface Prumo e sessão única

**Data:** 2026-12-16
**Base:** `main` em `96a8902`
**Mockup aprovado:** https://claude.ai/artifact/DwBUqL5vn8FEuybFQJYv7a (privado)
**Estado:** implementado, com as ressalvas de "Situação em 28/12/2026".

## Situação em 28/12/2026

Conferida por leitura do código, dos testes e do `git log`; nenhum build ou teste foi rodado nesta conferência.

Caminhos da web relativos a `src/Capataz.Web/src`. A conferência no app aberto (Anexo A, 1440 e 390 de largura) não está confirmada em nenhuma etapa.

| Etapa | Situação | Evidência |
|---|---|---|
| 0. Rede de segurança | Parcial: testes feitos, capturas não | `store.send.test.ts`, `derive.test.ts`, `attention.test.ts`; continuação com `chat: false` em `tests/Capataz.Tests/SessionFolderTests.cs`; `docs/ui/antes/` não existe |
| 1. Temas e fontes | Feita | `theme.ts` (cinco temas), `theme.test.ts`, `settings/AppearanceCard.tsx`, `@fontsource` no `package.json`, `DesktopTheme.cs`; `821a7bf2` |
| 2. Lista e casca | Feita | `sessionList.ts` e teste, `Sidebar.tsx`, `sidebar/`, `Rail.tsx`, Ctrl B e Ctrl . em `App.tsx`; `e0b9c1ce` |
| 3. Fio e caixa de texto | Feita | `threadRows.ts` (no lugar de `thread.ts`), `job/Thread.tsx`, `modes.ts`, com testes; "Sem plano" envia `question: false` |
| 4. Sessão única | Feita | `detachRepo` em `JobRequestValidator.cs` e na web; MCPs em pergunta (`DirectAnswerer.cs`); trava em `SubtaskPrompt.cs`; `SessionFolderTests` |
| 5. Painel da direita | Feita | `SidePanel.tsx`, `panel/`, `diffNotes.ts`, `job/InlineDiff.tsx`; `10346958` |
| 6. Documentos e anexos | Feita; citação com número de linha não confirmada | `job/MessageActions.tsx`, `panel/DocTab.tsx`, anexos no `Composer.tsx`, arquivo citado em `job/Answer.tsx`, frases prontas no `WorkspaceHub.tsx`; `dd1be332` |
| 7. Uso, projetos e celular | Feita com desvio; imagens de `docs/ui` só em parte | não há `GET /stats/quota-history`: a comparação vem em `normalPercent` do `GET /usage` (`Budget/QuotaHistory.cs`); abas em `Stats.tsx`, `ProjectsPage.tsx`, `css/responsive.css`; só `sessao-pt.png` e `sessao-en.png` são posteriores ao redesenho |
| 8. Pesquisa na internet | Feita | `ClaudeWorker:AllowWebSearch` (padrão desligado), botão no `Composer.tsx`, `ClaudeWorker.cs` só em leitura; `7be91834`, `4e70160c` |

## 1. O que muda para quem usa

1. O Capataz ganha a direção visual Prumo, com temas feitos de seis cores e fonte à escolha.
2. A lista de sessões é organizada por estado (Sua vez, Rodando, Recentes) ou por projeto, e recolhe em uma faixa de ícones.
3. A sessão vira um fio de linhas curtas, com uma caixa de destaque só quando a decisão é sua.
4. Chat e Code deixam de ser tipos de sessão. Há uma sessão só, com pasta opcional, e cada mensagem conversa ou altera.

### Regras que valem em todas as etapas

1. **Nada some.** O Anexo A lista os 46 recursos de hoje e onde cada um fica. Uma etapa só termina quando os recursos dela foram conferidos no app aberto.
2. **Só o merge mexe na branch do usuário.** Worktrees, branches de integração e `git merge --no-ff` continuam como estão.
3. **Contrato HTTP aditivo.** A CLI, o Desktop e os pedidos já gravados continuam funcionando. `chat` e `defaultMode` não são removidos.
4. **Âmbar e fita só quando é a vez do usuário.** Se aparecer em outro lugar, é erro.
5. **Lógica em arquivos puros.** O vitest do projeto roda em `node`, sem DOM. Agrupamento, tema, fio e modos ficam em `.ts` testáveis; os `.tsx` só desenham.
6. **Segurança mantida.** Markdown passa por `markdownHtml()`, arquivos do projeto têm proteção contra caminho fora da pasta, e `Headers` e `Env` dos MCPs nunca chegam à tela.

### Fora do escopo

- Colaboração entre usuários, RAG e mudança de formato da configuração.
- Refazer a tela de Configurações. Ela acabou de ser redesenhada e só recebe o tema novo e o cartão de aparência.
- Trocar Preact, Vite ou o modo como o servidor entrega a interface.

## 2. O que a leitura do código mostrou

| Achado | Onde | Consequência |
|---|---|---|
| O roteador já decide por mensagem entre responder, planejar e alterar, em sessões com repositório | `RuleAdvisor.PickExit`, `RuleRouter.Decide`, `JobService.PrepareAsync` | A sessão única não precisa de um classificador novo |
| O tipo é herdado só quando o pedido não diz nada: `request.Chat ?? previous.Chat` | `JobService.cs`, perto da linha 362 | Conversa que já tem pasta vira código enviando `chat: false`; falta um teste que prove isso |
| A pasta de uma continuação vem sempre do pedido anterior, mesmo vazia: `previous?.RepoPath ?? request.RepoPath` | `JobService.cs`, perto da linha 371 | Dar pasta a uma conversa solta exige mudança pequena no servidor |
| A web reenvia `chat: true` em toda continuação de chat | `store.ts`, `sendPrompt` | É o que hoje prende a sessão em Chat |
| MCPs só são ligados quando `job.Chat` | `DirectAnswerer.TryAnswerAsync` | Sem ajuste, perguntas em pasta perderiam os MCPs que o Chat tem hoje |
| Chat responde lendo a pasta do usuário, sem conferir o commit nem se algo mudou; pergunta confere os dois | `DirectAnswerer.TryAnswerAsync` | Em sessão com pasta, conversar deve usar o caminho de pergunta: ele enxerga a branch da sessão |
| As leituras de cota já são gravadas, no stream `quota` | `QuotaLog.cs` | **Corrige o mockup**, que dizia faltar guardar histórico. Falta expor e comparar |
| A leitura de cota só é gravada quando o roteador a usa | `RouteSignalsProvider.cs` | O histórico tem buracos; a comparação precisa dizer quando não há dados suficientes |
| O tema é salvo na abertura mesmo sem escolha | `store.ts`, `capataz.theme` | `slate` salvo não prova preferência; ver etapa 1 |
| O Desktop conhece só três temas pelo nome | `DesktopTheme.cs` | Tema personalizado precisa mandar as cores da moldura |
| O Desktop captura todo arquivo solto na janela como pasta nova | `desktop.ts` | Anexar arrastando precisa distinguir arquivo de pasta |
| Workers rodam sem rede: `WebFetch` e `WebSearch` negados | `ClaudeWorker.DeniedTools` | Pesquisa na internet é decisão de segurança, não só botão |

Validação da base hoje: `npm run typecheck` passa e `npm test` passa com 196 testes em 12 arquivos. Os testes .NET não foram rodados para este plano.

## 3. Etapas

Cada etapa é entregável sozinha e deixa o app utilizável. Toda etapa termina com:

- `npm run typecheck`, `npm test` e `npm run build` em `src/Capataz.Web`. O build regrava `src/Capataz.Server/wwwroot`, que é versionado.
- Quando tocar em C#: `dotnet test Capataz.sln --blame-hang-timeout 90s --blame-hang-dump-type none`.
- App aberto em 1440 e 390 de largura, nos temas Prumo e Cal, e os itens do Anexo A daquela etapa conferidos.

### Etapa 0: rede de segurança

**Objetivo:** saber se algo quebrou antes de mexer na aparência.

- Registrar, com o app atual, uma captura de cada tela e de cada final possível de um pedido. Guardar em `docs/ui/antes/`.
- Completar testes do que será movido:
  - `store.send.test.ts`: corpo enviado em cada combinação de modo, plano e executor, incluindo corrida, teste de reprodução e continuação após falha.
  - `derive.ts` e `attentionOf`: estado de atenção para cada final de pedido.
- `ChatTests.cs`: continuar um chat com pasta enviando `chat: false` e confirmar que altera em branch separada.

**Pronto quando:** os testes novos passam sem mudança de produção. Se o do `ChatTests` falhar, a causa entra na etapa 4.

### Etapa 1: temas e fontes

**Objetivo:** trocar a aparência sem mexer em nenhuma tela.

**Arquivos:** novo `theme.ts` e `theme.test.ts`; `styles.css`, `store.ts`, `settings/AppearanceCard.tsx`, `settings/base.css`, `main.tsx`, `package.json`; `Capataz.Desktop/DesktopTheme.cs` e `MainForm.cs`.

1. `deriveTheme({ fundo, texto, vez, rodando, passou, falhou })` devolve todas as variáveis CSS, incluindo as `--hl-*` do código. Função pura, com correção de contraste.
2. Cinco temas prontos: Prumo, Cal, Planta, Slate e Dracula. O `light` de hoje vira Cal.
3. Manter os nomes atuais (`--bg`, `--fg`, `--purple`…) como apelidos dos novos. São 481 usos de `var(--…)` em `styles.css`; trocar todos de uma vez só aumentaria o risco. Os apelidos saem tela por tela nas etapas 2, 3 e 5.
4. Trocar as cores fixas que restam fora dos blocos de tema por variáveis.
5. Fontes Barlow Condensed, IBM Plex Sans e IBM Plex Mono por `@fontsource`, só os pesos e alfabetos usados. Inter e JetBrains Mono continuam como opção.
6. Cartão Aparência: tema, fonte, tamanho, espaçamento, e importar ou copiar o tema em JSON. O JSON aceita só as seis cores e um nome; qualquer outro campo é recusado.
7. Migração: nova chave `capataz.appearance`. Quem tem `dracula` ou `light` mantém o equivalente. Quem tem `slate` vai para Prumo, porque era o padrão salvo sem escolha.
8. Desktop: a mensagem `theme` passa a levar também as cores da moldura. Sem elas, vale o nome, como hoje. Validar que são cores `#rrggbb`.

**Testes:** contraste de 4,5:1 para texto e 3:1 para ícones e estados, nos cinco temas; JSON inválido; migração dos três valores antigos.

**Pronto quando:** trocar de tema muda o app inteiro, inclusive diff, código e moldura da janela, e nenhuma tela mudou de estrutura.

### Etapa 2: lista de sessões, faixa de ícones e casca

**Objetivo:** encontrar a sessão que precisa de você sem varrer a tela.

**Arquivos:** novo `sessionList.ts` e teste; `Sidebar.tsx` (dividir em lista, linha, rodapé e Sistema), `TabBar.tsx`, `App.tsx`, `store.ts`, `Quotas.tsx`, `styles.css`.

1. `sessionList.ts` agrupa em Fixadas, Sua vez, Rodando e Recentes, e escreve o motivo curto de cada linha (plano, merge, falhou). Reaproveita `attentionOf` e `attentionThreads`.
2. Alternar entre "por estado" e "por projeto". Por projeto mantém workspaces, sessões soltas, grupos e arrastar.
3. Uma linha por sessão. Segunda linha e hora ao passar o mouse, ao focar pelo teclado, ou sempre, se ligado no Sistema.
4. Filtro atrás de um botão. A busca por título e por texto do pedido vale nas duas visões.
5. Rodapé com ícones, anéis de cota, e o painel Sistema com saúde, tema, notificações e detalhes na lista.
6. Recolhida (Ctrl B): hoje a lista some; passa a ser a faixa de 56 px com Nova sessão, estados com contagem, telas e cotas. Arrastar a borda continua recolhendo.
7. Só a conversa (Ctrl .): esconde lista e abas. `Esc` volta, depois de fechar diálogos e painel ampliado. Entra também na paleta.

**Não perder:** menu da sessão, `Shift` ou `Ctrl` + clique para abrir ao lado, Alt N, Alt 1 a 6, editor de comandos do projeto, largura ajustável.

**Testes:** uma sessão nunca aparece em dois grupos; arquivadas não aparecem; filtro nas duas visões.

**Pronto quando:** tudo o que a lista faz hoje é alcançável na nova, também só pelo teclado.

### Etapa 3: fio, caixa final e caixa de texto

**Objetivo:** ler uma sessão longa sem abrir cartões.

**Arquivos:** novo `thread.ts` e teste, novo `modes.ts` e teste; `Job.tsx` (dividir), `Timeline.tsx`, `PlanBar.tsx`, `Composer.tsx`, `Pane.tsx`, `commands.ts`, `styles.css`.

1. `thread.ts` transforma `JobState` e atividade em linhas do fio: decisão, plano, subtarefas, trocas de executor, integração, testes, revisão, corrida e reprodução. Cada linha abre os dados que o cartão mostra hoje.
2. Erro começa aberto só quando decide o resultado. Essa regra já existe em `Timeline.tsx` (`decisiveRow`).
3. Caixa final com fita para os finais que esperam o usuário. Os finais que não esperam nada usam a mesma caixa, sem fita.
4. A barra do plano vira a barra de etapas acima da caixa de texto: plano, subtarefas, integração, verificação e revisão. Mantém a lista e o salto para a subtarefa.
5. `modes.ts` junta Modo e Plano em uma lista e traduz cada opção para o corpo de hoje:

| Opção | Enviado hoje por | Corpo |
|---|---|---|
| Auto | Auto + Auto | nada |
| Só conversar | Só leitura | `question: true` |
| Alterar | Alterar + Auto | `question: false` |
| Só planejar | Só plano | `planOnly: true, skipPlan: false` |
| Planejar e executar | Com plano | `skipPlan: false` |
| Sem plano | Alterar + Direto | `question: false, skipPlan: true, escalateOnFailure: true` |

Comandos como `/sem-plano` e `/pergunta` mudam a mesma opção.

**Uma combinação de hoje não cabe na lista:** Alterar + Direto. Ela envia `question: false` junto com `skipPlan: true`, e por isso nunca vira resposta; "Sem plano" sozinho ainda pode ser tratado como pergunta pelo roteador. Proposta: "Sem plano" passa a enviar também `question: false`, já que quem escolhe isso quer execução. É a única mudança de comportamento desta etapa e precisa de teste próprio. Alterar com Só plano ou Com plano já equivale às opções da tabela.

**Testes:** tabela de modos comparada com os corpos registrados na etapa 0; um fio para cada final possível.

**Risco:** é a etapa com mais funções em um arquivo só (`Job.tsx`, 975 linhas). Fazer em dois pull requests: primeiro dividir sem mudar a tela, depois trocar o desenho.

**Pronto quando:** os corpos enviados são idênticos aos de antes, salvo a exceção acima, e cada final da etapa 0 foi reaberto no desenho novo.

### Etapa 4: sessão única

**Objetivo:** conversar e alterar na mesma sessão, com ou sem pasta.

**Servidor** (`JobService.cs`, `DirectAnswerer.cs`, `SubtaskPrompt.cs`):

1. Continuação com `repoPath` preenchido pode definir ou trocar a pasta quando não há trabalho pendente na sessão, ou seja, quando `CarriedBranch(previous)` é nulo ou a entrega já foi integrada ou descartada. Caso contrário, erro claro: terminar ou descartar antes, ou abrir outra sessão. Nem a web nem a CLI enviam `repoPath` em continuações hoje.
2. Ao trocar de pasta, commit base, comando de teste e comando de build vêm da pasta nova, nunca da anterior.
3. Tirar a pasta precisa de um sinal próprio, porque `repoPath` nulo hoje significa "herdar". Campo novo opcional `detachRepo`, com a mesma trava do item 1.
4. Resolver MCPs também para perguntas, não só para chat. Workers que alteram arquivos continuam sem MCP nesta etapa.
5. Pergunta em sessão com pasta recebe instrução para dizer que nada foi alterado quando o pedido for de mudança e a trava estiver ligada.

**Web** (`store.ts`, `Composer.tsx`, `Pane.tsx`, `Job.tsx`, `WorkspaceHub.tsx`, `WorkspaceCreateModal.tsx`, `commands.ts`):

6. Um botão Nova sessão. Herda a pasta da sessão aberta, com troca e "Sem pasta" ao lado.
7. O que enviar:

| Situação | Corpo |
|---|---|
| Sem pasta | `chat: true` |
| Com pasta, trava ligada | `chat: false, question: true` |
| Com pasta, outros modos | `chat: false` mais a tabela da etapa 3 |

8. Pasta visível no topo da sessão, com escolher, trocar e tirar. Se houver trabalho pendente, o controle explica por que está travado.
9. `defaultMode: chat` de um projeto passa a significar "começa com Só conversar ligado". O campo continua no banco e na API; muda só o nome na tela.
10. **Conversas antigas abrem com a trava ligada.** Elas nunca alteraram arquivos, e uma atualização não pode mudar isso sem um clique do usuário.

**Testes novos no servidor:** conversa solta que ganha pasta e altera; troca de pasta recusada com branch pendente; comandos da pasta nova; tirar a pasta; MCP em pergunta; trava ligada com pedido de mudança deixa HEAD e `git status` iguais. `ChatTests` existentes passam sem edição.

**Risco principal:** em Auto, uma mensagem ambígua pode virar alteração. O dano é limitado, porque a mudança fica em branch separada, mas custa cota. O fio mostra a decisão na primeira linha e a trava fica a um clique.

**Pronto quando:** o caminho completo funciona em uma sessão: perguntar sem pasta, escolher a pasta, perguntar sobre o código, pedir a mudança e fazer o merge.

### Etapa 5: painel da direita e diff

**Objetivo:** um lugar só para tudo o que hoje abre em gaveta ou janela.

**Arquivos:** novo `SidePanel.tsx`; `Pane.tsx`, `DiffView.tsx`, `ProjectContextDrawer.tsx`, `Timeline.tsx`, `store.ts`, `styles.css`.

1. Abas Diff, Atividade, Decisões e Contexto. Reaproveita a largura ajustável de `inspectorWidth`.
2. Diff na aba, com "Tela cheia" abrindo o tamanho de hoje. Mantém unificado, lado a lado, filtro, copiar, pedir ajuste e merge.
3. Comentar uma linha do diff: junta arquivo, linha e texto em um pedido de ajuste que o usuário revisa antes de enviar. Não muda o servidor.
4. Aba Equipe: agentes do pedido lado a lado, a partir das subtarefas que já chegam. Subagentes internos de um executor ficam fora, porque hoje não há evento que os informe.

5. Em "Só a conversa", sem painel, as alterações aparecem dentro do fio, com os arquivos e os trechos mudados.

**Pronto quando:** nenhum conteúdo das gavetas e janelas atuais ficou sem aba, inclusive com seis painéis abertos.

### Etapa 6: documentos, anexos e ações por mensagem

Implementa a Fase 4 de `docs/projects-chat-ux-implementation-plan.md`, que continua valendo no detalhe. Não encontrei nenhum item dela no código. Muda o seguinte:

1. Valem em toda sessão, não só em Chat.
2. **Documento editável** em vez do painel só de leitura. Com projeto, grava em `workspace-files`; falta criar a edição de arquivo já enviado, com aviso se ele mudou enquanto estava aberto. Sem projeto, oferece baixar ou salvar em um projeto.
3. "Implementar aqui" continua a mesma sessão com o documento no pedido. "Em nova sessão" leva só o documento e começa em Só planejar.
4. **Anexos:** no Desktop, pasta solta na janela continua abrindo projeto e arquivo solto na caixa de texto vira anexo. O servidor não recebe anexo: o texto entra no pedido, com limite visível.
5. Trecho de código na resposta com arquivo e linha, quando a resposta os citar.
6. Frases prontas por projeto ficam por último, porque exigem migração do banco.

Pode ser dividida em três entregas: ações por mensagem e anexos; documento; frases prontas e exportar.

### Etapa 7: uso, projetos e celular

1. **Comparação da cota:** novo `GET /stats/quota-history`, só leitura, sobre os eventos `quota.read`. Compara com o mesmo ponto da janela nas últimas quatro semanas.
2. Com menos de duas semanas ou leituras espaçadas demais, a tela diz que ainda não há base e não desenha a marca.
3. Estatísticas com as abas "Cotas agora" e do mês. O conteúdo do mês é o de hoje.
4. Página com todos os projetos. Sessões dentro do projeto agrupadas por `sessionList.ts`.
5. Celular: lista em gaveta, um painel por vez, painel da direita em tela cheia, botões de decisão ao alcance.
6. Remover os apelidos de cor e o CSS sem uso. Atualizar `README.md`, as imagens de `docs/ui` e os planos antigos substituídos.

### Etapa 8: pesquisa na internet (opcional)

Separada porque muda a segurança do produto. Um executor que lê o repositório e também acessa a internet pode ser induzido por uma página a enviar código para fora.

- Liberar só `WebSearch`, só no Claude, só em mensagens que conversam. `WebFetch` continua negado, por permitir endereços arbitrários.
- Desligada por padrão, com opção em Configurações e botão por mensagem.
- Nunca em mensagem que altera arquivos.
- A resposta mostra as fontes.

## 4. Ordem e dependências

| Etapa | Depende de | Toca no servidor | Risco |
|---|---|---|---|
| 0. Rede de segurança | nada | só testes | baixo |
| 1. Temas e fontes | 0 | só Desktop | baixo |
| 2. Lista e casca | 1 | não | médio |
| 3. Fio e caixa de texto | 1 | não | alto |
| 4. Sessão única | 0; web depende da 3 | sim | alto |
| 5. Painel da direita | 3 | não | médio |
| 6. Documentos e anexos | 4 e 5 | sim | médio |
| 7. Uso, projetos e celular | 2 e 5 | sim | baixo |
| 8. Internet | 4 | sim | segurança |

As etapas 2 e 3 e o servidor da 4 podem andar em paralelo depois da 1, em branches separadas. Duas áreas vão conflitar: `styles.css`, que deve ser dividido por tela no início da 2, e `wwwroot`, que se resolve rodando o build de novo, nunca editando à mão.

**Como voltar atrás:** cada etapa é um merge próprio e pode ser revertida. Não há migração de banco antes do fim da etapa 6. Não mantemos a interface antiga em paralelo, porque cada ajuste teria de ser feito duas vezes.

## 5. Decisões já assumidas neste plano

Podem ser mudadas antes da etapa indicada.

| Decisão | Motivo | Etapa |
|---|---|---|
| Prumo vira o tema padrão, e quem está em Slate muda junto | Slate era salvo sem escolha; voltar custa um clique | 1 |
| Conversas antigas abrem em Só conversar | Atualizar não pode dar poder novo a uma sessão antiga | 4 |
| Trocar de pasta só sem trabalho pendente | Evita perder de vista uma branch não integrada | 4 |
| Internet fica para o fim e desligada | Risco de vazar código | 8 |

## Anexo A: contrato do que existe hoje

"Igual" mantém a função e o lugar. "Muda" mantém a função com outro desenho. "Junta" une dois controles. "Novo" não existe hoje.

### Lista de sessões

| Hoje | Como fica | Tipo | Etapa |
|---|---|---|---|
| Atenção: Rodando, Ação e Merge | Grupos “Sua vez” e “Rodando” da própria lista; à direita, o que falta: plano, merge, falhou | Junta | 2 |
| Segunda linha e hora em cada sessão | Ao passar o mouse, ou sempre, com “Detalhes na lista” ligado no Sistema | Muda | 2 |
| Filtro de projetos e sessões | Botão de filtro ao lado de “Por projeto”; abre o campo | Muda | 2 |
| Projetos, com isolado, contagem e nova sessão | Lista “por projeto” | Igual | 2 |
| Sessões soltas, grupos, engrenagem de comandos | Lista “por projeto”, com os mesmos botões ao passar o mouse | Igual | 2 |
| Menu da sessão: abrir ao lado, renomear, fixar, mover, separar, arquivar | Mesmo menu | Igual | 2 |
| Arrastar a sessão para um projeto ou grupo | Continua; o mockup não mostra o arraste | Igual | 2 |
| Anéis de cota: Claude, Codex, Gemini e 3P do Antigravity, dinheiro | Mesmos anéis duplos (fora a semana, dentro as 5 horas), agora em “livre” e com o traço do seu normal | Muda | 2 |
| Saúde do servidor, tema e sino | Bolinha no canto de baixo; abre o Sistema | Muda | 2 |
| Quadro, Estatísticas, Configurações | Mesmo lugar, em ícones com o nome ao passar o mouse | Muda | 2 |

### Abas e painéis

| Hoje | Como fica | Tipo | Etapa |
|---|---|---|---|
| Abas com estado, fechar e nova | Mesmo lugar | Igual | 2 |
| Foco, Split, Spotlight e Grid, até seis painéis | Mesmos quatro botões | Igual | 2 |
| Destacar, ampliar e fechar painel; Alt 1 a 6; Ctrl B | Iguais | Igual | 2 |
| Mudar a largura da lista, dos painéis e das gavetas | Continua; no mockup as larguras são fixas | Igual | 2 |
| Cotas e orçamento no topo | Botão “US$ no mês”, com os mesmos números | Igual | 2 |

### Conversa

| Hoje | Como fica | Tipo | Etapa |
|---|---|---|---|
| Pílula de decisão com “Por que?” | Primeira linha do fio; abre motivo, quem decidiu, quem ficou de fora, caminho e assessor | Muda | 3 |
| Etapas: plano, subtarefas, integração, verificação, revisão | Barra acima da caixa de texto | Junta | 3 |
| Barra do plano com a lista de subtarefas | A mesma barra; abre a lista e leva à subtarefa | Junta | 3 |
| Cartões de subtarefa, integração, testes, revisão, corrida e reprodução | Uma linha do fio para cada, com os mesmos dados ao abrir | Muda | 3 |
| Cartão final e seus botões | Caixa com fita, com os mesmos botões | Muda | 3 |
| Cada final possível: parcial, sem verificação, interrompido, falhas… | Prancha “Todo estado de um pedido” | Igual | 3 |
| Trocas de executor e failover | Linha no fio, onde aconteceu | Muda | 3 |
| Chat sem projeto e sem pasta | Sessão com “Sem pasta” escolhido | Igual | 4 |
| Resposta de chat: copiar, detalhes, custo | Embaixo da resposta | Igual | 3 |

### Caixa de texto

| Hoje | Como fica | Tipo | Etapa |
|---|---|---|---|
| Projeto e Chat ou Code | Só a pasta, que é opcional. Conversar ou alterar é decidido a cada mensagem, como o roteador já faz hoje em sessões de código | Junta | 4 |
| Modo e Plano, em duas listas | Uma lista só, com as mesmas seis combinações; “Só leitura” passa a se chamar “Só conversar” | Junta | 3 |
| MCPs no chat | Aba Contexto, com liga e desliga por sessão | Muda | 5 |
| Executor, com pago e indisponível | Igual | Igual | 3 |
| Opções: corrida, teste de reprodução, modelo, esforço | Igual | Igual | 3 |
| Comandos com / | Os mesmos 14; sem pasta, só os que valem lá | Igual | 3 e 4 |
| Fila de envio, com editar e cancelar | Igual | Igual | 3 |
| Avisos: base atrasada, alterações sem commit, sem testes | Acima da caixa, com o botão que resolve | Igual | 3 |
| Linha de pedidos, custo, tokens e tempo | Embaixo da caixa | Igual | 3 |

### Painel da direita

| Hoje | Como fica | Tipo | Etapa |
|---|---|---|---|
| Diff: unificado, lado a lado, filtro, copiar, pedir ajuste, merge | Aba Diff; “Tela cheia” abre o tamanho de hoje | Muda | 5 |
| Atividade e Console, resumo, filtros e copiar | Aba Atividade | Muda | 5 |
| Gaveta de decisões, com custo por papel | Aba Decisões | Igual | 5 |
| Gaveta de contexto: instruções, conhecimento, MCPs | Aba Contexto | Igual | 5 |

### Outras telas

| Hoje | Como fica | Tipo | Etapa |
|---|---|---|---|
| Quadro com quatro colunas | Igual | Igual | 2 |
| Estatísticas do mês, rotas, assessor, orçamento | Aba do mês | Igual | 7 |
| Cotas dentro de Estatísticas | Aba “Cotas agora”, com a comparação | Muda | 7 |
| Projeto: instruções, conhecimento, configurações, sessões | As mesmas quatro abas | Igual | 7 |
| Novo projeto e escolher pasta | Mesmos campos | Igual | 4 |
| Configurações: 10 seções, alteradas, pendentes, salvar e aplicar | As mesmas, com os nomes de hoje | Igual | 1 |
| Editores de lista: perfis, complexidade, preferência, agentes próprios, webhooks | Na mesma seção; o mockup só mostra a entrada | Igual | 1 |
| Opções avançadas e avisos: somente leitura, base com problema, porta mudou | Continuam; o mockup só conta quantas são | Igual | 1 |
| Paleta Ctrl K | Igual | Igual | 2 |

### Novo

| O que entra | Etapa |
|---|---|
| Comparação da cota com a média de 4 semanas. As leituras já são gravadas; falta expor e comparar | 7 |
| A mesma sessão passa de conversa para código. Hoje o tipo é fixado na primeira mensagem e as seguintes herdam | 4 |
| Escolher, trocar ou tirar a pasta de uma conversa já começada | 4 |
| Anexar arquivo na mensagem, refazer a resposta, editar a pergunta, guardar no projeto. Já está no seu plano de chat (Fase 4) | 6 |
| Pesquisar na internet. Hoje os workers rodam com a pesquisa bloqueada | 8 |
| Documento editável ao lado da conversa, implementado ali mesmo ou em uma sessão nova | 6 |
| Lista recolhida em uma faixa de ícones | 2 |
| Só a conversa (Ctrl .): esconde lista e abas e mostra o código dentro da conversa | 2 e 5 |
| Trecho de código com arquivo e linha na resposta de chat | 6 |
| Página com todos os projetos | 7 |
| Equipe: agentes lado a lado. Subagentes dentro de um agente dependem de o executor informar | 5 |
| Temas feitos de seis cores, fontes, tamanho e espaçamento à escolha | 1 |
| Comentar uma linha do diff | 5 |
