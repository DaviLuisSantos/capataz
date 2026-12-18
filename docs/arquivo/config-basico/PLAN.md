# Configurações: modo Básico + Avançado
Status: concluído e arquivado (commits 546fda6, e737be6, 58d7cd7 e 87e4a36). Mockups em `mockups/`; para vê-los, `node docs/arquivo/config-basico/mockups/server.cjs` (porta 5399).

## Contexto
- A tela de configurações mostra parâmetros demais. O desenho aprovado (C + A) abre num modo **Básico** (Equipe, Provedores, Geral) e mantém as seções atuais no **Avançado**.
- Onde desenho e servidor divergem, vale o servidor, mantendo o método do desenho.
- Só muda `src/Capataz.Web` (e o `wwwroot` gerado). Nenhuma chave de configuração nova ou renomeada.
- Decidido pelo usuário: planejador Claude com "Automático" + fixo; Reparar define a 1ª tentativa e a reserva é o Claude; recomendado = padrão do servidor; acesso remoto com liga/desliga + endereço.
- Fora: Perfis (conceito B), redesenho das outras seções do Avançado, C#, commit e push.

## Contratos
Caminhos relativos a `src/Capataz.Web/src/`.

`settings/types.ts`
```ts
export type SettingsMode = 'basic' | 'advanced';
export type BasicPageId = 'equipe' | 'provedores' | 'geral';
```

`settings/route.ts` (mantém `settingsCategory`, `isSettingsHash`, `parseSettingsHash`, `settingsHash` sem mudança)
```ts
export const settingsMode: Signal<SettingsMode>;      // starts at savedMode()
export const basicPage: Signal<BasicPageId>;          // starts at 'equipe'
export const basicHash: (p: BasicPageId) => string;   // '#/config/basico/<page>'
export const currentSettingsHash: () => string;       // of the current mode
export function savedMode(): SettingsMode;            // localStorage 'capataz.settingsMode' in try/catch; default 'basic'
export function applySettingsHash(hash: string): void; // category -> advanced; basico/<page> -> basic; bare/unknown -> savedMode(), pages untouched
export function openAdvanced(c: SettingsCategoryId): void; // does NOT change the saved preference
export function switchMode(m: SettingsMode): void;    // saves; equipe<->orquestracao, provedores<->provedores, geral<->geral; other category -> basicPage unchanged
```

`settings/team.ts` (lógica pura, sem signals)
```ts
export type TeamRole = 'plan' | 'run' | 'review' | 'repair';
export interface TeamContext { fields: ConfigField[]; get: (path: string) => unknown; caps: MachineCapabilities | null }
export interface TeamChoice { value: string; label: string }
export type TeamEdit = { path: string; value: unknown } | { path: string; revert: true };
export interface TeamRow {
  role: TeamRole; title: string; description: string; advanced: SettingsCategoryId;
  choice: string; choices: TeamChoice[];
  effort: string | null; efforts: TeamChoice[];  // null -> "—"
  reserve: string | null;                        // label; null -> "—"
  locked: boolean;                               // a field it writes comes from env/cli
  paths: string[];                               // fields it writes, for the error line
}
export function teamRows(ctx: TeamContext): TeamRow[];
export function chooseModel(ctx: TeamContext, role: TeamRole, value: string): TeamEdit[];
export function chooseEffort(ctx: TeamContext, role: TeamRole, value: string): TeamEdit[];
export const TEAM_RULES = ['Budget.MonthlyMoneyUsd', 'MaxConcurrency', 'Critic.AutoRepairBlocking'] as const;
export function teamChanges(ctx: TeamContext): { count: number; edits: TeamEdit[] }; // count = rows + rules that differ, not fields
export function rolesOf(ctx: TeamContext, id: ProviderId): string[]; // ['Planejar', 'reserva de Revisar']
```

`settings/providers.ts`: `quotaWindows(usageId: string | null, entries: UsageEntry[]): { label: string; percent: number }[]`
`settings/QuotaMeters.tsx`: `QuotaMeters(p: { provider: ProviderInfo }): JSX.Element | null` (null sem dados)
`types.ts`, em `MachineCapabilities`: `claudeFound?: boolean; codexFound?: boolean; geminiKey?: boolean` (o servidor já envia)
Páginas, sem props: `settings/TeamPage.tsx` `TeamPage`, `settings/BasicProvidersPage.tsx` `BasicProvidersPage`, `settings/BasicGeneralPage.tsx` `BasicGeneralPage`.

## Regras do executor
Execução no `dsh` (`allowedWorkers=["dsh"]`), modelo fraco ou barato. Cada passo abaixo é fechado: um arquivo (ou par arquivo+teste), sem decisão de desenho.
- Leia só os arquivos citados no passo. Não explore a base, não refatore, não toque em arquivo fora da lista. Se faltar algo, pare e diga o que faltou.
- Não duplique o que já existe: antes de criar um helper, procure em `settings/logic.ts`, `settings/providers.ts` e `SettingRow.tsx`.
- Textos da UI em pt-BR; comentários em inglês; arquivos em LF; nenhuma dependência nova.
- Desenho em `docs/arquivo/config-basico/mockups/` (`Equipe.html`, `Provedores.html`, `Geral.html`). Copie a disposição e os textos; use as classes e variáveis de tema do projeto (`settings/base.css`, `SettingRow.css`), nunca o `kit.css` nem cor fixa. Os valores vêm do servidor, não do desenho.
- Comandos em `src/Capataz.Web`: `npm run typecheck` e `npx vitest run <arquivo>`. Não rode `npm run build` nem `npm test`: são da verificação da onda.
- Todo controle tem rótulo acessível e respeita `readOnly` e campos travados (`isLocked`).
- Cada passo termina com o comando de "Pronto quando" passando. Falhou: corrija só aquele arquivo; duas falhas seguidas, pare e relate a saída.
- Passos com a mesma onda e sem "Depende de" entre si rodam em paralelo; não edite o arquivo de outro passo.

## Passos
Cada passo: `Arquivos` (únicos que pode editar) | `Fazer` | `Pronto quando` | `Depende de`. Modelo de todos: dsh, esforço baixo.

### Onda A (sem dependências)
**P1: tipos e rotas**
- Arquivos: `settings/types.ts`, `settings/route.ts`, `settings/route.test.ts`, `types.ts`
- Fazer: acrescentar os tipos e as funções de "Contratos" para `types.ts` e `route.ts`; em `types.ts` (raiz), `claudeFound?`, `codexFound?`, `geminiKey?` em `MachineCapabilities`. Testes (1 por item): ida e volta de `#/config/basico/<page>`; `openAdvanced` não troca a preferência salva; `switchMode` mantém o par equipe↔orquestracao, provedores, geral.
- Pronto quando: `npx vitest run src/settings/route.test.ts` passa.
- Depende de: -

**P2: menu de categorias**
- Arquivos: `settings/meta/index.ts`
- Fazer: `orquestracao` vira título "Equipe", ícone `board`. Ordem: orquestracao, provedores, roteamento, orcamento, reparo, execucao, memoria, integracoes, geral, sistema. Ids não mudam.
- Pronto quando: `npx vitest run src/settings/meta` passa.
- Depende de: -

**P3: estado do provedor e cota**
- Arquivos: `settings/providers.ts`, `settings/providers.test.ts`
- Fazer: em `providerStatus`: OpenCode instalado com `caps.openRouterKey === false` → warn "Falta a chave OPENROUTER_API_KEY"; Claude/Codex com `claudeFound`/`codexFound === false` → "Não instalado", nunca "Pronto". Nova `quotaWindows(usageId: string | null, entries: UsageEntry[]): { label: string; percent: number }[]`. Teste: OpenCode sem chave; Claude não instalado; `quotaWindows` com e sem dados.
- Pronto quando: `npx vitest run src/settings/providers.test.ts` passa.
- Depende de: -

**P4: lógica da Equipe, parte 1 (base, planejar, executar)**
- Arquivos: `settings/team.ts`, `settings/team.test.ts`
- Fazer: tipos de "Contratos", `TEAM_RULES`, `teamRows`/`chooseModel`/`chooseEffort` só para `plan` e `run`, seguindo a seção "Regras da Equipe". Os papéis `review` e `repair` ficam como `throw new Error('todo')` até P5.
- Pronto quando: `npx vitest run src/settings/team.test.ts -t "Claude automático"` e `-t "executor"` passam (2 testes: Claude automático ↔ fixo grava e reverte os 5 campos; escolher o executor preserva `simple` e ignora indisponível e Claude).
- Depende de: -

### Onda B
**P5: lógica da Equipe, parte 2 (revisar, reparar, resumo)**
- Arquivos: `settings/team.ts`, `settings/team.test.ts`
- Fazer: `review` e `repair` (normal e só-Claude), `teamChanges` e `rolesOf`, segundo as "Regras da Equipe".
- Pronto quando: `npx vitest run src/settings/team.test.ts` passa (3 testes; o novo: reparo muda entre perfil normal e só-Claude).
- Depende de: P4

**P6: medidor de cota**
- Arquivos: `settings/QuotaMeters.tsx`, `settings/QuotaMeters.css`
- Fazer: `QuotaMeters(p: { provider: ProviderInfo })`: uma barra por janela (rótulo, barra, %) com `quotaWindows` e `usage` de `../store`; `role="img"` com `aria-label`; cor `--vezt` a partir de 85%; `null` sem dados.
- Pronto quando: `npm run typecheck` sem erro nestes arquivos.
- Depende de: P3

**P7: estado e erros**
- Arquivos: `settings/state.ts`
- Fazer: `fail()` em erro 400 usa `openAdvanced(categoria)`; `newUrl` em `applyNow` usa `currentSettingsHash()`.
- Pronto quando: `npx vitest run src/settings/state.test.ts src/settings/logic.test.ts` passa.
- Depende de: P1

**P8: menu lateral**
- Arquivos: `settings/SettingsNav.tsx`, `settings/SettingsNav.css`
- Fazer: `SegmentedControl` (de `../SettingsControls`) Básico/Avançado no topo → `switchMode`, limpando busca e filtro. Básico: Equipe (`board`), Provedores (`box`), Geral (`gear`) por `basicHash`. Avançado como hoje. Filtros Alteradas/Pendentes só no Avançado; busca nos dois.
- Pronto quando: `npm run typecheck` sem erro nestes arquivos.
- Depende de: P1, P2

**P9: casca da tela, páginas provisórias**
- Arquivos: `settings/SettingsScreen.tsx`, `settings/base.css`, `settings/TeamPage.tsx`, `settings/BasicProvidersPage.tsx`, `settings/BasicGeneralPage.tsx`
- Fazer: criar as três páginas só com `<h1>` em `set-head` (sem props). `SettingsScreen`: no Básico, sem busca nem filtro, renderiza a página de `basicPage`; Equipe usa `.set-page.wide` (max-width 1000px); rolagem volta ao topo ao trocar modo ou página; `AppearanceCard` só no Geral do Avançado.
- Pronto quando: `npm run typecheck` sem erro nestes arquivos.
- Depende de: P1

**P10: entradas do app**
- Arquivos: `App.tsx`, `store.ts`, `CommandPalette.tsx`
- Fazer: trocar o par atual por `currentSettingsHash()` e `applySettingsHash()`. `openSettings(categoria)` → `openAdvanced`; sem categoria → `settingsMode.value = savedMode()`. Paleta: entradas das três páginas do Básico; as de categoria ganham "(avançado)".
- Pronto quando: `npm run typecheck` sem erro e `npx vitest run src/store.test.ts src/store.send.test.ts` passam.
- Depende de: P1

### Onda C
**P11: página Equipe**
- Arquivos: `settings/TeamPage.tsx`, `settings/TeamPage.css`
- Fazer: cartão "Quem faz o quê" (nº, etapa + frase, Modelo, Esforço, Reserva, seta → `openAdvanced(row.advanced)`); "Cota agora" (`QuotaMeters` de Claude e Codex; sem dados, "Sem leitura de cota ainda."); "Regras" (`SettingRow` dos `TEAM_RULES`, sem descrição). Linha "N ajustes seus diferem do recomendado" + botão "Restaurar o recomendado"; some com 0. Contexto: `view`, `caps`, `pending`, `pendingAwareGet(readPath, …)`. Aplicar edições em `batch` com `setPath`/`revert` de `state.ts`. Mostrar `fieldErrors` de `row.paths`. Abaixo de 860px: sem cabeçalho de colunas, reserva com rótulo "Reserva:".
- Pronto quando: `npm run typecheck` sem erro nestes arquivos.
- Depende de: P5, P6, P7, P9

**P12: Provedores do Básico**
- Arquivos: `settings/BasicProvidersPage.tsx`, `settings/BasicProvidersPage.css`, `settings/ProvidersPage.tsx` (só exportar `setEnabled` e `State`)
- Fazer: um cartão por provedor ligado em tom `ok`: tipo, estado, Modelos (se houver), Cota, "Na equipe" (`rolesOf`, ou "Fora da equipe"), seta → `openAdvanced('provedores')`. "Conectar mais": os que faltam entre gemini, openrouter, opencode e ollama, com o ganho, o estado e "Como conectar" (expansível: criar a chave, definir a variável de `keyInfo`, reiniciar o Capataz). Desligado sem pendência: botão "Ligar" (`setEnabled`). "Verificar de novo" = `load()`. Nunca pedir a chave na tela. Copilot, Antigravity e dsh fora de uso: linha "Outros: …" com link ao Avançado.
- Pronto quando: `npm run typecheck` sem erro nestes arquivos.
- Depende de: P5, P6, P9

**P13: Geral do Básico**
- Arquivos: `settings/BasicGeneralPage.tsx`, `settings/BasicGeneralPage.css`
- Fazer: `SettingRow` de `AutoResumeInterrupted`, `Memory.Enabled`, `Workspaces.AutoTitleEnabled`, `Update.Check` e `Update.Channel` (meta sobreposto na página: `segmented`, Estável/Beta). Tema: select com `PRESETS` de `theme.ts` + o tema próprio, se houver, por `setAppearance` de `store.ts`. Acesso remoto: `SwitchControl`; ligar = `setPath('Remote.Listen', '0.0.0.0:' + Port)`, desligar = null. Ligado, mostra a `SettingRow` do endereço e "Aberto para toda a rede; quem acessa de fora precisa do token."
- Pronto quando: `npm run typecheck` sem erro nestes arquivos.
- Depende de: P9

## Regras da Equipe
Para P4 e P5. Implementar reusando `providers.ts` (`PROVIDERS`, `providerStatus`, `providerEnabled`, `modelLabel`) e `logic.ts` (`fallbackOf`, `isLocked`, `isSameValue`). Caminhos sem diferenciar maiúsculas.
- **Disponível** = `providerStatus` em tom `ok`. `agy*` e `antigravity` → provedor `antigravity`; nome fora da lista aparece cru e conta como disponível. O valor atual sempre entra nas opções; se indisponível, com "(indisponível)".
- **Só-Claude** (espelha `src/Capataz.Core/Profiles.cs`): `Profile` = `claude-only`; ou `auto` com codex, dsh, gemini, opencode, copilot e antigravity desligados e nenhum `AcpWorkers.*` ligado. OpenRouter e Ollama não contam: não são workers.
- **plan** → `orquestracao`, "Divide o pedido em tarefas."
  - Opções: `claude:auto` "Claude · Automático", `claude:sonnet`, `claude:opus`, `claude:custom` "Claude · Personalizado" (só como estado atual); mais as de `Lead.Provider` disponíveis, com o modelo no rótulo (`Lead.CodexModel`, `Lead.GeminiModel`, `Lead.DshModel`, 1º de `OpenRouter.Models`).
  - Estado pelos 4 `Lead.ByComplexity.{trivial,simple,moderate,complex}.Model`: todos iguais a `fallbackOf` = auto; todos com o mesmo valor = fixo; senão custom.
  - Fixo grava os 4 + `Lead.Model`; auto reverte os 5. Esforço: mesma regra com `.Effort` e `Lead.Effort` (auto, low, medium, high, xhigh, max; custom só como estado). Lead que não é Claude: esforço null.
  - Reserva: `Lead.Fallback`. Se o novo planejador for a reserva atual, ela recebe o planejador anterior.
- **run** → `roteamento`, "Faz cada tarefa numa worktree. As simples têm ordem própria."
  - Usa `Router.Order.default`: disponíveis na ordem, com agente `Direct` por último. O Claude é direct, salvo `Workers.claude.Direct` = false ou só-Claude.
  - Escolha = 1º, reserva = 2º. Opções = disponíveis não direct; se não houver, o Claude. Escolher move o agente para a frente de `default` e preserva `simple`. Esforço null.
- **review** → `orquestracao`, "Confere o diff antes de integrar."
  - Opções: `off` "Não revisar" (`Critic.Enabled` false, reserva null) e as de `Critic.Provider` disponíveis. Modelo no rótulo: Claude = `Critic.Model` ?? `Lead.Model`; Gemini/OpenRouter = o `CriticModel` deles; outros = `Critic.Model`.
  - Escolher grava `Critic.Enabled` true e `Critic.Provider`; limpa `Critic.Model` (null) se o provedor mudou e havia valor; troca com `Critic.FallbackProvider` se coincidir. Esforço null.
- **repair** → `reparo`, "Corrige o que a verificação reprovou."
  - Normal: `same` "Quem executou" (`Repair.Rung1Worker` null) e as de `Repair.Rung1Worker` disponíveis, sem o Claude. Com `Repair.Rung1Attempts` 0, estado `none` "Direto na reserva"; escolher outra reverte `Rung1Attempts`, ou grava 1 se `fallbackOf` também for 0. Reserva "Claude · <ClaudeWorker.Model>", null com `Repair.Rung2Attempts` 0. Esforço null.
  - Só-Claude: modelo `Repair.ClaudeRung1Model` (sonnet, opus), esforço `Repair.ClaudeRung1Effort`, reserva "Claude · <Repair.ClaudeRung2Model>".
- `teamChanges`: compara `get(path)` com `fallbackOf`; devolve reverts só dos campos não travados.

## Ondas
| Onda | Tarefas | Verificação | Status |
|---|---|---|---|
| A | P1, P2, P3, P4 | `npx vitest run` dos arquivos de cada passo | concluída |
| B | P5, P6, P7, P8, P9, P10 | idem | concluída |
| C | P11, P12, P13 | `npm run typecheck` | concluída |

**Verificação final (depois da onda C):**
1. Em `src/Capataz.Web`: `npm test` e `npm run build` (inclui o typecheck; grava o `wwwroot`). `dotnet test` não é necessário: só a web mudou.
2. `git status --short`: só arquivos das listas, o `wwwroot` e o plano. `git ls-files --eol src/Capataz.Server/wwwroot`: html, js e css em `w/lf`.
3. No navegador, pelo coordenador: `node docs/arquivo/config-basico/mockups/server.cjs` (`http://127.0.0.1:5399`, configuração simulada). Parar só esse processo no fim. Conferir a 1280 e 390px, nos temas Prumo e Cal:
   - `#/config` abre Básico › Equipe; `#/config/roteamento` abre o Avançado; trocar de modo mantém o assunto; recarregar mantém o modo.
   - Planejar Automático → Opus → Automático zera as pendências; escolher o executor muda o 1º da ordem em Roteamento.
   - Restaurar, descartar e salvar funcionam; `MaxConcurrency` 999 volta como erro 400 e leva ao campo no Avançado.
   - Acesso remoto liga e desliga; sem rolagem lateral em 390px; sem erro no console.
