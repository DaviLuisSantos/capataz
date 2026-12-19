import { t, tn, type Key } from './i18n';
import { newAcpWorker, newMcpServer } from './settings/newEntries';
import { useEffect, useId, useState } from 'preact/hooks';
import type { ConfigField } from './types';
import type { SettingMeta } from './settings/types';
import { Icon } from './ui';

export type PendingChange = { kind: 'set'; value: unknown } | { kind: 'remove' };

export const isSameValue = (a: unknown, b: unknown) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);

export function formatValue(v: unknown): string {
  if (v === null || v === undefined) return '—';
  if (typeof v === 'string') return v === '' ? '""' : v;
  if (typeof v === 'boolean') return v ? t('settings.controls.boolOn') : t('settings.controls.boolOff');
  return JSON.stringify(v);
}

export function formatDurationPreview(value: number, unit: 's' | 'm' | 'h' | 'd'): string {
  if (!Number.isFinite(value) || value < 0) return '';
  if (value === 0) return t('settings.controls.noWait');
  const seconds = unit === 's' ? value : unit === 'm' ? value * 60 : unit === 'h' ? value * 3600 : value * 86400;
  if (seconds < 60) return `${seconds} s`;
  if (seconds < 3600) {
    const mins = Math.floor(seconds / 60);
    const rem = Math.round(seconds % 60);
    return rem ? `${mins} min ${rem} s` : `${mins} min`;
  }
  if (seconds < 86400) {
    const hrs = Math.floor(seconds / 3600);
    const mins = Math.round((seconds % 3600) / 60);
    return mins ? `${hrs} h ${mins} min` : `${hrs} h`;
  }
  const days = (seconds / 86400).toFixed(1).replace(/\.0$/, '');
  return t('settings.controls.days', { n: days });
}

export function formatBytesPreview(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes < 0) return '';
  if (bytes >= 1048576) return `${(bytes / 1048576).toFixed(2).replace(/\.?0+$/, '')} MB`;
  if (bytes >= 1024) return `${(bytes / 1024).toFixed(1).replace(/\.0$/, '')} KB`;
  return `${bytes} B`;
}

function envVarStatus(f: ConfigField): 'defined' | 'missing' | null {
  const desc = f.description ?? '';
  if (/variável [^:]+: definida/i.test(desc)) return 'defined';
  if (/variável [^:]+: ausente/i.test(desc)) return 'missing';
  return null;
}

// ---- Basic semantic controls ----

export function SwitchControl({ id, label, value, disabled, onChange }: {
  id: string; label: string; value: unknown; disabled: boolean; onChange: (v: boolean) => void;
}) {
  const on = value === true;
  return (
    <div class="cfg-switch-wrap">
      <button id={id} type="button" role="switch" aria-checked={on} aria-label={label} disabled={disabled}
        class={`cfg-switch${on ? ' on' : ''}`} onClick={() => onChange(!on)}>
        <span class="knob" />
      </button>
    </div>
  );
}

export function SegmentedControl({ id, label, choices, choiceLabels, value, nullable, disabled, onChange }: {
  id: string; label: string; choices: string[]; choiceLabels?: Record<string, string>;
  value: unknown; nullable?: boolean; disabled: boolean; onChange: (v: unknown) => void;
}) {
  const cur = typeof value === 'string' ? value : '';
  const selectedIndex = choices.findIndex((c) => c.toLowerCase() === cur.toLowerCase());
  const onKeyDown = (e: KeyboardEvent, i: number) => {
    if (e.altKey || e.ctrlKey || e.metaKey || e.shiftKey) return;
    const d = e.key === 'ArrowRight' || e.key === 'ArrowDown' ? 1
      : e.key === 'ArrowLeft' || e.key === 'ArrowUp' ? -1 : 0;
    if (d === 0) return;
    e.preventDefault();
    const j = (i + d + choices.length) % choices.length;
    const group = (e.currentTarget as HTMLElement).parentElement;
    group?.querySelectorAll<HTMLElement>('[role="radio"]')[j]?.focus();
    onChange(choices[j]);
  };
  return (
    <div id={id} class="cfg-seg" role="radiogroup" aria-label={label}>
      {choices.map((c, i) => {
        const selected = i === selectedIndex;
        return (
          <button key={c} type="button" role="radio" aria-checked={selected} disabled={disabled}
            tabIndex={i === Math.max(selectedIndex, 0) ? 0 : -1}
            class={`cfg-seg-btn${selected ? ' sel' : ''}`}
            onKeyDown={(e) => onKeyDown(e, i)}
            onClick={() => onChange(c)}>
            {choiceLabels?.[c] ?? c}
          </button>
        );
      })}
      {nullable && cur !== '' && !disabled && (
        <button type="button" class="cfg-seg-btn clear" title={t('settings.controls.clearChoice')}
          onClick={() => onChange(null)}>{t('settings.common.clear')}</button>
      )}
    </div>
  );
}

function SelectControl({ id, label, choices, choiceLabels, value, nullable, disabled, onChange }: {
  id: string; label: string; choices: string[]; choiceLabels?: Record<string, string>;
  value: unknown; nullable?: boolean; disabled: boolean; onChange: (v: unknown) => void;
}) {
  const cur = typeof value === 'string' ? value : '';
  const hasCur = choices.some((c) => c.toLowerCase() === cur.toLowerCase());
  return (
    <select id={id} class="field" aria-label={label} disabled={disabled} value={cur}
      onChange={(e) => {
        const v = e.currentTarget.value;
        onChange(v === '' && nullable ? null : v);
      }}>
      {nullable && <option value="">{t('settings.controls.noneOrDefault')}</option>}
      {cur && !hasCur && <option value={cur}>{cur}</option>}
      {choices.map((c) => <option key={c} value={c}>{choiceLabels?.[c] ?? c}</option>)}
    </select>
  );
}

function RangeNumberControl({ id, label, isRatio, value, min = 0, max = 100, step, nullable, disabled, onChange }: {
  id: string; label: string; isRatio: boolean; value: unknown; min?: number; max?: number; step?: number;
  nullable?: boolean; disabled: boolean; onChange: (v: unknown) => void;
}) {
  const num = typeof value === 'number' && Number.isFinite(value) ? value : null;
  const displayPct = num === null ? '' : String(Math.round((isRatio ? num * 100 : num) * 100) / 100);
  const sliderMin = isRatio ? Math.round(min * 100) : min;
  const sliderMax = isRatio ? Math.round(max * 100) : max;
  const sliderStep = isRatio ? Math.max(1, Math.round((step ?? 0.05) * 100)) : (step ?? 1);
  const sliderVal = num === null ? sliderMin : (isRatio ? num * 100 : num);

  return (
    <div class="cfg-range">
      <input type="range" min={sliderMin} max={sliderMax} step={sliderStep} disabled={disabled}
        aria-label={t('settings.controls.slider', { label })}
        value={sliderVal}
        onInput={(e) => {
          const pct = Number(e.currentTarget.value);
          if (Number.isFinite(pct)) onChange(isRatio ? Math.round(pct) / 100 : pct);
        }} />
      <div class="cfg-unit-input">
        <input id={id} class="field cfg-num" type="number" min={sliderMin} max={sliderMax} step="any" disabled={disabled}
          aria-label={label} value={displayPct}
          onInput={(e) => {
            const raw = e.currentTarget.value;
            if (raw === '') {
              if (nullable) onChange(null);
              return;
            }
            const pct = Number(raw);
            if (Number.isFinite(pct)) onChange(isRatio ? pct / 100 : pct);
          }} />
        <span class="cfg-unit-tag">%</span>
      </div>
    </div>
  );
}

function UnitNumberControl({ id, label, f, meta, value, disabled, onChange }: {
  id: string; label: string; f: ConfigField; meta: SettingMeta; value: unknown; disabled: boolean; onChange: (v: unknown) => void;
}) {
  const [draft, setDraft] = useState(() => (value === null || value === undefined ? '' : String(value)));
  const [err, setErr] = useState<string | null>(null);
  useEffect(() => {
    setDraft(value === null || value === undefined ? '' : String(value));
    setErr(null);
  }, [value]);

  const numeric = typeof value === 'number' && Number.isFinite(value) ? value : null;
  const preview = numeric !== null
    ? meta.control === 'duration' && meta.durationUnit
      ? formatDurationPreview(numeric, meta.durationUnit)
      : meta.control === 'bytes'
        ? formatBytesPreview(numeric)
        : null
    : null;
  const suffix = meta.control === 'duration'
    ? t(meta.durationUnit === 's' ? 'settings.controls.suffixSeconds' : meta.durationUnit === 'm' ? 'settings.controls.suffixMinutes'
      : meta.durationUnit === 'h' ? 'settings.controls.suffixHours' : 'settings.controls.suffixDays')
    : meta.control === 'bytes' ? 'bytes'
      : meta.control === 'megabytes' ? 'MB'
        : meta.control === 'currency' ? undefined : meta.unit;

  const commit = (raw: string) => {
    const trimmed = raw.trim();
    if (trimmed === '') {
      if (f.nullable) { setErr(null); onChange(null); }
      else setErr(t('settings.controls.needNumber'));
      return;
    }
    const parsed = f.type === 'int' ? Math.trunc(Number(trimmed)) : Number(trimmed);
    if (!Number.isFinite(parsed)) {
      setErr(t('settings.controls.badNumber'));
      return;
    }
    if (meta.min !== undefined && parsed < meta.min) {
      setErr(t('settings.controls.min', { n: meta.min }));
      return;
    }
    if (meta.max !== undefined && parsed > meta.max) {
      setErr(t('settings.controls.max', { n: meta.max }));
      return;
    }
    setErr(null);
    onChange(parsed);
  };

  return (
    <div class="cfg-unit-wrap">
      <div class="cfg-unit-row">
        <div class="cfg-unit-input">
          {meta.control === 'currency' && <span class="cfg-unit-prefix">{t('settings.controls.currencyPrefix')}</span>}
          <input id={id} class="field cfg-num" type="number"
            min={meta.min} max={meta.max}
            step={f.type === 'int' ? (meta.step ?? 1) : (meta.step ?? 'any')}
            disabled={disabled} aria-label={label} aria-invalid={!!err}
            placeholder={f.nullable ? t('settings.controls.noLimit') : undefined}
            value={draft}
            onInput={(e) => {
              const raw = e.currentTarget.value;
              setDraft(raw);
              setErr(null);
              if (raw === '' && f.nullable) onChange(null);
              else if (raw !== '') {
                const n = f.type === 'int' ? Math.trunc(Number(raw)) : Number(raw);
                if (Number.isFinite(n)) onChange(n);
              }
            }}
            onBlur={(e) => commit(e.currentTarget.value)} />
          {suffix && <span class="cfg-unit-tag">{suffix}</span>}
        </div>
        {f.nullable && numeric !== null && !disabled && (
          <button type="button" class="btn btn-sm" onClick={() => { setDraft(''); setErr(null); onChange(null); }}>
            {t('settings.controls.noLimit')}
          </button>
        )}
      </div>
      {preview && <span class="muted cfg-preview">≈ {preview}</span>}
      {err && <span class="field-err" role="alert">{err}</span>}
    </div>
  );
}

export function OrderedListControl({ id, label, choices, choiceLabels, value, disabled, allowRepeats, onChange }: {
  id: string; label: string; choices?: string[] | null; choiceLabels?: Record<string, string>; allowRepeats?: boolean;
  value: unknown[]; disabled: boolean; onChange: (v: unknown[]) => void;
}) {
  const [draft, setDraft] = useState('');
  const free = choices ? choices.filter((c) => !value.some((v) => String(v).toLowerCase() === c.toLowerCase())) : [];
  const move = (i: number, d: number) => {
    const j = i + d;
    if (j < 0 || j >= value.length) return;
    const next = [...value];
    [next[i], next[j]] = [next[j], next[i]];
    onChange(next);
  };
  const add = (v: string) => {
    const t = v.trim();
    if (!t || (!allowRepeats && value.some((x) => String(x).toLowerCase() === t.toLowerCase()))) return;
    onChange([...value, t]);
    setDraft('');
  };
  return (
    <div id={id} class="cfg-list">
      <ol>
        {value.length === 0 && <li class="muted">{t('settings.controls.emptyList')}</li>}
        {value.map((item, i) => (
          <li key={`${String(item)}:${i}`}>
            <span class="cfg-list-item">{choiceLabels?.[String(item)] ?? formatValue(item)}</span>
            <button type="button" class="icon-btn" disabled={disabled || i === 0} title={t('settings.common.up')} aria-label={t('settings.common.upItem', { item: formatValue(item) })}
              onClick={() => move(i, -1)}><span aria-hidden="true">↑</span></button>
            <button type="button" class="icon-btn" disabled={disabled || i === value.length - 1} title={t('settings.common.down')} aria-label={t('settings.common.downItem', { item: formatValue(item) })}
              onClick={() => move(i, 1)}><span aria-hidden="true">↓</span></button>
            <button type="button" class="icon-btn" disabled={disabled} title={t('settings.common.remove')} aria-label={t('settings.common.removeItem', { item: formatValue(item) })}
              onClick={() => onChange(value.filter((_, k) => k !== i))}><Icon name="close" size={13} /></button>
          </li>
        ))}
      </ol>
      {!disabled && (choices ? free.length > 0 && (
        <select class="field" aria-label={t('settings.controls.addTo', { label })} value="" onChange={(e) => add(e.currentTarget.value)}>
          <option value="">{t('settings.controls.addItem')}</option>
          {free.map((c) => <option key={c} value={c}>{choiceLabels?.[c] ?? c}</option>)}
        </select>
      ) : (
        <div class="cfg-add">
          <input class="field" placeholder={t('settings.controls.newItem')} aria-label={t('settings.controls.addTo', { label })} value={draft}
            spellcheck={false} autocorrect="off" autocapitalize="none"
            onInput={(e) => setDraft(e.currentTarget.value)}
            onKeyDown={(e) => {
              if (e.key === 'Enter' && !e.isComposing) {
                e.preventDefault();
                add(draft);
              }
            }} />
          <button type="button" class="btn btn-sm" disabled={!draft.trim()} onClick={() => add(draft)}>{t('settings.controls.add')}</button>
        </div>
      ))}
    </div>
  );
}

function SecretKvControl({ id, label, value, disabled, onChange }: {
  id: string; label: string; value: unknown; disabled: boolean; onChange: (v: Record<string, string> | null) => void;
}) {
  const initialPairs = value && typeof value === 'object' && !Array.isArray(value)
    ? Object.entries(value as Record<string, string>)
    : [];
  const [pairs, setPairs] = useState<Array<{ k: string; v: string; show: boolean }>>(() =>
    initialPairs.map(([k, v]) => ({ k, v: String(v ?? ''), show: false })));

  const emit = (next: Array<{ k: string; v: string; show: boolean }>) => {
    setPairs(next);
    const out: Record<string, string> = {};
    for (const row of next) {
      if (row.k.trim()) out[row.k.trim()] = row.v;
    }
    onChange(out);
  };

  return (
    <div id={id} class="cfg-kv-secret">
      <p class="muted cfg-preview">{t('settings.controls.kvHint')}</p>
      {pairs.map((row, idx) => (
        <div key={idx} class="cfg-kv-row">
          <input class="field mono" placeholder={t('settings.controls.kvKeyPlaceholder')} aria-label={t('settings.controls.kvKey', { label, n: idx + 1 })}
            disabled={disabled} spellcheck={false} autocorrect="off" autocapitalize="none"
            value={row.k} onInput={(e) => emit(pairs.map((r, i) => i === idx ? { ...r, k: e.currentTarget.value } : r))} />
          <input class="field mono" type={row.show ? 'text' : 'password'} placeholder={t('settings.controls.kvValuePlaceholder')}
            aria-label={t('settings.controls.kvValue', { label, n: idx + 1 })} disabled={disabled}
            value={row.v} onInput={(e) => emit(pairs.map((r, i) => i === idx ? { ...r, v: e.currentTarget.value } : r))} />
          <button type="button" class="btn btn-sm" aria-pressed={row.show} disabled={disabled}
            onClick={() => setPairs(pairs.map((r, i) => i === idx ? { ...r, show: !r.show } : r))}>
            {row.show ? t('settings.common.hide') : t('settings.common.show')}
          </button>
          <button type="button" class="icon-btn" disabled={disabled} aria-label={t('settings.controls.kvRemove')}
            onClick={() => emit(pairs.filter((_, i) => i !== idx))}><Icon name="close" size={13} /></button>
        </div>
      ))}
      {!disabled && (
        <button type="button" class="btn btn-sm" onClick={() => setPairs([...pairs, { k: '', v: '', show: false }])}>
          {t('settings.controls.kvAdd')}
        </button>
      )}
    </div>
  );
}

function JsonControl({ id, label, value, disabled, onChange }: {
  id: string; label: string; value: unknown; disabled: boolean; onChange: (v: unknown) => void;
}) {
  const [text, setText] = useState(() => JSON.stringify(value ?? {}, null, 2));
  const [bad, setBad] = useState(false);
  useEffect(() => {
    setText(JSON.stringify(value ?? {}, null, 2));
    setBad(false);
  }, [value]);

  return (
    <div class="cfg-json">
      <textarea id={id} class="field mono" rows={4} disabled={disabled} aria-label={label} aria-invalid={bad}
        spellcheck={false} autocorrect="off" autocapitalize="none" value={text}
        onInput={(e) => {
          const t = e.currentTarget.value;
          setText(t);
          try {
            onChange(JSON.parse(t));
            setBad(false);
          } catch {
            // Wait until blur to flag invalid syntax while typing
          }
        }}
        onBlur={(e) => {
          try {
            onChange(JSON.parse(e.currentTarget.value));
            setBad(false);
          } catch {
            setBad(true);
          }
        }} />
      {bad && <span class="field-err" role="alert">{t('settings.controls.badJson')}</span>}
    </div>
  );
}

function TextLikeControl({ id, f, meta, value, disabled, onChange }: {
  id: string; f: ConfigField; meta: SettingMeta; value: unknown; disabled: boolean; onChange: (v: unknown) => void;
}) {
  const [showSecret, setShowSecret] = useState(false);
  if (f.secret && meta.control !== 'secret-kv') {
    const str = typeof value === 'string' ? value : '';
    return (
      <div class="cfg-secret-inline">
        <input id={id} class="field mono" type={showSecret ? 'text' : 'password'} disabled={disabled}
          aria-label={meta.label} placeholder={t('settings.controls.writeOnly')}
          value={str} onInput={(e) => onChange(e.currentTarget.value || null)} />
        <button type="button" class="btn btn-sm" aria-pressed={showSecret} disabled={disabled}
          onClick={() => setShowSecret(!showSecret)}>{showSecret ? t('settings.common.hide') : t('settings.common.show')}</button>
      </div>
    );
  }
  const str = value === null || value === undefined ? '' : String(value);
  const envStatus = meta.control === 'env-var' ? envVarStatus(f) : null;
  const isIdentifier = meta.control === 'url' || meta.control === 'env-var' || /Executable|Model|Path|Directory|Repository/i.test(f.path);

  return (
    <div class="cfg-text-wrap">
      <div class="cfg-unit-row">
        <input id={id} class={`field${isIdentifier ? ' mono' : ''}`}
          type={meta.control === 'url' ? 'url' : 'text'}
          disabled={disabled} aria-label={meta.label}
          placeholder={meta.placeholder ?? (f.nullable ? t('settings.controls.defaultOrEmpty') : undefined)}
          spellcheck={isIdentifier ? false : undefined}
          autocorrect={isIdentifier ? 'off' : undefined}
          autocapitalize={isIdentifier ? 'none' : undefined}
          value={str}
          onInput={(e) => {
            const v = e.currentTarget.value;
            onChange(v === '' && f.nullable ? null : v);
          }} />
        {f.nullable && str !== '' && !disabled && (
          <button type="button" class="btn btn-sm" onClick={() => onChange(null)}>{t('settings.common.clear')}</button>
        )}
      </div>
      {envStatus && (
        <span class={`origin-badge ${envStatus === 'defined' ? 't-ok' : 't-warn'}`}>
          {t(envStatus === 'defined' ? 'settings.controls.envDefined' : 'settings.controls.envMissing', { name: str || '—' })}
        </span>
      )}
    </div>
  );
}

export function SemanticControl({ f, meta, value, disabled, onChange }: {
  f: ConfigField; meta: SettingMeta; value: unknown; disabled: boolean; onChange: (v: unknown) => void;
}) {
  const id = useId();
  if (f.secret && f.type === 'map') return <SecretKvControl id={id} label={meta.label} value={value} disabled={disabled} onChange={onChange} />;
  if (f.secret) return <TextLikeControl id={id} f={f} meta={meta} value={value} disabled={disabled} onChange={onChange} />;

  switch (meta.control) {
    case 'switch':
      return <SwitchControl id={id} label={meta.label} value={value} disabled={disabled} onChange={onChange} />;
    case 'segmented':
      if (f.choices && f.choices.length > 0) {
        return <SegmentedControl id={id} label={meta.label} choices={f.choices} choiceLabels={meta.choiceLabels}
          value={value} nullable={f.nullable} disabled={disabled} onChange={onChange} />;
      }
      return <TextLikeControl id={id} f={f} meta={meta} value={value} disabled={disabled} onChange={onChange} />;
    case 'select':
      if (f.choices && f.choices.length > 0) {
        return <SelectControl id={id} label={meta.label} choices={f.choices} choiceLabels={meta.choiceLabels}
          value={value} nullable={f.nullable} disabled={disabled} onChange={onChange} />;
      }
      return <TextLikeControl id={id} f={f} meta={meta} value={value} disabled={disabled} onChange={onChange} />;
    case 'percent':
    case 'ratio':
      return <RangeNumberControl id={id} label={meta.label} isRatio={meta.control === 'ratio'} value={value}
        min={meta.min} max={meta.max} step={meta.step} nullable={f.nullable} disabled={disabled} onChange={onChange} />;
    case 'duration':
    case 'currency':
    case 'bytes':
    case 'megabytes':
    case 'number':
      return <UnitNumberControl id={id} label={meta.label} f={f} meta={meta} value={value} disabled={disabled} onChange={onChange} />;
    case 'ordered-list':
      return <OrderedListControl id={id} label={meta.label} choices={f.choices} choiceLabels={meta.choiceLabels}
        value={Array.isArray(value) ? value : []} disabled={disabled} onChange={onChange} />;
    case 'json':
      return <JsonControl id={id} label={meta.label} value={value} disabled={disabled} onChange={onChange} />;
    default:
      return <TextLikeControl id={id} f={f} meta={meta} value={value} disabled={disabled} onChange={onChange} />;
  }
}

// ---- Structured CRUD editors ----

export interface EditorContext {
  fields: ConfigField[];
  pending: Record<string, PendingChange>;
  restartPending: boolean;
  readOnly: boolean;
  onSet: (path: string, value: unknown) => void;
  onRevert: (f: ConfigField) => void;
  onRemovePending: (prefix: string) => void;
  onDeletePath: (path: string) => void;
}

const currentVal = (f: ConfigField, restartPending: boolean) =>
  restartPending && f.origin !== 'env' && f.origin !== 'cli'
    ? (f.machine ?? f.detected ?? f.base ?? f.default)
    : f.effective;

export function readEffective(ctx: EditorContext, path: string, fallback: unknown = undefined): unknown {
  const p = ctx.pending[path];
  if (p?.kind === 'set') return p.value;
  if (p?.kind === 'remove') {
    const f = ctx.fields.find((x) => x.path.toLowerCase() === path.toLowerCase());
    return f ? (f.detected ?? f.base ?? f.default) : fallback;
  }
  const f = ctx.fields.find((x) => x.path.toLowerCase() === path.toLowerCase());
  return f ? currentVal(f, ctx.restartPending) : fallback;
}

export function collectGroupKeys(ctx: EditorContext, prefix: string): string[] {
  const seen = new Set<string>();
  const keys: string[] = [];
  const add = (k: string) => {
    const lower = k.toLowerCase();
    if (!seen.has(lower)) { seen.add(lower); keys.push(k); }
  };
  for (const f of ctx.fields) {
    if (!f.path.toLowerCase().startsWith(prefix.toLowerCase() + '.')) continue;
    const key = f.path.slice(prefix.length + 1).split('.')[0];
    const pWhole = ctx.pending[`${prefix}.${key}`];
    if (pWhole?.kind === 'remove' || (pWhole?.kind === 'set' && pWhole.value === null)) continue;
    add(key);
  }
  for (const [path, p] of Object.entries(ctx.pending)) {
    if (!path.toLowerCase().startsWith(prefix.toLowerCase() + '.')) continue;
    if (p.kind === 'remove' || (p.kind === 'set' && p.value === null)) continue;
    const key = path.slice(prefix.length + 1).split('.')[0];
    add(key);
  }
  return keys;
}

export function RouterOrderEditor({ ctx }: { ctx: EditorContext }) {
  const f = ctx.fields.find((x) => x.path === 'Router.Order');
  const val = (readEffective(ctx, 'Router.Order', {}) ?? {}) as Record<string, string[]>;
  const allWorkers = ctx.fields.find((x) => x.path === 'Lead.Explorer')?.choices
    ?? ['claude', 'codex', 'dsh', 'gemini', 'opencode', 'copilot'];
  const updateList = (bucket: 'simple' | 'default', next: unknown[]) => {
    ctx.onSet('Router.Order', { ...val, [bucket]: next.map(String) });
  };
  return (
    <div class="cfg-crud-stack">
      <div class="cfg-two-col">
        <div class="cfg-crud-card">
          <h4>{t('settings.router.simpleTitle')}</h4>
          <p class="muted cfg-preview">{t('settings.router.simpleHint')}</p>
          <OrderedListControl id="order-simple" label={t('settings.router.simpleOrder')}
            choices={allWorkers} value={Array.isArray(val.simple) ? val.simple : []}
            disabled={ctx.readOnly} onChange={(next) => updateList('simple', next)} />
        </div>
        <div class="cfg-crud-card">
          <h4>{t('settings.router.defaultTitle')}</h4>
          <p class="muted cfg-preview">{t('settings.router.defaultHint')}</p>
          <OrderedListControl id="order-default" label={t('settings.router.defaultOrder')}
            choices={allWorkers} value={Array.isArray(val.default) ? val.default : []}
            disabled={ctx.readOnly} onChange={(next) => updateList('default', next)} />
        </div>
      </div>
      {f && (f.machine !== null && f.machine !== undefined) && !ctx.readOnly && (
        <div>
          <button type="button" class="btn btn-sm" onClick={() => ctx.onRevert(f)}>{t('settings.router.revert')}</button>
        </div>
      )}
    </div>
  );
}

const COMPLEXITY_LABELS: Array<{ key: string; label: Key }> = [
  { key: 'trivial', label: 'settings.complexity.trivial' },
  { key: 'simple', label: 'settings.complexity.simple' },
  { key: 'moderate', label: 'settings.complexity.moderate' },
  { key: 'complex', label: 'settings.complexity.complex' },
];
const EFFORT_CHOICES = ['none', 'minimal', 'low', 'medium', 'high', 'xhigh', 'max'];

export function LeadComplexityEditor({ ctx }: { ctx: EditorContext }) {
  return (
    <div class="cfg-crud-card">
      <p class="muted cfg-preview">{t('settings.complexity.hint')}</p>
      <table class="cfg-table" aria-label={t('settings.complexity.table')}>
        <thead>
          <tr><th>{t('settings.complexity.column')}</th><th>{t('settings.common.model')}</th><th>{t('settings.common.effort')}</th></tr>
        </thead>
        <tbody>
          {COMPLEXITY_LABELS.map(({ key, label }) => {
            const mPath = `Lead.ByComplexity.${key}.Model`;
            const ePath = `Lead.ByComplexity.${key}.Effort`;
            const model = (readEffective(ctx, mPath, '') ?? '') as string;
            const effort = (readEffective(ctx, ePath, '') ?? '') as string;
            return (
              <tr key={key}>
                <td><strong>{t(label)}</strong></td>
                <td>
                  <input class="field mono" aria-label={t('settings.complexity.modelFor', { label: t(label) })} disabled={ctx.readOnly}
                    spellcheck={false} value={model} placeholder={t('settings.common.defaultLower')}
                    onInput={(e) => ctx.onSet(mPath, e.currentTarget.value || null)} />
                </td>
                <td>
                  <select class="field" aria-label={t('settings.complexity.effortFor', { label: t(label) })} disabled={ctx.readOnly}
                    value={effort} onChange={(e) => ctx.onSet(ePath, e.currentTarget.value || null)}>
                    <option value="">{t('settings.complexity.defaultOption')}</option>
                    {EFFORT_CHOICES.map((ef) => <option key={ef} value={ef}>{ef}</option>)}
                  </select>
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

function ItemToggle({ name, state, model, open, controls, onToggle }: {
  name: string; state: string; model: string; open: boolean; controls: string; onToggle: () => void;
}) {
  return (
    <button type="button" aria-expanded={open} aria-controls={controls} onClick={onToggle}
      style={{
        display: 'flex', alignItems: 'center', gap: '10px', flex: 1, minWidth: 0, padding: '4px',
        background: 'none', border: 0, borderRadius: 'var(--r-sm)', color: 'var(--ink)', textAlign: 'left',
      }}>
      <span class="chev" aria-hidden="true"><Icon name={open ? 'chevronDown' : 'chevron'} size={14} /></span>
      <strong class="mono">{name}</strong>
      <span class="muted">{state}</span>
      <span class="muted mono" style={{ minWidth: 0, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{model}</span>
    </button>
  );
}

function useOpenItems() {
  const [open, setOpen] = useState<Set<string>>(() => new Set());
  const toggle = (name: string, force?: boolean) => setOpen((prev) => {
    const next = new Set(prev);
    if (force ?? !next.has(name)) next.add(name);
    else next.delete(name);
    return next;
  });
  return [open, toggle] as const;
}

export function AntigravityProfilesEditor({ ctx }: { ctx: EditorContext }) {
  const [newName, setNewName] = useState('');
  const [openItems, toggleItem] = useOpenItems();
  const baseId = useId();
  const names = collectGroupKeys(ctx, 'Antigravity.Profiles');
  const getDraftObj = (name: string) => {
    const whole = ctx.pending[`Antigravity.Profiles.${name}`];
    if (whole?.kind === 'set' && whole.value && typeof whole.value === 'object') return whole.value as Record<string, unknown>;
    return null;
  };
  const valOf = (name: string, prop: string, fb: unknown) => {
    const obj = getDraftObj(name);
    if (obj && prop in obj) return obj[prop];
    return readEffective(ctx, `Antigravity.Profiles.${name}.${prop}`, fb);
  };
  const setProp = (name: string, prop: string, v: unknown) => {
    const obj = getDraftObj(name);
    if (obj) ctx.onSet(`Antigravity.Profiles.${name}`, { ...obj, [prop]: v });
    else ctx.onSet(`Antigravity.Profiles.${name}.${prop}`, v);
  };

  const addProfile = () => {
    const clean = newName.trim().toLowerCase().replace(/[^a-z0-9-_]/g, '-');
    if (!clean || names.some((n) => n.toLowerCase() === clean)) return;
    ctx.onSet(`Antigravity.Profiles.${clean}`, { Enabled: true, Model: 'gemini-4-hydrogen-medium', QuotaScope: 'gemini', CostRank: 45 });
    toggleItem(clean, true);
    setNewName('');
  };

  return (
    <div class="cfg-crud-stack">
      {names.length === 0 && <p class="muted">{t('settings.antigravity.empty')}</p>}
      {names.map((name) => {
        const enabled = valOf(name, 'Enabled', true) === true;
        const model = String(valOf(name, 'Model', '') ?? '');
        const scope = String(valOf(name, 'QuotaScope', '') ?? '');
        const costRank = valOf(name, 'CostRank', '') as number | '';
        const family = String(valOf(name, 'ModelFamily', '') ?? '');
        const maxCtx = valOf(name, 'MaxContextTokens', '') as number | '';
        const isPendingCreate = !!getDraftObj(name);
        const hasMachine = ctx.fields.some((f) => f.path.toLowerCase().startsWith(`antigravity.profiles.${name.toLowerCase()}.`) && f.machine != null);
        const hasBase = ctx.fields.some((f) => f.path.toLowerCase().startsWith(`antigravity.profiles.${name.toLowerCase()}.`) && f.base != null);
        const open = openItems.has(name);
        const bodyId = `${baseId}-${name}`;

        return (
          <div key={name} class="cfg-crud-card">
            <div class="cfg-crud-head">
              <ItemToggle name={name} state={enabled ? t('settings.common.active') : t('settings.common.inactive')} model={model || t('settings.antigravity.defaultModel')}
                open={open} controls={bodyId} onToggle={() => toggleItem(name)} />
              <SwitchControl id={`agy-${name}`} label={t('settings.common.enableItem', { name })} value={enabled} disabled={ctx.readOnly}
                onChange={(v) => setProp(name, 'Enabled', v)} />
              {!ctx.readOnly && (
                <button type="button" class="btn btn-sm" onClick={() => {
                  if (isPendingCreate) ctx.onRemovePending(`Antigravity.Profiles.${name}`);
                  else if (hasMachine && !hasBase) ctx.onDeletePath(`Antigravity.Profiles.${name}`);
                  else ctx.onSet(`Antigravity.Profiles.${name}`, null);
                }}>{t('settings.common.remove')}</button>
              )}
            </div>
            <div id={bodyId} class="cfg-crud-grid" hidden={!open} style={open ? undefined : { display: 'none' }}>
              <label>{t('settings.common.model')}<input class="field mono" disabled={ctx.readOnly} value={model} spellcheck={false}
                onInput={(e) => setProp(name, 'Model', e.currentTarget.value || null)} /></label>
              <label>{t('settings.antigravity.quotaScope')}<input class="field mono" disabled={ctx.readOnly} value={scope} spellcheck={false} placeholder={t('settings.antigravity.quotaScopePlaceholder')}
                onInput={(e) => setProp(name, 'QuotaScope', e.currentTarget.value || null)} /></label>
              <label>{t('settings.common.costPriority')}<input class="field cfg-num" type="number" disabled={ctx.readOnly} value={costRank ?? ''} placeholder="50"
                onInput={(e) => setProp(name, 'CostRank', e.currentTarget.value === '' ? null : Math.trunc(Number(e.currentTarget.value)))} /></label>
              <label>{t('settings.antigravity.family')}<input class="field mono" disabled={ctx.readOnly} value={family} spellcheck={false} placeholder={t('settings.antigravity.familyPlaceholder')}
                onInput={(e) => setProp(name, 'ModelFamily', e.currentTarget.value || null)} /></label>
              <label>{t('settings.common.maxContext')}<input class="field cfg-num" type="number" disabled={ctx.readOnly} value={maxCtx ?? ''} placeholder={t('settings.common.defaultLower')}
                onInput={(e) => setProp(name, 'MaxContextTokens', e.currentTarget.value === '' ? null : Math.trunc(Number(e.currentTarget.value)))} /></label>
            </div>
          </div>
        );
      })}
      {!ctx.readOnly && (
        <div class="cfg-add">
          <input class="field mono" placeholder={t('settings.antigravity.newPlaceholder')} aria-label={t('settings.antigravity.newLabel')}
            value={newName} spellcheck={false} onInput={(e) => setNewName(e.currentTarget.value)}
            onKeyDown={(e) => { if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); addProfile(); } }} />
          <button type="button" class="btn btn-sm" disabled={!newName.trim()} onClick={addProfile}>{t('settings.antigravity.add')}</button>
        </div>
      )}
    </div>
  );
}

export function WorkersCatalogEditor({ ctx }: { ctx: EditorContext }) {
  const known = ctx.fields.find((x) => x.path === 'Lead.Explorer')?.choices
    ?? ['claude', 'codex', 'dsh', 'gemini', 'opencode', 'copilot'];
  const [openItems, toggleItem] = useOpenItems();
  const baseId = useId();
  const configured = collectGroupKeys(ctx, 'Workers');
  const availableToAdd = known.filter((w) => !configured.some((c) => c.toLowerCase() === w.toLowerCase()));
  const getDraftObj = (name: string) => {
    const whole = ctx.pending[`Workers.${name}`];
    if (whole?.kind === 'set' && whole.value && typeof whole.value === 'object') return whole.value as Record<string, unknown>;
    return null;
  };
  const valOf = (name: string, prop: string, fb: unknown) => {
    const obj = getDraftObj(name);
    if (obj && prop in obj) return obj[prop];
    return readEffective(ctx, `Workers.${name}.${prop}`, fb);
  };
  const setProp = (name: string, prop: string, v: unknown) => {
    const obj = getDraftObj(name);
    if (obj) ctx.onSet(`Workers.${name}`, { ...obj, [prop]: v });
    else ctx.onSet(`Workers.${name}.${prop}`, v);
  };

  return (
    <div class="cfg-crud-stack">
      {configured.map((name) => {
        const enabled = valOf(name, 'Enabled', true);
        const direct = valOf(name, 'Direct', null);
        const cheapRepair = valOf(name, 'CheapRepair', null);
        const simpleOnly = valOf(name, 'SimpleOnly', null);
        const costRank = valOf(name, 'CostRank', null) as number | null;
        const maxCtx = valOf(name, 'MaxContextTokens', null) as number | null;
        const models = valOf(name, 'Models', []) as string[];
        const isPendingCreate = !!getDraftObj(name);
        const open = openItems.has(name);
        const bodyId = `${baseId}-${name}`;
        const state = enabled === null || enabled === undefined ? t('settings.common.default')
          : String(enabled) === 'true' ? t('settings.common.active') : t('settings.common.inactive');
        const modelList = Array.isArray(models) && models.length > 0 ? models.join(', ') : t('settings.antigravity.defaultModel');
        return (
          <div key={name} class="cfg-crud-card">
            <div class="cfg-crud-head">
              <ItemToggle name={name} state={state} model={modelList}
                open={open} controls={bodyId} onToggle={() => toggleItem(name)} />
              {!ctx.readOnly && isPendingCreate && (
                <button type="button" class="btn btn-sm" onClick={() => ctx.onRemovePending(`Workers.${name}`)}>{t('settings.common.cancel')}</button>
              )}
            </div>
            <div id={bodyId} class="cfg-crud-stack" hidden={!open} style={open ? undefined : { display: 'none' }}>
            <div class="cfg-crud-head">
              <span class="muted">{t('settings.common.active')}</span>
              <SegmentedControl id={`wk-en-${name}`} label={t('settings.workers.activeOf', { name })} choices={['default', 'true', 'false']}
                choiceLabels={{ default: t('settings.common.default'), 'true': t('settings.common.on'), 'false': t('settings.common.off') }}
                value={enabled === null || enabled === undefined ? 'default' : String(enabled)} disabled={ctx.readOnly}
                onChange={(v) => setProp(name, 'Enabled', v === 'default' ? null : v === 'true')} />
            </div>
            <div class="cfg-crud-grid">
              <label>{t('settings.common.costPriority')}<input class="field cfg-num" type="number" disabled={ctx.readOnly} value={costRank ?? ''} placeholder={t('settings.workers.catalog')}
                onInput={(e) => setProp(name, 'CostRank', e.currentTarget.value === '' ? null : Math.trunc(Number(e.currentTarget.value)))} /></label>
              <label>{t('settings.common.maxContext')}<input class="field cfg-num" type="number" disabled={ctx.readOnly} value={maxCtx ?? ''} placeholder={t('settings.workers.catalog')}
                onInput={(e) => setProp(name, 'MaxContextTokens', e.currentTarget.value === '' ? null : Math.trunc(Number(e.currentTarget.value)))} /></label>
              <label>{t('settings.workers.direct')}
                <select class="field" disabled={ctx.readOnly} value={direct === null || direct === undefined ? '' : String(direct)}
                  onChange={(e) => setProp(name, 'Direct', e.currentTarget.value === '' ? null : e.currentTarget.value === 'true')}>
                  <option value="">{t('settings.workers.catalogDefault')}</option><option value="true">{t('settings.workers.yes')}</option><option value="false">{t('settings.workers.no')}</option>
                </select>
              </label>
              <label>{t('settings.workers.cheapRepair')}
                <select class="field" disabled={ctx.readOnly} value={cheapRepair === null || cheapRepair === undefined ? '' : String(cheapRepair)}
                  onChange={(e) => setProp(name, 'CheapRepair', e.currentTarget.value === '' ? null : e.currentTarget.value === 'true')}>
                  <option value="">{t('settings.workers.catalogDefault')}</option><option value="true">{t('settings.workers.yes')}</option><option value="false">{t('settings.workers.no')}</option>
                </select>
              </label>
              <label>{t('settings.workers.simpleOnly')}
                <select class="field" disabled={ctx.readOnly} value={simpleOnly === null || simpleOnly === undefined ? '' : String(simpleOnly)}
                  onChange={(e) => setProp(name, 'SimpleOnly', e.currentTarget.value === '' ? null : e.currentTarget.value === 'true')}>
                  <option value="">{t('settings.workers.catalogDefault')}</option><option value="true">{t('settings.workers.yes')}</option><option value="false">{t('settings.workers.no')}</option>
                </select>
              </label>
            </div>
            <div class="cfg-crud-sub">
              <span class="muted">{t('settings.workers.modelsHint')}</span>
              <OrderedListControl id={`wk-models-${name}`} label={t('settings.workers.modelsOf', { name })}
                value={Array.isArray(models) ? models : []} disabled={ctx.readOnly}
                onChange={(next) => setProp(name, 'Models', next.length > 0 ? next : null)} />
            </div>
            </div>
          </div>
        );
      })}
      {!ctx.readOnly && availableToAdd.length > 0 && (
        <select class="field" aria-label={t('settings.workers.configure')} value=""
          onChange={(e) => {
            const w = e.currentTarget.value;
            if (w) {
              ctx.onSet(`Workers.${w}`, { Enabled: true });
              toggleItem(w, true);
            }
          }}>
          <option value="">{t('settings.workers.configureOption')}</option>
          {availableToAdd.map((w) => <option key={w} value={w}>{w}</option>)}
        </select>
      )}
    </div>
  );
}

export function McpServersEditor({ ctx }: { ctx: EditorContext }) {
  const [newName, setNewName] = useState('');
  const names = collectGroupKeys(ctx, 'McpServers');
  const getDraftObj = (name: string) => {
    const whole = ctx.pending[`McpServers.${name}`];
    if (whole?.kind === 'set' && whole.value && typeof whole.value === 'object') return whole.value as Record<string, unknown>;
    return null;
  };
  const valOf = (name: string, prop: string, fb: unknown) => {
    const obj = getDraftObj(name);
    if (obj && prop in obj) return obj[prop];
    return readEffective(ctx, `McpServers.${name}.${prop}`, fb);
  };
  const setProp = (name: string, prop: string, v: unknown) => {
    const obj = getDraftObj(name);
    if (obj) ctx.onSet(`McpServers.${name}`, { ...obj, [prop]: v });
    else ctx.onSet(`McpServers.${name}.${prop}`, v);
  };

  const addServer = () => {
    const clean = newName.trim().toLowerCase().replace(/[^a-z0-9-_]/g, '-');
    if (!clean || names.some((n) => n.toLowerCase() === clean)) return;
    ctx.onSet(`McpServers.${clean}`, newMcpServer());
    setNewName('');
  };

  return (
    <div class="cfg-crud-stack">
      {names.length === 0 && <p class="muted">{t('settings.mcp.empty')}</p>}
      {names.map((name) => {
        const type = String(valOf(name, 'Type', 'http') ?? 'http');
        const url = String(valOf(name, 'Url', '') ?? '');
        const command = String(valOf(name, 'Command', '') ?? '');
        const args = valOf(name, 'Args', []) as string[];
        const readTools = valOf(name, 'ReadTools', []) as string[];
        const trusted = valOf(name, 'Trusted', false) === true;
        const isStdio = type.toLowerCase() === 'stdio';
        const isPendingCreate = !!getDraftObj(name);
        const hasMachine = ctx.fields.some((f) => f.path.toLowerCase().startsWith(`mcpservers.${name.toLowerCase()}.`) && f.machine != null);
        const hasBase = ctx.fields.some((f) => f.path.toLowerCase().startsWith(`mcpservers.${name.toLowerCase()}.`) && f.base != null);

        return (
          <div key={name} class="cfg-crud-card">
            <div class="cfg-crud-head">
              <strong class="mono">{name}</strong>
              <SegmentedControl id={`mcp-type-${name}`} label={t('settings.mcp.typeOf', { name })} choices={['http', 'sse', 'stdio']}
                choiceLabels={{ http: 'HTTP', sse: 'SSE', stdio: t('settings.mcp.stdio') }}
                value={type} disabled={ctx.readOnly} onChange={(v) => setProp(name, 'Type', v)} />
              {!ctx.readOnly && (
                <button type="button" class="btn btn-sm" onClick={() => {
                  if (isPendingCreate) ctx.onRemovePending(`McpServers.${name}`);
                  else if (hasMachine && !hasBase) ctx.onDeletePath(`McpServers.${name}`);
                  else ctx.onSet(`McpServers.${name}`, null);
                }}>{t('settings.common.remove')}</button>
              )}
            </div>
            {!isStdio ? (
              <>
                <label class="cfg-crud-full">{t('settings.mcp.url')}
                  <input class="field mono" type="url" disabled={ctx.readOnly} value={url} spellcheck={false}
                    placeholder={t('settings.mcp.urlPlaceholder')}
                    onInput={(e) => setProp(name, 'Url', e.currentTarget.value || null)} />
                </label>
                <div class="cfg-crud-sub">
                  <span class="muted">{t('settings.mcp.headersHint')}</span>
                  <SecretKvControl id={`mcp-hdr-${name}`} label={t('settings.mcp.headersOf', { name })}
                    value={valOf(name, 'Headers', null)} disabled={ctx.readOnly}
                    onChange={(v) => setProp(name, 'Headers', v)} />
                </div>
              </>
            ) : (
              <>
                <label class="cfg-crud-full">{t('settings.mcp.command')}
                  <input class="field mono" disabled={ctx.readOnly} value={command} spellcheck={false} placeholder="npx"
                    onInput={(e) => setProp(name, 'Command', e.currentTarget.value || null)} />
                </label>
                <div class="cfg-crud-sub">
                  <span class="muted">{t('settings.common.arguments')}</span>
                  <OrderedListControl id={`mcp-args-${name}`} label={t('settings.common.argumentsOf', { name })}
                    value={Array.isArray(args) ? args : []} disabled={ctx.readOnly}
                    onChange={(next) => setProp(name, 'Args', next)} />
                </div>
                <div class="cfg-crud-sub">
                  <span class="muted">{t('settings.mcp.envHint')}</span>
                  <SecretKvControl id={`mcp-env-${name}`} label={t('settings.mcp.envOf', { name })}
                    value={valOf(name, 'Env', null)} disabled={ctx.readOnly}
                    onChange={(v) => setProp(name, 'Env', v)} />
                </div>
              </>
            )}
            <div class="cfg-crud-sub">
              <span class="muted">{t('settings.mcp.trustHint')}</span>
              <SwitchControl id={`mcp-trusted-${name}`} label={t('settings.mcp.trust', { name })} value={trusted}
                disabled={ctx.readOnly} onChange={(v) => setProp(name, 'Trusted', v)} />
            </div>
            {!trusted && (
              <div class="cfg-crud-sub">
                <span class="muted">{t('settings.mcp.readHint')}</span>
                <OrderedListControl id={`mcp-read-${name}`} label={t('settings.mcp.readOf', { name })}
                  value={Array.isArray(readTools) ? readTools : []} disabled={ctx.readOnly}
                  onChange={(next) => setProp(name, 'ReadTools', next)} />
              </div>
            )}
          </div>
        );
      })}
      {!ctx.readOnly && (
        <div class="cfg-add">
          <input class="field mono" placeholder={t('settings.mcp.newPlaceholder')} aria-label={t('settings.mcp.newLabel')}
            value={newName} spellcheck={false} onInput={(e) => setNewName(e.currentTarget.value)}
            onKeyDown={(e) => { if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); addServer(); } }} />
          <button type="button" class="btn btn-sm" disabled={!newName.trim()} onClick={addServer}>{t('settings.mcp.add')}</button>
        </div>
      )}
    </div>
  );
}

export function AcpWorkersEditor({ ctx }: { ctx: EditorContext }) {
  const [newName, setNewName] = useState('');
  const names = collectGroupKeys(ctx, 'AcpWorkers');
  const getDraftObj = (name: string) => {
    const whole = ctx.pending[`AcpWorkers.${name}`];
    if (whole?.kind === 'set' && whole.value && typeof whole.value === 'object') return whole.value as Record<string, unknown>;
    return null;
  };
  const valOf = (name: string, prop: string, fb: unknown) => {
    const obj = getDraftObj(name);
    if (obj && prop in obj) return obj[prop];
    return readEffective(ctx, `AcpWorkers.${name}.${prop}`, fb);
  };
  const setProp = (name: string, prop: string, v: unknown) => {
    const obj = getDraftObj(name);
    if (obj) ctx.onSet(`AcpWorkers.${name}`, { ...obj, [prop]: v });
    else ctx.onSet(`AcpWorkers.${name}.${prop}`, v);
  };

  const addWorker = () => {
    const clean = newName.trim().toLowerCase().replace(/[^a-z0-9-_]/g, '-');
    if (!clean || names.some((n) => n.toLowerCase() === clean)) return;
    ctx.onSet(`AcpWorkers.${clean}`, newAcpWorker(clean));
    setNewName('');
  };

  return (
    <div class="cfg-crud-stack">
      {names.length === 0 && <p class="muted">{t('settings.acp.empty')}</p>}
      {names.map((name) => {
        const enabled = valOf(name, 'Enabled', true) === true;
        const executable = String(valOf(name, 'Executable', '') ?? '');
        const model = String(valOf(name, 'Model', '') ?? '');
        const pooled = valOf(name, 'Pooled', false) === true;
        const costRank = valOf(name, 'CostRank', 20) as number;
        const timeout = valOf(name, 'TimeoutSeconds', '') as number | '';
        const args = valOf(name, 'Arguments', []) as string[];
        const isPendingCreate = !!getDraftObj(name);
        const hasMachine = ctx.fields.some((f) => f.path.toLowerCase().startsWith(`acpworkers.${name.toLowerCase()}.`) && f.machine != null);
        const hasBase = ctx.fields.some((f) => f.path.toLowerCase().startsWith(`acpworkers.${name.toLowerCase()}.`) && f.base != null);

        return (
          <div key={name} class="cfg-crud-card">
            <div class="cfg-crud-head">
              <strong class="mono">{name}</strong>
              <SwitchControl id={`acp-en-${name}`} label={t('settings.common.enableItem', { name })} value={enabled} disabled={ctx.readOnly}
                onChange={(v) => setProp(name, 'Enabled', v)} />
              {!ctx.readOnly && (
                <button type="button" class="btn btn-sm" onClick={() => {
                  if (isPendingCreate) ctx.onRemovePending(`AcpWorkers.${name}`);
                  else if (hasMachine && !hasBase) ctx.onDeletePath(`AcpWorkers.${name}`);
                  else ctx.onSet(`AcpWorkers.${name}`, null);
                }}>{t('settings.common.remove')}</button>
              )}
            </div>
            <div class="cfg-crud-grid">
              <label>{t('settings.common.executable')}<input class="field mono" disabled={ctx.readOnly} value={executable} spellcheck={false}
                onInput={(e) => setProp(name, 'Executable', e.currentTarget.value)} /></label>
              <label>{t('settings.common.model')}<input class="field mono" disabled={ctx.readOnly} value={model} spellcheck={false} placeholder={t('settings.acp.optional')}
                onInput={(e) => setProp(name, 'Model', e.currentTarget.value || null)} /></label>
              <label>{t('settings.common.costPriority')}<input class="field cfg-num" type="number" disabled={ctx.readOnly} value={costRank}
                onInput={(e) => setProp(name, 'CostRank', Math.trunc(Number(e.currentTarget.value || 20)))} /></label>
              <label>{t('settings.acp.timeout')}<input class="field cfg-num" type="number" disabled={ctx.readOnly} value={timeout ?? ''} placeholder={t('settings.common.defaultLower')}
                onInput={(e) => setProp(name, 'TimeoutSeconds', e.currentTarget.value === '' ? null : Math.trunc(Number(e.currentTarget.value)))} /></label>
              <label class="cfg-check">
                <input type="checkbox" disabled={ctx.readOnly} checked={pooled}
                  onChange={(e) => setProp(name, 'Pooled', e.currentTarget.checked)} /> {t('settings.acp.pooled')}
              </label>
            </div>
            <div class="cfg-crud-sub">
              <span class="muted">{t('settings.common.arguments')}</span>
              <OrderedListControl id={`acp-args-${name}`} label={t('settings.common.argumentsOf', { name })}
                value={Array.isArray(args) ? args : []} disabled={ctx.readOnly}
                onChange={(next) => setProp(name, 'Arguments', next)} />
            </div>
            <div class="cfg-crud-sub">
              <span class="muted">{t('settings.acp.envHint')}</span>
              <SecretKvControl id={`acp-env-${name}`} label={t('settings.acp.envOf', { name })}
                value={valOf(name, 'Environment', null)} disabled={ctx.readOnly}
                onChange={(v) => setProp(name, 'Environment', v)} />
            </div>
          </div>
        );
      })}
      {!ctx.readOnly && (
        <div class="cfg-add">
          <input class="field mono" placeholder={t('settings.acp.newPlaceholder')} aria-label={t('settings.acp.newLabel')}
            value={newName} spellcheck={false} onInput={(e) => setNewName(e.currentTarget.value)}
            onKeyDown={(e) => { if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); addWorker(); } }} />
          <button type="button" class="btn btn-sm" disabled={!newName.trim()} onClick={addWorker}>{t('settings.acp.add')}</button>
        </div>
      )}
    </div>
  );
}

interface SyncRule { manifest: string; lockfile: string; command: string }

const DEFAULT_SYNC_RULES: SyncRule[] = [
  { manifest: 'package.json', lockfile: 'package-lock.json', command: 'npm install --package-lock-only --ignore-scripts --no-audit --no-fund' },
  { manifest: 'package.json', lockfile: 'pnpm-lock.yaml', command: 'pnpm install --lockfile-only --ignore-scripts' },
];

export function DependencySyncRulesEditor({ ctx }: { ctx: EditorContext }) {
  const raw = readEffective(ctx, 'DependencySync.Rules', null);
  const usingDefaults = raw === null || raw === undefined;
  const rules: SyncRule[] = Array.isArray(raw)
    ? raw.map((r) => ({
      manifest: String((r as Record<string, unknown>).manifest ?? (r as Record<string, unknown>).Manifest ?? ''),
      lockfile: String((r as Record<string, unknown>).lockfile ?? (r as Record<string, unknown>).Lockfile ?? ''),
      command: String((r as Record<string, unknown>).command ?? (r as Record<string, unknown>).Command ?? ''),
    }))
    : DEFAULT_SYNC_RULES;

  const setRules = (next: SyncRule[] | null) => ctx.onSet('DependencySync.Rules', next);

  return (
    <div class="cfg-crud-stack">
      <div class="cfg-crud-head">
        <span class="muted">{usingDefaults ? t('settings.sync.defaults') : tn('settings.sync.custom', rules.length)}</span>
        {!usingDefaults && !ctx.readOnly && (
          <button type="button" class="btn btn-sm" onClick={() => setRules(null)}>{t('settings.common.restoreDefault')}</button>
        )}
      </div>
      {rules.map((r, i) => (
        <div key={i} class="cfg-crud-card">
          <div class="cfg-crud-grid">
            <label>{t('settings.sync.manifest')}<input class="field mono" disabled={ctx.readOnly} value={r.manifest} spellcheck={false} placeholder="package.json"
              onInput={(e) => setRules(rules.map((x, k) => k === i ? { ...x, manifest: e.currentTarget.value } : x))} /></label>
            <label>{t('settings.sync.lockfile')}<input class="field mono" disabled={ctx.readOnly} value={r.lockfile} spellcheck={false} placeholder="package-lock.json"
              onInput={(e) => setRules(rules.map((x, k) => k === i ? { ...x, lockfile: e.currentTarget.value } : x))} /></label>
            <label class="cfg-crud-full">{t('settings.common.command')}<input class="field mono" disabled={ctx.readOnly} value={r.command} spellcheck={false}
              onInput={(e) => setRules(rules.map((x, k) => k === i ? { ...x, command: e.currentTarget.value } : x))} /></label>
          </div>
          {!ctx.readOnly && (
            <button type="button" class="btn btn-sm" onClick={() => setRules(rules.filter((_, k) => k !== i))}>{t('settings.sync.removeRule')}</button>
          )}
        </div>
      ))}
      {!ctx.readOnly && (
        <button type="button" class="btn btn-sm" onClick={() => setRules([...rules, { manifest: '', lockfile: '', command: '' }])}>
          {t('settings.sync.addRule')}
        </button>
      )}
    </div>
  );
}

interface NotifierDraft {
  name: string;
  url: string;
  format: 'json' | 'discord' | 'slack';
  events: string[];
  timeoutSeconds: number;
  headers: Record<string, string>;
  showUrl?: boolean;
}

const NOTIFIER_EVENTS = ['job.completed', 'job.failed', 'job.cancelled'];

export function NotifiersEditor({ ctx }: { ctx: EditorContext }) {
  const f = ctx.fields.find((x) => x.path === 'Notifiers');
  const pending = ctx.pending['Notifiers'];
  const items: NotifierDraft[] = pending?.kind === 'set' && Array.isArray(pending.value)
    ? (pending.value as NotifierDraft[])
    : [];
  const [showUrls, setShowUrls] = useState<Record<number, boolean>>({});

  const update = (next: NotifierDraft[]) => {
    const clean = next.map(({ showUrl: _, ...rest }) => rest);
    ctx.onSet('Notifiers', clean);
  };

  return (
    <div class="cfg-crud-stack">
      <p class="muted cfg-preview">
        {t('settings.notifiers.hint')}
      </p>
      {items.map((item, i) => (
        <div key={i} class="cfg-crud-card">
          <div class="cfg-crud-head">
            <input class="field" placeholder={t('settings.notifiers.namePlaceholder')} aria-label={t('settings.notifiers.nameOf', { n: i + 1 })}
              disabled={ctx.readOnly} value={item.name}
              onInput={(e) => update(items.map((x, k) => k === i ? { ...x, name: e.currentTarget.value } : x))} />
            <SegmentedControl id={`wh-fmt-${i}`} label={t('settings.notifiers.formatOf', { n: i + 1 })}
              choices={['json', 'discord', 'slack']} choiceLabels={{ json: 'JSON', discord: 'Discord', slack: 'Slack' }}
              value={item.format} disabled={ctx.readOnly}
              onChange={(v) => update(items.map((x, k) => k === i ? { ...x, format: v as 'json' | 'discord' | 'slack' } : x))} />
            {!ctx.readOnly && (
              <button type="button" class="btn btn-sm" onClick={() => update(items.filter((_, k) => k !== i))}>{t('settings.common.remove')}</button>
            )}
          </div>
          <div class="cfg-secret-inline">
            <input class="field mono" type={showUrls[i] ? 'text' : 'password'} placeholder="https://discord.com/api/webhooks/..."
              aria-label={t('settings.notifiers.urlOf', { n: i + 1 })} disabled={ctx.readOnly} value={item.url} spellcheck={false}
              onInput={(e) => update(items.map((x, k) => k === i ? { ...x, url: e.currentTarget.value } : x))} />
            <button type="button" class="btn btn-sm" aria-pressed={!!showUrls[i]}
              onClick={() => setShowUrls({ ...showUrls, [i]: !showUrls[i] })}>
              {showUrls[i] ? t('settings.common.hide') : t('settings.common.show')}
            </button>
          </div>
          <div class="cfg-crud-head">
            <span class="muted">{t('settings.notifiers.events')}</span>
            {NOTIFIER_EVENTS.map((ev) => (
              <label key={ev} class="cfg-check">
                <input type="checkbox" disabled={ctx.readOnly} checked={item.events.includes(ev)}
                  onChange={(e) => {
                    const checked = e.currentTarget.checked;
                    const nextEv = checked ? [...new Set([...item.events, ev])] : item.events.filter((x) => x !== ev);
                    update(items.map((x, k) => k === i ? { ...x, events: nextEv } : x));
                  }} /> {ev}
              </label>
            ))}
            <label>{t('settings.notifiers.timeout')}
              <input class="field cfg-num" type="number" min={1} max={120} disabled={ctx.readOnly} value={item.timeoutSeconds}
                onInput={(e) => update(items.map((x, k) => k === i ? { ...x, timeoutSeconds: Math.trunc(Number(e.currentTarget.value || 10)) } : x))} />
            </label>
          </div>
          <SecretKvControl id={`wh-hdr-${i}`} label={t('settings.notifiers.headersOf', { n: i + 1 })} value={item.headers} disabled={ctx.readOnly}
            onChange={(hdr) => update(items.map((x, k) => k === i ? { ...x, headers: hdr ?? {} } : x))} />
        </div>
      ))}
      <div class="cfg-actions">
        {!ctx.readOnly && (
          <button type="button" class="btn btn-sm"
            onClick={() => update([...items, { name: 'webhook', url: '', format: 'json', events: [...NOTIFIER_EVENTS], timeoutSeconds: 10, headers: {} }])}>
            {t('settings.notifiers.add')}
          </button>
        )}
        {f && !ctx.readOnly && (
          <button type="button" class="btn btn-sm" onClick={() => ctx.onRevert(f)}>{t('settings.notifiers.removeAll')}</button>
        )}
      </div>
    </div>
  );
}
