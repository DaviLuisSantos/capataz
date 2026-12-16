# Plano: Redesenho da tela de Configurações
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: configuracoes-ui | Criado: 2026-12-16 | Limite de turnos: 40
Verificação final: `npm --prefix src/Capataz.Web run typecheck && npm --prefix src/Capataz.Web test && npm --prefix src/Capataz.Web run build && dotnet test Capataz.sln`
Sujos antes: PLAN.md, docs/superpowers/specs/2026-12-16-configuracoes-ui-design.md

Desenho: `docs/superpowers/specs/2026-12-16-configuracoes-ui-design.md`.
Linha de base em 2026-12-16: typecheck limpo, 89 testes web passando.

## Contratos

Base dos caminhos: `W` = `src/Capataz.Web/src`. Stack: Preact + `@preact/signals`, sem dependência nova. Interface em português do Brasil; comentários de código em inglês, como no resto do projeto. O projeto só testa lógica pura (`*.test.ts`, ambiente node): nenhum teste importa `.tsx` nem `.css`.

### `W/settings/types.ts` (T1)
```ts
import type { ConfigField } from '../types';
export type SettingsCategoryId = 'geral' | 'execucao' | 'provedores' | 'orquestracao' | 'roteamento'
  | 'orcamento' | 'reparo' | 'memoria' | 'integracoes' | 'sistema';
export type SettingTier = 'essential' | 'advanced' | 'expert';
export type ControlKind = /* igual ao atual de settingsMeta.ts */;
export type StructuredEditorId = /* o atual, sem 'providers-list' */;
export interface SettingsCategory { id: SettingsCategoryId; title: string; subtitle: string; icon: string }
export interface SettingMeta {
  /* todos os campos atuais, mais: */
  dependsOn?: { path: string; equals?: unknown };  // equals ausente = true
  provider?: ProviderId;                           // aparece no detalhe do provedor
}
export type PartialMeta = Partial<Omit<SettingMeta, 'category'>>;
export type ProviderId = 'claude' | 'codex' | 'gemini' | 'antigravity' | 'openrouter' | 'ollama' | 'opencode' | 'copilot' | 'dsh';
export type PendingChange = { kind: 'set'; value: unknown } | { kind: 'remove' };
export type FilterMode = 'all' | 'modified' | 'pending';
export type ApplyPhase = 'idle' | 'saving' | 'restarting' | 'waiting' | 'failed';
export interface FieldItem { f: ConfigField; meta: SettingMeta }
export interface GroupView { name: string; essential: FieldItem[]; more: FieldItem[] }
```

### `W/settings/meta/` (T1 cria com os textos atuais; T2 a T4 completam)
Um arquivo por categoria (`geral.ts`, `execucao.ts`, `provedores.ts`, `orquestracao.ts`, `roteamento.ts`, `orcamento.ts`, `reparo.ts`, `memoria.ts`, `integracoes.ts`, `sistema.ts`), cada um com `export const META: Record<string, PartialMeta>`. A categoria é dada pelo arquivo.
`meta/index.ts`: `SETTINGS_CATEGORIES`, `metaFor(f: ConfigField): SettingMeta`, `isCurated(path: string): boolean`.
Títulos, na ordem do menu: Geral, Execução, Provedores, Agentes (`orquestracao`), Roteamento, Limites e cotas (`orcamento`), Reparo, Memória e projetos, Integrações, Sistema.

### `W/settings/route.ts` (T1)
```ts
export const settingsCategory: Signal<SettingsCategoryId>;            // padrão 'geral'
export const isSettingsHash: (hash: string) => boolean;               // '#/config' ou '#/config/...'
export const parseSettingsHash: (hash: string) => SettingsCategoryId; // inválido = 'geral'
export const settingsHash: (c: SettingsCategoryId) => string;         // '#/config/<id>'
```

### `W/settings/logic.ts` (T5, funções puras)
```ts
export const ORIGIN_LABEL: Record<ConfigOrigin, string>;
export function isSameValue(a: unknown, b: unknown): boolean;     // cópia da de SettingsControls.tsx
export function isSecretField(f: ConfigField): boolean;
export function isModified(f: ConfigField): boolean;            // origin machine | env | cli
export function isLocked(f: ConfigField): boolean;              // origin env | cli
export function fallbackOf(f: ConfigField): unknown;
export function currentOf(f: ConfigField, restartPending: boolean): unknown;
export function valueOf(f: ConfigField, p: PendingChange | undefined, restartPending: boolean): unknown;
export function dependencyMet(meta: SettingMeta, get: (path: string) => unknown): boolean;
export function groupFields(items: FieldItem[], opts: { get: (p: string) => unknown; pending: Record<string, PendingChange>; errors: Record<string, string> }): GroupView[];
export function searchFields(items: FieldItem[], query: string): FieldItem[];
export function buildPatch(pending: Record<string, PendingChange>): ConfigPatch;
export function parseFieldErrors(body: string): Record<string, string>;
export function nextPort(view: ConfigView, currentPort: number): number | null; // porta nova se vai mudar
```
`logic.ts` e `state.ts` só usam `import type` de arquivos `.tsx`, para os testes rodarem em node.
Regras de `groupFields`: item com `structuredEditor` ou `provider` fica fora; `legacy` só entra se `isModified` ou pendente; dependência não atendida sai, salvo se pendente ou com erro; pendente ou com erro sobe de `more` para `essential`; `essential` e `more` mantêm a ordem dos arquivos de meta.
Regra de `searchFields`: ignora acentos e caixa; procura em rótulo, descrição, grupo, categoria e chave; todas as palavras precisam casar; inclui legado e `Providers.*`.

### `W/settings/state.ts` (T5, signals de módulo: a alteração pendente sobrevive a sair da tela)
```ts
export const view: Signal<ConfigView | null>;
export const caps: Signal<MachineCapabilities | null>;
export const pending: Signal<Record<string, PendingChange>>;
export const fieldErrors: Signal<Record<string, string>>;
export const query: Signal<string>;
export const filterMode: Signal<FilterMode>;
export const forbidden: Signal<boolean>;
export const message: Signal<{ tone: 'ok' | 'error'; text: string } | null>;
export const apply: Signal<{ phase: ApplyPhase; runningJobs: number; newUrl?: string }>;
export const baseDiff: Signal<string | null>;
export const items: ReadonlySignal<FieldItem[]>;
export const readOnly: ReadonlySignal<boolean>;
export const pendingCount: ReadonlySignal<number>;
export function fieldAt(path: string): ConfigField | undefined;  // sem diferenciar caixa
export function readPath(path: string): unknown;                 // pendente, senão atual
export function load(): Promise<void>;
export function setPath(path: string, value: unknown): void;     // igual ao atual = tira de pending
export function revert(f: ConfigField): void;
export function discard(): void;
export function saveOnly(): Promise<boolean>;
export function saveAndApply(): Promise<void>;
export function applyNow(force: boolean): Promise<void>;
export function promote(f: ConfigField): Promise<void>;
export function prune(): Promise<void>;
export function editorContext(): EditorContext;                  // para SettingsControls.tsx
```
Fluxo de `saveAndApply`: `PUT /config/machine` → `POST /config/apply?whenIdle=true` → `restarting` ou `waiting`. Nas duas fases, consulta `GET /config` (a cada 1 s e 5 s), tolera falha de rede e termina quando `pendingRestart === false`. `restarting` sem resposta por 60 s vira `failed`. Erro 409 ou 500 vira `failed` com a mensagem, e as alterações continuam salvas. Se `nextPort` devolver porta, não consulta: preenche `newUrl`.

### `W/SettingsControls.tsx` (T6, mesmo caminho)
Mantém os exports `SemanticControl`, `EditorContext`, `PendingChange`, `formatValue`, `isSameValue` e os editores `RouterOrderEditor`, `LeadComplexityEditor`, `AntigravityProfilesEditor`, `WorkersCatalogEditor`, `McpServersEditor`, `AcpWorkersEditor`, `DependencySyncRulesEditor`, `NotifiersEditor`. `SwitchControl` passa a ser exportado.

### Componentes (ondas 2 e 3)
```ts
// W/settings/SettingRow.tsx (T7)
export function SettingRow(p: { item: FieldItem; breadcrumb?: boolean }): JSX.Element;
export function SettingGroup(p: { group: GroupView }): JSX.Element;
// W/settings/ProvidersPage.tsx (T8)
export function ProvidersPage(): JSX.Element;
// W/settings/AppearanceCard.tsx e SystemPage.tsx (T9)
export function AppearanceCard(): JSX.Element;
export function SystemPage(): JSX.Element;
// W/settings/SettingsNav.tsx, SaveBar.tsx, Notices.tsx (T10)
export function SettingsNav(p: { onBack: () => void }): JSX.Element;
export function SaveBar(): JSX.Element | null;
export function Notices(): JSX.Element;
```
Leem e gravam só por `state.ts`. `SettingRow` põe `data-path={f.path}` e `tabIndex={-1}` na raiz.

### Visual
- `W/settings/base.css` (T1): classes `set-shell`, `set-main`, `set-page` (largura máxima 760px, centralizada), `set-head`, `set-card`, `set-card-title`, `set-row`, `set-row-text`, `set-row-control`, `set-more`, `set-dot` (`ok`, `warn`, `off`).
- Cada componente tem o próprio CSS ao lado (`SettingRow.css`, `ProvidersPage.css`, `SettingsNav.css`, `SaveBar.css`), prefixo `set-`, importado pelo próprio `.tsx`.
- Só variáveis de `W/styles.css` (`--bg*`, `--line*`, `--fg*`, `--muted`, `--purple`, `--r-*`), para os três temas funcionarem. Sem cor fixa.
- Linha: texto 13px e descrição 12px `--muted`; controle alinhado à direita; divisória `--line`; abaixo de 760px o controle desce. Nada de caixa alta ou fonte mono no rótulo.
- Acessível por teclado, foco visível, `aria-expanded` em tudo que abre, `prefers-reduced-motion` respeitado.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `npm --prefix src/Capataz.Web run typecheck && npm --prefix src/Capataz.Web test` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `npm --prefix src/Capataz.Web run typecheck && npm --prefix src/Capataz.Web test` | correções: 0
- [x] Onda 2: T7 ✓, T9 ✓, T10 ✓, T11 ✓ | verificação: `npm --prefix src/Capataz.Web run typecheck && npm --prefix src/Capataz.Web test` | correções: 0
- [x] Onda 3: T8 ✓, T13 ✓ | verificação: `npm --prefix src/Capataz.Web run typecheck && npm --prefix src/Capataz.Web test && dotnet test Capataz.sln` | correções: 0
- [x] Onda 4: T12 ✓ | verificação: `npm --prefix src/Capataz.Web run typecheck && npm --prefix src/Capataz.Web test && npm --prefix src/Capataz.Web run build` | correções: 0
- [x] Onda 5: T14 ✓ | verificação: a verificação final | correções: 0

## T1
- O que: criar a base compartilhada dos Contratos.
  - `types.ts`, `route.ts` (com teste) e `base.css`.
  - `meta/*.ts`: distribuir as entradas de `EXACT` de `W/settingsMeta.ts` sem mudar textos. `geral`: `Profile`, `Port`, `DirectAnswer`, `GitSync`, `AutoResumeInterrupted`. `execucao`: o resto da antiga `geral`. As demais ficam na categoria que já têm; `Router.*` de ritmo de cota fica em `orcamento`.
  - `meta/index.ts`: `metaFor` com a inferência atual de categoria, grupo e controle e os padrões de editor estruturado, adaptada às novas categorias. `Providers.*` vai para `sistema`, com `legacy: true` e rótulo "Catálogo de provedores (sem efeito)".
  - `provider` nos campos de `provedores`: prefixos `ClaudeWorker.`→claude, `Codex*`→codex, `Gemini.`→gemini, `Antigravity.`→antigravity, `OpenRouter.`→openrouter, `Ollama.`→ollama, `OpenCode.`→opencode, `Copilot.`→copilot, `Dsh.`→dsh.
  - `W/settingsMeta.ts` vira reexport de `./settings/meta` e `./settings/types`. `W/Settings.tsx` recebe só o mínimo para compilar: sai o cartão `providers-list`, com o `case` e o import. `W/SettingsControls.tsx` não muda.
  - `W/test/config-fields.json`: gerar de `GET http://127.0.0.1:5317/config` (só leitura) com, por campo, apenas `path`, `type`, `description`, `choices`, `nullable`, `secret`. Remover de `description` o trecho `(variável X: definida|ausente)` e trocar nomes de perfis em `Antigravity.Profiles.<nome>` por `exemplo`, sem repetir caminhos. Nenhum valor de configuração entra no arquivo. Se o servidor não responder, reporte BLOQUEADA.
- Arquivos: `src/Capataz.Web/src/settings/types.ts`, `src/Capataz.Web/src/settings/route.ts`, `src/Capataz.Web/src/settings/route.test.ts`, `src/Capataz.Web/src/settings/base.css`, `src/Capataz.Web/src/settings/meta/index.ts`, `src/Capataz.Web/src/settings/meta/{geral,execucao,provedores,orquestracao,roteamento,orcamento,reparo,memoria,integracoes,sistema}.ts`, `src/Capataz.Web/src/settingsMeta.ts`, `src/Capataz.Web/src/Settings.tsx`, `src/Capataz.Web/src/test/config-fields.json`
- Depende de: nada
- Pronto quando: todos os nomes dos Contratos de T1 existem; nenhuma entrada de `EXACT` se perdeu; `route.test.ts` cobre hash válido, inválido e sem seção; a fixture não tem valores nem caminhos do disco.
- modelo: sonnet | esforço: high

## T2
- O que: completar os textos de `geral`, `execucao` e `provedores`. Cada campo de `config-fields.json` que cai nessas categorias ganha entrada com `label`, `description`, `group`, `tier` e `control`, inclusive `CodexPrice.*`, `Dsh.Price.*` e os campos de Gemini, OpenRouter, OpenCode, Copilot e Ollama hoje sem rótulo.
  - Rótulo: até 45 caracteres, sem nome de classe nem chave. Descrição: uma frase dizendo o efeito, até 140 caracteres. Use a `description` em inglês da fixture e, na dúvida, o comentário em `src/Capataz.Core/CapatazOptions.cs`. Não invente efeito.
  - `tier: 'essential'` só para o que alguém muda no uso normal: no máximo 5 por grupo.
  - `dependsOn` onde a opção só vale com outra ligada (ex.: `ConcurrencyReserveMb` → `AutoConcurrency`; `Dsh.MinBalance` → `Dsh.CheckBalance`; `CodexAppServer*` → `CodexUseAppServer`).
  - Grupos de `provedores`: "Modelos", "Acesso", "Limites", "Preços", "Desempenho" (o provedor já vem de `provider`).
- Arquivos: `src/Capataz.Web/src/settings/meta/geral.ts`, `src/Capataz.Web/src/settings/meta/execucao.ts`, `src/Capataz.Web/src/settings/meta/provedores.ts`
- Depende de: T1
- Pronto quando: todo campo não estruturado dessas categorias na fixture tem rótulo e descrição em português.
- modelo: sonnet | esforço: medium

## T3
- O que: o mesmo de T2, com as mesmas regras de texto, para `orquestracao` e `roteamento`.
  - `orquestracao`: grupos "Planejamento", "Exploração e pesquisa", "Reuso de planos", "Crítico", "Advisor", "Scout", "Teste de reprodução", "Corrida", "Custos e limites". `Critic.*`, `Advisor.*`, `Scout.*` e `WaveReview.*` dependem do próprio `.Enabled`; `Repro.HoldOnCompileError` depende de `Repro.Mode` igual a `auto`.
  - `roteamento`: "Roteador", "Planejamento para workers econômicos", "Seleção multidimensional", "Bandit", "Contexto", "Duelos". `Router.*` depende de `Router.Enabled` só quando `CapatazOptions.cs` confirmar.
  - Explique em linguagem comum: Lead, Crítico, Advisor, Scout, Repro, Race, Bandit, Duelo, shadow.
  - `choiceLabels` em português para todo campo com `choices` que não sejam nomes próprios.
- Arquivos: `src/Capataz.Web/src/settings/meta/orquestracao.ts`, `src/Capataz.Web/src/settings/meta/roteamento.ts`
- Depende de: T1
- Pronto quando: todo campo não estruturado dessas categorias na fixture tem rótulo e descrição em português.
- modelo: sonnet | esforço: medium

## T4
- O que: o mesmo de T2, com as mesmas regras de texto, para `orcamento`, `reparo`, `memoria`, `integracoes` e `sistema`.
  - `StuckDetection.*`, `CircuitBreaker.*`, `DependencySync.*` e `Memory.*` dependem do próprio `.Enabled`; `Telemetry.Otlp.*` só faz sentido com `Endpoint`, o que fica dito na descrição.
  - `Memory.UseOllama` e `Memory.UseOpenRouter` continuam `legacy`.
- Arquivos: `src/Capataz.Web/src/settings/meta/orcamento.ts`, `src/Capataz.Web/src/settings/meta/reparo.ts`, `src/Capataz.Web/src/settings/meta/memoria.ts`, `src/Capataz.Web/src/settings/meta/integracoes.ts`, `src/Capataz.Web/src/settings/meta/sistema.ts`
- Depende de: T1
- Pronto quando: todo campo não estruturado dessas categorias na fixture tem rótulo e descrição em português.
- modelo: sonnet | esforço: medium

## T5
- O que: `logic.ts` e `state.ts` conforme os Contratos, levando para lá o comportamento de `W/Settings.tsx` (`setPath`, `revertField`, `deletePath`, `removePendingPrefix`, `fail`, `promote`, `prune`, `apply`). Erro 400 preenche `fieldErrors`, leva `settingsCategory` à categoria do primeiro campo e limpa a busca. Erro 403 liga `forbidden`. `pending` com alteração registra `beforeunload`. Só um ciclo de consulta por vez.
  - `logic.test.ts`: agrupamento (legado, dependência, pendente que sobe, erro que sobe), busca sem acento, patch, `valueOf` com reinício pendente, `nextPort`.
  - `state.test.ts`, com `fetch` simulado e timers falsos: sucesso, `waiting` que conclui, 409, tempo esgotado, troca de porta, valor igual ao atual sai de `pending`.
- Arquivos: `src/Capataz.Web/src/settings/logic.ts`, `src/Capataz.Web/src/settings/logic.test.ts`, `src/Capataz.Web/src/settings/state.ts`, `src/Capataz.Web/src/settings/state.test.ts`
- Depende de: T1
- Pronto quando: os Contratos estão completos e os testes cobrem os casos listados.
- modelo: sonnet | esforço: high | skills: superpowers:test-driven-development

## T6
- O que: limpar `SettingsControls.tsx`.
  - Remover `ProvidersListEditor`, `PROVIDER_FIELD_CONFIGS`, `PROVIDER_TYPE_LABELS`, `PROVIDER_TYPES`, `ProviderField` e `ProviderType`.
  - `SwitchControl`: exportar e tirar o texto "Ligado/Desligado" visível (o estado segue em `aria-checked`).
  - `SegmentedControl`: setas do teclado movem a seleção, com `tabIndex` móvel. `ratio` deixa de mostrar "fator 0,80".
  - Rótulos técnicos em português: "Enabled:" → "Ativo", "Rank de custo" → "Prioridade de custo", "override" → "ajuste".
  - Corrigir a criação em `AntigravityProfilesEditor.addProfile` e em `WorkersCatalogEditor`: gravam chaves minúsculas (`enabled`, `model`), mas a leitura procura `Enabled`, `Model`, e o item recém-criado aparece vazio. Usar a grafia maiúscula.
  - `WorkersCatalogEditor` e `AntigravityProfilesEditor`: cada item recolhido por padrão (nome, estado e modelo), com `aria-expanded`.
- Arquivos: `src/Capataz.Web/src/SettingsControls.tsx`
- Depende de: T1
- Pronto quando: os exports do Contrato existem, nada de `Providers.` resta no arquivo, e o perfil recém-criado mostra o modelo preenchido.
- modelo: sonnet | esforço: medium

## T7
- O que: `SettingRow` e `SettingGroup`.
  - Esquerda: rótulo e descrição; com `breadcrumb`, "Categoria › Grupo" acima. Direita: `SemanticControl`. Listas, JSON e segredos em mapa ocupam a largura toda, abaixo do texto.
  - Ponto de "alterado" ao lado do rótulo só se `isModified` ou pendente. Nada de selo "padrão".
  - Menu "⋯" (botão visível ao passar o mouse, com foco ou em tela de toque): chave com "Copiar", origem, valor da base, "Voltar pra base" e "Promover pra base" (só com `view.baseOrigin === 'repo'`, valor da máquina e nada pendente). Fecha com Esc e clique fora, devolvendo o foco.
  - Bloqueado por ambiente ou CLI: controle desabilitado e a frase "Definido por variável de ambiente" ou "Definido na linha de comando".
  - Valor salvo ainda não aplicado: "Vale após reiniciar". Segredo nunca mostra valor. Erro com `role="alert"`.
  - `SettingGroup`: cartão com título, essenciais e "Mostrar mais (N)" com `aria-expanded`. Sem essenciais, o botão continua visível.
- Arquivos: `src/Capataz.Web/src/settings/SettingRow.tsx`, `src/Capataz.Web/src/settings/SettingRow.css`
- Depende de: T5, T6
- Pronto quando: todos os itens acima estão implementados com as assinaturas do Contrato.
- modelo: sonnet | esforço: high | skills: frontend-design:frontend-design

## T8
- O que: página de provedores.
  - `providers.ts` (puro, testado): `PROVIDERS`, com `id`, `name`, `kind` ("API", "Assinatura" ou "Local"), `enabledPath`, `modelPath` e `quotaSource`; e `providerStatus(id, get, caps, fields)`, que devolve `{ tone: 'ok' | 'warn' | 'off'; text: string }`.
  - Liga/desliga pelas chaves reais: `Gemini.Enabled`, `OpenRouter.Enabled`, `Ollama.Enabled`, `OpenCode.Enabled`, `Copilot.Enabled`; `Workers.claude.Enabled`, `Workers.codex.Enabled`, `Workers.dsh.Enabled` (ausente ou nulo = ligado). Antigravity não tem interruptor: mostra "N de M perfis ativos".
  - Estado: desligado → "Desligado"; chave ausente (descrição de `*.ApiKeyVariable` com "ausente") → "Falta a chave X"; Ollama sem resposta → "Não está respondendo"; OpenCode, dsh ou agy não encontrados (`caps`) → "Não instalado"; senão "Pronto". Sem dado para afirmar (Claude, Codex, Copilot) → "Ligado", nunca "Pronto".
  - Lista: linha com ponto de estado, nome, tipo, modelo atual, cota usada quando houver (`claudeUsage`, `codexUsage`, `antigravityUsage` de `W/store.ts`), interruptor e seta. Só a área da linha abre o detalhe, não o interruptor.
  - Detalhe na mesma página, com "← Provedores", estado e os campos com aquele `provider`, por `SettingGroup`. Antigravity inclui `AntigravityProfilesEditor`. O foco vai ao título ao abrir e volta à linha ao fechar.
  - Variável de chave: mostrar o nome da variável e se está definida; nunca pedir a chave em si.
  - Importa `SettingGroup` de `./SettingRow` (T7).
- Arquivos: `src/Capataz.Web/src/settings/ProvidersPage.tsx`, `src/Capataz.Web/src/settings/ProvidersPage.css`, `src/Capataz.Web/src/settings/providers.ts`, `src/Capataz.Web/src/settings/providers.test.ts`
- Depende de: T5, T6, T7
- Pronto quando: os nove provedores aparecem, nenhum controle grava em `Providers.*`, e os testes cobrem cada estado.
- modelo: sonnet | esforço: high | skills: frontend-design:frontend-design

## T9
- O que:
  - `AppearanceCard`: tema (`THEMES`, `THEME_LABELS`, `setTheme`) em três opções e notificações (`notifyEnabled`, `toggleNotify`), de `W/store.ts`. Nota: "Vale na hora, só neste navegador". Com a permissão negada pelo navegador, dizer isso.
  - `SystemPage`: leva `MachineDiagnostics` e `windowsOf` de `W/Settings.tsx`, com textos em português (nada de `Dsh.ApiKeyVariable` como rótulo), caminhos com "Copiar", e as ações "Remover exceções repetidas" (`prune`) e "Recarregar" (`load`).
- Arquivos: `src/Capataz.Web/src/settings/AppearanceCard.tsx`, `src/Capataz.Web/src/settings/SystemPage.tsx`
- Depende de: T5
- Pronto quando: as duas telas usam só `state.ts`, `store.ts` e as classes de `base.css`.
- modelo: sonnet | esforço: medium

## T10
- O que:
  - `SettingsNav`: "← Voltar", busca (`query`; Esc limpa), seções com ícone (`Icon` de `W/ui.tsx`, só nomes existentes) e contagem de pendentes; links `<a href={settingsHash(id)}>` com `aria-current`. Abaixo: "Alteradas (N)" e "Pendentes (N)" para `filterMode`. Escolher uma seção limpa busca e filtro. Abaixo de 860px, vira barra horizontal rolável no topo.
  - `SaveBar`: some sem pendências, exceto em `restarting`, `waiting` e `failed`. Botões "Descartar", "Ver alterações" (tabela opção, de, para; rótulo em português; segredo como "oculto"), "Só salvar" e "Salvar e aplicar" (principal). Textos: "Reiniciando o servidor…", "Será aplicado quando N job(s) terminarem" com "Aplicar agora" (`applyNow(true)`, confirmado por `dialog` de `W/store.ts`, avisando quantos jobs param), falha com "Tentar de novo".
  - `Notices`: somente leitura, erro de leitura, base com problema, base com alteração não commitada (comando e `baseDiff`), alteração salva e não aplicada com "Aplicar", `message` e `newUrl` como link.
- Arquivos: `src/Capataz.Web/src/settings/SettingsNav.tsx`, `src/Capataz.Web/src/settings/SettingsNav.css`, `src/Capataz.Web/src/settings/SaveBar.tsx`, `src/Capataz.Web/src/settings/SaveBar.css`, `src/Capataz.Web/src/settings/Notices.tsx`
- Depende de: T5
- Pronto quando: cada `ApplyPhase` tem texto e ação, e tudo funciona só com teclado.
- modelo: sonnet | esforço: high | skills: frontend-design:frontend-design

## T11
- O que: navegação. `W/App.tsx` e `W/store.ts` passam a usar `isSettingsHash`, `parseSettingsHash` e `settingsHash` onde hoje comparam com `SETTINGS_HASH`; o endereço acompanha `settingsCategory`, e `hashchange` atualiza o signal.
  - `openSettings(category?: SettingsCategoryId)` e `closeSettings()` em `store.ts`. `closeSettings` volta à sessão em foco e troca o hash.
  - `App.tsx`: classe `settings-mode` na raiz `.app` enquanto `settingsOpen`. A `Sidebar` continua montada e é escondida por CSS (`.side`, `.side-resizer` e a barra de abas; `.app` com uma coluna só), para não perder o estado dela. CSS em `W/settings/mode.css`, importado por `App.tsx`. Continua renderizando `./Settings` até T12.
  - `CommandPalette.tsx`: uma ação por seção ("Configurações: Provedores" etc.).
  - `vite.config.ts`: incluir `/config`, `/workers` e `/workspaces` no proxy, confirmando as rotas que o `store.ts` e o `workspaces.ts` chamam.
- Arquivos: `src/Capataz.Web/src/App.tsx`, `src/Capataz.Web/src/store.ts`, `src/Capataz.Web/src/settings/mode.css`, `src/Capataz.Web/src/CommandPalette.tsx`, `src/Capataz.Web/vite.config.ts`
- Depende de: T1
- Pronto quando: `#/config/provedores` abre a seção após recarregar, voltar/avançar funciona, e os testes de `store` seguem válidos.
- modelo: sonnet | esforço: medium

## T12
- O que: montar a tela e apagar a antiga.
  - `SettingsScreen.tsx`: `load()` e `refreshHeader()` ao montar; importa `base.css`; `SettingsNav` + `Notices` + página + `SaveBar`. `geral` começa com `AppearanceCard`; `provedores` é `ProvidersPage`; `sistema` começa com `SystemPage`; as demais usam `groupFields` + `SettingGroup`.
  - Editores estruturados, com título e frase em português: `lead-complexity` em Agentes; `router-order`, `workers-catalog` e `acp-workers` em Roteamento; `dependency-sync-rules` em Reparo; `mcp-servers` e `notifiers` em Integrações. `antigravity-profiles` fica em `ProvidersPage`.
  - Busca ou filtro ativo: lista única com `breadcrumb`, incluindo editores cujas palavras-chave casem (levar `keywords` de `STRUCTURED_CARDS`), e "Nada encontrado para X" com botão de limpar. Campos estruturados alterados continuam visíveis em "Alteradas".
  - Erro de validação: rola até `[data-path]` e foca.
  - `App.tsx` passa a importar `SettingsScreen`. Apagar `W/Settings.tsx` e `W/settingsMeta.ts`; o import de tipo em `SettingsControls.tsx` aponta para `./settings/types`.
  - `styles.css`: remover as regras `.cfg-*` e `.settings` que nenhum `.tsx` usa mais; manter as dos controles e editores.
  - `meta/coverage.test.ts`: todo campo não estruturado da fixture passa em `isCurated` e tem descrição; todo `dependsOn.path` existe na fixture; nenhum caminho aparece em dois arquivos de meta.
- Arquivos: `src/Capataz.Web/src/settings/SettingsScreen.tsx`, `src/Capataz.Web/src/settings/meta/coverage.test.ts`, `src/Capataz.Web/src/App.tsx`, `src/Capataz.Web/src/Settings.tsx`, `src/Capataz.Web/src/settingsMeta.ts`, `src/Capataz.Web/src/SettingsControls.tsx`, `src/Capataz.Web/src/styles.css`
- Depende de: T2, T3, T4, T7, T8, T9, T10, T11
- Pronto quando: toda opção é alcançável por seção ou busca, os arquivos antigos sumiram e não há import quebrado.
- modelo: sonnet | esforço: high

## T13
- O que:
  - `ConfigSchema.IsSecret`: nome terminado em `PerToken` não é segredo. Teste: `ContextRouting.CharsPerToken` não é segredo; `Remote.Token` e `Telemetry.Otlp.Headers` continuam sendo.
  - `README.md`, parágrafo "Settings screen": seções com link, página de provedores, "Salvar e aplicar" e o novo nome de "Limpar redundâncias". Manter o inglês do arquivo.
  - `SETTINGS_PROVIDERS_IMPROVEMENT_PLAN.md`: nota no topo dizendo que foi substituído pelo desenho de 2026-12-16 e que `Providers.*` não é usado na execução.
- Arquivos: `src/Capataz.Core/Config/ConfigSchema.cs`, `tests/Capataz.Tests/ConfigEndpointsTests.cs`, `README.md`, `SETTINGS_PROVIDERS_IMPROVEMENT_PLAN.md`
- Depende de: nada
- Pronto quando: o teste novo existe e o README descreve a tela nova.
- modelo: sonnet | esforço: low

## T14
- O que: testar no navegador contra um servidor isolado e corrigir o que aparecer. Autorizado a rodar os comandos abaixo.
  - **Nunca** grave pela porta 5317 nem em `%LOCALAPPDATA%\Capataz`: são o servidor e a configuração reais do usuário. Nunca use "Promover pra base": grava em `config/base.json` do repositório.
  - Subir: `Capataz__DataDirectory=<pasta nova no scratchpad> Capataz__Port=5399 dotnet run --project src/Capataz.Server`, em segundo plano, depois do build da onda 4. Abrir `http://127.0.0.1:5399/#/config`. Ao final, encerrar só os processos iniciados aqui, inclusive o que nascer do reinício.
  - Roteiro: cada seção nos três temas; 1440×900 e 375×812; link direto e recarregar; voltar e avançar; sair e voltar com pendência; busca com e sem acento; "Mostrar mais"; dependência do Crítico; provedor ligado e desligado; detalhe de Antigravity; Porta como bloqueada pelo ambiente; erro de validação; "Só salvar"; "Salvar e aplicar" até a faixa sumir; menu "⋯" e barra de salvar só com teclado; console sem erros.
  - Depois das correções, rodar `npm --prefix src/Capataz.Web run build` para atualizar `wwwroot`.
- Arquivos: `src/Capataz.Web/src/settings/*.tsx`, `src/Capataz.Web/src/settings/*.css`, `src/Capataz.Web/src/settings/*.ts`, `src/Capataz.Web/src/SettingsControls.tsx`, `src/Capataz.Web/src/App.tsx`, `src/Capataz.Web/src/styles.css`, `src/Capataz.Server/wwwroot/**`
- Depende de: T12, T13
- Pronto quando: o relatório lista cada item do roteiro como passou ou falhou, `config/base.json` não mudou e os processos iniciados foram encerrados.
- modelo: sonnet | esforço: high

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 17 de 40
Correções por onda: Onda 0: 0, Onda 1: 0, Onda 2: 0, Onda 3: 0, Onda 4: 0, Onda 5: 0
Tarefas que precisaram de correção: nenhuma na verificação (T14 parou no limite de 40 turnos do agente e foi retomada uma vez; ela corrigiu 4 defeitos vistos no navegador)
Tarefas bloqueadas: nenhuma
