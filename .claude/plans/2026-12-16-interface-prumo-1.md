# Plano: Interface Prumo e sessão única (parte 1 de 2)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: interface-prumo-1 | Criado: 2026-12-16 | Limite de turnos: 40
Verificação final: `W && S` (comandos abaixo)
Sujos antes: PLAN.md, docs/interface-prumo-implementation-plan.md, docs/interface-prumo-parte-2.md, docs/ui/prumo/, dois arquivos em reports/

Motivos, riscos e contrato do que não pode sumir: `docs/interface-prumo-implementation-plan.md`.
Parte 2 (painel da direita, documentos, anexos, uso, projetos, celular): `docs/interface-prumo-parte-2.md`.
Linha de base em 2026-12-16: typecheck limpo, 196 testes web passando. Testes .NET não rodados.

## Preparação (quem conduz, antes da Onda 0)
1. `git switch -c feat/interface-prumo`
2. `npm --prefix src/Capataz.Web install @fontsource/barlow-condensed @fontsource/ibm-plex-sans @fontsource/ibm-plex-mono`
3. Rodar `S` uma vez e anotar falhas que já existiam.
4. Ao fim de cada onda verificada, um commit nessa branch, com o autor configurado no git e **sem** linha `Co-Authored-By`. Sem push e sem merge.

Comandos:
- `W`: `npm --prefix src/Capataz.Web run typecheck && npm --prefix src/Capataz.Web test && npm --prefix src/Capataz.Web run build`
- `S`: `dotnet test Capataz.sln --blame-hang-timeout 90s --blame-hang-dump-type none`

## Contratos

Caminhos: `W/` = `src/Capataz.Web/src/`, `C/` = `src/Capataz.Core/`, `T/` = `tests/Capataz.Tests/`.

### Regras para todo executor
- Não rodar `npm run build` nem editar `src/Capataz.Server/wwwroot`: só a verificação da onda faz isso.
- Outros executores editam a mesma árvore. No web, rodar só o próprio teste (`npx vitest run <arquivo>`) e, no typecheck, corrigir só erros dos próprios arquivos. `dotnet` só nas tarefas de C#.
- Não criar commit, não trocar de branch, não instalar pacote.
- Textos da tela em português do Brasil; comentários de código em inglês. Sem dependência nova.
- Testes web são de lógica pura (`*.test.ts`, ambiente node, sem DOM).
- Nenhuma função atual some. Se algo não couber no desenho novo, manter acessível e relatar.
- Âmbar (`--vez`) e fita só quando a decisão é do usuário. Azul é rodando, verde passou, vermelho falhou.
- Cor nunca é o único sinal: sempre ícone ou texto junto. Todo botão só com ícone tem `aria-label` e `title`. Tudo funciona pelo teclado.
- Referência visual: `docs/ui/prumo/<Tela>.png` (abrir com Read) e medidas em `docs/ui/prumo/estilo-do-mockup.css`. Os dados das imagens são fictícios.

### CSS (T2)
`W/styles.css` vira só uma lista de `@import './css/<nome>.css';`, nesta ordem, com blocos contíguos das linhas atuais:
`base` 1–144, `sidebar` 145–251, `quotas` 252–272, `tabs` 273–301, `panes` 302–371, `thread` 372–506, `timeline` 507–582, `planbar` 583–598, `composer` 599–645, `buttons` 646–657, `diff` 658–709, `modal` 710–751, `screens` 752–795, `decisions` 796–863, `responsive` 864–884, `settings-controls` 885–945, `hub` 946–1047, `chat` 1048–1079. Depois, vazios: `rail`, `panel`.

### `W/theme.ts` (T5, puro)
```ts
export interface ThemeColors { fundo: string; texto: string; vez: string; rodando: string; passou: string; falhou: string } // #rrggbb
export type ThemeId = 'prumo' | 'cal' | 'planta' | 'slate' | 'dracula' | 'meu';
export interface Appearance {
  theme: ThemeId; custom: (ThemeColors & { nome: string }) | null;
  title: 'barlow' | 'interface'; ui: 'plex' | 'inter' | 'system'; mono: 'plex-mono' | 'jetbrains' | 'consolas';
  size: number;      // 12..18, padrão 14
  compact: boolean;
}
export const PRESETS: readonly { id: Exclude<ThemeId, 'meu'>; label: string; colors: ThemeColors }[];
export const DEFAULT_APPEARANCE: Appearance; // prumo, barlow, plex, plex-mono, 14, false
export function contrast(a: string, b: string): number;
export function deriveTheme(c: ThemeColors): { light: boolean; vars: Record<string, string> }; // nomes com "--"
export function appearanceVars(a: Appearance): { light: boolean; vars: Record<string, string> };
export function parseThemeJson(text: string): (ThemeColors & { nome: string }) | null;
export function readAppearance(saved: string | null, legacyTheme: string | null): Appearance;
```
Cores e cálculo:
```
prumo   #15181b #eceef0 #f5b83d #78b6ff #63cc91 #ff8677   (fundo texto vez rodando passou falhou)
cal     #ffffff #14181b #f5b83d #1a5fbe #17713f #b93127
planta  #10263d #e8f1fa #ffc94d #8cc8ff #74d6a4 #ff9a8c
slate   #16181d #eceff4 #9b87f5 #67d4ef #4ade80 #f87171
dracula #282a36 #f8f8f2 #ffb86c #8be9fd #50fa7b #ff7b7b
mix(a,b,p) = a + (b-a)*p por canal. claro = luminância(fundo) > .4
legivel(cor, fundo, alvo): mistura com preto ou branco, o que contrastar mais, em passos de 1/20 até atingir o alvo
--g1 fundo | --g0 claro ? mix(f,x,.075) : mix(f,#000,.28) | --g2 mix(f,x,.04) | --g3 mix(f,x, claro ? .11 : .10)
--ln mix(f,x,.15) | --fio mix(f,x,.32) | --ink legivel(x,g3,7) | --i2 legivel(mix(x,f,.2),g3,4.5) | --i3 legivel(mix(x,f,.42),g3,4.5)
--vez vez | --vezt legivel(vez,g3,4.5) | --onvez #14110a ou #ffffff, o de maior contraste sobre vez
--run/--ok/--bad legivel(rodando/passou/falhou, g3, 4.5) | --addbg mix(f,passou,.13) | --delbg mix(f,falhou,.13)
```
Desvios aceitos na T5: em fundo de meio-tom em que nenhuma cor alcança 4,5 nas três superfícies, `deriveTheme` afasta `--g2`/`--g3` da fórmula; `--onvez` pode ficar abaixo de 4,5 com `vez` cinza médio (as duas cores são fixas).
Outras variáveis: `--k` (`size/14`), `--py` (`7px`, compacto `3px`), `--ft` títulos, `--fi` interface, `--fm` código, `--sh` sombra.
`deriveTheme` também devolve os nomes antigos como apelidos, para o CSS atual continuar válido: `--bg`=g1, `--bg-2`/`--bg-sidebar`/`--bg-3`/`--bg-canvas`=g0, `--bg-surface`=g1, `--bg-elevated`/`--bubble-bg`=g3, `--line`/`--border-subtle`/`--bubble-border`=ln, `--line-2`/`--border-strong`=fio, `--fg`=ink, `--fg-2`=i2, `--muted`=i3, `--purple`=run, `--pink`=i2, `--cyan`=run, `--green`=ok, `--orange`=vezt, `--yellow`=vezt, `--red`=bad, `--on-accent` o que contrastar com run, `--hl-kw`=run, `--hl-str`=ok, `--hl-cmt`=i3, `--hl-num`=vezt. `--sans` e `--mono` saem de `appearanceVars`.
Migração de `readAppearance`: JSON salvo válido vence; senão `dracula`→dracula, `light`→cal, `slate` ou nada→prumo (slate era gravado sem escolha).

### `W/store.ts`, aparência (T6)
```ts
export const appearance: Signal<Appearance>;               // chave capataz.appearance; capataz.theme só é lida
export function setAppearance(patch: Partial<Appearance>): void;
export const themeIsLight: ReadonlySignal<boolean>;
export function toggleLightDark(): void;                   // prumo <-> cal
```
Saem `THEMES`, `THEME_LABELS`, `theme`, `setTheme`, `cycleTheme`. Mensagem ao Desktop: `{ type:'theme', value:<ThemeId>, background, foreground, accent, caption, dark }`, cores `#rrggbb` e `dark` booleano; `value` é `light` quando o tema é `cal`, para um Desktop antigo acertar.

### `W/shell.ts` e `W/sessionList.ts` (T7)
```ts
// shell.ts: signals salvos em localStorage, menos zen
export const listMode: Signal<'state' | 'project'>;  export function setListMode(m: 'state' | 'project'): void;
export const listDetails: Signal<boolean>;           export function setListDetails(v: boolean): void;
export const foldedGroups: Signal<Record<string, boolean>>; export function toggleGroup(id: string): void;
export const zen: Signal<boolean>;                   export function toggleZen(): void;
// sessionList.ts: puro
export type SessionGroupId = 'turn' | 'running' | 'pinned' | 'recent';
export interface SessionEntry { thread: Thread; group: SessionGroupId; reason: string; tone: Tone; pinned: boolean }
export interface SessionGroup { id: SessionGroupId; title: string; items: SessionEntry[] }
export function sessionReason(last: JobSummary, att: AttentionKind | undefined): string;
export function groupSessions(threads: Thread[], meta: Record<string, ThreadMetadata>, att: Record<string, AttentionKind>,
  opts?: { words?: string[]; live?: (s: JobSummary) => JobSummary; title?: (t: Thread) => string }): SessionGroup[];
```
Títulos: Sua vez, Rodando, Fixadas, Recentes. Cada sessão em um grupo só: sua vez e rodando vencem fixada; dentro do grupo, fixadas primeiro e depois as mais novas. Arquivadas ficam fora. Grupo vazio não volta. `needs_attention` e `ready_merge` vão para `turn`. Motivos: `plano` (planned), `merge`, `falhou`, `parou` (`reason` começa com `interrupted`), `parcial`, `aviso` (limite de passos), `espera` (`deferred`), senão vazio.

### `W/modes.ts` (T8, puro)
```ts
export type TurnMode = 'auto' | 'talk' | 'change' | 'plan-only' | 'plan' | 'direct';
export const TURN_MODES: readonly { id: TurnMode; label: string; hint: string }[]; // Auto, Só conversar, Alterar, Só planejar, Planejar e executar, Sem plano
export function toTurnMode(mode: ModeChoice, plan: PlanChoice): TurnMode;
export function fromTurnMode(t: TurnMode): { mode: ModeChoice; plan: PlanChoice };
export function turnBody(mode: ModeChoice, plan: PlanChoice, race: number): { question?: boolean; planOnly?: boolean; skipPlan?: boolean; escalateOnFailure?: boolean };
export function modeAfterSend(mode: ModeChoice): ModeChoice; // 'read' fica (é uma trava); o resto volta a 'auto'
```
`read` + qualquer plano = `talk`. `turnBody` reproduz o `sendPrompt` de hoje, com **uma** mudança: `auto` + `direct` também envia `question: false`. `direct` grava `{ mode:'auto', plan:'direct' }`. O plano escolhido continua salvo como hoje.

### `W/threadRows.ts` (T9, puro)
```ts
export type RowKind = 'decision' | 'plan' | 'subtask' | 'swap' | 'integration' | 'tests' | 'review' | 'race' | 'repro' | 'notice';
export interface ThreadRow { id: string; kind: RowKind; tone: Tone; title: string; detail?: string; worker?: string; meta?: string; subtaskId?: string; open: boolean }
export function threadRows(j: JobState, events: JobEvent[]): ThreadRow[];
export function needsYou(j: JobState, opts: { merged: boolean; discarded: boolean }): boolean;
```
`open` é true só quando a linha decide o resultado (a falha que encerrou o pedido) ou quando é o plano de um pedido `planned`.

### `W/job/` (T3)
`Job.tsx` mantém `JobBlock` com as mesmas props. As funções atuais saem sem mudar para: `job/Cards.tsx` (`subtaskMeta`, `SubtaskCard`, `SimpleCard`, `ReviewCards`, `RaceCard`, `ReproCard`, `CriticCard`, `repairNote`), `job/Activity.tsx` (`ActivityPanel`, `Pipeline`), `job/Decision.tsx` (`DecisionSection`), `job/Plan.tsx` (`PlanCard`), `job/Answer.tsx` (`MarkdownBody`, `Answer`), `job/Final.tsx` (`FinalCard`).

### `W/test/fixtures.ts` (T1)
```ts
export const FINALS: Record<string, { job: JobState; events: JobEvent[] }>;
```
Chaves: `planned, running, running3, approved, unverified, partial, stepLimited, failedTests, failedPlan, interrupted, needsHuman, outOfCredit, cancelled, escalated, conflict, merged, discarded, question, noChanges, chat, raceWon, raceNoWinner, repro, reviewFindings, reviewSkipped`.

### Servidor, pasta da sessão (T4)
`CreateJobRequest` ganha no fim `bool? DetachRepo = null`. Numa continuação:
- `RepoPath` preenchido e diferente do anterior troca a pasta.
- `DetachRepo: true` tira a pasta e exige chat. O repositório do workspace não volta sozinho nesse caso.
- As duas só valem sem entrega pendente: `CarriedBranch(previous)` nulo, ou o pedido dono dessa branch (que pode ser anterior a `previous`, se depois dela só houve perguntas) está `Merged` ou `Discarded`. Senão, erro em `repoPath`: `Esta sessão tem uma entrega que ainda não foi integrada. Faça o merge ou descarte antes de trocar a pasta.`
- Com pasta nova: base `HEAD` da pasta nova (ou `BaseRef` do pedido), `TestCommand` e `BuildCommand` nunca herdados, e pasta antiga inexistente ou branch antiga já apagada não impedem a troca. A conversa anterior continua no contexto.
- Sem `RepoPath` e sem `DetachRepo`, tudo como hoje.

### Corpo da sessão única (T19)
| Situação | Enviado |
|---|---|
| Sem pasta | `chat: true` |
| Com pasta, `talk` | `chat: false, question: true` |
| Com pasta, outros | `chat: false` + `turnBody` |

## Ondas
- [x] Onda 0: T1 ✓, T2 ✓, T3 ✓, T4 ✓, T5 ✓ | verificação: `W && S` | correções: 0
- [x] Onda 1: T6 ✓, T7 ✓, T8 ✓, T9 ✓, T10 ✓ | verificação: `W && S` | correções: 1
- [x] Onda 2: T11 ✓, T12 ✓, T13 ✓, T14 ✓, T15 ✓ | verificação: `W && S` | correções: 0
- [x] Onda 3: T16 ✓, T17 ✓, T18 ✓ | verificação: `W` | correções: 0
- [x] Onda 4: T19 ✓ | verificação: `W && S` | correções: 0
- [x] Onda 5: T20 ✓ | verificação: `W && S` e a conferência no app (abaixo) | correções: 0

Conferência no app, por quem conduz:
- Ao fim das ondas 1 a 5, abrir `dev.html` com `npm --prefix src/Capataz.Web run dev` e olhar os finais nos temas Prumo e Cal.
- Na Onda 5, subir o servidor com pasta de dados temporária e vazia e outra porta (`Capataz:DataDirectory` e `Capataz:Port`), nunca sobre os dados reais. Conferir em 1440 e 390 de largura cada linha do Anexo A com etapa 1 a 4. Não enviar pedidos que gastem cota: para os estados, usar `dev.html`.
- Parar só o servidor que foi aberto. Relatar o que não deu para conferir.

## T1
- O que:
  - `test/fixtures.ts` conforme o contrato, com dados coerentes com `types.ts` e com os eventos que `derive.ts` lê.
  - `derive.test.ts`: `attentionOf`, `statusOf` e `pipeline` para cada final.
  - `store.send.test.ts`: tabela com o corpo enviado em cada combinação de `mode` × `plan`, com e sem corrida, com teste de reprodução, na primeira mensagem, em continuação e após falha. Registrar o comportamento atual, sem mudá-lo.
  - `summaryOf` em `derive.ts` perde `chat` e `workspaceId`: incluir os dois e testar.
  - `dev.html` e `dev/estados.tsx`: página só de desenvolvimento que preenche os signals de `store.ts` com as fixtures e desenha um `JobBlock` por final, com troca de tema. Não chama o servidor e não entra no build (a entrada do Vite é só `index.html`).
- Arquivos: `W/test/fixtures.ts`, `W/derive.ts`, `W/derive.test.ts`, `W/store.send.test.ts`, `W/dev/estados.tsx`, `src/Capataz.Web/dev.html`
- Depende de: nada
- Pronto quando: testes novos passam e `dev.html` mostra todos os finais.
- modelo: sonnet | esforço: high

## T2
- O que: dividir `styles.css` conforme o contrato, sem mudar nenhuma regra.
- Arquivos: `W/styles.css`, `W/css/*.css` (novos)
- Depende de: nada
- Pronto quando: a concatenação dos arquivos, na ordem, é idêntica ao `styles.css` de `git show HEAD:src/Capataz.Web/src/styles.css`.
- modelo: sonnet | esforço: low

## T3
- O que: dividir `Job.tsx` em `job/` conforme o contrato, sem mudar marcação, texto nem comportamento.
- Arquivos: `W/Job.tsx`, `W/job/Cards.tsx`, `W/job/Activity.tsx`, `W/job/Decision.tsx`, `W/job/Plan.tsx`, `W/job/Answer.tsx`, `W/job/Final.tsx`
- Depende de: nada
- Pronto quando: typecheck limpo nesses arquivos e nenhum import circular.
- modelo: sonnet | esforço: low

## T4
- O que: pasta da sessão conforme o contrato. Pontos: `ValidateAsync` (cadeia `previous`/`isChat`/`repoPath` e a checagem de `Directory.Exists(previous.RepoPath)`), `ValidatedRequest`, e os dois lugares de `PrepareAsync` que herdam `TestCommand` e `BuildCommand`.
  Testes: chat sem pasta + `repoPath` + `chat: false` altera em branch separada; chat com pasta + `chat: false` altera; troca recusada com entrega pendente e aceita depois de merge, de descarte e de merge seguido de pergunta; comandos da pasta antiga não vazam; `detachRepo` em workspace com repositório fica sem pasta; `detachRepo` com `chat: false` é erro; continuação sem campo novo continua igual.
- Arquivos: `C/Jobs/JobModels.cs`, `C/Jobs/JobService.cs`, `T/SessionFolderTests.cs`
- Depende de: nada
- Pronto quando: testes novos, `ChatTests` e `PromptSubmissionTests` passam sem editar os existentes.
- modelo: sonnet | esforço: high

## T5
- O que: `theme.ts` e testes: contraste de 4,5 para `--ink`, `--i2`, `--i3`, `--vezt`, `--run`, `--ok` e `--bad` sobre `--g1`, `--g2` e `--g3`, e de `--onvez` sobre `--vez`, nos cinco temas e em um tema ruim (fundo e texto quase iguais); JSON com cor faltando, formato errado ou campo extra é recusado; `nome` limitado a 40 caracteres; as três migrações.
- Arquivos: `W/theme.ts`, `W/theme.test.ts`
- Depende de: nada
- Pronto quando: os testes passam.
- modelo: sonnet | esforço: medium

## T6
- O que: ligar o tema ao app.
  - Aparência em `store.ts` conforme o contrato, aplicada no `documentElement` (variáveis e `color-scheme`) antes do primeiro desenho.
  - `css/base.css`: remover os três blocos de cor, usar `--fi`, `--fm`, `--k` no corpo. Trocar as cores fixas e `rgba(...)` dos demais CSS por variáveis ou `color-mix`.
  - `main.tsx`: fontes Barlow Condensed 600, IBM Plex Sans 400/500/600, IBM Plex Mono 400/500; Inter e JetBrains Mono continuam disponíveis. Só alfabeto latino onde o pacote permitir.
  - `AppearanceCard`: temas com miniatura, as seis cores, copiar e colar JSON com mensagem de erro, fontes, tamanho, espaçamento. Manter notificações. Referência: `Ajustes.png`.
  - Trocar os usos antigos em `Sidebar.tsx`, `CommandPalette.tsx`, `dev/estados.tsx`.
- Arquivos: `W/store.ts`, `W/types.ts`, `W/main.tsx`, `W/css/*.css`, `W/settings/AppearanceCard.tsx`, `W/settings/*.css`, `W/Sidebar.tsx`, `W/CommandPalette.tsx`, `W/dev/estados.tsx`, `W/store.test.ts`
- Depende de: T1, T2, T5
- Pronto quando: trocar o tema muda o app todo, incluindo diff e código, e nenhuma cor fixa sobra em `W/css`, salvo cores de marca dos provedores.
- modelo: sonnet | esforço: high

## T7
- O que: `shell.ts` e `sessionList.ts` conforme o contrato. Testes com `FINALS`: sessão em um grupo só, arquivadas fora, ordem, fixada que vira "sua vez", filtro por título e por prompt, motivo de cada final.
- Arquivos: `W/shell.ts`, `W/sessionList.ts`, `W/sessionList.test.ts`
- Depende de: T1
- Pronto quando: os testes passam.
- modelo: sonnet | esforço: medium

## T8
- O que: `modes.ts` conforme o contrato. Teste comparando `turnBody` com a tabela de `store.send.test.ts`, com a única diferença prevista.
- Arquivos: `W/modes.ts`, `W/modes.test.ts`
- Depende de: T1
- Pronto quando: as 12 combinações e a corrida estão cobertas.
- modelo: sonnet | esforço: low

## T9
- O que: `threadRows.ts` conforme o contrato, reaproveitando `integrationInfo`, `testInfo`, `mergeText` e os textos dos cartões atuais. Ordem cronológica; troca de executor e reparo aparecem onde aconteceram; corrida, uma linha por participante. Referências: `Falhou.png`, `Corrida.png`, `Rodando.png`, `Estados.png`.
- Arquivos: `W/threadRows.ts`, `W/threadRows.test.ts`
- Depende de: T1, T3
- Pronto quando: há teste para cada final de `FINALS`, e todo dado que o cartão atual mostra existe na linha ou continua no detalhe.
- modelo: sonnet | esforço: high

## T10
- O que: perguntas em sessão com pasta herdam o que o chat tinha.
  - `DirectAnswerer`: resolver MCPs também quando `job.Question`. Tarefas que alteram arquivos continuam sem MCP.
  - `BuildQuestion`: acrescentar que é só leitura e que, se o pedido for de mudança, a resposta deve dizer que nada foi alterado e como liberar.
  - Testes: MCP em pergunta; lista vazia desliga; pedido de mudança com `question: true` deixa HEAD e `git status` iguais; pergunta após uma entrega lê a branch da sessão, não a pasta do usuário.
- Arquivos: `C/Jobs/DirectAnswerer.cs`, `C/Jobs/SubtaskPrompt.cs`, `T/QuestionSessionTests.cs`
- Depende de: T4
- Pronto quando: testes novos e os de chat, pergunta e `ClaudeWorkerTests` passam.
- modelo: sonnet | esforço: high

## T11
- O que: lista de sessões nova. Referências: `Falhou.png` e `Contexto.png` (por projeto).
  - Cabeçalho com logo do prumo, busca (Ctrl K) e recolher; "Nova sessão"; alternância por estado e por projeto; filtro atrás de botão.
  - Por estado: grupos de `groupSessions`, dobráveis, com contagem. Uma linha por sessão e motivo à direita. Subtarefas de quem está rodando ficam abaixo, dobráveis. Segunda linha ao passar o mouse, ao focar, ou sempre com `listDetails`.
  - Por projeto: workspaces, sessões soltas, grupos, comandos do projeto, contagem, "nova aqui".
  - Rodapé: `QuotaRings`, ícones Quadro, Estatísticas e Configurações, e bolinha que abre "Sistema" (saúde, memória, tema, notificações, detalhes na lista).
  - Manter: menu da sessão inteiro, arrastar, Shift ou Ctrl + clique, não lidas, `sideOpen` exportado de `Sidebar.tsx`.
- Arquivos: `W/Sidebar.tsx`, `W/sidebar/SessionList.tsx`, `W/sidebar/ProjectTree.tsx`, `W/sidebar/SessionRow.tsx`, `W/sidebar/SidebarFooter.tsx`, `W/css/sidebar.css`
- Depende de: T6, T7
- Pronto quando: todas as linhas de "Lista de sessões" do Anexo A estão na tela e funcionam pelo teclado.
- modelo: sonnet | esforço: high

## T12
- O que: casca do app. Referências: `Recolhida.png`, `SoCodigo.png`.
  - `Rail.tsx`: com `sidebarCollapsed`, faixa de 56 px com logo, nova sessão, busca, contagem de sua vez e rodando (abrem a lista), `QuotaRings compact`, telas e saúde. Ctrl B e arrastar a borda alternam como hoje. Em tela estreita, a lista continua sendo gaveta.
  - Só a conversa (Ctrl .): `zen` esconde lista, faixa e abas; `Esc` sai por último, depois de diálogos, menus e painel ampliado. Botão nas abas e item na paleta.
  - Abas e quatro disposições no desenho novo, sem mudar função.
- Arquivos: `W/App.tsx`, `W/Rail.tsx`, `W/TabBar.tsx`, `W/CommandPalette.tsx`, `W/css/rail.css`, `W/css/tabs.css`, `W/css/base.css`
- Depende de: T6, T7
- Pronto quando: "Abas e painéis" do Anexo A funciona, e os atalhos atuais continuam.
- modelo: sonnet | esforço: high

## T13
- O que: anéis de cota no desenho novo: semana fora, cinco horas dentro, cor do provedor, percentual **livre** em texto, "pausa" quando bloqueado. `QuotaRings` ganha `compact?: boolean` (um anel por provedor, sem texto, com `aria-label` completo). Manter popover, falhas de leitura, pagos e cartões de Estatísticas. Não inventar a marca do normal: ela vem na parte 2.
- Arquivos: `W/Quotas.tsx`, `W/css/quotas.css`
- Depende de: T6
- Pronto quando: o leitor de tela recebe provedor, janela, percentual livre e reset.
- modelo: sonnet | esforço: medium

## T14
- O que: o fio. Referências: `Falhou.png`, `Plano.png`, `Rodando.png`, `Corrida.png`, `Conversa.png`, `Estados.png`.
  - `job/Thread.tsx` desenha `threadRows`; abrir uma linha mostra o conteúdo do cartão atual (`SubtaskCard`, `PlanCard`, `CriticCard`, `RaceCard`, `ReproCard`, decisão, saída de teste), com os mesmos botões, incluindo trocar o worker de uma subtarefa do plano.
  - `Final.tsx`: caixa única; fita e prumo âmbar só com `needsYou`. Um botão principal por caixa. Todos os botões e mensagens atuais de cada final continuam.
  - Pergunta e chat usam o mesmo fio, com resposta ao vivo no mesmo lugar e sem salto ao terminar.
  - Manter os ids `job-<id>` e `subtask-<id>`, usados para rolar até o item, e a atividade com seus filtros.
- Arquivos: `W/Job.tsx`, `W/job/*.tsx`, `W/css/thread.css`, `W/css/decisions.css`, `W/css/buttons.css`
- Depende de: T3, T6, T9
- Pronto quando: cada final de `dev.html` mostra os mesmos dados e botões de antes, e "Conversa" do Anexo A está completo.
- modelo: opus | esforço: high

## T15
- O que: `DesktopTheme` aceita as cores da mensagem (contrato de aparência). Validar `#rrggbb`; campo ausente ou inválido cai no tema pelo nome; nomes novos (`prumo`, `cal`, `planta`) conhecidos; padrão Prumo. Converter para `COLORREF`. Testes de conversão, cor inválida e nome desconhecido.
- Arquivos: `src/Capataz.Desktop/DesktopTheme.cs`, `src/Capataz.Desktop/MainForm.cs`, `T/DesktopThemeTests.cs`
- Depende de: T6
- Pronto quando: os testes passam.
- modelo: sonnet | esforço: medium

## T16
- O que: caixa de texto com um modo só. Referências: `Falhou.png`, `NovaPasta.png`.
  - Modo e Plano viram um menu com `TURN_MODES`. "Só conversar" com cadeado, e enquanto estiver ligado aparece acima da caixa com um clique para soltar.
  - `sendPrompt` usa `turnBody`; depois de enviar, usa `modeAfterSend`. Atualizar em `store.send.test.ts` só o caso previsto.
  - `/pergunta texto` vale só para a mensagem; `/pergunta` sozinho liga a trava; `/planejar` e `/sem-plano` mudam o mesmo menu.
  - Manter: executor com pago e indisponível, corrida, reprodução, modelo, esforço, fila com editar e cancelar, avisos de base atrasada, alterações sem commit e sem testes, altura ajustável, linha de métricas.
- Arquivos: `W/Composer.tsx`, `W/Pane.tsx`, `W/store.ts`, `W/store.send.test.ts`, `W/css/composer.css`, `W/css/panes.css`
- Depende de: T8, T14
- Pronto quando: todos os corpos batem com a tabela e "Caixa de texto" do Anexo A (etapa 3) está completa.
- modelo: sonnet | esforço: high

## T17
- O que: `PlanBar` vira a barra de etapas com `pipeline()`: plano, subtarefas, integração, verificação, revisão. Clique abre a lista de subtarefas atual, com atividade ao vivo e salto. Mesmas props. Sem subtarefas, mostra as etapas sem lista; em pergunta e chat, não aparece.
- Arquivos: `W/PlanBar.tsx`, `W/css/planbar.css`
- Depende de: T14
- Pronto quando: todo final de `FINALS` mostra etapas coerentes com `pipeline()`.
- modelo: sonnet | esforço: medium

## T18
- O que: projeto deixa de ser Chat ou Code. Em criar e configurar, `defaultMode` vira "Começar em Só conversar" (ligado = `chat`, desligado = `code`); pasta é opcional nos dois. O envio rápido do projeto usa `TURN_MODES`. O valor gravado e a API não mudam. Visual pelo tema novo, sem mudar as quatro abas. Referências: `NovaPasta.png`, `Projeto.png`.
- Arquivos: `W/WorkspaceCreateModal.tsx`, `W/WorkspaceHub.tsx`, `W/workspaces.test.ts`, `W/css/hub.css`, `W/css/modal.css`
- Depende de: T6, T8
- Pronto quando: criar e editar projeto gravam os mesmos campos de hoje.
- modelo: sonnet | esforço: medium

## T19
- O que: sessão única na web. Referências: `ChatNovo.png`, `NovaPasta.png`, `ChatDoc.png`, `Mesma.png`.
  - `newSession()` herda pasta e workspace da sessão em foco; sem foco, como hoje. `Draft` aceita "Sem pasta" explícito (`projectPath: null` com `noFolder: true`).
  - Corpo conforme o contrato. Não exigir pasta para conversar. Falta de pasta com modo que altera explica e oferece escolher.
  - Pasta no topo da sessão: escolher, trocar, tirar. Envia `repoPath` ou `detachRepo` na mensagem seguinte. Com entrega pendente, desabilitado com o motivo. Erro do servidor aparece no painel e o texto não se perde.
  - Conversa antiga (`last.chat === true`) e projeto com `defaultMode: 'chat'` abrem com a trava ligada.
  - Comandos: sem pasta, `CHAT_COMMANDS`; com pasta, todos. Some o alternador Chat e Code e o selo "Chat".
  - MCPs do projeto visíveis em qualquer sessão que os tenha.
  - Texto da tela vazia muda entre com e sem pasta.
- Arquivos: `W/store.ts`, `W/types.ts`, `W/Pane.tsx`, `W/Composer.tsx`, `W/commands.ts`, `W/commands.test.ts`, `W/store.send.test.ts`, `W/store.test.ts`, `W/css/chat.css`, `W/css/composer.css`, `W/css/panes.css`
- Depende de: T4, T10, T16, T18
- Pronto quando: há testes do corpo para sem pasta, com pasta, troca, retirada, trava e conversa antiga.
- modelo: opus | esforço: high

## T20
- O que: acabamento.
  - `css/responsive.css` e ajustes nos demais: sem rolagem lateral a 390 px, alvo de toque de 44 px, um painel por vez, foco visível, `prefers-reduced-motion`.
  - Telas que só recebem o tema (Quadro, Estatísticas, Configurações, paleta, diálogos, escolher pasta): corrigir contraste e espaçamento.
  - `README.md`: sessão única, modos, atalhos (Ctrl B, Ctrl .), temas.
- Arquivos: `W/css/*.css`, `W/settings/*.css`, `README.md`
- Depende de: T11 a T19
- Pronto quando: a conferência no app passa, ou o que faltar está listado.
- modelo: sonnet | esforço: medium

## Resultado
Status: concluído
Turnos: 22 de 40
Correções por onda: Onda 0: 0, Onda 1: 1, Onda 2: 0, Onda 3: 0, Onda 4: 0, Onda 5: 0
Tarefas que precisaram de correção: T6 (sonnet/high): efeito do tema assumia `style.setProperty` e quebrava `workspaces.test.ts`
Tarefas bloqueadas: nenhuma
Fora das listas das tarefas, incorporado por quem conduziu: `deferred` em `summaryOf` (achado da T7); csproj de testes compila `DesktopTheme.cs` (T15).

Não conferido no app (servidor temporário, sem sessões e sem enviar pedidos): pedido real de ponta a ponta, menu e arraste de sessão com sessões reais, divisão em painéis, fila de envio, moldura do Desktop. Os finais foram vistos por amostragem no `dev.html`.

Ficou em aberto:
- Pergunta que passa pelo scheduler (ex.: após entrega não integrada) segue sem MCP.
- O MCP do Capataz exige `repoPath` mesmo com `continuesFrom`: cliente que mande outra pasta agora troca a pasta ou recebe o erro de entrega pendente.
- `--onvez` pode ficar abaixo de 4,5 em tema personalizado com `vez` cinza médio.
- "Sem pasta" em rascunho tira também o projeto, porque o servidor herda a pasta do workspace.
- Componente `Pipeline` em `job/Activity.tsx` ficou sem uso.
- Ícone do provedor nas linhas do fio não foi feito.
