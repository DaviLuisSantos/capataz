# Correção do fluxo de envio de prompt

## Context
A análise de 15/12/2026 achou 13 problemas no envio de prompt: pedido rodando no repositório errado, fila que trava ou perde texto, contexto e projeto perdidos na continuação, entre outros. Objetivo: corrigir todos, com testes de regressão.

Decisões do usuário:
- Alterações sem commit: só avisar.
- Após falha/cancelamento: a continuação parte da base do pedido que falhou.
- Fila: uma mensagem por vez, em ordem. Se um pedido falhar, as restantes voltam ao rascunho.

Fora do escopo: CLI interativo (continua abrindo conversa nova após falha), `DefaultModel` do workspace, fila compartilhada entre várias janelas.

Mapa problema → tarefa: 1,2,3,6,7,10 → T2 · 3,4,5,11,13 (servidor) → T1 · 5,8,9,12 (tela) → T3.

## Regras de velocidade
- Todo o código numa onda só, com 3 executores. Os Contratos são fixos: ninguém espera nem espia o trabalho do outro.
- Ler só os arquivos da tarefa e trechos necessários. Nada de exploração ampla, refatoração extra ou skill.
- Executor roda só o teste filtrado da própria tarefa. Só T1 usa `dotnet`. Ninguém roda a suíte completa.
- Suíte completa uma única vez, na Onda 2, em segundo plano e com limite de travamento de 90 s por teste.
- Na falha, rodar de novo só os testes que falharam. Após 2 tentativas sem resolver, o executor para e reporta.
- Testes: um por comportamento listado, sem combinações extras.

## Contratos

**HTTP**
- `POST /jobs`: `continuesFrom` aceita job `completed`, `planned`, `failed` ou `cancelled`. `workspaceId`, `chat` e worker explícito são opcionais e herdados.
- `GET /ui/pending?path=` → `{ "count": number }`. Pasta inexistente, não git, erro ou timeout → `count: 0`. Sem `path` → 400, como `/ui/remote`.

**`src/Capataz.Web/src/store.ts`**
```ts
export const queuedPrompts: Signal<Record<string, QueuedPrompt[]>>;      // antes: um só item
export function queuePrompt(k: string, item: QueuedPrompt): void;         // acrescenta no fim
export function removeQueuedPrompt(k: string, index: number): void;
export function clearQueuedPrompts(k: string): void;                       // substitui clearQueuedPrompt
export const autoSending: Signal<Record<string, boolean>>;                 // fila enviando neste fio
export const paneErrors: Signal<Record<string, string>>;                   // erro de envio a mostrar no painel
export function setPaneError(k: string, text: string): void;               // '' remove
export async function checkPending(path: string): Promise<number>;         // qualquer erro → 0
// sendPrompt ganha um 8º parâmetro: keepDraft = false
```

**`src/Capataz.Web/src/commands.ts`** (novo, puro)
```ts
export type ParsedInput =
  | { kind: 'prompt'; text: string }
  | { kind: 'command'; name: string; arg: string }
  | { kind: 'unknown'; name: string };
export function parseInput(text: string, names: readonly string[]): ParsedInput;
```

## Onda 1 — concluída

## T1 — Servidor: continuação, workspace, worker padrão e pendências
- **Arquivos**: `src/Capataz.Core/Jobs/JobService.cs`, `src/Capataz.Core/Jobs/JobRunner.cs`, `src/Capataz.Core/Git/PendingChanges.cs` (novo), `src/Capataz.Server/ProjectEndpoints.cs`, `tests/Capataz.Tests/ContinuationAndMergeTests.cs`, `tests/Capataz.Tests/PromptSubmissionTests.cs` (novo), `tests/Capataz.Tests/PendingChangesTests.cs` (novo)
- **Dependências**: nenhuma · **modelo**: `sonnet` · **esforço**: `medium`
- **Fazer em `ValidateAsync`**:
  1. Aceitar `previous` `Failed`/`Cancelled`. Job não terminal segue com erro em `continuesFrom`. Para esses, nunca usar `IntegrationBranch`/`IntegrationCommit` do próprio job: usar `previous.RepoPath`, `BaseRef` e `BaseCommit`. Com `BaseCommit` vazio (falhou no preparo), resolver `BaseRef`. Commit que não resolve → erro em `continuesFrom`. Chat sem repositório (`RepoPath` vazio) segue pelo ramo de chat sem repo. Ajustar também `CarriedBranch`.
  2. Antes de qualquer chamada git com `previous.RepoPath` não vazio, checar `Directory.Exists`; se não existir → erro de validação em `continuesFrom` (400), não 500.
  3. `workspaceId` efetivo: o do pedido; senão, seguir `ContinuesFrom` até o job raiz e ler `_threads.GetAsync(raiz)`: `WorkspaceId` não nulo → usar; nulo com `MovedFromWorkspaceId` preenchido → nenhum; senão → `previous.WorkspaceId`. Workspace herdado que não existe mais → ignorar; explícito inexistente → erro, como hoje.
  4. `isChat = request.Chat ?? (previous is not null ? previous.Chat : workspace em modo chat)`. Um fio de código em workspace chat não pode virar chat ao continuar.
  5. Workers: pedido > herdado explícito > `DefaultWorker` do workspace > automático. O `DefaultWorker` passa por `ResolveWorkers` e entra em `Given`, para o `PrepareAsync` não sobrescrever. Não se aplica a corrida.
- **`AcceptAsync`**: gravar em `job.accepted` o `WorkspaceId` e o `Chat` efetivos.
- **`PrepareAsync`**: em chat sem repositório e sem worker nomeado, escolher o primeiro elegível com `AnswersInPlace`.
- **`JobRunner`**: se `job.Chat`, `RepoPath` vazio e `TryAnswerAsync` devolver null (ou `DirectAnswer` desligado), terminar com `job.failed` e motivo claro. Nunca seguir para o scheduler, que usaria a pasta do servidor.
- **Testes**: trocar o teste `Continuing_a_job_that_did_not_complete_is_a_400...` (manter o 400 para id inexistente); cobrir falho e cancelado (mesmo `BaseCommit` e conversa presente), falho que continuava uma entrega, pasta apagada → 400, workspace herdado/movido/removido, chat herdado, `DefaultWorker` usado e sobreposto pelo pedido, chat sem repo que não pode ser respondido.
- **Endpoint `GET /ui/pending`**:
  - **Fazer**: contar linhas de `git --no-optional-locks status --porcelain --untracked-files=normal` com `GitClient`, limite de 5 s. Seguir o padrão de `GetRemoteAsync`.
  - Testes: limpo, modificado, arquivo novo, pasta que não é git, `path` ausente.
- **Pronto**: `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~Continuation|FullyQualifiedName~PromptSubmission|FullyQualifiedName~PendingChanges|FullyQualifiedName~Chat|FullyQualifiedName~Workspace"` passa.

## T2 — Store: fila, rascunho, continuação e sessão nova
- **Arquivos**: `src/Capataz.Web/src/store.ts`, `src/Capataz.Web/src/store.send.test.ts` (novo)
- **Dependências**: nenhuma · **modelo**: `sonnet` · **esforço**: `medium`
- **Fazer**:
  1. **Repositório errado**: em `newSession`, com `opts.workspaceId` usar só `projectPath ?? null`, sem cair em `activeProject`/`projectList`. Sem `defaultMode`, ler o do workspace no signal `workspaces`.
  2. **Fila presa**: em `noteTransition`, se `j` é terminal mas `jobData[j.id].j` ainda não é, não marcar `prevTerminal`; chamar `refreshJob(j.id)` e sair. A transição acontece quando o detalhe chegar; se a leitura falhar, o próximo ciclo tenta de novo.
  3. **Fila em lista**, conforme Contratos. `readQueued` migra o formato antigo (objeto único → lista de um). `replaceKey` concatena as listas. `flushQueued` envia só o primeiro item, com `autoSending` ligado até terminar e `keepDraft = true`. Se o pedido anterior não concluiu ou o envio falhar, todas as restantes voltam ao rascunho, separadas por linha em branco e depois do texto que já estiver lá; falha de envio também vai para `setPaneError`.
  4. **Rascunho**: `sendPrompt` guarda o rascunho no início e só o limpa no fim se `!keepDraft` e ele não mudou.
  5. **Continuação**: `canContinue` aceita `failed` e `cancelled`. `flushQueued` continua enviando só após `completed`/`planned`. Ao continuar um job falho/cancelado, mandar também `testCommand`/`buildCommand` atuais do projeto (fora do modo leitura), para uma correção de comando valer.
  6. **Chat sem repositório**: com `draftChat` e sem pasta, enviar `chat: true` e `workspaceId` sem exigir `ensureProject`. Rascunho de workspace com `defaultMode: 'code'` envia `chat: false`.
  7. `checkPending`, `paneErrors`, `setPaneError`.
- **Testes**: importar o store com `localStorage`, `document`, `location`, `history`, `window` e `fetch` simulados e `vi.resetModules()` por teste. Um teste por item acima, incluindo lista chegando antes do detalhe, dois itens enviados em ordem e migração do formato antigo.
- **Pronto**: `npx vitest run src/store.send.test.ts` em `src/Capataz.Web` passa. Ignorar erros de tipo em arquivos de T3.

## T3 — Tela: comandos, painel, campo de envio e projeto
- **Arquivos**: `src/Capataz.Web/src/commands.ts` (novo), `src/Capataz.Web/src/commands.test.ts` (novo), `src/Capataz.Web/src/Pane.tsx`, `src/Capataz.Web/src/Composer.tsx`, `src/Capataz.Web/src/WorkspaceHub.tsx`, `src/Capataz.Web/src/styles.css`
- **Dependências**: nenhuma (usa o store pelos Contratos) · **modelo**: `sonnet` · **esforço**: `medium`
- **`parseInput`**:
  - **Regras**: sem `/` inicial → `prompt`. Primeiro termo em `names` (sem diferenciar maiúsculas) → `command`. Termo com caracteres além de letras e hífen (`/api/users`, `/src`+`.`) → `prompt`. Só letras/hífen, sem mais texto → `unknown`. Com mais texto: `unknown` se o termo é prefixo de um comando ou começa com um; senão `prompt`. `/` sozinho → `unknown`.
- **`Pane.tsx` e `Composer.tsx`**:
  1. `submit(textOverride?: string)` usa `parseInput`; `Composer.pick` chama `onSubmit('/' + nome)`, sem `setTimeout` nem texto antigo. Conferir que `onClick` não passa o evento como texto.
  2. `willQueue` usa `parseInput`, não `startsWith('/')`.
  3. `live` inclui `autoSending[k]`. Mostrar a fila como lista, com Editar e Cancelar por item; Editar acrescenta ao rascunho existente sem apagá-lo.
  4. Remover o `setText('')` após `sendPrompt` em `send`; o reenvio de `onRetryWithPlan` usa `keepDraft = true`.
  5. Mostrar `paneErrors[k]` na mensagem do painel e limpar no próximo envio.
  6. Faixa "N alterações sem commit não serão vistas pelos workers", com `checkPending` nos mesmos momentos de `askRemote`. Oculta no modo leitura, em chat e com contagem 0.
  7. Rascunho de workspace não usa `activeProject` como pasta exibida. Ao escolher um workspace no seletor, definir também `defaultMode`.
- **`WorkspaceHub.tsx`**:
  - **Fazer**: em `handleNewSession`, guardar a chave da sessão criada e, se `sendPrompt` falhar, chamar `setPaneError(chave, mensagem)` em vez de `setError`. O texto continua no rascunho.
- **Pronto**: `npx vitest run src/commands.test.ts` passa. Erro de tipo só pelos itens novos do store é aceito até T2 terminar.

**Verificação da Onda 1**: `npm run typecheck` e `npm test` em `src/Capataz.Web`. O teste filtrado de T1 já cobre o servidor.

## Onda 2 — concluída

## T4 — Integração e conferência (sessão principal, sem executor)
- **Arquivos**: `src/Capataz.Server/wwwroot/*` (gerados) e correções pontuais da Onda 1
- **Dependências**: T1, T2, T3
- **Fazer**: `npm run build`; em seguida a suíte completa em segundo plano e, ao mesmo tempo, a conferência no navegador embutido com servidor simulado fora do repositório: `/canc` + Enter executa `/cancelar`; `/api/users retorna 500` é enviado; duas mensagens na fila saem em ordem; digitar durante o envio automático não perde texto; a faixa de pendências aparece; projeto sem repositório não mostra outra pasta.

**Verificação da Onda 2**: `dotnet test Capataz.sln --blame-hang-timeout 90s --blame-hang-dump-type none` (uma vez). Sem chamadas pagas. Sem commit nem push até o usuário pedir.
