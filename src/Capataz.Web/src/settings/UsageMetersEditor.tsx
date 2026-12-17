// Editor of the user's own usage meters (`Usage.Meters.<name>`), with a button that reads a meter before it is saved.
import type { JSX } from 'preact';
import { useRef, useState } from 'preact/hooks';
import {
  OrderedListControl, SegmentedControl, SwitchControl, collectGroupKeys, readEffective, type EditorContext,
} from '../SettingsControls';
import { ApiError, postJson } from '../api';
import { amountText } from '../Quotas';
import type { UsageEntry } from '../types';
import { newUsageMeter, newUsageMeterName } from './newEntries';
import './UsageMetersEditor.css';

const PREFIX = 'Usage.Meters';
const DEFAULT_COLOR = '#8a8f98';

const FIELD_PATHS: Array<{ prop: string; label: string; example: string }> = [
  { prop: 'UsedPercentPath', label: 'Uso em % (0 a 100)', example: 'data.used_percent' },
  { prop: 'UsedPath', label: 'Usado', example: 'data.usage' },
  { prop: 'LimitPath', label: 'Limite', example: 'data.limit' },
  { prop: 'RemainingPath', label: 'Restante', example: 'data.remaining' },
  { prop: 'ResetsAtPath', label: 'Quando renova', example: 'data.reset_at' },
];

const COMMAND_EXAMPLE = `{
  "windows": [
    { "label": "Semana", "usedPercent": 42, "resetsAt": "2026-12-20T00:00:00Z" }
  ],
  "balance": { "amount": 3.5, "currency": "USD" },
  "error": null
}`;

type TestState =
  | { phase: 'idle' }
  | { phase: 'reading' }
  | { phase: 'done'; entry: UsageEntry }
  | { phase: 'failed'; text: string };

const percent = new Intl.NumberFormat('pt-BR', { maximumFractionDigits: 1 });
const when = new Intl.DateTimeFormat('pt-BR', { dateStyle: 'short', timeStyle: 'short' });

function formatReset(iso: string | null | undefined): string {
  if (!iso) return '';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? '' : `, renova em ${when.format(d)}`;
}

function TestResult({ state }: { state: TestState }) {
  if (state.phase === 'idle') return null;
  if (state.phase === 'reading') return <span class="muted">Lendo…</span>;
  if (state.phase === 'failed') return <span class="um-error">{state.text}</span>;
  const { windows, balance, error } = state.entry;
  const empty = windows.length === 0 && !balance && !error;
  return (
    <>
      {error && <span class="um-error">{error}</span>}
      {empty && <span class="muted">A leitura não trouxe uso nem saldo.</span>}
      {(windows.length > 0 || balance) && (
        <dl class="um-reading">
          {windows.map((w, i) => (
            <div key={`${w.label}:${i}`}>
              <dt>{w.label}</dt>
              <dd>{percent.format(w.usedPercent)}% usado{w.detail ? `, ${w.detail}` : ''}{formatReset(w.resetsAt)}</dd>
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
      next = { phase: 'done', entry: await postJson<UsageEntry>('/usage/meters/test', { name, meter }) };
    } catch (e) {
      next = {
        phase: 'failed',
        text: e instanceof ApiError && e.status === 403
          ? 'O teste só funciona nesta máquina.'
          : `O teste não rodou: ${(e as Error).message}`,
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
      <legend class="um-legend">Medidor {name}</legend>
      <div class="cfg-crud-head">
        <strong class="mono" aria-hidden="true">{name}</strong>
        <SwitchControl id={`um-on-${name}`} label={`Ligar ${name}`} value={enabled} disabled={ctx.readOnly}
          onChange={(v) => setProp('Enabled', v)} />
        {!ctx.readOnly && (
          <button type="button" class="btn btn-sm" aria-label={`Remover ${name}`} onClick={remove}>Remover</button>
        )}
      </div>

      <div class="cfg-crud-grid">
        <label>Nome{input('Name', name, false)}</label>
        <label>Sigla (até 8 letras){input('Short', (text('Name') || name).slice(0, 8), false, 8)}</label>
        <label>Cor
          <input class="field um-color" type="color" disabled={ctx.readOnly} value={color}
            onInput={(e) => setProp('Color', e.currentTarget.value)} />
        </label>
      </div>

      <div class="cfg-crud-sub">
        <span class="muted" aria-hidden="true">Origem</span>
        <SegmentedControl id={`um-source-${name}`} label={`Origem de ${name}`} choices={['http', 'command']}
          choiceLabels={{ http: 'API', command: 'Comando' }} value={source} disabled={ctx.readOnly}
          onChange={(v) => setProp('Source', v)} />
      </div>

      {source === 'http' ? (
        <>
          <label class="cfg-crud-full">Endereço
            {input('Url', 'https://api.exemplo.com/v1/usage')}
          </label>
          <label class="cfg-crud-full">Nome da variável da chave
            {input('ApiKeyVariable', 'EXEMPLO_API_KEY')}
            <span class="um-hint">A chave fica na variável de ambiente. Aqui entra só o nome dela.</span>
          </label>
          <fieldset class="um-group">
            <legend>Campos da resposta</legend>
            <p class="um-hint">
              Onde cada valor está no JSON, com pontos entre os níveis; um número é a posição na lista.
              Preencha só o que a API informa.
            </p>
            <div class="cfg-crud-grid">
              {FIELD_PATHS.map((f) => (
                <label key={f.prop}>{f.label}{input(f.prop, f.example)}</label>
              ))}
              <label>Nome da janela{input('WindowLabel', 'Uso', false)}</label>
              <label>Limite fixo
                <input class="field" type="number" min={0} step="any" disabled={ctx.readOnly} value={limit ?? ''}
                  placeholder="se a API não informa"
                  onInput={(e) => {
                    const n = e.currentTarget.valueAsNumber;
                    if (Number.isFinite(n)) setProp('Limit', n);
                    else if (!e.currentTarget.validity.badInput) setProp('Limit', null);
                  }} />
              </label>
              <label>Moeda
                <input class="field mono" disabled={ctx.readOnly} value={text('Currency')} spellcheck={false}
                  placeholder="USD" maxLength={3}
                  onInput={(e) => setProp('Currency', e.currentTarget.value.toUpperCase())} />
              </label>
            </div>
          </fieldset>
        </>
      ) : (
        <>
          <label class="cfg-crud-full">Executável
            {input('Executable', 'node')}
          </label>
          <div class="cfg-crud-sub">
            <span class="muted">Argumentos, na ordem</span>
            <OrderedListControl id={`um-args-${name}`} label={`Argumentos de ${name}`} allowRepeats
              value={argList} disabled={ctx.readOnly} onChange={(next) => setProp('Arguments', next)} />
          </div>
          <div class="cfg-crud-sub">
            <span class="um-hint">O comando escreve um objeto JSON na saída. Todos os campos são opcionais, mas é preciso ao menos um de <code>windows</code>, <code>balance</code> ou <code>error</code>.</span>
            <pre class="um-example mono" tabIndex={0} aria-label="Exemplo da saída esperada">{COMMAND_EXAMPLE}</pre>
          </div>
        </>
      )}

      <details class="um-more">
        <summary>Mais opções</summary>
        <div class="cfg-crud-grid">
          {source === 'http' && (
            <>
              <label>Cabeçalho da chave
                <input class="field mono" disabled={ctx.readOnly} value={text('KeyHeader', 'Authorization')} spellcheck={false}
                  placeholder="Authorization"
                  onInput={(e) => setProp('KeyHeader', e.currentTarget.value)}
                  onBlur={(e) => { if (!e.currentTarget.value.trim()) setProp('KeyHeader', 'Authorization'); }} />
              </label>
              <label>Prefixo antes da chave
                <input class="field mono" disabled={ctx.readOnly} value={text('KeyPrefix', 'Bearer ')} spellcheck={false}
                  placeholder="sem prefixo"
                  onInput={(e) => setProp('KeyPrefix', e.currentTarget.value)} />
              </label>
            </>
          )}
          <label>Ler a cada (segundos, mínimo 60){seconds('RefreshSeconds', refresh)}</label>
          <label>Tempo limite (segundos, até 120){seconds('TimeoutSeconds', timeout)}</label>
        </div>
      </details>

      <div class="um-test">
        {/* aria-disabled, not disabled: a disabled button drops keyboard focus while the read runs. */}
        <button type="button" class="btn btn-sm" aria-disabled={test.phase === 'reading'}
          aria-label={`Testar ${name}`} onClick={() => { if (test.phase !== 'reading') void runTest(); }}>Testar</button>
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
        ? 'Já existe um medidor com esse nome.'
        : 'Use ao menos uma letra ou um número no nome.');
      return;
    }
    ctx.onSet(`${PREFIX}.${clean}`, newUsageMeter());
    setNewName('');
    setProblem('');
  };

  return (
    <div class="cfg-crud-stack">
      {names.length === 0 && <p class="muted">Nenhum medidor ainda. Dê um nome abaixo para criar o primeiro.</p>}
      {names.map((name) => (
        <MeterCard key={name} ctx={ctx} name={name} onRemoved={() => addInput.current?.focus()} />
      ))}
      {!ctx.readOnly && (
        <div class="cfg-add">
          <input ref={addInput} class="field mono" placeholder="Nome do medidor (ex: groq)" aria-label="Nome do novo medidor"
            value={newName} spellcheck={false}
            onInput={(e) => { setNewName(e.currentTarget.value); setProblem(''); }}
            onKeyDown={(e) => { if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); add(); } }} />
          <button type="button" class="btn btn-sm" disabled={!newName.trim()} onClick={add}>Adicionar medidor</button>
        </div>
      )}
      <p class="um-error um-add-error" role="status">{problem}</p>
    </div>
  );
}
