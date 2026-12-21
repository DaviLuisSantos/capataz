// Pure logic of the settings screen: field values, grouping, search and the shape of what goes to and comes from the API.
import { t } from '../i18n';
import { serverText } from '../serverText';
import type { ConfigField, ConfigOrigin, ConfigPatch, ConfigView } from '../types';
import { SETTINGS_CATEGORIES } from './meta';
import type { FieldItem, GroupView, PendingChange, SettingMeta } from './types';

export const ORIGIN_LABEL: Record<ConfigOrigin, string> = {
  default: t('settings.logic.originDefault'), base: t('settings.logic.originBase'), detected: t('settings.logic.originDetected'),
  machine: t('settings.logic.originMachine'), env: t('settings.logic.originEnv'), cli: t('settings.logic.originCli'),
};

export function isSameValue(a: unknown, b: unknown): boolean {
  return JSON.stringify(a ?? null) === JSON.stringify(b ?? null);
}

export function isSecretField(f: ConfigField): boolean {
  return f.secret === true || /ApiKey$/i.test(f.path);
}

export function isModified(f: ConfigField): boolean {
  return f.origin === 'machine' || f.origin === 'env' || f.origin === 'cli';
}

export function isLocked(f: ConfigField): boolean {
  return f.origin === 'env' || f.origin === 'cli';
}

export function fallbackOf(f: ConfigField): unknown {
  return f.detected ?? f.base ?? f.default;
}

/** The value in force, or, while saved edits wait for a restart, the one the next server will read. */
export function currentOf(f: ConfigField, restartPending: boolean): unknown {
  if (restartPending && !isLocked(f)) return f.machine ?? fallbackOf(f);
  return f.effective;
}

export function valueOf(f: ConfigField, p: PendingChange | undefined, restartPending: boolean): unknown {
  if (!p) return currentOf(f, restartPending);
  return p.kind === 'set' ? p.value : fallbackOf(f);
}

export function dependencyMet(meta: SettingMeta, get: (path: string) => unknown): boolean {
  const dep = meta.dependsOn;
  if (!dep) return true;
  return isSameValue(get(dep.path), dep.equals === undefined ? true : dep.equals);
}

export function groupFields(
  items: FieldItem[],
  opts: { get: (p: string) => unknown; pending: Record<string, PendingChange>; errors: Record<string, string> },
): GroupView[] {
  const groups = new Map<string, GroupView>();
  for (const item of items) {
    const { f, meta } = item;
    if (meta.structuredEditor || meta.provider) continue;
    const pending = f.path in opts.pending;
    const attention = pending || f.path in opts.errors;
    if (meta.legacy && !isModified(f) && !pending) continue;
    if (!attention && !dependencyMet(meta, opts.get)) continue;
    let g = groups.get(meta.group);
    if (!g) groups.set(meta.group, g = { name: meta.group, essential: [], more: [] });
    (meta.tier === 'essential' || attention ? g.essential : g.more).push(item);
  }
  return [...groups.values()];
}

const fold = (s: string) => s.normalize('NFD').replace(/[̀-ͯ]/g, '').toLowerCase();

export function searchFields(items: FieldItem[], query: string): FieldItem[] {
  const words = fold(query).split(/\s+/).filter(Boolean);
  if (words.length === 0) return items;
  return items.filter(({ f, meta }) => {
    const category = SETTINGS_CATEGORIES.find((c) => c.id === meta.category)?.title ?? '';
    const hay = fold([meta.label, meta.description ?? '', meta.group, category, f.path].join(' '));
    return words.every((w) => hay.includes(w));
  });
}

export function buildPatch(pending: Record<string, PendingChange>): ConfigPatch {
  const patch: ConfigPatch = { set: {}, remove: [] };
  for (const [path, p] of Object.entries(pending)) {
    if (p.kind === 'set') patch.set[path] = p.value;
    else patch.remove.push(path);
  }
  return patch;
}

/** Field errors of a ValidationProblemDetails body; empty when the body is anything else. */
export function parseFieldErrors(body: string): Record<string, string> {
  const out: Record<string, string> = {};
  try {
    const errors = (JSON.parse(body) as { errors?: unknown } | null)?.errors;
    if (!errors || typeof errors !== 'object') return out;
    for (const [k, v] of Object.entries(errors)) out[k] = (Array.isArray(v) ? v : [v]).map((m) => serverText(String(m)).text).join('; ');
  } catch {
    /* not JSON */
  }
  return out;
}

/** The port the server will listen on after the restart, or null when it stays on `currentPort`. */
export function nextPort(view: ConfigView, currentPort: number): number | null {
  const f = view.fields.find((x) => x.path.toLowerCase() === 'port');
  if (!f) return null;
  const port = Number(currentOf(f, view.pendingRestart));
  return Number.isInteger(port) && port > 0 && port !== currentPort ? port : null;
}
