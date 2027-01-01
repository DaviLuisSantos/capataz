# Sessão contínua do agente no chat

## Situação em 28/12/2026

- Feito: retomada da sessão do agente no turno seguinte (`6181dc39`; `AnswerSessions.cs`, `DirectAnswerer.cs`, `ResumeSession`). O "aguardando aprovação" está vencido.
- Fora do escopo da entrega (código, se o dono quiser): retomada para Codex e ACP.
- Corrigido em 01/01/2027: com o processo vivo (`LiveSessions`), o turno seguinte responde na mesma sessão, então o identificador
  deixa de ser um retrato do turno anterior. Um ramo só retoma a sessão se nenhum turno posterior foi escrito nela
  (`AnswerSessions.MovedOnAsync`); senão parte do resumo em texto.
- Falta: conferência em uso real de expiração de sessão e custo do cache: não confirmado.

Data: 2026-12-19 · Status: proposta, aguardando aprovação

## Por quê

Hoje cada mensagem de uma conversa é um job novo que abre um processo novo do worker. O que o agente leu, as
ferramentas que chamou e o raciocínio do turno anterior se perdem: o turno seguinte recebe só um resumo em texto
(pedido e resposta final de cada turno, `Conversation.cs`), cortado em 60 mil caracteres ou 50 turnos. No Claude Code
a conversa é uma sessão só, e o agente lembra do que fez. O objetivo é o chat do Capataz, solto ou dentro de um
projeto, ter essa mesma memória.

## Metas

- O turno N+1 de uma conversa retoma a sessão do agente do turno N, em vez de começar do zero com um resumo.
- Funciona igual em chat solto, chat de projeto e pergunta sobre um repositório (tudo que passa pela resposta direta).
- Editar pergunta, refazer e comparar continuam funcionando: um ramo retoma a sessão como ela estava no turno de onde
  ele parte, sem ver os turnos seguintes.
- Quando a sessão não pode ser retomada, a conversa segue como hoje, com o resumo em texto. O usuário nunca vê erro por
  causa disso.

## Não-metas

- Jobs de mudança (lead, worktree, verificação): cada um roda em outra pasta e continuam como estão.
- Codex e workers ACP: seguem com o resumo em texto nesta entrega. Os tipos novos já servem para eles depois.
- Texto token a token, texto parcial após reconexão, corrigir no meio da resposta, imagens, @arquivo, percentual da
  janela de contexto. São entregas separadas.

## Antimetas

- Uma conversa falhar ou ficar muda porque a sessão sumiu, expirou ou foi feita por outro worker.
- Um ramo (editar pergunta) enxergar mensagens que vieram depois do ponto de onde ele parte.
- Renomear chave de configuração, nome de evento ou tipo gravado no log. Só campos novos, opcionais, no fim.

## Como funciona hoje (verificado no código)

- A resposta direta (`DirectAnswerer.TryAnswerAsync`) atende chat e pergunta: monta o prompt com contexto do projeto,
  `## Earlier conversation` e a mensagem (`SubtaskPrompt.Build`), e roda o worker uma vez na pasta do repositório ou em
  `<dados>/chat` ou `<dados>/workspace-files/<id>`.
- `ClaudeWorker.BuildArguments` sempre passa `--no-session-persistence` (`ClaudeWorker.cs:58`) e nunca `--resume`.
- O lead do Claude já retoma sessão com `--resume <id> --fork-session` e lê o `session_id` da linha `result`
  (`ClaudeLead.cs:47`, `LeadPrimers.cs:79-90`). É o mesmo mecanismo que este desenho usa.
- `WorkerSettings.Session` existe, mas só o Codex app-server o usa, e só no escalonador.
- `WorkerFinished` é o evento durável do fim da execução; guarda a mensagem final, tokens e custo.

## Abordagens

1. **Sessão contínua do agente (escolhida).** O turno seguinte retoma a sessão do anterior. Resolve a perda de memória
   na origem. Custo: mexe no worker, na resposta direta e no evento do fim da execução.
2. **Só ajustes de interface e de streaming.** Mais barato, melhora a sensação, mas o agente continua esquecendo o que
   fez. Não atende ao objetivo.
3. **Processo do agente vivo entre turnos.** Daria a menor latência, mas o processo não sobrevive a reinício do
   servidor, prende uma vaga de processo por conversa aberta e não combina com ramos. Descartada.

Escolha feita na conversa de 2026-12-19: a primeira.

## Desenho

### Uma sessão por turno

Cada turno respondido pelo Claude termina com um identificador de sessão próprio. O turno seguinte roda com
`--resume <id do turno anterior> --fork-session`: o CLI copia a sessão anterior, acrescenta o turno novo e devolve um
identificador novo. Assim o identificador de cada job é um retrato da conversa até aquele job, e um ramo que parte do
turno 2 retoma o retrato do turno 2, mesmo que a conversa original já esteja no turno 5.

### De onde vem a sessão a retomar

Regra única, no início da resposta direta: olha o job de `ContinuesFrom`. Retoma se, e só se:

- esse job tem uma execução de resposta direta (subtask `answer`) concluída com sucesso e com identificador de sessão;
- o worker escolhido para o turno atual é o mesmo dessa execução e sabe retomar sessão;
- a pasta de execução do turno atual é a mesma dessa execução. O CLI acha a sessão em qualquer pasta, mas o cache
  de prompt é por pasta e a sessão descreve os arquivos daquela pasta;
- a execução anterior não foi compactada pelo CLI (ver "Conversa longa");
- o modo é o mesmo (chat ou pergunta) e a lista de servidores MCP do turno é a mesma;
- em turno com repositório, o commit base é o mesmo. O mapa do repositório vai no prompt da sessão nova e ficaria
  velho depois de um commit.

(As duas últimas condições são decisão minha: sessão nova custa pouco e evita retomar com ferramentas ou código
diferentes dos que a sessão conhece.)

Quando o job anterior tem mais de uma execução de resposta (segunda tentativa em worktree, retomada do job), vale a
última concluída com sucesso, com a pasta em que ela rodou. Editar pergunta e refazer criam um job cujo
`ContinuesFrom` é o turno pai, então a regra já cobre os ramos. O Capataz usa uma conta só do Claude (não há
`CLAUDE_CONFIG_DIR` por worker), então comparar o nome do worker basta.

Só o job imediatamente anterior conta. Se ele foi respondido por outro worker, foi um job de mudança ou falhou, o
turno começa sessão nova com o resumo em texto, como hoje.

### O que vai no prompt

- Sessão nova: o prompt de hoje, sem mudança (contexto do projeto, conversa em texto, mensagem).
- Sessão retomada: só a mensagem nova. O contexto do projeto e a conversa já estão na sessão.
- Contexto do projeto alterado desde o início da sessão: o turno começa sessão nova, com o prompt completo. O
  contexto novo passa a valer daí em diante. (Decisão minha: é mais simples e mais previsível do que emendar o contexto
  no meio da sessão.) Para saber se mudou, a execução grava um hash do texto do contexto junto do identificador.

### Quando retomar falha

Se a execução retomada falha antes de o agente começar, a resposta direta roda mais uma vez, na mesma hora, com
sessão nova e o prompt completo. Dois casos contam: a saída diz que a sessão não existe (o teste que o lead já faz,
`LeadPrimers.IsMissingSession`) ou diz que a sessão é de outra conta (`This session was started with`, quando o login
do Claude mudou). Nos dois o agente nem começou, então repetir é seguro mesmo com servidores MCP. O rascunho da interface é
zerado (`answer.delta` com `Reset`), como já acontece na segunda tentativa por mudança no repositório. Qualquer outra
falha segue o tratamento de hoje, sem repetição.

A segunda tentativa em worktree compartilhado (quando a pasta mudou durante a resposta) roda em outra pasta, então
sempre começa sessão nova.

### Mudanças por arquivo

- `Workers/IWorker.cs`: `WorkerSettings` ganha `ResumeSession` (identificador a retomar) e `KeepSession` (a execução
  deve guardar a sessão); `WorkerResult` ganha `SessionId`. Uma interface pequena, `ISessionWorker`, marca o worker que
  sabe retomar. Todos no fim, opcionais.
- `Workers/ClaudeWorker.cs`: implementa `ISessionWorker`. Com `KeepSession`, não passa `--no-session-persistence`; com
  `ResumeSession`, passa `--resume <id> --fork-session`. Lê `session_id` da linha `result`. Sem essas opções, os
  argumentos ficam byte a byte como hoje (o escalonador não muda).
- `Events/TaskEvent.cs`: `WorkerFinished` ganha `SessionId`, `SessionDir`, `SessionKey`, `ResumedFrom` e
  `SessionCompacted`, opcionais. `SessionKey` é um hash só do que a regra compara além de worker e pasta: modo,
  lista de MCP, commit base e texto do contexto do projeto.
- `Jobs/AnswerSessions.cs` (novo): a regra de retomada como funções puras, testáveis sem servidor.
- `Jobs/JobState.cs`: `SubtaskState` ganha `SessionId` e `ResumedFrom`, para a web saber se o turno retomou.
- `Jobs/DirectAnswerer.cs`: aplica a regra de retomada, escolhe o prompt, grava os campos novos e faz a nova tentativa
  quando retomar falha.
- `Jobs/SubtaskPrompt.cs`: forma curta do prompt de chat e de pergunta para sessão retomada.
- `Options/ProviderOptions.cs`: `ClaudeWorker:ResumeSessions` (padrão ligado) para desligar tudo e voltar ao
  comportamento de hoje. Entra também nos rótulos de configuração dos dois idiomas, em
  `src/Capataz.Web/src/test/config-fields.json` e em `docs/jobs.md`. O schema é gerado por reflexão.
- Web: nos detalhes do turno, uma linha dizendo se a sessão foi retomada ou começou nova. Textos no catálogo, em
  português e inglês.

### Testes

Três, chamando as classes direto, sem processo real:

1. `ClaudeWorker.BuildArguments`: com retomada, tem `--resume` e `--fork-session` e não tem
   `--no-session-persistence`; sem as opções novas, a lista é a de hoje.
2. `DirectAnswerer` com worker falso: o segundo turno recebe `ResumeSession` igual ao `SessionId` do primeiro e o
   prompt curto; trocando o worker ou a pasta, recebe sessão nova e o prompt completo.
3. `DirectAnswerer` com worker falso que falha ao retomar dizendo que a sessão não existe: há segunda execução com
   sessão nova e o turno conclui. No mesmo teste, um turno anterior marcado como compactado leva a sessão nova.

## Efeitos que você deve conhecer

- **Sessões gravadas no disco.** Sem `--no-session-persistence`, as sessões do chat ficam em `~/.claude/projects/`, na
  entrada da pasta onde o turno rodou, em texto simples, com tudo que passou pelas ferramentas. A documentação do
  Claude Code diz que sessões criadas com `claude -p` ficam fora do seletor de sessões e do `claude --continue`, e só
  são retomáveis pelo identificador. Ela não diz se isso vale para os forks; não confirmei na tela.
- **Validade.** O CLI apaga sessões antigas (30 dias por padrão). Conversa retomada depois disso volta ao resumo em
  texto, sem erro.
- **Disco.** Cada turno copia a sessão anterior. Uma conversa de 20 turnos guarda 20 arquivos crescentes até a limpeza
  do CLI.
- **Conversa longa.** A sessão retomada não passa pelo corte de 60 mil caracteres. Quando ela fica grande, o CLI a
  compacta sozinho, e a compactação pode perder o que está no início, que é onde vai o contexto do projeto (a
  pesquisa mediu perda de regras a cada rodada). Por isso a execução anota quando o CLI compactou (linha
  `compact_boundary` do stream) e o turno seguinte começa sessão nova, com o prompt completo. (Decisão minha: é a
  saída mais simples entre as que a pesquisa aponta; a outra seria reenviar o contexto do projeto a cada turno por
  `--append-system-prompt`.)
- **Cache.** Na assinatura o cache de prompt dura 1 hora. Um turno retomado depois disso paga a conversa inteira sem
  cache, uma vez.
- **Custo e tokens.** Medido no CLI 2.1.340: com `--fork-session`, a linha `result` traz o custo e os tokens só
  daquela execução, não o acumulado da conversa. A soma por turno do orçamento continua certa. A documentação avisa
  que `--resume` sem fork reporta o acumulado, então o fork também evita contar em dobro.

## Conferido no CLI (2026-12-19, Claude Code 2.1.340)

Rodei o CLI à mão numa pasta temporária, com as opções da resposta direta (`--restricted`, `--tools Read,Glob,Grep`,
`--disallowedTools`):

- `claude -p --resume <id> --fork-session` funciona, lembra do turno anterior e devolve um `session_id` novo na linha
  `result`. O fork lê do cache o prefixo da sessão de origem.
- Um ramo a partir do turno 1, feito depois de a conversa já ter três turnos, só enxerga o turno 1.
- Trocar `--model` ao retomar funciona (haiku para sonnet); o cache não é reaproveitado entre modelos.
- Identificador inexistente: código de saída 1, `No conversation found with session ID: <id>` no stderr e uma linha
  `result` com `is_error: true`, `subtype: "error_during_execution"` e `num_turns: 0`.
- Custo e tokens da linha `result` de um fork são só os daquela execução.

Não conferido: `--mcp-config` na retomada (a documentação diz que deve ser repassado a cada execução, e o desenho já
repassa), a linha `compact_boundary` no stream do `-p` (só documentada), a mensagem de troca de conta (só
documentada) e a estabilidade do texto do `WorkspaceContextBuilder` entre turnos, que é verificada na implementação:
se tiver algo que muda sozinho (data, ordem), o hash é calculado sobre o texto sem essa parte.

Fontes da pesquisa: `docs/pesquisa/reports/Sessão contínua em chats de IA.md`.

## Fica para quem implementa

- Nome exato da interface e a ordem dos campos novos.
- Onde a linha de detalhe aparece na web e o texto dela.
- Como o worker falso dos testes é montado (`tests/Capataz.Tests/Support/Build.cs`).
