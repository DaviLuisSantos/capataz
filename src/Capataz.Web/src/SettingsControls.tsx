import { useEffect, useId, useState } from 'preact/hooks';
import type { ConfigField } from './types';
import type { SettingMeta } from './settingsMeta';
import { Icon } from './ui';

export type PendingChange = { kind: 'set'; value: unknown } | { kind: 'remove' };

export const isSameValue = (a: unknown, b: unknown) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);

export function formatValue(v: unknown): string {
  if (v === null || v === undefined) return '—';
  if (typeof v === 'string') return v === '' ? '""' : v;
  if (typeof v === 'boolean') return v ? 'ligado' : 'desligado';
  return JSON.stringify(v);
}

export function formatDurationPreview(value: number, unit: 's' | 'm' | 'h' | 'd'): string {
  if (!Number.isFinite(value) || value < 0) return '';
  if (value === 0) return '0 (sem espera / imediato)';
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
  return `${days} dias`;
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

function SwitchControl({ id, label, value, disabled, onChange }: {
  id: string; label: string; value: unknown; disabled: boolean; onChange: (v: boolean) => void;
}) {
  const on = value === true;
  return (
    <div class="cfg-switch-wrap">
      <button id={id} type="button" role="switch" aria-checked={on} aria-label={label} disabled={disabled}
        class={`cfg-switch${on ? ' on' : ''}`} onClick={() => onChange(!on)}>
        <span class="knob" />
      </button>
      <span class="cfg-switch-state">{on ? 'Ligado' : 'Desligado'}</span>
    </div>
  );
}

function SegmentedControl({ id, label, choices, choiceLabels, value, nullable, disabled, onChange }: {
  id: string; label: string; choices: string[]; choiceLabels?: Record<string, string>;
  value: unknown; nullable?: boolean; disabled: boolean; onChange: (v: unknown) => void;
}) {
  const cur = typeof value === 'string' ? value : '';
  return (
    <div id={id} class="cfg-seg" role="radiogroup" aria-label={label}>
      {choices.map((c) => {
        const selected = cur.toLowerCase() === c.toLowerCase();
        return (
          <button key={c} type="button" role="radio" aria-checked={selected} disabled={disabled}
            class={`cfg-seg-btn${selected ? ' sel' : ''}`}
            onClick={() => onChange(c)}>
            {choiceLabels?.[c] ?? c}
          </button>
        );
      })}
      {nullable && cur !== '' && !disabled && (
        <button type="button" class="cfg-seg-btn clear" title="Remover escolha (deixar vazio)"
          onClick={() => onChange(null)}>Limpar</button>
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
      {nullable && <option value="">— Nenhum / padrão —</option>}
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
        aria-label={`${label} (controle deslizante)`}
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
      {isRatio && num !== null && <span class="muted cfg-preview">fator {num.toFixed(2)}</span>}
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
    ? (meta.durationUnit === 's' ? 'seg' : meta.durationUnit === 'm' ? 'min' : meta.durationUnit === 'h' ? 'horas' : 'dias')
    : meta.control === 'bytes' ? 'bytes'
      : meta.control === 'megabytes' ? 'MB'
        : meta.control === 'currency' ? undefined : meta.unit;

  const commit = (raw: string) => {
    const trimmed = raw.trim();
    if (trimmed === '') {
      if (f.nullable) { setErr(null); onChange(null); }
      else setErr('Informe um número válido.');
      return;
    }
    const parsed = f.type === 'int' ? Math.trunc(Number(trimmed)) : Number(trimmed);
    if (!Number.isFinite(parsed)) {
      setErr('Número inválido.');
      return;
    }
    if (meta.min !== undefined && parsed < meta.min) {
      setErr(`Mínimo permitido: ${meta.min}.`);
      return;
    }
    if (meta.max !== undefined && parsed > meta.max) {
      setErr(`Máximo permitido: ${meta.max}.`);
      return;
    }
    setErr(null);
    onChange(parsed);
  };

  return (
    <div class="cfg-unit-wrap">
      <div class="cfg-unit-row">
        <div class="cfg-unit-input">
          {meta.control === 'currency' && <span class="cfg-unit-prefix">US$</span>}
          <input id={id} class="field cfg-num" type="number"
            min={meta.min} max={meta.max}
            step={f.type === 'int' ? (meta.step ?? 1) : (meta.step ?? 'any')}
            disabled={disabled} aria-label={label} aria-invalid={!!err}
            placeholder={f.nullable ? 'Sem limite' : undefined}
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
            Sem limite
          </button>
        )}
      </div>
      {preview && <span class="muted cfg-preview">≈ {preview}</span>}
      {err && <span class="field-err" role="alert">{err}</span>}
    </div>
  );
}

function OrderedListControl({ id, label, choices, choiceLabels, value, disabled, onChange }: {
  id: string; label: string; choices?: string[] | null; choiceLabels?: Record<string, string>;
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
    if (!t || value.some((x) => String(x).toLowerCase() === t.toLowerCase())) return;
    onChange([...value, t]);
    setDraft('');
  };
  return (
    <div id={id} class="cfg-list">
      <ol>
        {value.length === 0 && <li class="muted">lista vazia</li>}
        {value.map((item, i) => (
          <li key={`${String(item)}:${i}`}>
            <span class="cfg-list-item">{choiceLabels?.[String(item)] ?? formatValue(item)}</span>
            <button type="button" class="icon-btn" disabled={disabled || i === 0} title="Subir" aria-label={`Subir ${formatValue(item)}`}
              onClick={() => move(i, -1)}><span aria-hidden="true">↑</span></button>
            <button type="button" class="icon-btn" disabled={disabled || i === value.length - 1} title="Descer" aria-label={`Descer ${formatValue(item)}`}
              onClick={() => move(i, 1)}><span aria-hidden="true">↓</span></button>
            <button type="button" class="icon-btn" disabled={disabled} title="Remover" aria-label={`Remover ${formatValue(item)}`}
              onClick={() => onChange(value.filter((_, k) => k !== i))}><Icon name="close" size={13} /></button>
          </li>
        ))}
      </ol>
      {!disabled && (choices ? free.length > 0 && (
        <select class="field" aria-label={`Adicionar a ${label}`} value="" onChange={(e) => add(e.currentTarget.value)}>
          <option value="">Adicionar item…</option>
          {free.map((c) => <option key={c} value={c}>{choiceLabels?.[c] ?? c}</option>)}
        </select>
      ) : (
        <div class="cfg-add">
          <input class="field" placeholder="Novo item" aria-label={`Adicionar a ${label}`} value={draft}
            spellcheck={false} autocorrect="off" autocapitalize="none"
            onInput={(e) => setDraft(e.currentTarget.value)}
            onKeyDown={(e) => {
              if (e.key === 'Enter' && !e.isComposing) {
                e.preventDefault();
                add(draft);
              }
            }} />
          <button type="button" class="btn btn-sm" disabled={!draft.trim()} onClick={() => add(draft)}>Adicionar</button>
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
      <p class="muted cfg-preview">Somente escrita: valores já salvos não são exibidos por segurança. Preencha abaixo para definir/substituir.</p>
      {pairs.map((row, idx) => (
        <div key={idx} class="cfg-kv-row">
          <input class="field mono" placeholder="CHAVE" aria-label={`${label} chave ${idx + 1}`}
            disabled={disabled} spellcheck={false} autocorrect="off" autocapitalize="none"
            value={row.k} onInput={(e) => emit(pairs.map((r, i) => i === idx ? { ...r, k: e.currentTarget.value } : r))} />
          <input class="field mono" type={row.show ? 'text' : 'password'} placeholder="Valor secreto"
            aria-label={`${label} valor ${idx + 1}`} disabled={disabled}
            value={row.v} onInput={(e) => emit(pairs.map((r, i) => i === idx ? { ...r, v: e.currentTarget.value } : r))} />
          <button type="button" class="btn btn-sm" aria-pressed={row.show} disabled={disabled}
            onClick={() => setPairs(pairs.map((r, i) => i === idx ? { ...r, show: !r.show } : r))}>
            {row.show ? 'Ocultar' : 'Mostrar'}
          </button>
          <button type="button" class="icon-btn" disabled={disabled} aria-label="Remover par"
            onClick={() => emit(pairs.filter((_, i) => i !== idx))}><Icon name="close" size={13} /></button>
        </div>
      ))}
      {!disabled && (
        <button type="button" class="btn btn-sm" onClick={() => setPairs([...pairs, { k: '', v: '', show: false }])}>
          + Adicionar par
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
      {bad && <span class="field-err" role="alert">JSON inválido: corrija antes de salvar.</span>}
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
          aria-label={meta.label} placeholder="Somente escrita (vazio mantém o atual)"
          value={str} onInput={(e) => onChange(e.currentTarget.value || null)} />
        <button type="button" class="btn btn-sm" aria-pressed={showSecret} disabled={disabled}
          onClick={() => setShowSecret(!showSecret)}>{showSecret ? 'Ocultar' : 'Mostrar'}</button>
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
          placeholder={meta.placeholder ?? (f.nullable ? 'Padrão / vazio' : undefined)}
          spellcheck={isIdentifier ? false : undefined}
          autocorrect={isIdentifier ? 'off' : undefined}
          autocapitalize={isIdentifier ? 'none' : undefined}
          value={str}
          onInput={(e) => {
            const v = e.currentTarget.value;
            onChange(v === '' && f.nullable ? null : v);
          }} />
        {f.nullable && str !== '' && !disabled && (
          <button type="button" class="btn btn-sm" onClick={() => onChange(null)}>Limpar</button>
        )}
      </div>
      {envStatus && (
        <span class={`origin-badge ${envStatus === 'defined' ? 't-ok' : 't-warn'}`}>
          variável {str || '—'}: {envStatus === 'defined' ? 'definida' : 'ausente'}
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

function readEffective(ctx: EditorContext, path: string, fallback: unknown = undefined): unknown {
  const p = ctx.pending[path];
  if (p?.kind === 'set') return p.value;
  if (p?.kind === 'remove') {
    const f = ctx.fields.find((x) => x.path.toLowerCase() === path.toLowerCase());
    return f ? (f.detected ?? f.base ?? f.default) : fallback;
  }
  const f = ctx.fields.find((x) => x.path.toLowerCase() === path.toLowerCase());
  return f ? currentVal(f, ctx.restartPending) : fallback;
}

function collectGroupKeys(ctx: EditorContext, prefix: string): string[] {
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
          <h4>Tarefas simples</h4>
          <p class="muted cfg-preview">Workers testados em ordem para mudanças simples.</p>
          <OrderedListControl id="order-simple" label="Ordem para tarefas simples"
            choices={allWorkers} value={Array.isArray(val.simple) ? val.simple : []}
            disabled={ctx.readOnly} onChange={(next) => updateList('simple', next)} />
        </div>
        <div class="cfg-crud-card">
          <h4>Tarefas padrão</h4>
          <p class="muted cfg-preview">Workers testados em ordem para tarefas comuns ou complexas.</p>
          <OrderedListControl id="order-default" label="Ordem para tarefas padrão"
            choices={allWorkers} value={Array.isArray(val.default) ? val.default : []}
            disabled={ctx.readOnly} onChange={(next) => updateList('default', next)} />
        </div>
      </div>
      {f && (f.machine !== null && f.machine !== undefined) && !ctx.readOnly && (
        <div>
          <button type="button" class="btn btn-sm" onClick={() => ctx.onRevert(f)}>Voltar ordem pra base</button>
        </div>
      )}
    </div>
  );
}

const COMPLEXITY_LABELS: Array<{ key: string; label: string }> = [
  { key: 'trivial', label: 'Trivial' },
  { key: 'simple', label: 'Simples' },
  { key: 'moderate', label: 'Moderada' },
  { key: 'complex', label: 'Complexa' },
];
const EFFORT_CHOICES = ['none', 'minimal', 'low', 'medium', 'high', 'xhigh', 'max'];

export function LeadComplexityEditor({ ctx }: { ctx: EditorContext }) {
  return (
    <div class="cfg-crud-card">
      <p class="muted cfg-preview">Modelo e esforço usados pelo Lead conforme a complexidade estimada pelo roteador.</p>
      <table class="cfg-table" aria-label="Modelo e esforço por complexidade">
        <thead>
          <tr><th>Complexidade</th><th>Modelo</th><th>Esforço</th></tr>
        </thead>
        <tbody>
          {COMPLEXITY_LABELS.map(({ key, label }) => {
            const mPath = `Lead.ByComplexity.${key}.Model`;
            const ePath = `Lead.ByComplexity.${key}.Effort`;
            const model = (readEffective(ctx, mPath, '') ?? '') as string;
            const effort = (readEffective(ctx, ePath, '') ?? '') as string;
            return (
              <tr key={key}>
                <td><strong>{label}</strong></td>
                <td>
                  <input class="field mono" aria-label={`Modelo para ${label}`} disabled={ctx.readOnly}
                    spellcheck={false} value={model} placeholder="padrão"
                    onInput={(e) => ctx.onSet(mPath, e.currentTarget.value || null)} />
                </td>
                <td>
                  <select class="field" aria-label={`Esforço para ${label}`} disabled={ctx.readOnly}
                    value={effort} onChange={(e) => ctx.onSet(ePath, e.currentTarget.value || null)}>
                    <option value="">— padrão —</option>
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

export function AntigravityProfilesEditor({ ctx }: { ctx: EditorContext }) {
  const [newName, setNewName] = useState('');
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
    ctx.onSet(`Antigravity.Profiles.${clean}`, { enabled: true, model: 'gemini-4-hydrogen-medium', quotaScope: 'gemini', costRank: 45 });
    setNewName('');
  };

  return (
    <div class="cfg-crud-stack">
      {names.length === 0 && <p class="muted">Nenhum perfil Antigravity configurado.</p>}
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

        return (
          <div key={name} class="cfg-crud-card">
            <div class="cfg-crud-head">
              <strong class="mono">{name}</strong>
              <SwitchControl id={`agy-${name}`} label={`Ativar ${name}`} value={enabled} disabled={ctx.readOnly}
                onChange={(v) => setProp(name, 'Enabled', v)} />
              {!ctx.readOnly && (
                <button type="button" class="btn btn-sm" onClick={() => {
                  if (isPendingCreate) ctx.onRemovePending(`Antigravity.Profiles.${name}`);
                  else if (hasMachine && !hasBase) ctx.onDeletePath(`Antigravity.Profiles.${name}`);
                  else ctx.onSet(`Antigravity.Profiles.${name}`, null);
                }}>Remover</button>
              )}
            </div>
            <div class="cfg-crud-grid">
              <label>Modelo<input class="field mono" disabled={ctx.readOnly} value={model} spellcheck={false}
                onInput={(e) => setProp(name, 'Model', e.currentTarget.value || null)} /></label>
              <label>Escopo de cota<input class="field mono" disabled={ctx.readOnly} value={scope} spellcheck={false} placeholder="gemini ou claude"
                onInput={(e) => setProp(name, 'QuotaScope', e.currentTarget.value || null)} /></label>
              <label>Rank de custo<input class="field cfg-num" type="number" disabled={ctx.readOnly} value={costRank ?? ''} placeholder="50"
                onInput={(e) => setProp(name, 'CostRank', e.currentTarget.value === '' ? null : Math.trunc(Number(e.currentTarget.value)))} /></label>
              <label>Família<input class="field mono" disabled={ctx.readOnly} value={family} spellcheck={false} placeholder="auto"
                onInput={(e) => setProp(name, 'ModelFamily', e.currentTarget.value || null)} /></label>
              <label>Contexto máx. (tokens)<input class="field cfg-num" type="number" disabled={ctx.readOnly} value={maxCtx ?? ''} placeholder="padrão"
                onInput={(e) => setProp(name, 'MaxContextTokens', e.currentTarget.value === '' ? null : Math.trunc(Number(e.currentTarget.value)))} /></label>
            </div>
          </div>
        );
      })}
      {!ctx.readOnly && (
        <div class="cfg-add">
          <input class="field mono" placeholder="Nome do novo perfil (ex: agy-pro)" aria-label="Nome do novo perfil Antigravity"
            value={newName} spellcheck={false} onInput={(e) => setNewName(e.currentTarget.value)}
            onKeyDown={(e) => { if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); addProfile(); } }} />
          <button type="button" class="btn btn-sm" disabled={!newName.trim()} onClick={addProfile}>+ Adicionar perfil</button>
        </div>
      )}
    </div>
  );
}

export function WorkersCatalogEditor({ ctx }: { ctx: EditorContext }) {
  const known = ctx.fields.find((x) => x.path === 'Lead.Explorer')?.choices
    ?? ['claude', 'codex', 'dsh', 'gemini', 'opencode', 'copilot'];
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
        return (
          <div key={name} class="cfg-crud-card">
            <div class="cfg-crud-head">
              <strong class="mono">{name}</strong>
              <span class="muted">Enabled:</span>
              <SegmentedControl id={`wk-en-${name}`} label={`Enabled ${name}`} choices={['padrão', 'true', 'false']}
                choiceLabels={{ 'padrão': 'Padrão', 'true': 'Ligado', 'false': 'Desligado' }}
                value={enabled === null || enabled === undefined ? 'padrão' : String(enabled)} disabled={ctx.readOnly}
                onChange={(v) => setProp(name, 'Enabled', v === 'padrão' ? null : v === 'true')} />
              {!ctx.readOnly && isPendingCreate && (
                <button type="button" class="btn btn-sm" onClick={() => ctx.onRemovePending(`Workers.${name}`)}>Cancelar</button>
              )}
            </div>
            <div class="cfg-crud-grid">
              <label>Rank de custo<input class="field cfg-num" type="number" disabled={ctx.readOnly} value={costRank ?? ''} placeholder="catálogo"
                onInput={(e) => setProp(name, 'CostRank', e.currentTarget.value === '' ? null : Math.trunc(Number(e.currentTarget.value)))} /></label>
              <label>Contexto máx. (tokens)<input class="field cfg-num" type="number" disabled={ctx.readOnly} value={maxCtx ?? ''} placeholder="catálogo"
                onInput={(e) => setProp(name, 'MaxContextTokens', e.currentTarget.value === '' ? null : Math.trunc(Number(e.currentTarget.value)))} /></label>
              <label>Somente execução direta (sem plano)
                <select class="field" disabled={ctx.readOnly} value={direct === null || direct === undefined ? '' : String(direct)}
                  onChange={(e) => setProp(name, 'Direct', e.currentTarget.value === '' ? null : e.currentTarget.value === 'true')}>
                  <option value="">Padrão do catálogo</option><option value="true">Sim</option><option value="false">Não</option>
                </select>
              </label>
              <label>Elegível para reparo barato (Degrau 1)
                <select class="field" disabled={ctx.readOnly} value={cheapRepair === null || cheapRepair === undefined ? '' : String(cheapRepair)}
                  onChange={(e) => setProp(name, 'CheapRepair', e.currentTarget.value === '' ? null : e.currentTarget.value === 'true')}>
                  <option value="">Padrão do catálogo</option><option value="true">Sim</option><option value="false">Não</option>
                </select>
              </label>
              <label>Preferido apenas para tarefas simples
                <select class="field" disabled={ctx.readOnly} value={simpleOnly === null || simpleOnly === undefined ? '' : String(simpleOnly)}
                  onChange={(e) => setProp(name, 'SimpleOnly', e.currentTarget.value === '' ? null : e.currentTarget.value === 'true')}>
                  <option value="">Padrão do catálogo</option><option value="true">Sim</option><option value="false">Não</option>
                </select>
              </label>
            </div>
            <div class="cfg-crud-sub">
              <span class="muted">Modelos (vazio = padrão do catálogo):</span>
              <OrderedListControl id={`wk-models-${name}`} label={`Modelos de ${name}`}
                value={Array.isArray(models) ? models : []} disabled={ctx.readOnly}
                onChange={(next) => setProp(name, 'Models', next.length > 0 ? next : null)} />
            </div>
          </div>
        );
      })}
      {!ctx.readOnly && availableToAdd.length > 0 && (
        <select class="field" aria-label="Configurar override para worker" value=""
          onChange={(e) => {
            const w = e.currentTarget.value;
            if (w) ctx.onSet(`Workers.${w}`, { enabled: true });
          }}>
          <option value="">+ Configurar override de worker…</option>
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
    ctx.onSet(`McpServers.${clean}`, { type: 'http', url: 'https://' });
    setNewName('');
  };

  return (
    <div class="cfg-crud-stack">
      {names.length === 0 && <p class="muted">Nenhum servidor MCP cadastrado no catálogo.</p>}
      {names.map((name) => {
        const type = String(valOf(name, 'Type', 'http') ?? 'http');
        const url = String(valOf(name, 'Url', '') ?? '');
        const command = String(valOf(name, 'Command', '') ?? '');
        const args = valOf(name, 'Args', []) as string[];
        const isStdio = type.toLowerCase() === 'stdio';
        const isPendingCreate = !!getDraftObj(name);
        const hasMachine = ctx.fields.some((f) => f.path.toLowerCase().startsWith(`mcpservers.${name.toLowerCase()}.`) && f.machine != null);
        const hasBase = ctx.fields.some((f) => f.path.toLowerCase().startsWith(`mcpservers.${name.toLowerCase()}.`) && f.base != null);

        return (
          <div key={name} class="cfg-crud-card">
            <div class="cfg-crud-head">
              <strong class="mono">{name}</strong>
              <SegmentedControl id={`mcp-type-${name}`} label={`Tipo de ${name}`} choices={['http', 'sse', 'stdio']}
                choiceLabels={{ http: 'HTTP', sse: 'SSE', stdio: 'Stdio (local)' }}
                value={type} disabled={ctx.readOnly} onChange={(v) => setProp(name, 'Type', v)} />
              {!ctx.readOnly && (
                <button type="button" class="btn btn-sm" onClick={() => {
                  if (isPendingCreate) ctx.onRemovePending(`McpServers.${name}`);
                  else if (hasMachine && !hasBase) ctx.onDeletePath(`McpServers.${name}`);
                  else ctx.onSet(`McpServers.${name}`, null);
                }}>Remover</button>
              )}
            </div>
            {!isStdio ? (
              <>
                <label class="cfg-crud-full">URL do servidor
                  <input class="field mono" type="url" disabled={ctx.readOnly} value={url} spellcheck={false}
                    placeholder="https://mcp.exemplo.com/mcp"
                    onInput={(e) => setProp(name, 'Url', e.currentTarget.value || null)} />
                </label>
                <div class="cfg-crud-sub">
                  <span class="muted">Headers HTTP (somente escrita):</span>
                  <SecretKvControl id={`mcp-hdr-${name}`} label={`Headers de ${name}`}
                    value={valOf(name, 'Headers', null)} disabled={ctx.readOnly}
                    onChange={(v) => setProp(name, 'Headers', v)} />
                </div>
              </>
            ) : (
              <>
                <label class="cfg-crud-full">Executável / Comando
                  <input class="field mono" disabled={ctx.readOnly} value={command} spellcheck={false} placeholder="npx"
                    onInput={(e) => setProp(name, 'Command', e.currentTarget.value || null)} />
                </label>
                <div class="cfg-crud-sub">
                  <span class="muted">Argumentos:</span>
                  <OrderedListControl id={`mcp-args-${name}`} label={`Argumentos de ${name}`}
                    value={Array.isArray(args) ? args : []} disabled={ctx.readOnly}
                    onChange={(next) => setProp(name, 'Args', next)} />
                </div>
                <div class="cfg-crud-sub">
                  <span class="muted">Variáveis de ambiente (somente escrita):</span>
                  <SecretKvControl id={`mcp-env-${name}`} label={`Env de ${name}`}
                    value={valOf(name, 'Env', null)} disabled={ctx.readOnly}
                    onChange={(v) => setProp(name, 'Env', v)} />
                </div>
              </>
            )}
          </div>
        );
      })}
      {!ctx.readOnly && (
        <div class="cfg-add">
          <input class="field mono" placeholder="Nome do servidor MCP (ex: context7)" aria-label="Nome do novo servidor MCP"
            value={newName} spellcheck={false} onInput={(e) => setNewName(e.currentTarget.value)}
            onKeyDown={(e) => { if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); addServer(); } }} />
          <button type="button" class="btn btn-sm" disabled={!newName.trim()} onClick={addServer}>+ Adicionar servidor MCP</button>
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
    ctx.onSet(`AcpWorkers.${clean}`, { enabled: true, executable: clean, arguments: [], pooled: false, costRank: 20 });
    setNewName('');
  };

  return (
    <div class="cfg-crud-stack">
      {names.length === 0 && <p class="muted">Nenhum worker ACP customizado cadastrado.</p>}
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
              <SwitchControl id={`acp-en-${name}`} label={`Ativar ${name}`} value={enabled} disabled={ctx.readOnly}
                onChange={(v) => setProp(name, 'Enabled', v)} />
              {!ctx.readOnly && (
                <button type="button" class="btn btn-sm" onClick={() => {
                  if (isPendingCreate) ctx.onRemovePending(`AcpWorkers.${name}`);
                  else if (hasMachine && !hasBase) ctx.onDeletePath(`AcpWorkers.${name}`);
                  else ctx.onSet(`AcpWorkers.${name}`, null);
                }}>Remover</button>
              )}
            </div>
            <div class="cfg-crud-grid">
              <label>Executável<input class="field mono" disabled={ctx.readOnly} value={executable} spellcheck={false}
                onInput={(e) => setProp(name, 'Executable', e.currentTarget.value)} /></label>
              <label>Modelo<input class="field mono" disabled={ctx.readOnly} value={model} spellcheck={false} placeholder="opcional"
                onInput={(e) => setProp(name, 'Model', e.currentTarget.value || null)} /></label>
              <label>Rank de custo<input class="field cfg-num" type="number" disabled={ctx.readOnly} value={costRank}
                onInput={(e) => setProp(name, 'CostRank', Math.trunc(Number(e.currentTarget.value || 20)))} /></label>
              <label>Timeout (seg)<input class="field cfg-num" type="number" disabled={ctx.readOnly} value={timeout ?? ''} placeholder="padrão"
                onInput={(e) => setProp(name, 'TimeoutSeconds', e.currentTarget.value === '' ? null : Math.trunc(Number(e.currentTarget.value)))} /></label>
              <label class="cfg-check">
                <input type="checkbox" disabled={ctx.readOnly} checked={pooled}
                  onChange={(e) => setProp(name, 'Pooled', e.currentTarget.checked)} /> Manter processo aquecido (Pooled)
              </label>
            </div>
            <div class="cfg-crud-sub">
              <span class="muted">Argumentos:</span>
              <OrderedListControl id={`acp-args-${name}`} label={`Argumentos de ${name}`}
                value={Array.isArray(args) ? args : []} disabled={ctx.readOnly}
                onChange={(next) => setProp(name, 'Arguments', next)} />
            </div>
            <div class="cfg-crud-sub">
              <span class="muted">Ambiente (somente escrita):</span>
              <SecretKvControl id={`acp-env-${name}`} label={`Ambiente de ${name}`}
                value={valOf(name, 'Environment', null)} disabled={ctx.readOnly}
                onChange={(v) => setProp(name, 'Environment', v)} />
            </div>
          </div>
        );
      })}
      {!ctx.readOnly && (
        <div class="cfg-add">
          <input class="field mono" placeholder="Nome do worker ACP (ex: goose)" aria-label="Nome do novo worker ACP"
            value={newName} spellcheck={false} onInput={(e) => setNewName(e.currentTarget.value)}
            onKeyDown={(e) => { if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); addWorker(); } }} />
          <button type="button" class="btn btn-sm" disabled={!newName.trim()} onClick={addWorker}>+ Adicionar worker ACP</button>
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
        <span class="muted">{usingDefaults ? 'Usando regras padrão embutidas (npm e pnpm).' : `${rules.length} regra(s) personalizada(s).`}</span>
        {!usingDefaults && !ctx.readOnly && (
          <button type="button" class="btn btn-sm" onClick={() => setRules(null)}>Restaurar padrão</button>
        )}
      </div>
      {rules.map((r, i) => (
        <div key={i} class="cfg-crud-card">
          <div class="cfg-crud-grid">
            <label>Manifesto<input class="field mono" disabled={ctx.readOnly} value={r.manifest} spellcheck={false} placeholder="package.json"
              onInput={(e) => setRules(rules.map((x, k) => k === i ? { ...x, manifest: e.currentTarget.value } : x))} /></label>
            <label>Lockfile<input class="field mono" disabled={ctx.readOnly} value={r.lockfile} spellcheck={false} placeholder="package-lock.json"
              onInput={(e) => setRules(rules.map((x, k) => k === i ? { ...x, lockfile: e.currentTarget.value } : x))} /></label>
            <label class="cfg-crud-full">Comando<input class="field mono" disabled={ctx.readOnly} value={r.command} spellcheck={false}
              onInput={(e) => setRules(rules.map((x, k) => k === i ? { ...x, command: e.currentTarget.value } : x))} /></label>
          </div>
          {!ctx.readOnly && (
            <button type="button" class="btn btn-sm" onClick={() => setRules(rules.filter((_, k) => k !== i))}>Remover regra</button>
          )}
        </div>
      ))}
      {!ctx.readOnly && (
        <button type="button" class="btn btn-sm" onClick={() => setRules([...rules, { manifest: '', lockfile: '', command: '' }])}>
          + Adicionar regra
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
        Por segurança, URLs e headers salvos em webhooks não são exibidos após gravar (somente escrita). Ao adicionar/editar aqui e salvar, a lista de webhooks da máquina será substituída pela lista abaixo.
      </p>
      {items.map((item, i) => (
        <div key={i} class="cfg-crud-card">
          <div class="cfg-crud-head">
            <input class="field" placeholder="Nome (ex: discord-equipe)" aria-label={`Nome do webhook ${i + 1}`}
              disabled={ctx.readOnly} value={item.name}
              onInput={(e) => update(items.map((x, k) => k === i ? { ...x, name: e.currentTarget.value } : x))} />
            <SegmentedControl id={`wh-fmt-${i}`} label={`Formato do webhook ${i + 1}`}
              choices={['json', 'discord', 'slack']} choiceLabels={{ json: 'JSON', discord: 'Discord', slack: 'Slack' }}
              value={item.format} disabled={ctx.readOnly}
              onChange={(v) => update(items.map((x, k) => k === i ? { ...x, format: v as 'json' | 'discord' | 'slack' } : x))} />
            {!ctx.readOnly && (
              <button type="button" class="btn btn-sm" onClick={() => update(items.filter((_, k) => k !== i))}>Remover</button>
            )}
          </div>
          <div class="cfg-secret-inline">
            <input class="field mono" type={showUrls[i] ? 'text' : 'password'} placeholder="https://discord.com/api/webhooks/..."
              aria-label={`URL do webhook ${i + 1}`} disabled={ctx.readOnly} value={item.url} spellcheck={false}
              onInput={(e) => update(items.map((x, k) => k === i ? { ...x, url: e.currentTarget.value } : x))} />
            <button type="button" class="btn btn-sm" aria-pressed={!!showUrls[i]}
              onClick={() => setShowUrls({ ...showUrls, [i]: !showUrls[i] })}>
              {showUrls[i] ? 'Ocultar' : 'Mostrar'}
            </button>
          </div>
          <div class="cfg-crud-head">
            <span class="muted">Eventos:</span>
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
            <label>Timeout (s)
              <input class="field cfg-num" type="number" min={1} max={120} disabled={ctx.readOnly} value={item.timeoutSeconds}
                onInput={(e) => update(items.map((x, k) => k === i ? { ...x, timeoutSeconds: Math.trunc(Number(e.currentTarget.value || 10)) } : x))} />
            </label>
          </div>
          <SecretKvControl id={`wh-hdr-${i}`} label={`Headers do webhook ${i + 1}`} value={item.headers} disabled={ctx.readOnly}
            onChange={(hdr) => update(items.map((x, k) => k === i ? { ...x, headers: hdr ?? {} } : x))} />
        </div>
      ))}
      <div class="cfg-actions">
        {!ctx.readOnly && (
          <button type="button" class="btn btn-sm"
            onClick={() => update([...items, { name: 'webhook', url: '', format: 'json', events: [...NOTIFIER_EVENTS], timeoutSeconds: 10, headers: {} }])}>
            + Configurar novo webhook
          </button>
        )}
        {f && !ctx.readOnly && (
          <button type="button" class="btn btn-sm" onClick={() => ctx.onRevert(f)}>Remover webhooks da máquina</button>
        )}
      </div>
    </div>
  );
}

// ============================================================================
// Providers List Editor
// ============================================================================

interface ProviderField {
  key: string;
  label: string;
  control: 'switch' | 'text' | 'number' | 'ordered-list' | 'secret-kv' | 'env-var';
  placeholder?: string;
  help?: string;
  min?: number;
  max?: number;
  choices?: string[];
  choiceLabels?: Record<string, string>;
}

const PROVIDER_FIELD_CONFIGS: Record<string, ProviderField[]> = {
  gemini: [
    { key: 'Enabled', label: 'Ativado', control: 'switch' },
    { key: 'ApiKeyVariable', label: 'Variável da API Key', control: 'env-var', placeholder: 'GOOGLE_AI_API_KEY', help: 'Nome da variável de ambiente com a API key' },
    { key: 'Model', label: 'Modelo', control: 'text', placeholder: 'gemini-1.5-pro', help: 'Nome do modelo (ex: gemini-1.5-pro, gemini-1.5-flash)' },
    { key: 'FallbackModels', label: 'Modelos fallback', control: 'ordered-list', help: 'Lista de modelos alternativos (ordem de prioridade)' },
    { key: 'MaxRequestsPerMinute', label: 'Máx. requisições/min', control: 'number', min: 1, max: 1000, help: 'Limite de taxa da API' },
    { key: 'MaxTokensPerMinute', label: 'Máx. tokens/min', control: 'number', min: 1000, max: 1000000, help: 'Limite de tokens por minuto' },
    { key: 'Temperature', label: 'Temperatura', control: 'number', min: 0, max: 2, help: 'Aleatoriedade da resposta (0-2)' },
    { key: 'TopP', label: 'Top-P', control: 'number', min: 0, max: 1, help: 'Amostragem nucleus (0-1)' },
    { key: 'TopK', label: 'Top-K', control: 'number', min: 1, max: 100, help: 'Amostragem top-k (1-100)' },
    { key: 'SystemPrompt', label: 'System prompt', control: 'text', placeholder: '', help: 'Instrução de sistema opcional' },
  ],
  openrouter: [
    { key: 'Enabled', label: 'Ativado', control: 'switch' },
    { key: 'ApiKeyVariable', label: 'Variável da API Key', control: 'env-var', placeholder: 'OPENROUTER_API_KEY', help: 'Nome da variável de ambiente com a API key' },
    { key: 'Model', label: 'Modelo', control: 'text', placeholder: 'openrouter/auto', help: 'ID do modelo no OpenRouter (ex: anthropic/claude-3.5-sonnet)' },
    { key: 'FallbackModels', label: 'Modelos fallback', control: 'ordered-list', help: 'Lista de modelos alternativos (ordem de prioridade)' },
    { key: 'MaxBudgetUsd', label: 'Orçamento máximo (USD)', control: 'number', min: 0.1, max: 1000, help: 'Limite de custo por sessão em USD' },
    { key: 'SiteUrl', label: 'URL do site', control: 'text', placeholder: 'https://seusite.com', help: 'Opcional: URL do seu site para rankings' },
    { key: 'AppName', label: 'Nome do app', control: 'text', placeholder: 'Capataz', help: 'Nome do aplicativo para headers' },
  ],
  ollama: [
    { key: 'Enabled', label: 'Ativado', control: 'switch' },
    { key: 'BaseUrl', label: 'URL base', control: 'text', placeholder: 'http://localhost:11434', help: 'Endpoint do servidor Ollama' },
    { key: 'Model', label: 'Modelo', control: 'text', placeholder: 'llama3.1:8b', help: 'Nome do modelo instalado no Ollama' },
    { key: 'FallbackModels', label: 'Modelos fallback', control: 'ordered-list', help: 'Lista de modelos alternativos (ordem de prioridade)' },
    { key: 'TimeoutSeconds', label: 'Timeout (seg)', control: 'number', min: 10, max: 600, help: 'Timeout máximo por requisição' },
  ],
  opencode: [
    { key: 'Enabled', label: 'Ativado', control: 'switch' },
    { key: 'Model', label: 'Modelo', control: 'text', placeholder: 'openrouter/anthropic/claude-3.5-sonnet', help: 'ID do modelo para OpenCode' },
    { key: 'Executable', label: 'Executável', control: 'text', placeholder: 'opencode', help: 'Comando para executar o OpenCode CLI' },
  ],
  claude: [
    { key: 'Enabled', label: 'Ativado', control: 'switch' },
    { key: 'Model', label: 'Modelo', control: 'text', placeholder: 'claude-3-5-sonnet-20241022', help: 'Modelo do Claude Code' },
    { key: 'FallbackModel', label: 'Modelo fallback', control: 'text', placeholder: 'claude-3-5-haiku-20241022', help: 'Modelo alternativo se o principal falhar' },
    { key: 'MaxBudgetUsd', label: 'Orçamento máximo (USD)', control: 'number', min: 0.1, max: 1000, help: 'Limite de custo por sessão em USD' },
    { key: 'MaxTurns', label: 'Máx. turnos', control: 'number', min: 1, max: 100, help: 'Número máximo de turnos por sessão' },
    { key: 'Lean', label: 'Modo lean', control: 'switch', help: 'Modo otimizado para velocidade' },
    { key: 'StablePrefix', label: 'Prefixo estável', control: 'text', placeholder: 'claude-', help: 'Prefixo para modelos estáveis' },
  ],
  codex: [
    { key: 'Enabled', label: 'Ativado', control: 'switch' },
    { key: 'Executable', label: 'Executável', control: 'text', placeholder: 'codex', help: 'Comando para executar o Codex CLI' },
    { key: 'UseAppServer', label: 'Usar app server', control: 'switch', help: 'Conectar ao servidor local do Codex' },
    { key: 'ReuseThreads', label: 'Reutilizar threads', control: 'switch', help: 'Manter contexto entre execuções' },
    { key: 'IdleSeconds', label: 'Tempo ocioso (seg)', control: 'number', min: 1, max: 3600, help: 'Segundos antes de encerrar thread ociosa' },
  ],
  dsh: [
    { key: 'Enabled', label: 'Ativado', control: 'switch' },
    { key: 'Executable', label: 'Executável', control: 'text', placeholder: 'dsh', help: 'Comando para executar o dsh CLI' },
    { key: 'Model', label: 'Modelo', control: 'text', placeholder: 'deepseek-chat', help: 'Modelo padrão do DeepSeek' },
    { key: 'MaxSteps', label: 'Máx. passos', control: 'number', min: 1, max: 100, help: 'Número máximo de passos de raciocínio' },
    { key: 'CheckBalance', label: 'Verificar saldo', control: 'switch', help: 'Verificar saldo da conta antes de executar' },
    { key: 'ApiKeyVariable', label: 'Variável da API Key', control: 'env-var', placeholder: 'DEEPSEEK_API_KEY', help: 'Nome da variável de ambiente com a API key' },
    { key: 'MinBalance', label: 'Saldo mínimo', control: 'number', min: 0, max: 1000, help: 'Saldo mínimo em USD para permitir execução' },
  ],
  copilot: [
    { key: 'Enabled', label: 'Ativado', control: 'switch' },
    { key: 'Model', label: 'Modelo', control: 'text', placeholder: 'gpt-4o', help: 'Modelo do GitHub Copilot' },
    { key: 'MaxAiCredits', label: 'Máx. créditos IA', control: 'number', min: 1, max: 10000, help: 'Limite de créditos IA por requisição' },
  ],
  antigravity: [
    { key: 'Enabled', label: 'Ativado', control: 'switch' },
    { key: 'Executable', label: 'Executável', control: 'text', placeholder: 'agy', help: 'Comando para executar o agy ACP' },
    { key: 'Pooled', label: 'Processo aquecido (Pooled)', control: 'switch', help: 'Manter processo rodando entre requisições' },
    { key: 'IdleSeconds', label: 'Tempo ocioso (seg)', control: 'number', min: 1, max: 3600, help: 'Segundos antes de encerrar processo ocioso' },
    { key: 'TimeoutSeconds', label: 'Timeout (seg)', control: 'number', min: 10, max: 600, help: 'Timeout máximo por requisição' },
  ],
  custom: [
    { key: 'Enabled', label: 'Ativado', control: 'switch' },
    { key: 'Type', label: 'Tipo interno', control: 'text', placeholder: 'custom', help: 'Identificador do tipo (não alterar)' },
    { key: 'Config', label: 'Configuração (JSON)', control: 'secret-kv', help: 'Campos customizados como chave-valor' },
  ],
};

const PROVIDER_TYPE_LABELS: Record<string, string> = {
  gemini: 'Google Gemini (REST API)',
  openrouter: 'OpenRouter',
  ollama: 'Ollama (Local)',
  opencode: 'OpenCode CLI',
  claude: 'Claude Code CLI',
  codex: 'OpenAI Codex CLI',
  dsh: 'DeepSeek (dsh)',
  copilot: 'GitHub Copilot CLI',
  antigravity: 'Antigravity (agy acp)',
  custom: 'Provedor Customizado',
};

const PROVIDER_TYPES = Object.keys(PROVIDER_FIELD_CONFIGS) as Array<keyof typeof PROVIDER_FIELD_CONFIGS>;

type ProviderType = keyof typeof PROVIDER_FIELD_CONFIGS;

export function ProvidersListEditor({ ctx }: { ctx: EditorContext }) {
  const [newProviderId, setNewProviderId] = useState('');
  const [newProviderType, setNewProviderType] = useState<ProviderType>('gemini');
  const providerNames = collectGroupKeys(ctx, 'Providers');

  const getDraftObj = (name: string) => {
    const whole = ctx.pending[`Providers.${name}`];
    if (whole?.kind === 'set' && whole.value && typeof whole.value === 'object') return whole.value as Record<string, unknown>;
    return null;
  };

  const valOf = (name: string, prop: string, fb: unknown) => {
    const obj = getDraftObj(name);
    if (obj && prop in obj) return obj[prop];
    return readEffective(ctx, `Providers.${name}.${prop}`, fb);
  };

  const setProp = (name: string, prop: string, v: unknown) => {
    const obj = getDraftObj(name);
    if (obj) ctx.onSet(`Providers.${name}`, { ...obj, [prop]: v });
    else ctx.onSet(`Providers.${name}.${prop}`, v);
  };

  const addProvider = () => {
    const clean = newProviderId.trim().toLowerCase().replace(/[^a-z0-9-_]/g, '-');
    if (!clean || providerNames.some((n) => n.toLowerCase() === clean)) return;

    // Create default config based on provider type
    const defaults: Record<string, unknown> = { Enabled: true };
    const fields = PROVIDER_FIELD_CONFIGS[newProviderType];
    for (const f of fields) {
      if (f.control === 'switch') defaults[f.key] = false;
      else if (f.control === 'number') defaults[f.key] = f.min ?? 0;
      else if (f.control === 'ordered-list') defaults[f.key] = [];
      else if (f.control === 'env-var') defaults[f.key] = f.placeholder;
      else if (f.control === 'text') defaults[f.key] = f.placeholder || '';
      else if (f.control === 'secret-kv') defaults[f.key] = {};
    }
    defaults.Type = newProviderType;

    ctx.onSet(`Providers.${clean}`, defaults);
    setNewProviderId('');
  };

  const removeProvider = (name: string) => {
    const path = `Providers.${name}`;
    const hasDraft = !!getDraftObj(name);
    const f = ctx.fields.find((x) => x.path.toLowerCase() === path.toLowerCase());
    if (hasDraft) ctx.onRemovePending(path);
    else if (f?.machine !== undefined && f.base === undefined) ctx.onDeletePath(path);
    else ctx.onSet(path, null);
  };

  return (
    <div class="cfg-crud-stack">
      <p class="muted cfg-preview">
        Cada provedor define um endpoint de modelo com suas credenciais e parâmetros.
        O tipo determina quais campos aparecem; use "Provedor Customizado" para configurações avançadas via JSON.
      </p>
      {providerNames.map((name) => {
        const typeVal = valOf(name, 'Type', 'gemini');
        const typeKey = typeof typeVal === 'string' ? typeVal : 'gemini';
        const typeLabel = PROVIDER_TYPE_LABELS[typeKey] ?? typeKey;
        const fields = PROVIDER_FIELD_CONFIGS[typeKey] ?? PROVIDER_FIELD_CONFIGS.gemini;
        const enabled = valOf(name, 'Enabled', false);

        return (
          <div key={name} class="cfg-crud-card">
            <div class="cfg-crud-head">
              <span class="cfg-type-badge">{typeLabel}</span>
              <input class="field mono cfg-crud-id" disabled aria-label={`ID do provedor ${name}`} value={name} />
              <SwitchControl id={`prov-en-${name}`} label="Ativado" value={enabled} disabled={ctx.readOnly}
                onChange={(v) => setProp(name, 'Enabled', v)} />
              {!ctx.readOnly && (
                <button type="button" class="btn btn-sm btn-danger" onClick={() => removeProvider(name)}>Remover</button>
              )}
            </div>
            <div class="cfg-crud-grid">
              {fields.map((f) => (
                <div key={f.key} class="cfg-crud-field">
                  <label>{f.label}{f.help && <span class="cfg-help" title={f.help}>?</span>}</label>
                  {f.control === 'switch' && (
                    <SwitchControl
                      id={`prov-${name}-${f.key}`}
                      label={f.label}
                      value={valOf(name, f.key, false)}
                      disabled={ctx.readOnly}
                      onChange={(v) => setProp(name, f.key, v)}
                    />
                  )}
                  {f.control === 'text' && (
                    <input
                      class="field mono"
                      id={`prov-${name}-${f.key}`}
                      type="text"
                      placeholder={f.placeholder || ''}
                      disabled={ctx.readOnly}
                      value={String(valOf(name, f.key, f.placeholder || '') ?? '')}
                      onInput={(e) => setProp(name, f.key, e.currentTarget.value)}
                    />
                  )}
                  {f.control === 'number' && (
                    <input
                      class="field cfg-num"
                      id={`prov-${name}-${f.key}`}
                      type="number"
                      min={f.min}
                      max={f.max}
                      placeholder={f.placeholder || ''}
                      disabled={ctx.readOnly}
                      value={String(valOf(name, f.key, f.min ?? 0) ?? '')}
                      onInput={(e) => setProp(name, f.key, Number(e.currentTarget.value) || 0)}
                    />
                  )}
                  {f.control === 'ordered-list' && (
                    <OrderedListControl
                      id={`prov-${name}-${f.key}`}
                      label={f.label}
                      value={Array.isArray(valOf(name, f.key, [])) ? valOf(name, f.key, []) as unknown[] : []}
                      disabled={ctx.readOnly}
                      onChange={(v) => setProp(name, f.key, v)}
                    />
                  )}
                  {f.control === 'secret-kv' && (
                    <SecretKvControl
                      id={`prov-${name}-${f.key}`}
                      label={f.label}
                      value={valOf(name, f.key, {})}
                      disabled={ctx.readOnly}
                      onChange={(v) => setProp(name, f.key, v)}
                    />
                  )}
                  {f.control === 'env-var' && (
                    <div class="cfg-env-var-row">
                      <input
                        class="field mono"
                        id={`prov-${name}-${f.key}`}
                        type="text"
                        placeholder={f.placeholder || ''}
                        disabled={ctx.readOnly}
                        value={String(valOf(name, f.key, f.placeholder || '') ?? '')}
                        onInput={(e) => setProp(name, f.key, e.currentTarget.value)}
                      />
                      <span class="cfg-env-status">{envVarStatus(ctx.fields.find((x) => x.path === `Providers.${name}.${f.key}`) ?? ({} as ConfigField)) === 'defined' ? '✓' : '✗'}</span>
                    </div>
                  )}
                </div>
              ))}
            </div>
          </div>
        );
      })}
      <div class="cfg-crud-card cfg-add-form">
        <div class="cfg-crud-head">
          <span class="cfg-type-badge novo">Novo provedor</span>
          <input
            class="field mono cfg-crud-id"
            placeholder="meu-provedor"
            aria-label="ID do novo provedor (slug)"
            value={newProviderId}
            onInput={(e) => setNewProviderId(e.currentTarget.value)}
          />
          <SelectControl
            id="new-prov-type"
            label="Tipo"
            choices={PROVIDER_TYPES}
            choiceLabels={PROVIDER_TYPE_LABELS}
            value={newProviderType}
            disabled={ctx.readOnly}
            onChange={(v) => setNewProviderType(v as ProviderType)}
          />
          {!ctx.readOnly && (
            <button type="button" class="btn btn-primary" onClick={addProvider} disabled={!newProviderId.trim()}>
              + Adicionar provedor
            </button>
          )}
        </div>
      </div>
    </div>
  );
}

