// State of the settings screen. Module-level signals, so pending edits survive leaving the screen.
import { computed, effect, signal, type ReadonlySignal } from '@preact/signals';
import type { EditorContext } from '../SettingsControls';
import { ApiError, getJson, postJson, sendJson } from '../api';
import type { ApplyResult, ConfigField, ConfigPatch, ConfigView, MachineCapabilities } from '../types';
import {
  buildPatch, currentOf, isSameValue, isSecretField, nextPort, parseFieldErrors, valueOf,
} from './logic';
import { metaFor } from './meta';
import { META as execucao } from './meta/execucao';
import { META as geral } from './meta/geral';
import { META as integracoes } from './meta/integracoes';
import { META as memoria } from './meta/memoria';
import { META as orcamento } from './meta/orcamento';
import { META as orquestracao } from './meta/orquestracao';
import { META as provedores } from './meta/provedores';
import { META as reparo } from './meta/reparo';
import { META as roteamento } from './meta/roteamento';
import { META as sistema } from './meta/sistema';
import { settingsCategory, settingsHash } from './route';
import type { ApplyPhase, FieldItem, FilterMode, PendingChange } from './types';

const FORBIDDEN_TEXT = 'Escrita liberada só no computador onde o servidor roda (acesso remoto é somente leitura).';
const LAUNCH_FAILED_TEXT = 'Não foi possível iniciar o novo servidor; o atual continua rodando.';
const TIMEOUT_TEXT = 'O servidor não voltou em 60 s. As alterações continuam salvas; verifique se ele está rodando.';

const RESTART_POLL_MS = 1000;
const WAITING_POLL_MS = 5000;
const RESTART_TIMEOUT_MS = 60_000;

const isLoopback = () => ['localhost', '127.0.0.1', '[::1]', '::1'].includes(location.hostname);

export const view = signal<ConfigView | null>(null);
export const caps = signal<MachineCapabilities | null>(null);
export const pending = signal<Record<string, PendingChange>>({});
export const fieldErrors = signal<Record<string, string>>({});
export const query = signal('');
export const filterMode = signal<FilterMode>('all');
export const forbidden = signal(!isLoopback());
export const message = signal<{ tone: 'ok' | 'error'; text: string } | null>(null);
export const apply = signal<{ phase: ApplyPhase; runningJobs: number; newUrl?: string }>({ phase: 'idle', runningJobs: 0 });
export const baseDiff = signal<string | null>(null);

const busy = signal(false);

// Position of every curated path, in the order of the categories and of the keys inside each meta file.
const META_ORDER = new Map<string, number>(
  [geral, execucao, provedores, orquestracao, roteamento, orcamento, reparo, memoria, integracoes, sistema]
    .flatMap((m) => Object.keys(m))
    .map((path, index): [string, number] => [path, index]),
);
const orderOf = (path: string) => META_ORDER.get(path) ?? META_ORDER.size;

export const items: ReadonlySignal<FieldItem[]> = computed(() =>
  (view.value?.fields ?? [])
    .map((f) => ({ f, meta: metaFor(f) }))
    .sort((a, b) => orderOf(a.f.path) - orderOf(b.f.path)));

export const readOnly: ReadonlySignal<boolean> = computed(() =>
  forbidden.value || busy.value || apply.value.phase === 'saving' || apply.value.phase === 'restarting');

export const pendingCount: ReadonlySignal<number> = computed(() => Object.keys(pending.value).length);

const warnBeforeUnload = (e: BeforeUnloadEvent) => {
  e.preventDefault();
  e.returnValue = '';
};
const hasPending = computed(() => pendingCount.value > 0);
effect(() => {
  if (!hasPending.value) return;
  window.addEventListener('beforeunload', warnBeforeUnload);
  return () => window.removeEventListener('beforeunload', warnBeforeUnload);
});

const restartPending = () => view.value?.pendingRestart === true;

export function fieldAt(path: string): ConfigField | undefined {
  const low = path.toLowerCase();
  return view.value?.fields.find((f) => f.path.toLowerCase() === low);
}

export function readPath(path: string): unknown {
  const f = fieldAt(path);
  if (f) return valueOf(f, pending.value[f.path], restartPending());
  const p = pending.value[path];
  return p?.kind === 'set' ? p.value : undefined;
}

export async function load(): Promise<void> {
  const capabilities = getJson<MachineCapabilities>('/config/capabilities')
    .then((c) => { caps.value = c; })
    .catch(() => { caps.value = null; });
  try {
    view.value = await getJson<ConfigView>('/config');
  } catch (e) {
    message.value = { tone: 'error', text: `Não consegui ler a configuração: ${(e as Error).message}` };
  }
  await capabilities;
}

function clearFieldError(path: string): void {
  if (!(path in fieldErrors.value)) return;
  const next = { ...fieldErrors.value };
  delete next[path];
  fieldErrors.value = next;
  if (Object.keys(next).length === 0) clearRefusal();
}

// A failed apply keeps its message: the save bar is showing it.
function clearRefusal(): void {
  if (message.value?.tone === 'error' && apply.value.phase !== 'failed') message.value = null;
}

export function setPath(path: string, value: unknown): void {
  const f = fieldAt(path);
  const key = f?.path ?? path;
  clearFieldError(key);
  const next = { ...pending.value };
  if (f && !isSecretField(f) && isSameValue(value, currentOf(f, restartPending()))) delete next[key];
  else next[key] = { kind: 'set', value };
  pending.value = next;
}

export function revert(f: ConfigField): void {
  clearFieldError(f.path);
  const next = { ...pending.value };
  if (f.machine === null || f.machine === undefined) delete next[f.path];
  else next[f.path] = { kind: 'remove' };
  pending.value = next;
}

function removePendingPrefix(prefix: string): void {
  const low = prefix.toLowerCase();
  const next = { ...pending.value };
  for (const k of Object.keys(next)) {
    if (k.toLowerCase() === low || k.toLowerCase().startsWith(low + '.')) delete next[k];
  }
  pending.value = next;
}

function deletePath(path: string): void {
  const low = path.toLowerCase();
  const next = { ...pending.value };
  for (const k of Object.keys(next)) {
    if (k.toLowerCase().startsWith(low + '.')) delete next[k];
  }
  next[path] = { kind: 'remove' };
  pending.value = next;
}

export function discard(): void {
  pending.value = {};
  if (Object.keys(fieldErrors.value).length > 0) clearRefusal();
  fieldErrors.value = {};
}

function fail(e: unknown): void {
  if (e instanceof ApiError && e.status === 403) {
    forbidden.value = true;
    message.value = { tone: 'error', text: FORBIDDEN_TEXT };
    return;
  }
  if (e instanceof ApiError && e.status === 400) {
    const errors: Record<string, string> = {};
    for (const [k, text] of Object.entries(parseFieldErrors(e.body))) errors[fieldAt(k)?.path ?? k] = text;
    fieldErrors.value = errors;
    const first = Object.keys(errors)[0];
    if (first !== undefined) {
      settingsCategory.value = metaFor(fieldAt(first) ?? { path: first, type: 'string', origin: 'machine' }).category;
      query.value = '';
    }
  }
  message.value = { tone: 'error', text: (e as Error).message };
}

async function run(fn: () => Promise<void>): Promise<boolean> {
  busy.value = true;
  message.value = null;
  try {
    await fn();
    return true;
  } catch (e) {
    fail(e);
    return false;
  } finally {
    busy.value = false;
  }
}

export function saveOnly(): Promise<boolean> {
  return run(async () => {
    fieldErrors.value = {};
    const sent = pending.value;
    const count = Object.keys(sent).length;
    if (count === 0) return;
    const r = await sendJson('PUT', '/config/machine', buildPatch(sent));
    view.value = (await r.json()) as ConfigView;
    // Only what was sent leaves: an edit made while the request was in flight stays pending.
    const next = { ...pending.value };
    for (const [path, p] of Object.entries(sent)) if (next[path] === p) delete next[path];
    pending.value = next;
    message.value = { tone: 'ok', text: `${count} alteração(ões) salva(s) na máquina.` };
  });
}

// One polling cycle at a time: starting or stopping one invalidates the token the previous cycle checks.
let cycle = 0;
let pollTimer: ReturnType<typeof setTimeout> | undefined;
let deadlineTimer: ReturnType<typeof setTimeout> | undefined;
let applying = false;

function stopPolling(): void {
  cycle++;
  clearTimeout(pollTimer);
  clearTimeout(deadlineTimer);
}

function startPolling(phase: 'restarting' | 'waiting'): void {
  stopPolling();
  const token = cycle;
  const interval = phase === 'waiting' ? WAITING_POLL_MS : RESTART_POLL_MS;
  if (phase === 'restarting') {
    deadlineTimer = setTimeout(() => {
      stopPolling();
      apply.value = { phase: 'failed', runningJobs: 0 };
      message.value = { tone: 'error', text: TIMEOUT_TEXT };
    }, RESTART_TIMEOUT_MS);
  }
  const tick = async () => {
    let v: ConfigView | null = null;
    try {
      v = await getJson<ConfigView>('/config');
    } catch {
      /* the server is expected to be unreachable while it restarts */
    }
    if (token !== cycle) return;
    if (v?.pendingRestart === false) {
      stopPolling();
      view.value = v;
      apply.value = { phase: 'idle', runningJobs: 0 };
      message.value = { tone: 'ok', text: 'Configurações aplicadas.' };
      return;
    }
    pollTimer = setTimeout(tick, interval);
  };
  pollTimer = setTimeout(tick, interval);
}

function applyFailure(e: unknown): void {
  apply.value = { phase: 'failed', runningJobs: 0 };
  if (e instanceof ApiError && e.status === 500) {
    let status: unknown = null;
    try { status = (JSON.parse(e.body) as { status?: unknown } | null)?.status; } catch { /* not JSON */ }
    if (status === 'launch_failed') {
      message.value = { tone: 'error', text: LAUNCH_FAILED_TEXT };
      return;
    }
  }
  message.value = { tone: 'error', text: (e as Error).message };
}

export async function applyNow(force: boolean): Promise<void> {
  if (applying) return;
  applying = true;
  stopPolling();
  message.value = null;
  try {
    let r: ApplyResult;
    try {
      r = await postJson<ApplyResult>(`/config/apply?whenIdle=${!force}`);
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) {
        apply.value = { phase: 'idle', runningJobs: 0 };
        fail(e);
      } else {
        applyFailure(e);
      }
      return;
    }
    if (r.status === 'launch_failed') {
      apply.value = { phase: 'failed', runningJobs: 0 };
      message.value = { tone: 'error', text: LAUNCH_FAILED_TEXT };
      return;
    }
    const phase = r.status === 'waiting' ? 'waiting' : 'restarting';
    const running = Number(fieldAt('Port')?.effective) || Number(location.port);
    const port = view.value ? nextPort(view.value, running) : null;
    if (port !== null) {
      // The new server answers on another origin, so there is nothing to poll from this page.
      const newUrl = `${location.protocol}//${location.hostname}:${port}/${settingsHash(settingsCategory.value)}`;
      apply.value = { phase, runningJobs: r.runningJobs, newUrl };
      return;
    }
    apply.value = { phase, runningJobs: r.runningJobs };
    startPolling(phase);
  } finally {
    applying = false;
  }
}

export async function saveAndApply(): Promise<void> {
  if (applying || apply.value.phase === 'saving' || apply.value.phase === 'restarting') return;
  const before = apply.value;
  apply.value = { ...before, phase: 'saving' };
  if (!(await saveOnly())) {
    // Nothing was saved. A restart that was already waiting for jobs is still scheduled.
    apply.value = before.phase === 'waiting' ? before : { phase: 'idle', runningJobs: 0 };
    return;
  }
  await applyNow(false);
}

export async function promote(f: ConfigField): Promise<void> {
  await run(async () => {
    const r = await sendJson('PUT', '/config/base', { set: { [f.path]: f.machine }, remove: [] } satisfies ConfigPatch);
    baseDiff.value = ((await r.json()) as ConfigView).diff ?? null;
    const r2 = await sendJson('PUT', '/config/machine', { set: {}, remove: [f.path] } satisfies ConfigPatch);
    view.value = (await r2.json()) as ConfigView;
    message.value = { tone: 'ok', text: `${f.path} promovido pra base.` };
  });
}

export async function prune(): Promise<void> {
  await run(async () => {
    const out = await postJson<unknown>('/config/machine/prune');
    const removed = Array.isArray(out) ? out : (out as { removed?: unknown } | null)?.removed;
    const list = Array.isArray(removed) ? removed.map(String) : [];
    await load();
    if (message.value?.tone === 'error') return;
    message.value = { tone: 'ok', text: list.length ? `Saíram da máquina: ${list.join(', ')}.` : 'Nada redundante na máquina.' };
  });
}

export function editorContext(): EditorContext {
  return {
    fields: view.value?.fields ?? [],
    pending: pending.value,
    restartPending: restartPending(),
    readOnly: readOnly.value,
    onSet: setPath,
    onRevert: revert,
    onRemovePending: removePendingPrefix,
    onDeletePath: deletePath,
  };
}
