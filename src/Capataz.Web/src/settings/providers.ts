// The providers of the settings screen and what can be said about each one from the configuration and the machine probe.
import { t, tn } from '../i18n';
import type { ConfigField, MachineCapabilities, UsageEntry } from '../types';
import { metaFor } from './meta';
import type { PendingChange, ProviderId } from './types';

export interface ProviderInfo {
  id: ProviderId;
  name: string;
  /** How it is paid or run, in the interface language. */
  kind: string;
  /** Null when the provider has no switch of its own (Antigravity is switched per profile). */
  enabledPath: string | null;
  modelPath: string | null;
  /** Id of the provider's entry in `GET /usage`; `agy` also stands for its scoped entries. Null when nothing is read. */
  usageId: string | null;
}

const API = t('settings.providers.kindApi');
const SUBSCRIPTION = t('settings.providers.kindSubscription');
const LOCAL = t('settings.providers.kindLocal');

export const PROVIDERS: readonly ProviderInfo[] = [
  { id: 'claude', name: 'Claude', kind: SUBSCRIPTION, enabledPath: 'Workers.claude.Enabled', modelPath: 'ClaudeWorker.Model', usageId: 'claude' },
  { id: 'codex', name: 'Codex', kind: SUBSCRIPTION, enabledPath: 'Workers.codex.Enabled', modelPath: 'Workers.codex.Models', usageId: 'codex' },
  // Billed per token to a key; `claude` is the subscription.
  { id: 'anthropic', name: 'Anthropic API', kind: API, enabledPath: 'Anthropic.Enabled', modelPath: 'Anthropic.Model', usageId: 'anthropic' },
  { id: 'gemini', name: 'Gemini', kind: API, enabledPath: 'Gemini.Enabled', modelPath: 'Gemini.Model', usageId: 'gemini' },
  { id: 'antigravity', name: 'Antigravity', kind: SUBSCRIPTION, enabledPath: null, modelPath: null, usageId: 'agy' },
  { id: 'openrouter', name: 'OpenRouter', kind: API, enabledPath: 'OpenRouter.Enabled', modelPath: 'OpenRouter.Models', usageId: 'openrouter' },
  { id: 'ollama', name: 'Ollama', kind: LOCAL, enabledPath: 'Ollama.Enabled', modelPath: 'Ollama.Model', usageId: null },
  { id: 'opencode', name: 'OpenCode', kind: API, enabledPath: 'OpenCode.Enabled', modelPath: 'OpenCode.Models', usageId: 'opencode' },
  { id: 'copilot', name: 'GitHub Copilot', kind: SUBSCRIPTION, enabledPath: 'Copilot.Enabled', modelPath: 'Copilot.Model', usageId: null },
  { id: 'dsh', name: 'DeepSeek', kind: API, enabledPath: 'Workers.dsh.Enabled', modelPath: 'Dsh.Model', usageId: 'deepseek' },
  // Presets of OpenAiCompatible: text calls only (router, titles, memory), not code workers.
  { id: 'groq', name: 'Groq', kind: API, enabledPath: 'OpenAiCompatible.groq.Enabled', modelPath: 'OpenAiCompatible.groq.Models', usageId: null },
  { id: 'cerebras', name: 'Cerebras', kind: API, enabledPath: 'OpenAiCompatible.cerebras.Enabled', modelPath: 'OpenAiCompatible.cerebras.Models', usageId: null },
  { id: 'nvidia', name: 'NVIDIA NIM', kind: API, enabledPath: 'OpenAiCompatible.nvidia.Enabled', modelPath: 'OpenAiCompatible.nvidia.Models', usageId: null },
];

/** Where to get what a provider needs: the page that creates its API key and the one that installs it. */
export interface ProviderLinks {
  key?: string;
  /** The account the key page belongs to, when it is another provider's (OpenCode uses OpenRouter's key). */
  keyAccount?: string;
  install?: string;
  /** The server endpoint that takes the pasted key (`POST /config/keys/<id>`), when it can be given on the screen. */
  keyTarget?: 'gemini' | 'openrouter' | 'dsh' | 'groq' | 'cerebras' | 'nvidia' | 'anthropic';
}

export const PROVIDER_LINKS: Record<ProviderId, ProviderLinks> = {
  claude: { install: 'https://code.claude.com/docs/en/setup' },
  codex: { install: 'https://developers.openai.com/codex/cli' },
  anthropic: { key: 'https://platform.claude.com/settings/keys', keyTarget: 'anthropic' },
  gemini: { key: 'https://aistudio.google.com/apikey', keyTarget: 'gemini' },
  antigravity: { install: 'https://antigravity.google/download' },
  openrouter: { key: 'https://openrouter.ai/settings/keys', keyTarget: 'openrouter' },
  ollama: { install: 'https://ollama.com/download' },
  opencode: { key: 'https://openrouter.ai/settings/keys', keyAccount: 'OpenRouter', install: 'https://opencode.ai/docs/', keyTarget: 'openrouter' },
  copilot: { install: 'https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/install-copilot-cli' },
  dsh: { key: 'https://platform.deepseek.com/api_keys', keyTarget: 'dsh' },
  groq: { key: 'https://console.groq.com/keys', keyTarget: 'groq' },
  // Cerebras publishes no direct link to its keys page: the console opens on it, under "API Keys".
  cerebras: { key: 'https://cloud.cerebras.ai/', keyTarget: 'cerebras' },
  nvidia: { key: 'https://build.nvidia.com/settings/api-keys', keyTarget: 'nvidia' },
};

/** Starts OpenRouter's OAuth on the server; it comes back to the providers page with the key saved. */
export const OPENROUTER_CONNECT_URL = '/config/openrouter/connect';

/** Whether the provider connects through OpenRouter's OAuth (one click instead of a pasted key). */
export const connectsWithOpenRouter = (id: ProviderId): boolean => PROVIDER_LINKS[id].keyTarget === 'openrouter';

const KEY_VARIABLE_PATHS: Partial<Record<ProviderId, string>> = {
  anthropic: 'Anthropic.ApiKeyVariable',
  gemini: 'Gemini.ApiKeyVariable',
  openrouter: 'OpenRouter.ApiKeyVariable',
  dsh: 'Dsh.ApiKeyVariable',
  groq: 'OpenAiCompatible.groq.ApiKeyVariable',
  cerebras: 'OpenAiCompatible.cerebras.ApiKeyVariable',
  nvidia: 'OpenAiCompatible.nvidia.ApiKeyVariable',
};

type Get = (path: string) => unknown;

export type ProviderTone = 'ok' | 'warn' | 'off';
export interface ProviderStatus { tone: ProviderTone; text: string }

const infoOf = (id: ProviderId) => PROVIDERS.find((p) => p.id === id)!;

export function providerEnabled(id: ProviderId, get: Get): boolean {
  const path = infoOf(id).enabledPath;
  if (!path) return true;
  const value = get(path);
  // A worker without an override is on; the other providers are opt-in.
  if (/^Workers\./.test(path)) return value !== false;
  return value === true;
}

/** On, or, for Antigravity (which has no switch), with at least one active profile. */
export function providerInUse(id: ProviderId, get: Get, fields: ConfigField[]): boolean {
  if (id !== 'antigravity') return providerEnabled(id, get);
  return profileNames(fields).some((n) => get(`Antigravity.Profiles.${n}.Enabled`) !== false);
}

/** The provider whose item shows this path, including the worker entry that holds its switch. */
export function providerOfPath(path: string): ProviderId | undefined {
  const low = path.toLowerCase();
  const worker = PROVIDERS.find((p) => {
    const entry = /^Workers\.[^.]+/.exec(p.enabledPath ?? '')?.[0].toLowerCase();
    return entry !== undefined && (low === entry || low.startsWith(entry + '.'));
  });
  if (worker) return worker.id;
  if (/^Antigravity\./i.test(path)) return 'antigravity';
  return metaFor({ path, type: 'string', origin: 'machine' }).provider;
}

/**
 * The providers in the list: those in use now or in the saved configuration, and those with unsaved edits.
 * So one that was just switched off stays in sight until the save; the others are offered by the add-provider menu.
 */
export function listedProviders(
  now: { get: Get; fields: ConfigField[] },
  saved: { get: Get; fields: ConfigField[] },
  pending: Record<string, PendingChange>,
): Set<ProviderId> {
  const listed = new Set<ProviderId>();
  for (const p of PROVIDERS) {
    if (providerInUse(p.id, now.get, now.fields) || providerInUse(p.id, saved.get, saved.fields)) listed.add(p.id);
  }
  for (const path of Object.keys(pending)) {
    const owner = providerOfPath(path);
    if (owner) listed.add(owner);
  }
  return listed;
}

export interface KeyInfo {
  /** Name of the environment variable the key is read from; empty when none is configured. */
  variable: string;
  /** `unknown`: the server said nothing about this variable (no name, or the name has an unsaved edit). */
  state: 'defined' | 'missing' | 'unknown';
}

/** Where a provider's API key comes from and whether it is there, or null for providers without a key variable. */
export function keyInfo(id: ProviderId, get: Get, fields: ConfigField[]): KeyInfo | null {
  const path = KEY_VARIABLE_PATHS[id];
  if (!path) return null;
  const f = fields.find((x) => x.path.toLowerCase() === path.toLowerCase());
  if (!f) return null;
  const value = get(f.path);
  const variable = typeof value === 'string' ? value : '';
  // The server appends "(variável NAME: definida|ausente)" to the description, about the variable in force.
  const match = /\(variável ([^:]+): (definida|ausente)\)/i.exec(f.description ?? '');
  if (!match || match[1] !== variable) return { variable, state: 'unknown' };
  return { variable, state: match[2].toLowerCase() === 'ausente' ? 'missing' : 'defined' };
}

function profileNames(fields: ConfigField[]): string[] {
  const names = new Map<string, string>();
  for (const f of fields) {
    const m = /^Antigravity\.Profiles\.([^.]+)\./i.exec(f.path);
    if (m && !names.has(m[1].toLowerCase())) names.set(m[1].toLowerCase(), m[1]);
  }
  return [...names.values()];
}

const notInstalled: ProviderStatus = { tone: 'warn', text: t('settings.providers.notInstalled') };

export function providerStatus(
  id: ProviderId, get: Get, caps: MachineCapabilities | null, fields: ConfigField[],
): ProviderStatus {
  if (!providerEnabled(id, get)) return { tone: 'off', text: t('settings.common.off') };

  const key = keyInfo(id, get, fields);
  if (key?.state === 'missing') return { tone: 'warn', text: t('settings.providers.missingKey', { name: key.variable }) };

  // Without the probe nothing can be asserted about what is installed or answering.
  const on: ProviderStatus = { tone: 'ok', text: t('settings.common.on') };
  const ready: ProviderStatus = { tone: 'ok', text: t('settings.providers.ready') };
  switch (id) {
    case 'ollama':
      if (!caps) return on;
      return caps.ollamaUp ? ready : { tone: 'warn', text: t('settings.providers.notResponding') };
    case 'opencode':
      if (!caps) return on;
      if (!caps.openCodeFound) return notInstalled;
      return caps.openRouterKey === false ? { tone: 'warn', text: t('settings.providers.missingKey', { name: 'OPENROUTER_API_KEY' }) } : ready;
    case 'claude':
      if (caps?.claudeFound === false) return notInstalled;
      return caps?.claudeFound ? ready : on;
    case 'codex':
      if (caps?.codexFound === false) return notInstalled;
      return caps?.codexFound ? ready : on;
    case 'dsh':
      if (!caps) return on;
      if (!caps.dshPath) return notInstalled;
      return key?.state === 'defined' ? ready : on;
    case 'antigravity': {
      if (caps && !caps.agyPath) return notInstalled;
      const names = profileNames(fields);
      const active = names.filter((n) => get(`Antigravity.Profiles.${n}.Enabled`) !== false).length;
      const text = tn('settings.providers.activeProfiles', names.length, { active });
      return { tone: active > 0 ? 'ok' : 'off', text };
    }
    case 'anthropic':
    case 'gemini':
    case 'openrouter':
    case 'groq':
    case 'cerebras':
    case 'nvidia':
      return key?.state === 'defined' ? ready : on;
    default:
      return on;
  }
}

const isRecord = (v: unknown): v is Record<string, unknown> => typeof v === 'object' && v !== null && !Array.isArray(v);

/** Reads a path taking into account a pending edit of one of its parents (the catalog editors stage whole entries). */
export function pendingAwareGet(read: Get, pending: Record<string, PendingChange>): Get {
  return (path) => {
    if (path in pending) return read(path);
    for (let i = path.lastIndexOf('.'); i > 0; i = path.lastIndexOf('.', i - 1)) {
      const p = pending[path.slice(0, i)];
      if (!p) continue;
      if (p.kind === 'set' && isRecord(p.value)) return p.value[path.slice(i + 1)];
      return undefined;
    }
    return read(path);
  };
}

/** The fields as they will be after the pending edits, as far as Antigravity profiles go: removed ones out, new ones in. */
export function liveFields(fields: ConfigField[], pending: Record<string, PendingChange>): ConfigField[] {
  const removed = new Set<string>();
  const added: ConfigField[] = [];
  const known = new Set(profileNames(fields).map((n) => n.toLowerCase()));
  for (const [path, p] of Object.entries(pending)) {
    const m = /^Antigravity\.Profiles\.([^.]+)(\.|$)/i.exec(path);
    if (!m) continue;
    const name = m[1].toLowerCase();
    const whole = m[2] === '';
    if (whole && (p.kind === 'remove' || p.value === null)) {
      removed.add(name);
    } else if (p.kind === 'set' && !known.has(name)) {
      known.add(name);
      added.push({ path: `Antigravity.Profiles.${m[1]}.Enabled`, type: 'bool', origin: 'machine' });
    }
  }
  const kept = fields.filter((f) => {
    const m = /^Antigravity\.Profiles\.([^.]+)\./i.exec(f.path);
    return !m || !removed.has(m[1].toLowerCase());
  });
  return added.length ? [...kept, ...added] : kept;
}

const CLAUDE_MODEL_LABELS: Record<string, string> = {
  sonnet: 'Sonnet',
  opus: 'Opus',
  haiku: 'Haiku',
};

function formatModelName(name: string): string {
  const trimmed = name.trim();
  return CLAUDE_MODEL_LABELS[trimmed.toLowerCase()] ?? trimmed;
}

/** The model shown in the list: the value itself, or the first of an ordered list and how many follow. */
export function modelLabel(value: unknown): string {
  if (typeof value === 'string') return formatModelName(value);
  if (!Array.isArray(value)) return '';
  const models = value.filter((m): m is string => typeof m === 'string' && m.trim() !== '').map(formatModelName);
  if (models.length === 0) return '';
  return models.length === 1 ? models[0] : t('settings.providers.andMore', { model: models[0], n: models.length - 1 });
}

/** The entries of `GET /usage` that belong to a provider's `usageId`. */
export function usageEntriesFor(usageId: string | null, entries: UsageEntry[]): UsageEntry[] {
  if (!usageId) return [];
  return entries.filter((e) => !e.statsOnly && (e.id === usageId || (usageId === 'agy' && e.id.startsWith('agy-'))));
}

/** One entry per quota window of the provider's meters, percent rounded and clamped to 0-100. */
export function quotaWindows(usageId: string | null, entries: UsageEntry[]): { label: string; percent: number }[] {
  return usageEntriesFor(usageId, entries)
    .flatMap((e) => e.windows)
    .filter((w) => Number.isFinite(w.usedPercent))
    .map((w) => ({ label: w.label, percent: Math.min(100, Math.max(0, Math.round(w.usedPercent))) }));
}

/** Percent used of the tightest quota window of these entries, or null when there is nothing to show. */
export function quotaUsed(entries: UsageEntry[]): number | null {
  const used = entries.flatMap((e) => e.windows).map((w) => w.usedPercent).filter((n) => Number.isFinite(n));
  if (used.length === 0) return null;
  return Math.min(100, Math.max(0, Math.round(Math.max(...used))));
}
