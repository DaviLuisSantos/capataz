# Configurações: modo Básico + Avançado
Status: aprovado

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
- Textos da UI em pt-BR; comentários em inglês; arquivos em LF; nenhuma dependência nova.
- Desenho em `D:/Projetos/capataz/artifacts/config-ui/` (`Equipe.html`, `Provedores.html`, `Geral.html`, `kit.css`). Copie a disposição e os textos; use as classes e variáveis de tema do projeto (`settings/base.css`, `SettingRow.css`), nunca o `kit.css`. Os valores vêm do servidor, não do desenho.
- Comandos em `src/Capataz.Web`: `npm run typecheck` e `npx vitest run <arquivo>`. Não rode `npm run build`: é da verificação da onda.
- Todo controle tem rótulo acessível e respeita `readOnly` e campos travados (`isLocked`).

## T1: modo, rotas, estado e provedores
- Arquivos: `settings/types.ts`, `settings/route.ts`, `settings/route.test.ts`, `settings/meta/index.ts`, `settings/state.ts`, `settings/providers.ts`, `settings/providers.test.ts`, `settings/QuotaMeters.tsx`, `settings/QuotaMeters.css`, `types.ts`; provisórios: `settings/TeamPage.tsx`, `settings/BasicProvidersPage.tsx`, `settings/BasicGeneralPage.tsx`
- Fazer:
  - Primeiro, as três páginas provisórias (só o `<h1>` em `set-head`) e os contratos de `types.ts` e `route.ts`.
  - `meta/index.ts`: `orquestracao` vira título "Equipe", ícone `board`. Ordem: orquestracao, provedores, roteamento, orcamento, reparo, execucao, memoria, integracoes, geral, sistema. Ids não mudam.
  - `state.ts`: `fail()` em erro 400 usa `openAdvanced(categoria)`; `newUrl` em `applyNow` usa `currentSettingsHash()`.
  - `providerStatus`: OpenCode instalado com `caps.openRouterKey === false` → warn "Falta a chave OPENROUTER_API_KEY". Claude/Codex com `claudeFound`/`codexFound === false` → "Não instalado"; nunca "Pronto" para os dois.
  - `quotaWindows` e `QuotaMeters`: uma barra por janela (rótulo, barra, %), `usage` de `../store`, `role="img"` com `aria-label`, cor `--vezt` a partir de 85%.
- Pronto quando: `npx vitest run src/settings/route.test.ts src/settings/state.test.ts src/settings/providers.test.ts src/settings/logic.test.ts src/settings/meta` passa, com testes novos para: ida e volta das rotas do Básico; link de categoria abre o Avançado sem trocar a preferência salva; `switchMode` mantém o par; OpenCode sem chave.
- Depende de: - | modelo: sonnet | esforço: medium

## T2: lógica da Equipe
- Arquivos: `settings/team.ts`, `settings/team.test.ts`
- Fazer: implementar o contrato reusando `providers.ts` (`PROVIDERS`, `providerStatus`, `providerEnabled`, `modelLabel`) e `logic.ts` (`fallbackOf`, `isLocked`, `isSameValue`). Caminhos sem diferenciar maiúsculas.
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
- Pronto quando: `npx vitest run src/settings/team.test.ts` passa com 3 testes: Claude automático ↔ fixo grava e reverte os 5 campos; escolher o executor preserva `simple` e ignora indisponível e Claude; reparo muda entre perfil normal e só-Claude.
- Depende de: - | modelo: sonnet | esforço: medium

## T3: casca, menu e entradas
- Arquivos: `settings/SettingsScreen.tsx`, `settings/SettingsNav.tsx`, `settings/SettingsNav.css`, `settings/base.css`, `App.tsx`, `store.ts`, `CommandPalette.tsx`
- Fazer:
  - `SettingsNav`: `SegmentedControl` (de `../SettingsControls`) Básico/Avançado no topo → `switchMode`, limpando busca e filtro. Básico: Equipe (`board`), Provedores (`box`), Geral (`gear`) por `basicHash`. Avançado como hoje. Filtros Alteradas/Pendentes só no Avançado; busca nos dois.
  - `SettingsScreen`: no Básico, sem busca nem filtro, renderiza a página de `basicPage`; a Equipe usa `.set-page.wide` (max-width 1000px). A rolagem volta ao topo também ao trocar modo ou página. Enquanto carrega, `AppearanceCard` só no Geral do Avançado.
  - `App.tsx` e `store.ts`: trocar o par atual por `currentSettingsHash()` e `applySettingsHash()`. `openSettings(categoria)` → `openAdvanced`; sem categoria → `settingsMode.value = savedMode()`. `Rail.tsx` não muda.
  - `CommandPalette.tsx`: entradas das três páginas do Básico; as de categoria ganham "(avançado)".
- Pronto quando: `npm run typecheck` sem erro nestes arquivos e `npx vitest run src/store.test.ts src/store.send.test.ts src/settings/route.test.ts` passa.
- Depende de: T1 | modelo: sonnet | esforço: medium

## T4: página Equipe
- Arquivos: `settings/TeamPage.tsx`, `settings/TeamPage.css`
- Fazer:
  - Cartão "Quem faz o quê" (nº, etapa + frase, Modelo, Esforço, Reserva, seta → `openAdvanced(row.advanced)`); "Cota agora" (`QuotaMeters` de Claude e Codex; sem dados, "Sem leitura de cota ainda."); "Regras" (`SettingRow` dos `TEAM_RULES`, sem descrição).
  - Linha "N ajustes seus diferem do recomendado" + botão "Restaurar o recomendado"; some com 0.
  - Contexto: `view`, `caps`, `pending` e `pendingAwareGet(readPath, …)`. Aplicar edições em `batch` com `setPath`/`revert` de `state.ts`. Mostrar `fieldErrors` de `row.paths`.
  - Abaixo de 860px: sem cabeçalho de colunas, reserva com rótulo "Reserva:".
- Pronto quando: `npm run typecheck` sem erro nestes arquivos.
- Depende de: T1, T2 | modelo: sonnet | esforço: medium

## T5: Provedores e Geral do Básico
- Arquivos: `settings/BasicProvidersPage.tsx`, `settings/BasicProvidersPage.css`, `settings/BasicGeneralPage.tsx`, `settings/BasicGeneralPage.css`, `settings/ProvidersPage.tsx` (só exportar `setEnabled` e `State`)
- Fazer, Provedores:
  - Um cartão por provedor ligado em tom `ok`: tipo, estado, Modelos (se houver), Cota, "Na equipe" (`rolesOf`, ou "Fora da equipe"), seta → `openAdvanced('provedores')`.
  - "Conectar mais": os que faltam entre gemini, openrouter, opencode e ollama, com o ganho, o estado e "Como conectar" (expansível: criar a chave, definir a variável de `keyInfo`, reiniciar o Capataz). Desligado sem pendência: botão "Ligar" (`setEnabled`). "Verificar de novo" = `load()`. Nunca pedir a chave na tela.
  - Copilot, Antigravity e dsh fora de uso: linha "Outros: …" com link ao Avançado.
- Fazer, Geral:
  - `SettingRow` de `AutoResumeInterrupted`, `Memory.Enabled`, `Workspaces.AutoTitleEnabled`, `Update.Check` e `Update.Channel` (meta sobreposto na página: `segmented`, Estável/Beta).
  - Tema: select com `PRESETS` de `theme.ts` + o tema próprio, se houver, por `setAppearance` de `store.ts`.
  - Acesso remoto: `SwitchControl`; ligar = `setPath('Remote.Listen', '0.0.0.0:' + Port)`, desligar = null. Ligado, mostra a `SettingRow` do endereço e "Aberto para toda a rede; quem acessa de fora precisa do token."
- Pronto quando: `npm run typecheck` sem erro nestes arquivos.
- Depende de: T1, T2 | modelo: sonnet | esforço: medium

## Ondas
| Onda | Tarefas | Verificação | Status |
|---|---|---|---|
| 1 | T1, T2 → T3, T4, T5 | ver abaixo | concluída |

**Verificação da onda 1 (final):**
1. Em `src/Capataz.Web`: `npm test` e `npm run build` (inclui o typecheck; grava o `wwwroot`). `dotnet test` não é necessário: só a web mudou.
2. `git status --short`: só arquivos das listas, o `wwwroot` e o plano. `git ls-files --eol src/Capataz.Server/wwwroot`: html, js e css em `w/lf`.
3. No navegador, pelo coordenador: `node D:/Projetos/capataz/artifacts/config-ui/server.cjs` (`http://127.0.0.1:5399`, configuração simulada). Parar só esse processo no fim. Conferir a 1280 e 390px, nos temas Prumo e Cal:
   - `#/config` abre Básico › Equipe; `#/config/roteamento` abre o Avançado; trocar de modo mantém o assunto; recarregar mantém o modo.
   - Planejar Automático → Opus → Automático zera as pendências; escolher o executor muda o 1º da ordem em Roteamento.
   - Restaurar, descartar e salvar funcionam; `MaxConcurrency` 999 volta como erro 400 e leva ao campo no Avançado.
   - Acesso remoto liga e desliga; sem rolagem lateral em 390px; sem erro no console.
