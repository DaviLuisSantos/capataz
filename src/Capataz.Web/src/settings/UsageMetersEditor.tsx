// Editor of the user's own usage meters (`Usage.Meters.<name>`), with a button that reads a meter before it is saved.
import type { JSX } from 'preact';
import { useRef, useState } from 'preact/hooks';
import {
  OrderedListControl, SegmentedControl, SwitchControl, collectGroupKeys, readEffective, type EditorContext,
} from '../SettingsControls';
import { ApiError, postJson } from '../api';
import { amountText } from '../Quotas';
import { locale, t } from '../i18n';
import type { UsageEntry } from '../types';
import { usageEntry } from '../serverText';
import { newUsageMeter, newUsageMeterName } from './newEntries';
import './UsageMetersEditor.css';

const PREFIX = 'Usage.Meters';
const DEFAULT_COLOR = '#8a8f98';

const FIELD_PATHS: Array<{ prop: string; label: string; example: string }> = [
  { prop: 'UsedPercentPath', label: t('settings.meters.percentPath'), example: 'data.used_percent' },
  { prop: 'UsedPath', label: t('settings.meters.usedPath'), example: 'data.usage' },
  { prop: 'LimitPath', label: t('settings.meters.limitPath'), example: 'data.limit' },
  { prop: 'RemainingPath', label: t('settings.meters.remainingPath'), example: 'data.remaining' },
  { prop: 'ResetsAtPath', label: t('settings.meters.resetsPath'), example: 'data.reset_at' },
];

const COMMAND_EXAMPLE = `{
  "windows": [
    { "label": "${t('settings.meters.exampleWindow')}", "usedPercent": 42, "resetsAt": "2026-12-20T00:00:00Z" }
  ],
  "balance": { "amount": 3.5, "currency": "USD" },
  "error": null
}`;

type TestState =
  | { phase: 'idle' }
  | { phase: 'reading' }
  | { phase: 'done'; entry: UsageEntry }
  | { phase: 'failed'; text: string };

const percent = new Intl.NumberFormat(locale(), { maximumFractionDigits: 1 });
const when = new Intl.DateTimeFormat(locale(), { dateStyle: 'short', timeStyle: 'short' });

function formatReset(iso: string | null | undefined): string {
  if (!iso) return '';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? '' : t('settings.meters.resets', { when: when.format(d) });
}

function TestResult({ state }: { state: TestState }) {
  if (state.phase === 'idle') return null;
  if (state.phase === 'reading') return <span class="muted">{t('settings.meters.reading')}</span>;
  if (state.phase === 'failed') return <span class="um-error">{state.text}</span>;
  const { windows, balance, error } = state.entry;
  const empty = windows.length === 0 && !balance && !error;
  return (
    <>
      {error && <span class="um-error">{error}</span>}
      {empty && <span class="muted">{t('settings.meters.emptyReading')}</span>}
      {(windows.length > 0 || balance) && (
        <dl class="um-reading">
          {windows.map((w, i) => (
            <div key={`${w.label}:${i}`}>
              <dt>{w.label}</dt>
              <dd>{t('settings.meters.used', { percent: percent.format(w.usedPercent) })}{w.detail ? `, ${w.detail}` : ''}{formatReset(w.resetsAt)}</dd>
            </div>
          ))}
          {balance && (
            <div>
              <dt>{balance.label}</dt>
              <dd>{amountText(balance)}</dd>
            </div>
          )}
        </dl>
      )}
    </>
  );
}

function MeterCard({ ctx, name, onRemoved }: { ctx: EditorContext; name: string; onRemoved: () => void }) {
  const [test, setTest] = useState<TestState>({ phase: 'idle' });
  // Bumped by every test and every edit: only the answer that still matches it is shown.
  const run = useRef(0);

  const path = `${PREFIX}.${name}`;
  const whole = ctx.pending[path];
  const draft = whole?.kind === 'set' && whole.value && typeof whole.value === 'object'
    ? whole.value as Record<string, unknown>
    : null;
  const valOf = (prop: string, fb: unknown): unknown => {
    if (draft && prop in draft) return draft[prop] ?? fb;
    return readEffective(ctx, `${path}.${prop}`, fb) ?? fb;
  };
  const text = (prop: string, fb = '') => String(valOf(prop, fb));
  const setProp = (prop: string, v: unknown) => {
    run.current++;
    setTest({ phase: 'idle' });
    if (draft) ctx.onSet(path, { ...draft, [prop]: v });
    else ctx.onSet(`${path}.${prop}`, v);
  };

  const enabled = valOf('Enabled', true) === true;
  const source = text('Source', 'http').toLowerCase() === 'command' ? 'command' : 'http';
  const color = /^#[0-9a-f]{6}$/i.test(text('Color')) ? text('Color') : DEFAULT_COLOR;
  const limit = valOf('Limit', null) as number | string | null;
  const args = valOf('Arguments', []);
  const argList = Array.isArray(args) ? args.map(String) : [];
  const refresh = Number(valOf('RefreshSeconds', 300));
  const timeout = Number(valOf('TimeoutSeconds', 30));

  const remove = () => {
    const low = `${path.toLowerCase()}.`;
    const own = ctx.fields.filter((f) => f.path.toLowerCase().startsWith(low));
    const hasMachine = own.some((f) => f.machine != null);
    const hasBase = own.some((f) => f.base != null);
    if (draft) ctx.onRemovePending(path);
    else if (hasMachine && !hasBase) ctx.onDeletePath(path);
    else ctx.onSet(path, null);
    onRemoved();
  };

  const runTest = async () => {
    const id = ++run.current;
    setTest({ phase: 'reading' });
    const optional = (prop: string) => text(prop).trim() || null;
    const meter = {
      enabled,
      name: optional('Name'),
      short: optional('Short'),
      color: optional('Color'),
      source,
      url: optional('Url'),
      apiKeyVariable: optional('ApiKeyVariable'),
      keyHeader: text('KeyHeader', 'Authorization').trim() || 'Authorization',
      keyPrefix: text('KeyPrefix', 'Bearer '),
      usedPercentPath: optional('UsedPercentPath'),
      usedPath: optional('UsedPath'),
      limitPath: optional('LimitPath'),
      limit: limit === null || limit === '' ? null : Number(limit),
      remainingPath: optional('RemainingPath'),
      resetsAtPath: optional('ResetsAtPath'),
      windowLabel: optional('WindowLabel'),
      currency: text('Currency').trim(),
      executable: optional('Executable'),
      arguments: argList,
      refreshSeconds: refresh,
      timeoutSeconds: timeout,
    };
    let next: TestState;
    try {
      next = { phase: 'done', entry: usageEntry(await postJson<UsageEntry>('/usage/meters/test', { name, meter })) };
    } catch (e) {
      next = {
        phase: 'failed',
        text: e instanceof ApiError && e.status === 403
          ? t('settings.meters.localOnly')
          : t('settings.meters.testFailed', { error: (e as Error).message }),
      };
    }
    if (id === run.current) setTest(next);
  };

  const input = (prop: string, placeholder: string, mono = true, maxLength?: number) => (
    <input class={mono ? 'field mono' : 'field'} disabled={ctx.readOnly} value={text(prop)} spellcheck={false}
      placeholder={placeholder} maxLength={maxLength}
      onInput={(e) => setProp(prop, e.currentTarget.value || null)} />
  );

  // An empty or partial number is not committed; leaving the field shows the value in use again.
  const seconds = (prop: string, value: number) => (
    <input class="field" type="number" min={1} step={1} disabled={ctx.readOnly} value={value}
      onInput={(e) => {
        const n = e.currentTarget.valueAsNumber;
        if (Number.isFinite(n)) setProp(prop, Math.trunc(n));
      }}
      onBlur={(e) => { e.currentTarget.value = String(value); }} />
  );

  return (
    <fieldset class="cfg-crud-card um-card">
      <legend class="um-legend">{t('settings.meters.legend', { name })}</legend>
      <div class="cfg-crud-head">
        <strong class="mono" aria-hidden="true">{name}</strong>
        <SwitchControl id={`um-on-${name}`} label={t('settings.meters.switch', { name })} value={enabled} disabled={ctx.readOnly}
          onChange={(v) => setProp('Enabled', v)} />
        {!ctx.readOnly && (
          <button type="button" class="btn btn-sm" aria-label={t('settings.common.removeItem', { item: name })} onClick={remove}>{t('settings.common.remove')}</button>
        )}
      </div>

      <div class="cfg-crud-grid">
        <label>{t('settings.meters.name')}{input('Name', name, false)}</label>
        <label>{t('settings.meters.short')}{input('Short', (text('Name') || name).slice(0, 8), false, 8)}</label>
        <label>{t('settings.meters.color')}
          <input class="field um-color" type="color" disabled={ctx.readOnly} value={color}
            onInput={(e) => setProp('Color', e.currentTarget.value)} />
        </label>
      </div>

      <div class="cfg-crud-sub">
        <span class="muted" aria-hidden="true">{t('settings.meters.source')}</span>
        <SegmentedControl id={`um-source-${name}`} label={t('settings.meters.sourceOf', { name })} choices={['http', 'command']}
          choiceLabels={{ http: t('settings.meters.sourceApi'), command: t('settings.common.command') }} value={source} disabled={ctx.readOnly}
          onChange={(v) => setProp('Source', v)} />
      </div>

      {source === 'http' ? (
        <>
          <label class="cfg-crud-full">{t('settings.meters.url')}
            {input('Url', t('settings.meters.urlPlaceholder'))}
          </label>
          <label class="cfg-crud-full">{t('settings.meters.keyVariable')}
            {input('ApiKeyVariable', t('settings.meters.keyPlaceholder'))}
            <span class="um-hint">{t('settings.meters.keyHint')}</span>
          </label>
          <fieldset class="um-group">
            <legend>{t('settings.meters.fields')}</legend>
            <p class="um-hint">{t('settings.meters.fieldsHint')}</p>
            <div class="cfg-crud-grid">
              {FIELD_PATHS.map((f) => (
                <label key={f.prop}>{f.label}{input(f.prop, f.example)}</label>
              ))}
              <label>{t('settings.meters.windowLabel')}{input('WindowLabel', t('settings.meters.windowPlaceholder'), false)}</label>
              <label>{t('settings.meters.fixedLimit')}
                <input class="field" type="number" min={0} step="any" disabled={ctx.readOnly} value={limit ?? ''}
                  placeholder={t('settings.meters.fixedLimitPlaceholder')}
                  onInput={(e) => {
                    const n = e.currentTarget.valueAsNumber;
                    if (Number.isFinite(n)) setProp('Limit', n);
                    else if (!e.currentTarget.validity.badInput) setProp('Limit', null);
                  }} />
              </label>
              <label>{t('settings.meters.currency')}
                <input class="field mono" disabled={ctx.readOnly} value={text('Currency')} spellcheck={false}
                  placeholder="USD" maxLength={3}
                  onInput={(e) => setProp('Currency', e.currentTarget.value.toUpperCase())} />
              </label>
            </div>
          </fieldset>
        </>
      ) : (
        <>
          <label class="cfg-crud-full">{t('settings.common.executable')}
            {input('Executable', 'node')}
          </label>
          <div class="cfg-crud-sub">
            <span class="muted">{t('settings.meters.argumentsInOrder')}</span>
            <OrderedListControl id={`um-args-${name}`} label={t('settings.common.argumentsOf', { name })} allowRepeats
              value={argList} disabled={ctx.readOnly} onChange={(next) => setProp('Arguments', next)} />
          </div>
          <div class="cfg-crud-sub">
            <span class="um-hint">{t('settings.meters.commandHint')} <code>windows</code>, <code>balance</code> {t('settings.meters.or')} <code>error</code>.</span>
            <pre class="um-example mono" tabIndex={0} aria-label={t('settings.meters.exampleLabel')}>{COMMAND_EXAMPLE}</pre>
          </div>
        </>
      )}

      <details class="um-more">
        <summary>{t('settings.meters.more')}</summary>
        <div class="cfg-crud-grid">
          {source === 'http' && (
            <>
              <label>{t('settings.meters.keyHeader')}
                <input class="field mono" disabled={ctx.readOnly} value={text('KeyHeader', 'Authorization')} spellcheck={false}
                  placeholder="Authorization"
                  onInput={(e) => setProp('KeyHeader', e.currentTarget.value)}
                  onBlur={(e) => { if (!e.currentTarget.value.trim()) setProp('KeyHeader', 'Authorization'); }} />
              </label>
              <label>{t('settings.meters.keyPrefix')}
                <input class="field mono" disabled={ctx.readOnly} value={text('KeyPrefix', 'Bearer ')} spellcheck={false}
                  placeholder={t('settings.meters.noPrefix')}
                  onInput={(e) => setProp('KeyPrefix', e.currentTarget.value)} />
              </label>
            </>
          )}
          <label>{t('settings.meters.refresh')}{seconds('RefreshSeconds', refresh)}</label>
          <label>{t('settings.meters.timeout')}{seconds('TimeoutSeconds', timeout)}</label>
        </div>
      </details>

      <div class="um-test">
        {/* aria-disabled, not disabled: a disabled button drops keyboard focus while the read runs. */}
        <button type="button" class="btn btn-sm" aria-disabled={test.phase === 'reading'}
          aria-label={t('settings.meters.testOf', { name })}
          onClick={() => { if (test.phase !== 'reading') void runTest(); }}>{t('settings.meters.test')}</button>
        <div class="um-result" role="status">
          <TestResult state={test} />
        </div>
      </div>
    </fieldset>
  );
}

export function UsageMetersEditor({ ctx }: { ctx: EditorContext }): JSX.Element {
  const [newName, setNewName] = useState('');
  const [problem, setProblem] = useState('');
  const addInput = useRef<HTMLInputElement>(null);
  const names = collectGroupKeys(ctx, PREFIX);

  const add = () => {
    if (!newName.trim()) return;
    const clean = newUsageMeterName(newName, names);
    if (!clean) {
      setProblem(newUsageMeterName(newName, [])
        ? t('settings.meters.duplicate')
        : t('settings.meters.badName'));
      return;
    }
    ctx.onSet(`${PREFIX}.${clean}`, newUsageMeter());
    setNewName('');
    setProblem('');
  };

  return (
    <div class="cfg-crud-stack">
      {names.length === 0 && <p class="muted">{t('settings.meters.empty')}</p>}
      {names.map((name) => (
        <MeterCard key={name} ctx={ctx} name={name} onRemoved={() => addInput.current?.focus()} />
      ))}
      {!ctx.readOnly && (
        <div class="cfg-add">
          <input ref={addInput} class="field mono" placeholder={t('settings.meters.newPlaceholder')} aria-label={t('settings.meters.newLabel')}
            value={newName} spellcheck={false}
            onInput={(e) => { setNewName(e.currentTarget.value); setProblem(''); }}
            onKeyDown={(e) => { if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); add(); } }} />
          <button type="button" class="btn btn-sm" disabled={!newName.trim()} onClick={add}>{t('settings.meters.add')}</button>
        </div>
      )}
      <p class="um-error um-add-error" role="status">{problem}</p>
    </div>
  );
}
