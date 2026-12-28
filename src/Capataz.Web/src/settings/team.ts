// Pure logic of the "Equipe" page: what each role of the team is set to and which edits a choice makes.
import { t } from '../i18n';
import type { ConfigField, MachineCapabilities } from '../types';
import { fallbackOf, isLocked, isSameValue } from './logic';
import { PROVIDERS, modelLabel, providerEnabled, providerInUse, providerStatus } from './providers';
import type { ProviderId, SettingsCategoryId } from './types';

export type TeamRole = 'plan' | 'run' | 'review' | 'repair' | 'route' | 'texts';
export interface TeamContext { fields: ConfigField[]; get: (path: string) => unknown; caps: MachineCapabilities | null }
export interface TeamChoice { value: string; label: string }
export type TeamEdit = { path: string; value: unknown } | { path: string; revert: true };
export interface TeamRow {
  role: TeamRole; title: string; description: string; advanced: SettingsCategoryId;
  choice: string; choices: TeamChoice[];
  effort: string | null; efforts: TeamChoice[];
  reserve: string | null;
  locked: boolean;
  paths: string[];
}

export const TEAM_RULES = ['Budget.MonthlyMoneyUsd', 'MaxConcurrency', 'Critic.AutoRepairBlocking'] as const;

const TIERS = ['trivial', 'simple', 'moderate', 'complex'] as const;
const TITLES: Record<TeamRole, string> = {
  plan: t('settings.team.plan'), run: t('settings.team.run'), review: t('settings.team.review'), repair: t('settings.team.repair'),
  route: t('settings.team.route'), texts: t('settings.team.texts'),
};
const EFFORT_LABELS: Record<string, string> = {
  auto: t('settings.team.effortAuto'), low: t('settings.team.effortLow'), medium: t('settings.team.effortMedium'),
  high: t('settings.team.effortHigh'), xhigh: t('settings.team.effortXhigh'), max: t('settings.team.effortMax'),
  custom: t('settings.team.effortCustom'),
};
const PLAN_EFFORTS = ['auto', 'low', 'medium', 'high', 'xhigh', 'max'];
const REPAIR_EFFORTS = ['low', 'medium', 'high', 'xhigh', 'max'];

const lower = (s: unknown) => (typeof s === 'string' ? s.trim().toLowerCase() : '');
const text = (v: unknown) => (typeof v === 'string' ? v.trim() : '');
const find = (ctx: TeamContext, path: string) => ctx.fields.find((f) => f.path.toLowerCase() === path.toLowerCase());
const real = (ctx: TeamContext, path: string) => find(ctx, path)?.path ?? path;
const read = (ctx: TeamContext, path: string) => ctx.get(real(ctx, path));
const set = (ctx: TeamContext, path: string, value: unknown): TeamEdit => ({ path: real(ctx, path), value });
const revert = (ctx: TeamContext, path: string): TeamEdit => ({ path: real(ctx, path), revert: true });
const fallbackValue = (ctx: TeamContext, path: string) => { const f = find(ctx, path); return f ? fallbackOf(f) : undefined; };
const lockedAny = (ctx: TeamContext, paths: string[]) => paths.some((p) => { const f = find(ctx, p); return f ? isLocked(f) : false; });
const choiceLabels = (values: string[], labels: Record<string, string>): TeamChoice[] =>
  values.map((v) => ({ value: v, label: labels[v] ?? v }));

/** The provider a name stands for; Antigravity answers to `agy*`; null for a name outside the list (an ACP worker). */
function providerOfName(name: string): ProviderId | null {
  const n = lower(name);
  if (n.startsWith('agy') || n === 'antigravity') return 'antigravity';
  return PROVIDERS.find((p) => p.id === n)?.id ?? null;
}

function available(ctx: TeamContext, name: string): boolean {
  const id = providerOfName(name);
  if (!id) return true;
  return providerStatus(id, ctx.get, ctx.caps, ctx.fields).tone === 'ok';
}

function nameLabel(name: string): string {
  const id = providerOfName(name);
  const base = id ? PROVIDERS.find((p) => p.id === id)!.name : name;
  const n = lower(name);
  return id === 'antigravity' && n.startsWith('agy-') ? `${base} · ${name.slice(4)}` : base;
}

function modelOf(ctx: TeamContext, id: ProviderId | null): string {
  const info = PROVIDERS.find((p) => p.id === id);
  return info?.modelPath ? modelLabel(read(ctx, info.modelPath)) : '';
}

const orUnavailable = (label: string, ok: boolean) => (ok ? label : t('settings.team.unavailable', { label }));

function withModel(ctx: TeamContext, name: string, model?: string): string {
  const id = providerOfName(name);
  const m = model !== undefined ? modelLabel(model) : modelOf(ctx, id);
  return m ? `${nameLabel(name)} · ${m}` : nameLabel(name);
}

/** Mirrors Profiles.IsClaudeOnly on the server. */
function claudeOnly(ctx: TeamContext): boolean {
  const profile = lower(read(ctx, 'Profile'));
  if (profile === 'claude-only') return true;
  if (profile !== 'auto') return false;
  const others: ProviderId[] = ['codex', 'dsh', 'gemini', 'opencode', 'copilot', 'antigravity'];
  if (others.some((id) => providerInUse(id, ctx.get, ctx.fields))) return false;
  return !ctx.fields.some((f) => /^AcpWorkers\.[^.]+\.Enabled$/i.test(f.path) && ctx.get(f.path) === true);
}

/** Names offered by a choice field of the server, with the current value always among them. */
function providerNames(ctx: TeamContext, path: string, current: string): string[] {
  const names = (find(ctx, path)?.choices ?? []).filter((c) => c.trim() !== '');
  const out = names.filter((n) => available(ctx, n));
  if (current && !out.some((n) => lower(n) === lower(current))) out.push(current);
  return out;
}

// ------------------------------------------------------------------ Plan

const tierPaths = (suffix: 'Model' | 'Effort') => TIERS.map((t) => `Lead.ByComplexity.${t}.${suffix}`);
const PLAN_PATHS = [
  'Lead.Provider', 'Lead.Fallback', 'Lead.Model', 'Lead.Effort', ...tierPaths('Model'), ...tierPaths('Effort'),
];

/** auto: all tiers at their fallback; fixed: all with one value; custom otherwise. */
function tierState(ctx: TeamContext, suffix: 'Model' | 'Effort'): { state: 'auto' | 'fixed' | 'custom'; value: string } {
  const paths = tierPaths(suffix);
  const values = paths.map((p) => read(ctx, p));
  if (paths.every((p, i) => isSameValue(values[i], fallbackValue(ctx, p)))) return { state: 'auto', value: 'auto' };
  const first = values[0];
  if (values.every((v) => isSameValue(v, first)) && text(first)) return { state: 'fixed', value: text(first) };
  return { state: 'custom', value: 'custom' };
}

function leadModelLabel(ctx: TeamContext, provider: string): string {
  switch (lower(provider)) {
    case 'codex': return text(read(ctx, 'Lead.CodexModel'));
    case 'gemini': return text(read(ctx, 'Lead.GeminiModel'));
    case 'dsh': return text(read(ctx, 'Lead.DshModel'));
    case 'anthropic': return modelLabel(read(ctx, 'Anthropic.Model'));
    case 'openrouter': {
      const models = read(ctx, 'OpenRouter.Models');
      return modelLabel(Array.isArray(models) ? models.filter((m) => text(m)).slice(0, 1) : models);
    }
    default: return '';
  }
}

function planRow(ctx: TeamContext): TeamRow & { choiceId: ProviderId | null; reserveId: ProviderId | null } {
  const provider = text(read(ctx, 'Lead.Provider')) || 'claude';
  const isClaude = lower(provider) === 'claude';
  const model = tierState(ctx, 'Model');
  const choices: TeamChoice[] = [
    { value: 'claude:auto', label: `Claude · ${EFFORT_LABELS.auto}` },
    { value: 'claude:sonnet', label: 'Claude · Sonnet' },
    { value: 'claude:opus', label: 'Claude · Opus' },
  ];
  let choice: string;
  if (!isClaude) {
    choice = provider;
  } else if (model.state === 'custom') {
    choice = 'claude:custom';
    choices.push({ value: 'claude:custom', label: `Claude · ${EFFORT_LABELS.custom}` });
  } else {
    choice = `claude:${model.value}`;
    if (!choices.some((c) => c.value === choice)) choices.push({ value: choice, label: `Claude · ${modelLabel(model.value)}` });
  }
  for (const n of providerNames(ctx, 'Lead.Provider', isClaude ? '' : provider)) {
    if (lower(n) === 'claude') continue;
    choices.push({ value: n, label: orUnavailable(withModel(ctx, n, leadModelLabel(ctx, n)), available(ctx, n)) });
  }

  let effort: string | null = null;
  let efforts: TeamChoice[] = [];
  if (isClaude) {
    const e = tierState(ctx, 'Effort');
    effort = e.value;
    const values = PLAN_EFFORTS.includes(e.value) || e.state === 'custom' ? [...PLAN_EFFORTS] : [...PLAN_EFFORTS, e.value];
    if (e.state === 'custom') values.push('custom');
    efforts = choiceLabels(values, EFFORT_LABELS);
  }
  const fb = text(read(ctx, 'Lead.Fallback'));
  return {
    role: 'plan', title: TITLES.plan, description: t('settings.team.planDescription'), advanced: 'orquestracao',
    choice, choices, effort, efforts, reserve: fb ? withModel(ctx, fb, leadModelLabel(ctx, fb)) : null,
    locked: lockedAny(ctx, PLAN_PATHS), paths: PLAN_PATHS,
    choiceId: providerOfName(provider), reserveId: fb ? providerOfName(fb) : null,
  };
}

/** Works only where it is chosen, so no choice here leaves it behind as a reserve. */
const PAID_API = 'anthropic';

function swapReserve(ctx: TeamContext, edits: TeamEdit[], pathFb: string, oldProvider: string, next: string) {
  // The paid API never becomes a reserve by itself: replaced, it leaves the role.
  if (lower(read(ctx, pathFb)) === lower(next) && oldProvider) edits.push(set(ctx, pathFb, lower(oldProvider) === PAID_API ? null : oldProvider));
}

function planModelEdits(ctx: TeamContext, value: string): TeamEdit[] {
  const edits: TeamEdit[] = [];
  const old = text(read(ctx, 'Lead.Provider')) || 'claude';
  if (value.startsWith('claude:')) {
    const model = value.slice(7);
    if (model === 'custom') return [];
    if (lower(old) !== 'claude') {
      edits.push(set(ctx, 'Lead.Provider', 'claude'));
      swapReserve(ctx, edits, 'Lead.Fallback', old, 'claude');
    }
    const paths = [...tierPaths('Model'), 'Lead.Model'];
    for (const p of paths) edits.push(model === 'auto' ? revert(ctx, p) : set(ctx, p, model));
    return edits;
  }
  if (lower(old) !== lower(value)) edits.push(set(ctx, 'Lead.Provider', value));
  swapReserve(ctx, edits, 'Lead.Fallback', old, value);
  return edits;
}

function planEffortEdits(ctx: TeamContext, value: string): TeamEdit[] {
  if (value === 'custom') return [];
  return [...tierPaths('Effort'), 'Lead.Effort'].map((p) => (value === 'auto' ? revert(ctx, p) : set(ctx, p, value)));
}

// ------------------------------------------------------------------ Run

const RUN_PATHS = ['Router.Order.default'];

function orderList(ctx: TeamContext): string[] {
  const v = read(ctx, 'Router.Order.default');
  return Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string' && x.trim() !== '') : [];
}

function isDirect(ctx: TeamContext, name: string, only: boolean): boolean {
  const n = lower(name);
  const flag = read(ctx, `Workers.${n}.Direct`);
  if (n === 'claude') return !(flag === false || only);
  return flag === true;
}

/** Available workers in the order of `default`, the ones with a Direct agent last. */
function runOrdered(ctx: TeamContext): { names: string[]; plain: string[] } {
  const only = claudeOnly(ctx);
  const names = orderList(ctx).filter((n) => available(ctx, n));
  const ordered = [...names.filter((n) => !isDirect(ctx, n, only)), ...names.filter((n) => isDirect(ctx, n, only))];
  const plain = names.filter((n) => !isDirect(ctx, n, only));
  return { names: ordered, plain };
}

function runRow(ctx: TeamContext): TeamRow & { choiceId: ProviderId | null; reserveId: ProviderId | null } {
  const { names, plain } = runOrdered(ctx);
  const options = plain.length > 0 ? plain : ['claude'];
  const choice = names[0] ?? 'claude';
  const choices = options.map((n) => ({ value: n, label: withModel(ctx, n) }));
  // Outside the order until it is chosen here.
  if (!names.some((n) => lower(n) === PAID_API) && providerEnabled(PAID_API, ctx.get) && available(ctx, PAID_API)) {
    choices.push({ value: PAID_API, label: withModel(ctx, PAID_API) });
  }
  if (!choices.some((c) => lower(c.value) === lower(choice))) choices.push({ value: choice, label: withModel(ctx, choice) });
  const second = names[1];
  return {
    role: 'run', title: TITLES.run, description: t('settings.team.runDescription'),
    advanced: 'roteamento', choice, choices, effort: null, efforts: [],
    reserve: second ? withModel(ctx, second) : null, locked: lockedAny(ctx, RUN_PATHS), paths: RUN_PATHS,
    choiceId: providerOfName(choice), reserveId: second ? providerOfName(second) : null,
  };
}

function runModelEdits(ctx: TeamContext, value: string): TeamEdit[] {
  if (!available(ctx, value)) return [];
  if (!runRow(ctx).choices.some((c) => lower(c.value) === lower(value))) return [];
  const rest = orderList(ctx).filter((n) => lower(n) !== lower(value) && lower(n) !== PAID_API);
  return [set(ctx, 'Router.Order.default', [value, ...rest])];
}

// ------------------------------------------------------------------ Review

const REVIEW_PATHS = ['Critic.Enabled', 'Critic.Provider', 'Critic.Model', 'Critic.FallbackProvider'];

function criticModel(ctx: TeamContext, provider: string): string {
  switch (lower(provider)) {
    case 'claude': return text(read(ctx, 'Critic.Model')) || text(read(ctx, 'Lead.Model'));
    case 'gemini': return text(read(ctx, 'Gemini.CriticModel'));
    case 'openrouter': return text(read(ctx, 'OpenRouter.CriticModel'));
    case 'anthropic': return text(read(ctx, 'Critic.Model')) || text(read(ctx, 'Anthropic.Model'));
    default: return text(read(ctx, 'Critic.Model'));
  }
}

function reviewRow(ctx: TeamContext): TeamRow & { choiceId: ProviderId | null; reserveId: ProviderId | null } {
  const enabled = read(ctx, 'Critic.Enabled') !== false;
  const provider = text(read(ctx, 'Critic.Provider'));
  const choices: TeamChoice[] = [{ value: 'off', label: t('settings.team.noReview') }];
  for (const n of providerNames(ctx, 'Critic.Provider', enabled ? provider : '')) {
    choices.push({ value: n, label: orUnavailable(withModel(ctx, n, criticModel(ctx, n)), available(ctx, n)) });
  }
  const fb = text(read(ctx, 'Critic.FallbackProvider'));
  const reserve = enabled && fb ? withModel(ctx, fb, criticModel(ctx, fb)) : null;
  return {
    role: 'review', title: TITLES.review, description: t('settings.team.reviewDescription'), advanced: 'orquestracao',
    choice: enabled ? provider : 'off', choices, effort: null, efforts: [], reserve,
    locked: lockedAny(ctx, REVIEW_PATHS), paths: REVIEW_PATHS,
    choiceId: enabled ? providerOfName(provider) : null, reserveId: reserve && fb ? providerOfName(fb) : null,
  };
}

function reviewModelEdits(ctx: TeamContext, value: string): TeamEdit[] {
  if (value === 'off') return [set(ctx, 'Critic.Enabled', false)];
  const old = text(read(ctx, 'Critic.Provider'));
  const edits: TeamEdit[] = [set(ctx, 'Critic.Enabled', true), set(ctx, 'Critic.Provider', value)];
  if (lower(old) !== lower(value) && text(read(ctx, 'Critic.Model'))) edits.push(set(ctx, 'Critic.Model', null));
  swapReserve(ctx, edits, 'Critic.FallbackProvider', old, value);
  return edits;
}

// ------------------------------------------------------------------ Repair

const REPAIR_PATHS = [
  'Repair.Rung1Worker', 'Repair.Rung1Attempts', 'Repair.Rung2Attempts', 'Repair.ClaudeRung1Model', 'Repair.ClaudeRung1Effort',
];

function repairRow(ctx: TeamContext): TeamRow & { choiceId: ProviderId | null; reserveId: ProviderId | null } {
  const base = { role: 'repair' as const, title: TITLES.repair, description: t('settings.team.repairDescription'), advanced: 'reparo' as const };
  if (claudeOnly(ctx)) {
    const model = text(read(ctx, 'Repair.ClaudeRung1Model'));
    const effort = text(read(ctx, 'Repair.ClaudeRung1Effort'));
    const models = ['sonnet', 'opus'];
    if (model && !models.includes(model)) models.push(model);
    const efforts = [...REPAIR_EFFORTS];
    if (effort && !efforts.includes(effort)) efforts.push(effort);
    return {
      ...base, choice: model, choices: models.map((m) => ({ value: m, label: `Claude · ${modelLabel(m)}` })),
      effort, efforts: choiceLabels(efforts, EFFORT_LABELS),
      reserve: `Claude · ${modelLabel(read(ctx, 'Repair.ClaudeRung2Model'))}`, locked: lockedAny(ctx, REPAIR_PATHS), paths: REPAIR_PATHS,
      choiceId: 'claude', reserveId: 'claude',
    };
  }
  const worker = text(read(ctx, 'Repair.Rung1Worker'));
  const none = read(ctx, 'Repair.Rung1Attempts') === 0;
  const choices: TeamChoice[] = [{ value: 'same', label: t('settings.team.sameWorker') }];
  if (none) choices.push({ value: 'none', label: t('settings.team.straightToReserve') });
  for (const n of providerNames(ctx, 'Repair.Rung1Worker', worker)) {
    if (lower(n) === 'claude') continue;
    choices.push({ value: n, label: orUnavailable(withModel(ctx, n), available(ctx, n)) });
  }
  const hasReserve = read(ctx, 'Repair.Rung2Attempts') !== 0;
  const choice = none ? 'none' : worker || 'same';
  return {
    ...base, choice, choices, effort: null, efforts: [],
    reserve: hasReserve ? `Claude · ${modelLabel(read(ctx, 'ClaudeWorker.Model'))}` : null,
    locked: lockedAny(ctx, REPAIR_PATHS), paths: REPAIR_PATHS,
    choiceId: choice === 'same' || choice === 'none' ? null : providerOfName(choice), reserveId: hasReserve ? 'claude' : null,
  };
}

function repairModelEdits(ctx: TeamContext, value: string): TeamEdit[] {
  if (claudeOnly(ctx)) return [set(ctx, 'Repair.ClaudeRung1Model', value)];
  if (value === 'none') return [set(ctx, 'Repair.Rung1Attempts', 0)];
  const edits: TeamEdit[] = [value === 'same' ? revert(ctx, 'Repair.Rung1Worker') : set(ctx, 'Repair.Rung1Worker', value)];
  if (read(ctx, 'Repair.Rung1Attempts') === 0) {
    edits.push(fallbackValue(ctx, 'Repair.Rung1Attempts') === 0 ? set(ctx, 'Repair.Rung1Attempts', 1) : revert(ctx, 'Repair.Rung1Attempts'));
  }
  return edits;
}

// ------------------------------------------------------------------ Route and texts

// The short text calls: the router picks the worker of each task; the texts are thread titles and memory lessons.
// Each one tries its ordered list and takes the first provider that answers; the second one shown is the reserve.
const ROUTE_PATHS = ['Router.Providers', 'Router.Provider', 'Router.Fallback'];
const TEXT_PATHS = ['Memory.Providers', 'Memory.UseOpenRouter', 'Memory.UseOllama'];
/** Mirrors ClaudeRouter.Supported and the writers of ThreadTitleGenerator and RepoMemoryConsolidator, on the server. */
const ROUTE_SUPPORTED = ['claude', 'codex', 'dsh', 'ollama', 'gemini', 'openrouter', PAID_API];
const TEXT_SUPPORTED = ['openrouter', 'ollama', PAID_API];

const strings = (v: unknown): string[] =>
  Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string' && x.trim() !== '').map((x) => lower(x)) : [];
const unique = (names: string[]) => names.filter((n, i) => n !== '' && names.indexOf(n) === i);

/** The OpenAiCompatible entries (Groq, Cerebras and those the user added): all of them serve every text call. */
function compatibleNames(ctx: TeamContext): string[] {
  return unique(ctx.fields.map((f) => /^OpenAiCompatible\.([^.]+)\.Enabled$/i.exec(f.path)?.[1].toLowerCase() ?? ''));
}

/** Mirrors RoutingOptions.EffectiveProviders and RepoMemoryOptions.EffectiveProviders. */
function textList(ctx: TeamContext, role: 'route' | 'texts'): string[] {
  if (role === 'route') {
    const list = strings(read(ctx, 'Router.Providers'));
    return unique(list.length > 0 ? list : [lower(read(ctx, 'Router.Provider')) || 'claude', lower(read(ctx, 'Router.Fallback'))]);
  }
  const list = strings(read(ctx, 'Memory.Providers'));
  if (list.length > 0) return unique(list);
  return [read(ctx, 'Memory.UseOpenRouter') === true ? 'openrouter' : '', read(ctx, 'Memory.UseOllama') === true ? 'ollama' : '']
    .filter((n) => n !== '');
}

function textRow(ctx: TeamContext, role: 'route' | 'texts'): TeamRow & { choiceId: ProviderId | null; reserveId: ProviderId | null } {
  const list = textList(ctx, role);
  const supported = [...(role === 'route' ? ROUTE_SUPPORTED : TEXT_SUPPORTED), ...compatibleNames(ctx)];
  const choice = list[0] ?? 'off';
  const choices: TeamChoice[] = list.length === 0 ? [{ value: 'off', label: t('settings.team.noText') }] : [];
  for (const n of unique([...supported.filter((n) => available(ctx, n)), ...(list[0] ? [list[0]] : [])])) {
    const model = n === PAID_API ? text(read(ctx, 'Anthropic.TextModel')) || undefined : undefined;
    choices.push({ value: n, label: orUnavailable(withModel(ctx, n, model), available(ctx, n)) });
  }
  const second = list[1];
  const paths = role === 'route' ? ROUTE_PATHS : TEXT_PATHS;
  return {
    role, title: TITLES[role],
    description: role === 'route' ? t('settings.team.routeDescription') : t('settings.team.textsDescription'),
    advanced: role === 'route' ? 'roteamento' : 'memoria',
    choice, choices, effort: null, efforts: [], reserve: second ? withModel(ctx, second) : null,
    locked: lockedAny(ctx, paths), paths,
    choiceId: list[0] ? providerOfName(list[0]) : null, reserveId: second ? providerOfName(second) : null,
  };
}

/** The chosen provider goes first; the others keep their order behind it. */
function textModelEdits(ctx: TeamContext, role: 'route' | 'texts', value: string): TeamEdit[] {
  if (value === 'off' || !available(ctx, value)) return [];
  const rest = textList(ctx, role).filter((n) => n !== lower(value) && n !== PAID_API);
  return [set(ctx, role === 'route' ? 'Router.Providers' : 'Memory.Providers', [lower(value), ...rest])];
}

// ------------------------------------------------------------------ API

function internalRows(ctx: TeamContext) {
  return [planRow(ctx), runRow(ctx), reviewRow(ctx), repairRow(ctx), textRow(ctx, 'route'), textRow(ctx, 'texts')];
}

export function teamRows(ctx: TeamContext): TeamRow[] {
  return internalRows(ctx).map(({ choiceId: _c, reserveId: _r, ...row }) => row);
}

export function chooseModel(ctx: TeamContext, role: TeamRole, value: string): TeamEdit[] {
  switch (role) {
    case 'plan': return planModelEdits(ctx, value);
    case 'run': return runModelEdits(ctx, value);
    case 'review': return reviewModelEdits(ctx, value);
    case 'repair': return repairModelEdits(ctx, value);
    case 'route':
    case 'texts': return textModelEdits(ctx, role, value);
  }
}

export function chooseEffort(ctx: TeamContext, role: TeamRole, value: string): TeamEdit[] {
  if (role === 'plan') return planEffortEdits(ctx, value);
  if (role === 'repair' && claudeOnly(ctx)) return [set(ctx, 'Repair.ClaudeRung1Effort', value)];
  return [];
}

/** Rows and rules whose fields differ from their fallback, and the reverts of those fields (the locked ones are left). */
export function teamChanges(ctx: TeamContext): { count: number; edits: TeamEdit[] } {
  const groups: string[][] = [...internalRows(ctx).map((r) => r.paths), ...TEAM_RULES.map((p) => [p])];
  const edits: TeamEdit[] = [];
  let count = 0;
  for (const paths of groups) {
    let changed = false;
    for (const p of paths) {
      const f = find(ctx, p);
      if (!f || isLocked(f) || isSameValue(ctx.get(f.path), fallbackOf(f))) continue;
      changed = true;
      edits.push({ path: f.path, revert: true });
    }
    if (changed) count++;
  }
  return { count, edits };
}

/** What a provider does in the team, in the interface language: ['Plan', 'backup for Review']. */
export function rolesOf(ctx: TeamContext, id: ProviderId): string[] {
  const out: string[] = [];
  for (const r of internalRows(ctx)) {
    if (r.choiceId === id) out.push(r.title);
    if (r.reserveId === id) out.push(t('settings.team.reserveOf', { role: r.title }));
  }
  return out;
}
