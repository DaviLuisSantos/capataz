# Pesquisa UI e UX de logs no chat (Alethe, DeepSeek Harness e Claude Code)

Data: 15/12/2026  
Escopo: Pesquisa comparativa de UI/UX para logs de execução em chats de agentes de código (**Alethe**, **DeepSeek Harness**, **Claude Code** e padrões complementares de **Cline**, **OpenCode** e **`agenttail`**) cruzada com a arquitetura atual do Capataz ([`src/Capataz.Web`](../src/Capataz.Web) e [`src/Capataz.Core`](../src/Capataz.Core)).

---

## Resumo Executivo

Os melhores harnesses e interfaces de agentes de código não renderizam a execução como uma caixa de console linear com texto plano. Eles tratam a área de atividade dentro do chat como uma **timeline estruturada de nós tipados** com **divulgação progressiva (*progressive disclosure*)**:

1. **Separam o fluxo humano/semântico do console bruto:** chamadas de ferramenta, raciocínio, comandos de terminal e edições de arquivo viram cartões ou linhas tipadas — nunca JSONL cru ou linhas soltas de stdout misturadas no mesmo bloco.
2. **Agrupam e comprimem ruído automaticamente:** sequências de leitura/busca são condensadas em uma linha (ex.: *`Read file ×2`* ou *`Explorou 6 arquivos`*), operações concluídas com sucesso colapsam para um resumo de 1 linha com métricas de impacto (`+12 -4`, duração, status), e falhas permanecem abertas em destaque (*sticky error*).
3. **Preservam um escape para inspeção técnica:** o usuário pode expandir um card específico ou alternar para um modo de transcript completo / console bruto sob demanda (ex.: *Switch to chat* no Alethe ou `Ctrl+O` no Claude Code).

No **Capataz**, a causa de o log parecer "uma janela/console com texto simples" é estrutural: [`TaskOrchestrator.cs`](../src/Capataz.Core/Orchestration/TaskOrchestrator.cs#L205-L229) e [`JobRunner.cs`](../src/Capataz.Core/Jobs/JobRunner.cs#L698-L723) já parseiam tool calls para `WorkerActivity`, mas o frontend ([`store.ts`](../src/Capataz.Web/src/store.ts#L362-L383)) **descarta o histórico dessas atividades** (sobrescrevendo apenas a atividade atual e limpando ao final) enquanto **despeja toda linha de stdout cru (`worker.output`)** no mesmo array plano `log` renderizado por [`LiveLog`](../src/Capataz.Web/src/Job.tsx#L78-L148).

---

## 1. Como os projetos de referência constroem UI e UX de logs

### 1.1 DeepSeek Harness (`deepseek-ai/deepseek-harness` / `dsh`)

O DSH adota uma arquitetura modular baseada no meta-framework **Cordis**, separando completamente o runtime de sessão da camada de apresentação web:

* **Log de sessão *event-sourced* (`@deepseek-ai/dsh-session`):**
  * O histórico não é um array de strings, mas um log *append-only* de eventos tipados (`SessionEvent`) com numeração sequencial estrita (`turn/start`, chunks de raciocínio, chamadas de ferramenta, resultados, entradas do usuário).
  * As mensagens e a UI da conversa são derivadas dinamicamente (`deriveMessages()`) a partir desse mesmo log, garantindo replay e reconstrução fiéis após recarregamentos.
* **Despacho de nós na conversa (`@deepseek-ai/dsh-client-ui-conversation`):**
  * A camada de conversa consome os eventos e despacha cada item ordenado através de chaves sob `conversation.chat.node`, separando visualmente o stream de raciocínio (*thinking*), texto da resposta e execuções de ferramentas.
* **Árvore de Tool Cards polimórfica (`@deepseek-ai/dsh-client-ui-tool`):**
  * Ferramentas são renderizadas como **cards interativos** representando uma árvore de chamada raiz (*root call*) com **subchamadas aninhadas** (*subcalls*).
  * Cada ferramenta registra sua visualização atômica no slot `tool.call.toolview`, com fallback automático para um card genérico quando uma ferramenta não tem view própria.
  * Execuções compostas (ex.: `run_code` / `cua_run_code`) exibem descrição humana antes de começar e, durante a execução, atualizam contadores agregados de subchamadas com ícones e títulos curtos (ex.: *"Read file ×2"*, *"Run command"*, *"Computer use"*).
  * O runtime mantém autoridade sobre pareamento chamada/resultado e estados de ciclo de vida (`running`, `successful`, `failed`, `interrupted`), preservando contratos de âncora no DOM (`data-chat-anchor-key="call:<id>"`, `data-chat-call-id`) para paginação e seleção.
* **Ecossistema complementar (`agenttail` / exportação):**
  * Utilitários como `dsh-session-log-export` convertem trajetórias em Markdown estruturado ou `.zip`; ferramentas como o `agenttail` acompanham o JSONL/SQLite em tempo real separando árvore de arquivos, edições ao vivo, output de build/testes e stream de raciocínio.

### 1.2 Claude Code (CLI/TUI + Extensão VS Code / Desktop App)

O Claude Code aplica **divulgação progressiva em dois níveis** para evitar que dezenas de chamadas de `Read`, `Grep`, `Edit` e `Bash` soterrarem a conversa:

* **Arquitetura reativa no terminal (React + Ink):**
  * A TUI usa componentes funcionais (`ToolUse`, `ToolResult`, `ToolGroup`, spinners, wrappers de markdown) renderizados sobre eventos assíncronos de streaming (`BetaRawMessageStreamEvent`).
* **Resumo compacto de 1 linha com métricas de impacto:**
  * Ao finalizar, cada ferramenta colapsa para uma linha semântica com verbo, alvo e métrica:
    * **`Edit` / `Write`:** exibe diff stats (`+N -M`, ex.: `+12 -4`);
    * **`Read` / `Grep`:** exibe quantidade de linhas ou arquivos lidos/encontrados (`+45 lines`);
    * **`Bash`:** exibe comando resumido e status/tamanho da saída;
    * **`Task` (subagente):** exibe progresso e tempo decorrido.
* **Dois níveis de colapso ("Chain fold" + "Per-tool"):**
  * **Visão normal:** cadeias consecutivas de pensamento e ferramentas ficam comprimidas (ex.: *"Edited 5 files +27 -23, ran 2 bash commands"* ou *"Called slack 3 times"*). Quando um passo é longo/verboso e termina com sucesso, ele **auto-colapsa** para devolver foco à síntese da resposta.
  * **Transcript Viewer (`Ctrl+O`):** alterna para o modo expandido expondo timestamps, identificadores de modelo, inputs/outputs completos e navegação rápida entre turnos (`{` / `}` em tela cheia).
* **Sticky Error e Diffs integrados:**
  * Se uma ferramenta retorna código de saída diferente de zero ou falha de validação, o bloco **expande automaticamente** com destaque visual de erro.
  * Nas superfícies gráficas (VS Code / Desktop), alterações de `Edit` e `Bash` são mapeadas por arquivo para **diffs inline ou lado a lado** com contadores `+N / -M`.

### 1.3 Alethe (`Kc1t/alethe-agents`)

Construído em **Tauri + Vite + TypeScript**, o Alethe resolve a tensão entre quem precisa de terminal real e quem quer um chat legível para múltiplos agentes (Claude Code, Codex, Copilot, OpenCode):

* **Dual-Mode ("Switch to chat"):**
  * Cada agente roda em um **PTY real** com scrollback persistido em disco e controle de memória (suspender/retomar grupos).
  * Pelo menu `⋯` do painel, o usuário pode acionar **"Switch to chat"**, trocando a janela de terminal cru por uma visão de chat estruturada que **parseia o transcript nativo da CLI on-the-fly** mantendo o histórico da sessão.
* **Organização dentro do Chat View:**
  * **Blocos de *thinking*:** dobram em passos compactos interativos;
  * **Tool calls:** organizados em linhas/blocos expansíveis e colapsáveis;
  * **Edições de arquivo:** renderizadas diretamente como **diffs visuais inline** em vez de texto de log de terminal;
  * **Cards contextuais auxiliares:** status de `/mcp` e `/agents` aparecem em cards dedicados acima do composer, sem poluir o fio da conversa.
* **Comportamento de scroll inteligente:**
  * Segue novas mensagens automaticamente apenas enquanto o leitor está no fundo; pausa assim que o usuário rola para cima para ler logs antigos e retoma ao voltar para o final.

### 1.4 Padrões convergentes em outros agentes (Cline, OpenCode)

* **Spine de timeline vertical:** linha conectora à esquerda ligando nós com ícones por categoria (pensamento, ferramenta, checkpoint git, erro).
* **Batching de chamadas homogêneas:** sequências repetidas de leitura/busca são agrupadas em um único item expansível (`Read 6 files...`).
* **Ações contextuais no header do card:** botões rápidos diretamente no cabeçalho do bloco (copiar saída, abrir arquivo, re-executar/reverter checkpoint) e botão persistente de parada/cancelamento visível durante a execução.

### 1.5 Quadro comparativo

| Aspecto | DeepSeek Harness (`dsh`) | Claude Code | Alethe | Capataz (Atual) |
|---|---|---|---|---|
| **Unidade de exibição no log** | Nó tipado (`conversation.chat.node`) + árvore de subcalls | Linha/bloco semântico colapsável com métricas | Bloco parseado do transcript ou PTY real | Linha de texto plana (`LogLine`) em caixa monospace |
| **Tool calls no chat** | Cards polimórficos via slot `tool.call.toolview` | 1 linha resumida (`Read`, `Edit +N -M`, `Bash`) + expansão | Blocos colapsáveis + diffs visuais inline | Apenas atividade **atual** efêmera no `SubtaskCard`; histórico descartado |
| **Agrupamento** | Subcalls aninhadas + contadores vivos (`Read file ×2`) | Chain fold + resumo por turno | Passos de thinking e tool calls agrupados por turno | Sem agrupamento; tudo em ordem cronológica plana |
| **Stdout / JSON bruto** | Separado pelo runtime; UI só recebe payloads estruturados | Oculto no resumo; visível sob demanda (`Ctrl+O`) | Separado entre modo PTY e modo Chat View | Misturado como `worker.output` truncado em 400 chars |
| **Comportamento pós-conclusão** | Árvore colapsável preservada no histórico da sessão | Auto-colapsa sucesso; mantém erro expandido | Histórico estruturado preservado | Fecha o bloco todo (`Esconder o log`), mas dentro dele continua texto cru |
| **Persistência pós-reload** | Log append-only local (`SessionEvent` em JSONL/SQLite) | Transcript `.jsonl` local | Scrollback em disco + transcript nativo da CLI | `worker.output` e `worker.activity` são **transientes**; reload só mostra `describeEvent` |

---

## 2. Diagnóstico técnico do Capataz atual

Pela inspeção direta do código-fonte do Capataz, o comportamento atual decorre de quatro pontos específicos:

### 2.1 `worker.output` despeja stdout cru (incluindo JSONL) na caixa de log
* Em [`TaskOrchestrator.cs`](../src/Capataz.Core/Orchestration/TaskOrchestrator.cs#L205-L218) e [`JobRunner.cs`](../src/Capataz.Core/Jobs/JobRunner.cs#L703-L716), cada linha emitida no stdout do processo do worker ou do lead é gravada em disco (`WorkerLog`) e publicada via SSE como `EventTypes.WorkerOutput`.
* No frontend, [`onFrame`](../src/Capataz.Web/src/store.ts#L374-L384) converte toda linha de `worker.output` e `verify.output` em um `LogLine` genérico:
  ```ts
  tag: type === 'verify.output' ? 'teste' : 'saída',
  tone: 'muted',
  text: text.length > 400 ? text.slice(0, 399) + '…' : text
  ```
* Como workers modernos (`claude`, `dsh`, `codex`, `agy`) imprimem eventos estruturados em JSONL/NDJSON, linhas inteiras de JSON acabam cortadas em 400 caracteres e exibidas como texto bruto no log, misturadas com linhas de `dotnet test` e eventos de ciclo do Capataz.

### 2.2 O parser de ferramentas já existe, mas seu histórico é descartado no cliente
* [`WorkerActivityParser.cs`](../src/Capataz.Core/Workers/WorkerActivityParser.cs#L6-L162) já extrai [`WorkerActivity`](../src/Capataz.Core/Workers/WorkerActivity.cs#L10-L12) (`Step`, `Tool`, `Target`, `Scope`, `Description`) para **DSH** (`tool_call`), **Codex** (`item.started` / `item/started`), **Claude** (`assistant` com `tool_use`) e **Antigravity** (`step_update`).
* Porém, [`store.ts`](../src/Capataz.Web/src/store.ts#L362-L367) guarda apenas **uma única atividade ativa por subtarefa** (`activity: { ...d.activity, [sub]: a }`) e remove tudo quando chegam eventos em [`ACTIVITY_END`](../src/Capataz.Web/src/store.ts#L309) (`worker.started`, `worker.finished`, `task.completed` etc.).
* Resultado: `SubtaskCard` mostra apenas uma linha efêmera enquanto a ferramenta está rodando, e todo o histórico de o que o worker leu, buscou, editou ou executou nunca aparece de forma organizada no log.

### 2.3 Renderização plana em `<div class="log">`
* [`LiveLog`](../src/Capataz.Web/src/Job.tsx#L78-L148) renderiza uma lista homogênea de `<div class="log-line">` (`HH:MM:SS` + tag + texto corrido) dentro de [`.log` (`max-height: 240px`, fonte monospace)](../src/Capataz.Web/src/styles.css#L487-L498).
* Não há diferenciação visual ou interativa entre:
  * **Marcos do orquestrador** ([`describeEvent`](../src/Capataz.Web/src/derive.ts#L293-L353): plano, integração, revisão, reparo);
  * **Chamadas de ferramenta** (`Read`, `Grep`, `Edit`, `Bash`);
  * **Blocos de verificação/testes** (`verify.output`, que deveriam ficar encapsulados num card próprio do comando com status e saída expansível);
  * **Subtarefas paralelas** (o filtro hoje é só um clique no `SubtaskCard` que filtra o texto plano pelo `subtaskId`).
* Além disso, `MAX_LOG = 400` ([`store.ts`](../src/Capataz.Web/src/store.ts#L310)) descarta linhas antigas sem agrupamento prévio — quando um teste ou worker é verboso, eventos úteis de orquestração são empurrados para fora do buffer.

### 2.4 Perda de contexto após recarregar a página
* Como `worker.output` e `worker.activity` são `StreamEvent.Transient` (não persistidos na tabela de eventos duráveis do job), recarregar a página em um job concluído exibe no log apenas os marcos de `describeEvent`, perdendo o detalhamento das execuções e saídas de teste (exceto `lastTestOutput` no card final de falha).

---

## 3. Arquitetura recomendada para os logs no chat do Capataz

Combinando os padrões de **Alethe**, **DeepSeek Harness** e **Claude Code** sobre a stack atual do Capataz (Preact + Signals + temas Dracula/Slate/Claro):

### 3.1 Dual-View na seção de atividade (`Atividade` vs. `Console`)
* **Modo padrão — `Atividade` (Timeline estruturada):**
  * Substitui a caixa de console por uma **timeline vertical de blocos tipados**, mantendo a estética já existente no Capataz (bordas sutis, chips de status `ok`/`run`/`bad`/`warn`, fonte `Inter` para títulos humanos e `JetBrains Mono` apenas para caminhos, comandos e payloads).
  * **Nunca** renderiza linhas JSONL cruas de `worker.output`.
* **Modo secundário — `Console` (toggle discreto no cabeçalho):**
  * Inspirado no *Switch to PTY/chat* do Alethe e no `Ctrl+O` do Claude Code: um botão/aba discreto no header da seção (`Atividade` | `Console`) para abrir o stream bruto (stderr/stdout) quando for necessário diagnosticar um worker ou CLI travado.

### 3.2 Taxonomia de nós da timeline (`TimelineNode`)

Agrupar os eventos por contexto (`lead`, `subtask:<id>`, `integração`, `verificação`, `revisão`) e renderizar cinco tipos visuais claros:

1. **`PhaseNode` (Marcos do Capataz):**
   * Eventos vindos de `describeEvent` (`plano`, `integração`, `reparo`, `revisão`, `sync`) aparecem como nós da timeline com ícone/ponto de status, título curto e timestamp discreto alinhado à direita (em vez de coluna fixa de `HH:MM:SS` à esquerda competindo com o texto).
2. **`ToolBatchRow` (Agrupamento automático de leitura/busca — padrão Claude Code / DSH):**
   * Sequências consecutivas de ferramentas de inspeção (`Read`, `View`, `Grep`, `Glob`, `Find`, `List`) dentro do mesmo turno/subtarefa são colapsadas em uma única linha expansível:
     * Ex.: `▸ Explorou 8 arquivos (5 leituras · 3 buscas) · 2,1s`
   * Ao clicar, expande a lista limpa com ícone da ação + path relativo/padrão em `mono`.
3. **`ToolCard` (Ações unitárias com impacto — padrão DSH `tool.call.toolview`):**
   * Para `Edit`, `Write`, `file_change`, `Bash` / `command_execution`, MCP tools:
   * **Header compacto (1 linha):** `[Ícone] [Verbo] [Alvo/Comando em mono] ... [Badge +N -M ou status] [Duração] [▾]`
   * **Corpo colapsado por padrão** (expande ao clicar ou automaticamente se falhar):
     * Se for edição de arquivo: lista arquivos tocados ou snippet compacto com atalho direto para abrir no [`DiffView`](../src/Capataz.Web/src/DiffView.tsx);
     * Se for comando shell: preview das últimas linhas de stdout/stderr com botão de copiar e "Ver saída completa".
4. **`VerifyCard` (Saída de build/testes encapsulada):**
   * Linhas de `verify.started` / `verify.output` / `verify.finished` (e `dependencies.synced` / `worktree.setup`) deixam de inundar o log principal e passam a alimentar **um único card colapsável por execução de comando**:
     * Header: `🧪 dotnet test` · badge `rodando` / `passou` / `falhou` · contagem de linhas.
     * Enquanto roda, exibe um preview compacto (ex.: últimas 5–8 linhas com auto-scroll interno) ou barra colapsável; se falhar, **permanece aberto** já focado no trecho do erro (`sticky error`).
5. **`SubtaskGroup` (Escopo por subtarefa dentro do fio):**
   * Quando um job tem múltiplas subtarefas (`T1`, `T2`...) ou tentativas de reparo, a timeline agrupa as ações dentro de seções colapsáveis por subtarefa (com badge do worker/modelo e status), eliminando a necessidade de ler linhas intercaladas de workers paralelos em um único console. Clicar num `SubtaskCard` pode rolar e expandir diretamente o grupo correspondente.

### 3.3 Regras de comportamento e micro-interações
* **Estado `running`:** a etapa/subtarefa atual fica expandida mostrando o último `ToolCard` ou `VerifyCard` com indicador pulsante e tempo decorrido; lotes de leitura anteriores vão se comprimindo automaticamente em `ToolBatchRow`.
* **Auto-colapso em `completed`:** quando o job ou subtarefa conclui com sucesso, os grupos detalhados colapsam para uma linha resumo (ex.: `T1 · Codex · 14 ações · 3 arquivos · 31s`), mantendo o chat limpo e o foco na resposta/entrega.
* **Sticky Error em `failed` / `repair`:** se uma subtarefa, build, verificação ou integração falhar, o nó específico da falha nasce **expandido automaticamente** com borda `--red` / `--orange`, enquanto passos anteriores bem-sucedidos permanecem recolhidos.
* **Preservação de scroll:** manter a mesma lógica de `near` já usada em [`Pane.tsx`](../src/Capataz.Web/src/Pane.tsx#L225) e no Alethe — acompanhar o fim apenas se o usuário não tiver rolado para cima.

### 3.4 Plano incremental de implementação sugerido

1. **Fase 1 — Frontend puro (ganho visual imediato sem mudar o contrato do servidor):**
   * No [`store.ts`](../src/Capataz.Web/src/store.ts), parar de jogar linhas JSON brutas (`line.trimStart().startsWith('{')`) no log de exibição padrão (mantê-las apenas num buffer separado `rawLog` para a aba `Console`).
   * Passar a acumular um array histórico `activities` por job/subtarefa a partir dos frames `worker.activity` já recebidos via SSE (em vez de sobrescrever um único objeto e apagá-lo em `ACTIVITY_END`).
   * Agrupar `verify.output` dentro de blocos por execução (`verify.started` → `verify.finished`) em vez de linhas soltas.
   * Substituir a lista plana de [`LiveLog`](../src/Capataz.Web/src/Job.tsx#L78-L148) por componentes estruturados (`ActivityTimeline`, `ToolBatchRow`, `ToolCard`, `VerifyCard`) com colapso inteligente e toggle `Atividade` | `Console`.
2. **Fase 2 — Enriquecimento do stream no backend ([`WorkerActivityParser.cs`](../src/Capataz.Core/Workers/WorkerActivityParser.cs) e [`WorkerActivity.cs`](../src/Capataz.Core/Workers/WorkerActivity.cs)):**
   * Adicionar `CallId` / `Phase` (`started` | `completed`), `Succeeded` / `ExitCode` e preview opcional de resultado/diff stats (`+N -M`) para permitir duração real por ferramenta e *sticky error* por tool call.
   * Capturar blocos de `thinking` (quando o stream do worker expuser) como nós discretos colapsáveis.
3. **Fase 3 — Persistência / hidratação pós-reload:**
   * Expor um endpoint leve no `Capataz.Server` (ex.: `GET /jobs/{id}/activity` ou leitura resumida do `WorkerLog` em disco) para reconstruir a timeline de ferramentas de jobs já concluídos quando o usuário recarregar a página ou abrir uma sessão antiga.
