// Settings screen: every option with the layer it comes from, edits held as pending until reviewed and saved to the machine layer.
import { useEffect, useMemo, useState } from 'preact/hooks';
import { ApiError, getJson, postJson, sendJson } from './api';
import { antigravityUsage, claudeUsage, codexUsage, refreshHeader } from './store';
import type { ApplyResult, ClaudeUsageStatus, ConfigField, ConfigOrigin, ConfigPatch, ConfigView, MachineCapabilities } from './types';
import { Icon } from './ui';

const ORIGIN_LABEL: Record<ConfigOrigin, string> = {
  default: 'padrão', base: 'base', detected: 'detectado', machine: 'máquina', env: 'ambiente',
};
const ORIGIN_TONE: Record<ConfigOrigin, string> = {
  default: 't-muted', base: 't-ok', detected: 't-info', machine: 't-warn', env: 't-info',
};
const DIFFERS: ConfigOrigin[] = ['machine', 'detected', 'env'];

/** A change held until it is saved: a new value for the machine layer, or the removal of the machine's value. */
type Pending = { kind: 'set'; value: unknown } | { kind: 'remove' };

const same = (a: unknown, b: unknown) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);
const isLoopback = () => ['localhost', '127.0.0.1', '[::1]', '::1'].includes(location.hostname);
const sectionOf = (path: string) => path.split('.')[0];
const isSecret = (f: ConfigField) => /ApiKey$/i.test(f.path);

function show(v: unknown): string {
  if (v === null || v === undefined) return '—';
  if (typeof v === 'string') return v === '' ? '""' : v;
  if (typeof v === 'boolean') return v ? 'ligado' : 'desligado';
  return JSON.stringify(v);
}

/** What the field would be without the machine's value: the next layer down. */
const fallbackOf = (f: ConfigField) => (f.detected ?? f.base ?? f.default);

/** The value the server will have after the pending restart: first defined of machine, detected, base, default (a null machine value removes it). */
const nextOf = (f: ConfigField) => (f.machine ?? f.detected ?? f.base ?? f.default);
/** What to show as the current value: the next value while a restart is pending, else the running one (env always wins). */
const currentOf = (f: ConfigField, restartPending: boolean) => (restartPending && f.origin !== 'env' ? nextOf(f) : f.effective);

function Badge({ origin }: { origin: ConfigOrigin }) {
  return <span class={`origin-badge ${ORIGIN_TONE[origin]}`} title={`Valor vindo de: ${ORIGIN_LABEL[origin]}`}>{ORIGIN_LABEL[origin]}</span>;
}

function ListEditor({ f, value, disabled, onChange }: { f: ConfigField; value: unknown[]; disabled: boolean; onChange: (v: unknown[]) => void }) {
  const [draft, setDraft] = useState('');
  const choices = f.choices ?? null;
  const free = choices ? choices.filter((c) => !value.includes(c)) : [];
  const move = (i: number, d: number) => {
    const j = i + d;
    if (j < 0 || j >= value.length) return;
    const next = [...value];
    [next[i], next[j]] = [next[j], next[i]];
    onChange(next);
  };
  const add = (v: string) => {
    const t = v.trim();
    if (!t || value.includes(t)) return;
    onChange([...value, t]);
    setDraft('');
  };
  return (
    <div class="cfg-list">
      <ol>
        {value.length === 0 && <li class="muted">lista vazia</li>}
        {value.map((item, i) => (
          <li key={`${String(item)}:${i}`}>
            <span class="cfg-list-item">{show(item)}</span>
            <button type="button" class="icon-btn" disabled={disabled || i === 0} title="Subir" aria-label={`Subir ${show(item)}`}
              onClick={() => move(i, -1)}><span aria-hidden="true">↑</span></button>
            <button type="button" class="icon-btn" disabled={disabled || i === value.length - 1} title="Descer" aria-label={`Descer ${show(item)}`}
              onClick={() => move(i, 1)}><span aria-hidden="true">↓</span></button>
            <button type="button" class="icon-btn" disabled={disabled} title="Remover" aria-label={`Remover ${show(item)}`}
              onClick={() => onChange(value.filter((_, k) => k !== i))}><Icon name="close" size={13} /></button>
          </li>
        ))}
      </ol>
      {!disabled && (choices ? free.length > 0 && (
        <select class="field" aria-label={`Adicionar a ${f.path}`} value="" onChange={(e) => add(e.currentTarget.value)}>
          <option value="">Adicionar…</option>
          {free.map((c) => <option key={c} value={c}>{c}</option>)}
        </select>
      ) : (
        <form class="cfg-add" onSubmit={(e) => { e.preventDefault(); add(draft); }}>
          <input class="field" placeholder="Novo item" aria-label={`Adicionar a ${f.path}`} value={draft}
            onInput={(e) => setDraft(e.currentTarget.value)} />
          <button type="submit" class="btn btn-sm" disabled={!draft.trim()}>Adicionar</button>
        </form>
      ))}
    </div>
  );
}

function JsonEditor({ f, value, disabled, onChange }: { f: ConfigField; value: unknown; disabled: boolean; onChange: (v: unknown) => void }) {
  const [text, setText] = useState(() => JSON.stringify(value ?? {}, null, 2));
  const [bad, setBad] = useState(false);
  return (
    <div class="cfg-json">
      <textarea class="field mono" rows={4} disabled={disabled} aria-label={f.path} aria-invalid={bad} value={text}
        onInput={(e) => {
          const t = e.currentTarget.value;
          setText(t);
          try { onChange(JSON.parse(t)); setBad(false); } catch { setBad(true); }
        }} />
      {bad && <span class="field-err">JSON inválido: a edição não foi guardada.</span>}
    </div>
  );
}

function Control({ f, value, disabled, onChange }: { f: ConfigField; value: unknown; disabled: boolean; onChange: (v: unknown) => void }) {
  if (isSecret(f)) return <span class="muted">oculto</span>;
  if (f.type === 'bool') {
    const on = value === true;
    return (
      <button type="button" role="switch" aria-checked={on} aria-label={f.path} disabled={disabled}
        class={`cfg-switch${on ? ' on' : ''}`} onClick={() => onChange(!on)}><span class="knob" /></button>
    );
  }
  if (f.type === 'list') return <ListEditor f={f} value={Array.isArray(value) ? value : []} disabled={disabled} onChange={onChange} />;
  if (f.type === 'map' || f.type === 'object') return <JsonEditor f={f} value={value} disabled={disabled} onChange={onChange} />;
  if (f.type === 'int' || f.type === 'number') {
    return (
      <input class="field cfg-num" type="number" step={f.type === 'int' ? 1 : 'any'} aria-label={f.path} disabled={disabled}
        value={value === null || value === undefined ? '' : String(value)}
        onInput={(e) => {
          const raw = e.currentTarget.value;
          if (raw === '') return;
          const n = f.type === 'int' ? Math.trunc(Number(raw)) : Number(raw);
          if (Number.isFinite(n)) onChange(n);
        }} />
    );
  }
  if (f.choices && f.choices.length > 0) {
    const cur = typeof value === 'string' ? value : '';
    return (
      <select class="field" aria-label={f.path} disabled={disabled} value={cur} onChange={(e) => onChange(e.currentTarget.value)}>
        {!f.choices.includes(cur) && <option value={cur}>{cur || '—'}</option>}
        {f.choices.map((c) => <option key={c} value={c}>{c}</option>)}
      </select>
    );
  }
  return (
    <input class="field" type="text" aria-label={f.path} disabled={disabled} value={value === null || value === undefined ? '' : String(value)}
      onInput={(e) => onChange(e.currentTarget.value)} />
  );
}

function FieldRow({ f, pending, readOnly, canPromote, restartPending, onEdit, onRevert, onPromote }: {
  f: ConfigField; pending?: Pending; readOnly: boolean; canPromote: boolean; restartPending: boolean;
  onEdit: (v: unknown) => void; onRevert: () => void; onPromote: () => void;
}) {
  const current = currentOf(f, restartPending);
  const afterRestart = restartPending && !same(current, f.effective);
  const value = pending ? (pending.kind === 'set' ? pending.value : fallbackOf(f)) : current;
  const hasMachine = f.machine !== null && f.machine !== undefined;
  const locked = readOnly || f.origin === 'env';
  return (
    <div class={`cfg-row${pending ? ' dirty' : ''}`} data-path={f.path}>
      <div class="cfg-meta">
        <span class="cfg-name">{f.path}</span>
        <Badge origin={f.origin} />
        {pending && <span class="origin-badge t-warn">pendente</span>}
        {f.description && <p class="muted cfg-desc">{f.description}</p>}
      </div>
      <div class="cfg-control">
        <Control f={f} value={value} disabled={locked} onChange={onEdit} />
        <div class="cfg-actions">
          {(hasMachine || pending?.kind === 'set') && !readOnly && (
            <button type="button" class="btn btn-sm" title="Remove o valor desta máquina e volta ao da base"
              onClick={onRevert}>Voltar pra base</button>
          )}
          {hasMachine && canPromote && !readOnly && !pending && (
            <button type="button" class="btn btn-sm" title="Grava este valor em config/base.json e tira a exceção da máquina"
              onClick={onPromote}>Promover pra base</button>
          )}
        </div>
        {afterRestart && !isSecret(f) && (
          <span class="muted cfg-base">vale após reiniciar (em execução: {show(f.effective)})</span>
        )}
        {f.origin !== 'default' && f.base !== null && f.base !== undefined && !same(f.base, current) && !isSecret(f) && (
          <span class="muted cfg-base">base: {show(f.base)}</span>
        )}
      </div>
    </div>
  );
}

function windowsOf(s: ClaudeUsageStatus | null): string {
  if (!s) return 'indisponível';
  if (s.error && s.windows.length === 0) return 'indisponível';
  if (s.windows.length === 0) return 'sem janelas';
  return s.windows.map((w) => `${w.scope ? w.scope + ' ' : ''}${w.kind === 'session' ? '5h' : w.kind === 'week' ? 'semana' : w.resetsText || w.kind}: ${Math.round(w.usedPercent)}% usado`).join(' · ');
}

function Machine({ caps, fields }: { caps: MachineCapabilities | null; fields: ConfigField[] }) {
  const keys = fields.filter((f) => /ApiKeyVariable$/i.test(f.path));
  const yes = (b: boolean) => <span class={b ? 't-ok' : 't-warn'}>{b ? 'sim' : 'não'}</span>;
  return (
    <section class="cfg-machine" aria-label="Esta máquina">
      <h2>Esta máquina</h2>
      {caps ? (
        <dl class="cfg-caps">
          <dt>Ollama respondendo</dt><dd>{yes(caps.ollamaUp)}</dd>
          <dt>OpenCode encontrado</dt><dd>{yes(caps.openCodeFound)}</dd>
          <dt>Antigravity</dt><dd>{caps.agyPath ? <code>{caps.agyPath}</code> : yes(false)}</dd>
          <dt>Dsh</dt><dd>{caps.dshPath ? <code>{caps.dshPath}</code> : yes(false)}</dd>
          <dt>Chave do OpenRouter</dt><dd>{yes(caps.openRouterKey)}</dd>
          {keys.map((f) => (
            <><dt key={f.path + ':t'}>{f.path}</dt>
              <dd key={f.path + ':d'}>{yes(!/ausente/i.test(f.description ?? '') && !!f.effective)}</dd></>
          ))}
          {Object.entries(caps.notes ?? {}).map(([k, v]) => <><dt key={k + ':t'}>{k}</dt><dd key={k + ':d'} class="muted">{v}</dd></>)}
        </dl>
      ) : <p class="muted" role="status">Detectando…</p>}
      <h3>Cota dos workers</h3>
      <dl class="cfg-caps">
        <dt>Claude</dt><dd>{windowsOf(claudeUsage.value)}</dd>
        <dt>Codex</dt><dd>{windowsOf(codexUsage.value)}</dd>
        <dt>Antigravity</dt><dd>{windowsOf(antigravityUsage.value)}</dd>
      </dl>
    </section>
  );
}

export function Settings() {
  const [view, setView] = useState<ConfigView | null>(null);
  const [caps, setCaps] = useState<MachineCapabilities | null>(null);
  const [loadErr, setLoadErr] = useState<string | null>(null);
  const [saveErr, setSaveErr] = useState<string | null>(null);
  const [pending, setPending] = useState<Record<string, Pending>>({});
  const [query, setQuery] = useState('');
  const [onlyDiff, setOnlyDiff] = useState(false);
  const [section, setSection] = useState('');
  const [reviewing, setReviewing] = useState(false);
  const [busy, setBusy] = useState(false);
  const [forbidden, setForbidden] = useState(!isLoopback());
  const [note, setNote] = useState<string | null>(null);
  const [diff, setDiff] = useState<string | null>(null);
  const [forceJobs, setForceJobs] = useState<number | null>(null);

  const load = async () => {
    try {
      setView(await getJson<ConfigView>('/config'));
      setLoadErr(null);
    } catch (e) { setLoadErr((e as Error).message); }
  };
  useEffect(() => {
    load();
    getJson<MachineCapabilities>('/config/capabilities').then(setCaps).catch(() => setCaps(null));
    refreshHeader();
  }, []);

  const fields = view?.fields ?? [];
  const sections = useMemo(() => [...new Set(fields.map((f) => sectionOf(f.path)))], [fields]);
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  const visible = fields.filter((f) => {
    if (section && sectionOf(f.path) !== section) return false;
    if (onlyDiff && !DIFFERS.includes(f.origin) && !pending[f.path]) return false;
    const hay = `${f.path} ${f.description ?? ''}`.toLowerCase();
    return words.every((w) => hay.includes(w));
  });
  const readOnly = forbidden || busy;
  const pendingCount = Object.keys(pending).length;
  const byPath = (p: string) => fields.find((f) => f.path === p);
  const restartPending = view?.pendingRestart === true;

  const fail = (e: unknown) => {
    if (e instanceof ApiError && e.status === 403) {
      setForbidden(true);
      setSaveErr('Escrita liberada só no computador onde o servidor roda (acesso remoto é somente leitura).');
    } else setSaveErr((e as Error).message);
  };

  const edit = (f: ConfigField, v: unknown) => setPending((p) => {
    const next = { ...p };
    if (same(v, currentOf(f, restartPending)) && f.origin !== 'default') delete next[f.path];
    else next[f.path] = { kind: 'set', value: v };
    return next;
  });
  const revert = (f: ConfigField) => setPending((p) => {
    const next = { ...p };
    if (f.machine === null || f.machine === undefined) delete next[f.path];
    else next[f.path] = { kind: 'remove' };
    return next;
  });

  const run = async (fn: () => Promise<void>) => {
    setBusy(true); setSaveErr(null); setNote(null);
    try { await fn(); } catch (e) { fail(e); } finally { setBusy(false); }
  };

  const save = () => run(async () => {
    const body: ConfigPatch = { set: {}, remove: [] };
    for (const [path, p] of Object.entries(pending)) {
      if (p.kind === 'set') body.set[path] = p.value; else body.remove.push(path);
    }
    const r = await sendJson('PUT', '/config/machine', body);
    setView((await r.json()) as ConfigView);
    setPending({}); setReviewing(false);
    setNote(`${pendingCount} alteração(ões) salva(s) na máquina.`);
  });

  const promote = (f: ConfigField) => run(async () => {
    const r = await sendJson('PUT', '/config/base', { set: { [f.path]: f.machine }, remove: [] } satisfies ConfigPatch);
    const v = (await r.json()) as ConfigView;
    setDiff(v.diff ?? null);
    const r2 = await sendJson('PUT', '/config/machine', { set: {}, remove: [f.path] } satisfies ConfigPatch);
    setView((await r2.json()) as ConfigView);
    setNote(`${f.path} promovido pra base.`);
  });

  const prune = () => run(async () => {
    const out = await postJson<unknown>('/config/machine/prune');
    const list = Array.isArray(out) ? out : Array.isArray((out as { removed?: unknown })?.removed) ? (out as { removed: unknown[] }).removed : [];
    await load();
    setNote(list.length ? `Saíram da máquina: ${list.map(String).join(', ')}.` : 'Nada redundante na máquina.');
  });

  const apply = (whenIdle: boolean, askForce = false) => run(async () => {
    setForceJobs(null);
    let r: ApplyResult;
    try {
      r = await postJson<ApplyResult>(`/config/apply?whenIdle=${whenIdle}`);
    } catch (e) {
      if (e instanceof ApiError && e.status === 500) {
        let st: unknown = null;
        try { st = JSON.parse(e.body)?.status; } catch { /* not JSON */ }
        if (st === 'launch_failed') {
          setSaveErr('Não foi possível iniciar o novo servidor; o atual continua rodando.');
          return;
        }
      }
      throw e;
    }
    if (r.status === 'launch_failed') {
      setSaveErr('Não foi possível iniciar o novo servidor; o atual continua rodando.');
    } else if (r.status === 'waiting' && askForce && r.runningJobs > 0) {
      setForceJobs(r.runningJobs);
    } else {
      setNote(r.status === 'waiting' ? `Reinício aguardando ${r.runningJobs} job(s) terminarem.` : 'Reiniciando o servidor…');
    }
  });
  const applyNow = () => apply(true, true);

  const baseWritable = view?.baseOrigin === 'repo';

  return (
    <main class="stats settings" aria-label="Configurações">
      <div class="stats-inner">
        <div class="stats-head">
          <h1>Configurações</h1>
          <button type="button" class="btn" disabled={readOnly || !view} onClick={prune}
            title="Tira da máquina o que já é igual ao que a base e a detecção dão">Limpar redundâncias</button>
          <button type="button" class="btn" onClick={() => { load(); }}>Atualizar</button>
        </div>

        {forbidden && <p class="warn-band" role="alert">Modo somente leitura: só o computador do servidor pode alterar a configuração.</p>}
        {loadErr && <p class="warn-band" role="alert">Não consegui ler a configuração: {loadErr}</p>}
        {view?.baseError && <p class="warn-band" role="alert">Base com problema: {view.baseError}</p>}
        {view && !baseWritable && (
          <p class="muted">Base: {view.baseOrigin === 'embedded' ? 'embutida no programa (sem repositório; só a máquina é editável)' : view.baseOrigin}.</p>
        )}
        {note && <p class="cfg-note" role="status">{note}</p>}
        {saveErr && <p class="warn-band" role="alert">{saveErr}</p>}

        {view?.pendingRestart && (
          <div class="cfg-band" role="status">
            <span>Há alterações salvas que só valem depois de reiniciar o servidor.</span>
            <button type="button" class="btn btn-primary btn-sm" disabled={readOnly} onClick={applyNow}>Aplicar agora</button>
            <button type="button" class="btn btn-sm" disabled={readOnly} onClick={() => apply(true)}>Aplicar quando ocioso</button>
          </div>
        )}
        {view?.pendingRestart && forceJobs !== null && (
          <div class="cfg-band warn" role="alert">
            <span>{forceJobs} job(s) em execução seriam interrompidos pelo reinício.</span>
            <button type="button" class="btn btn-sm" disabled={readOnly} onClick={() => apply(false)}>Forçar reinício agora</button>
          </div>
        )}
        {view?.baseDirty && (
          <div class="cfg-band warn" role="status">
            <span>Base com alteração não commitada.</span>
            {view.basePath && <code>git -C {view.basePath.replace(/[\\/]config[\\/]base\.json$/i, '')} commit config/base.json</code>}
            {diff && <pre class="cfg-diff">{diff}</pre>}
          </div>
        )}

        <Machine caps={caps} fields={fields} />

        <div class="cfg-filters">
          <input class="field" type="search" placeholder="Buscar opção…" aria-label="Buscar opção" value={query}
            onInput={(e) => setQuery(e.currentTarget.value)} />
          <label class="cfg-check"><input type="checkbox" checked={onlyDiff} onChange={(e) => setOnlyDiff(e.currentTarget.checked)} /> só o que difere da base</label>
        </div>
        <div class="cfg-sections" role="tablist" aria-label="Seções">
          <button type="button" role="tab" aria-selected={section === ''} class={`chip${section === '' ? ' sel' : ''}`} onClick={() => setSection('')}>Todas</button>
          {sections.map((s) => (
            <button key={s} type="button" role="tab" aria-selected={section === s} class={`chip${section === s ? ' sel' : ''}`}
              onClick={() => setSection(s)}>{s}</button>
          ))}
        </div>

        {!view && !loadErr && <p class="muted" role="status">Carregando…</p>}
        {view && visible.length === 0 && <p class="muted">Nenhuma opção encontrada.</p>}
        <div class="cfg-fields">
          {visible.map((f) => (
            <FieldRow key={f.path} f={f} pending={pending[f.path]} readOnly={readOnly}
              canPromote={baseWritable} restartPending={restartPending} onEdit={(v) => edit(f, v)} onRevert={() => revert(f)} onPromote={() => promote(f)} />
          ))}
        </div>

        {pendingCount > 0 && (
          <div class="cfg-savebar">
            {reviewing && (
              <table class="cfg-review" aria-label="Alterações pendentes">
                <thead><tr><th>Opção</th><th>De</th><th>Para</th></tr></thead>
                <tbody>
                  {Object.entries(pending).map(([path, p]) => {
                    const f = byPath(path);
                    const secret = !!f && isSecret(f);
                    return (
                      <tr key={path}>
                        <td><code>{path}</code></td>
                        <td>{secret ? 'oculto' : show(f ? currentOf(f, restartPending) : null)}</td>
                        <td>{secret ? 'oculto' : p.kind === 'set' ? show(p.value) : `${show(f ? fallbackOf(f) : null)} (volta pra base)`}</td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            )}
            <div class="cfg-savebar-row">
              <span>{pendingCount} alteração(ões) pendente(s)</span>
              <button type="button" class="btn" onClick={() => { setPending({}); setReviewing(false); }}>Descartar</button>
              <button type="button" class="btn" onClick={() => setReviewing(!reviewing)}>{reviewing ? 'Ocultar revisão' : 'Revisar'}</button>
              <button type="button" class="btn btn-primary" disabled={readOnly || !reviewing} onClick={save}
                title={reviewing ? undefined : 'Revise antes de salvar'}>Salvar na máquina</button>
            </div>
          </div>
        )}
      </div>
    </main>
  );
}
