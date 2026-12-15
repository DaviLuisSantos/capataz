// Settings screen: master-detail UX with progressive disclosure, semantic controls, CRUD editors, and pending machine edits.
import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { ApiError, getJson, postJson, sendJson } from './api';
import {
  AcpWorkersEditor, AntigravityProfilesEditor, DependencySyncRulesEditor, LeadComplexityEditor,
  McpServersEditor, NotifiersEditor, RouterOrderEditor, SemanticControl, WorkersCatalogEditor,
  ProvidersListEditor,
  formatValue, isSameValue, type EditorContext, type PendingChange,
} from './SettingsControls';
import {
  SETTINGS_CATEGORIES, metaFor, type SettingMeta, type SettingsCategoryId, type StructuredEditorId,
} from './settingsMeta';
import { antigravityUsage, claudeUsage, codexUsage, refreshHeader } from './store';
import type {
  ApplyResult, ClaudeUsageStatus, ConfigField, ConfigOrigin, ConfigPatch, ConfigView, MachineCapabilities,
} from './types';

const ORIGIN_LABEL: Record<ConfigOrigin, string> = {
  default: 'padrão', base: 'base', detected: 'detectado', machine: 'máquina', env: 'ambiente', cli: 'cli',
};
const ORIGIN_TONE: Record<ConfigOrigin, string> = {
  default: 't-muted', base: 't-ok', detected: 't-info', machine: 't-warn', env: 't-info', cli: 't-info',
};
const MODIFIED_ORIGINS: ConfigOrigin[] = ['machine', 'detected', 'env', 'cli'];

type FilterMode = 'all' | 'modified' | 'pending';

const isLoopback = () => ['localhost', '127.0.0.1', '[::1]', '::1'].includes(location.hostname);
const isSecretField = (f: ConfigField) => f.secret === true || /ApiKey$/i.test(f.path);

const fallbackOf = (f: ConfigField) => (f.detected ?? f.base ?? f.default);
const nextOf = (f: ConfigField) => (f.machine ?? f.detected ?? f.base ?? f.default);
const currentOf = (f: ConfigField, restartPending: boolean) =>
  (restartPending && f.origin !== 'env' && f.origin !== 'cli' ? nextOf(f) : f.effective);

function Badge({ origin }: { origin: ConfigOrigin }) {
  return (
    <span class={`origin-badge ${ORIGIN_TONE[origin]}`} title={`Valor vindo de: ${ORIGIN_LABEL[origin]}`}>
      {ORIGIN_LABEL[origin]}
    </span>
  );
}

function FieldRow({
  f, meta, pending, error, readOnly, canPromote, restartPending, showBreadcrumb,
  onEdit, onRevert, onPromote,
}: {
  f: ConfigField; meta: SettingMeta; pending?: PendingChange; error?: string;
  readOnly: boolean; canPromote: boolean; restartPending: boolean; showBreadcrumb?: boolean;
  onEdit: (v: unknown) => void; onRevert: () => void; onPromote: () => void;
}) {
  const current = currentOf(f, restartPending);
  const afterRestart = restartPending && !isSameValue(current, f.effective);
  const value = pending ? (pending.kind === 'set' ? pending.value : fallbackOf(f)) : current;
  const hasMachine = f.machine !== null && f.machine !== undefined;
  const locked = readOnly || f.origin === 'env' || f.origin === 'cli';
  const modified = MODIFIED_ORIGINS.includes(f.origin);
  const secret = isSecretField(f);
  const categoryTitle = showBreadcrumb
    ? SETTINGS_CATEGORIES.find((c) => c.id === meta.category)?.title
    : null;

  return (
    <div class={`cfg-row${modified ? ' modified' : ''}${pending ? ' dirty' : ''}${error ? ' has-error' : ''}`}
      data-path={f.path} tabIndex={-1}>
      <div class="cfg-meta">
        {categoryTitle && <span class="cfg-breadcrumb">{categoryTitle} › {meta.group}</span>}
        <div class="cfg-title-line">
          <span class="cfg-label">{meta.label}</span>
          <Badge origin={f.origin} />
          {pending && <span class="origin-badge t-warn">pendente</span>}
          {meta.legacy && <span class="origin-badge t-muted">legado</span>}
          {meta.tier === 'expert' && !meta.legacy && <span class="origin-badge t-muted">especialista</span>}
        </div>
        <code class="cfg-path">{f.path}</code>
        {meta.description && <p class="muted cfg-desc">{meta.description}</p>}
      </div>
      <div class="cfg-control">
        <SemanticControl f={f} meta={meta} value={value} disabled={locked} onChange={onEdit} />
        {(f.origin === 'env' || f.origin === 'cli') && (
          <span class="muted cfg-base">Bloqueado por {ORIGIN_LABEL[f.origin]} — altere na variável/comando de inicialização.</span>
        )}
        {error && <span class="field-err" role="alert">{error}</span>}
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
        {afterRestart && !secret && (
          <span class="muted cfg-base">vale após reiniciar (em execução: {formatValue(f.effective)})</span>
        )}
        {f.origin !== 'default' && f.base !== null && f.base !== undefined && !isSameValue(f.base, current) && !secret && (
          <span class="muted cfg-base">base: {formatValue(f.base)}</span>
        )}
      </div>
    </div>
  );
}

function windowsOf(s: ClaudeUsageStatus | null): string {
  if (!s) return 'indisponível';
  if (s.error && s.windows.length === 0) return 'indisponível';
  if (s.windows.length === 0) return 'sem janelas';
  return s.windows.map((w) =>
    `${w.scope ? w.scope + ' ' : ''}${w.kind === 'session' ? '5h' : w.kind === 'week' ? 'semana' : w.resetsText || w.kind}: ${Math.round(w.usedPercent)}% usado`,
  ).join(' · ');
}

function MachineDiagnostics({ caps, fields, view }: {
  caps: MachineCapabilities | null; fields: ConfigField[]; view: ConfigView | null;
}) {
  const keys = fields.filter((f) => /ApiKeyVariable$/i.test(f.path));
  const yes = (b: boolean) => <span class={b ? 't-ok' : 't-warn'}>{b ? 'sim' : 'não'}</span>;
  return (
    <div class="cfg-diag-grid">
      <section class="cfg-card" aria-label="Capacidades desta máquina">
        <h3>Capacidades desta máquina</h3>
        {caps ? (
          <dl class="cfg-caps">
            <dt>Ollama respondendo</dt><dd>{yes(caps.ollamaUp)}</dd>
            <dt>OpenCode encontrado</dt><dd>{yes(caps.openCodeFound)}</dd>
            <dt>Antigravity (agy)</dt><dd>{caps.agyPath ? <code>{caps.agyPath}</code> : yes(false)}</dd>
            <dt>Dsh</dt><dd>{caps.dshPath ? <code>{caps.dshPath}</code> : yes(false)}</dd>
            <dt>Chave OpenRouter</dt><dd>{yes(caps.openRouterKey)}</dd>
            {keys.map((f) => (
              <><dt key={f.path + ':t'}>{f.path}</dt>
                <dd key={f.path + ':d'}>{yes(!/ausente/i.test(f.description ?? '') && !!f.effective)}</dd></>
            ))}
            {Object.entries(caps.notes ?? {}).map(([k, v]) => (
              <><dt key={k + ':t'}>{k}</dt><dd key={k + ':d'} class="muted">{v}</dd></>
            ))}
          </dl>
        ) : <p class="muted" role="status">Detectando…</p>}
        <h4>Cota dos workers</h4>
        <dl class="cfg-caps">
          <dt>Claude</dt><dd>{windowsOf(claudeUsage.value)}</dd>
          <dt>Codex</dt><dd>{windowsOf(codexUsage.value)}</dd>
          <dt>Antigravity</dt><dd>{windowsOf(antigravityUsage.value)}</dd>
        </dl>
      </section>

      <section class="cfg-card" aria-label="Caminhos e arquivos de configuração">
        <h3>Caminhos e camadas (somente leitura)</h3>
        <dl class="cfg-caps">
          <dt>Diretório de dados</dt><dd><code>{view?.dataDirectory ?? '—'}</code></dd>
          <dt>Arquivo da máquina</dt><dd><code>{view?.machinePath ?? '—'}</code></dd>
          <dt>Base ({view?.baseOrigin ?? '—'})</dt><dd><code>{view?.basePath ?? 'embutida no executável'}</code></dd>
        </dl>
        <p class="muted cfg-desc">
          Comandos de build/teste por repositório (<code>.capataz.json</code>) são configurados diretamente em cada projeto na barra lateral ou no Hub do Projeto.
          Configurações de infraestrutura (<code>appsettings.json</code>) e flags CLI de inicialização não são editadas aqui.
        </p>
      </section>
    </div>
  );
}

const STRUCTURED_CARDS: Array<{
  id: StructuredEditorId; category: SettingsCategoryId; title: string; subtitle: string; keywords: string;
}> = [
  { id: 'providers-list', category: 'provedores', title: 'Provedores de Modelos', subtitle: 'Lista unificada de provedores (Gemini, OpenRouter, Ollama, OpenCode, Claude, Codex, Dsh, Copilot, Antigravity, Custom).', keywords: 'providers models gemini openrouter ollama opencode claude codex dsh copilot antigravity' },
  { id: 'antigravity-profiles', category: 'provedores', title: 'Perfis Antigravity (agy acp)', subtitle: 'Modelos e escopos de cota expostos via ACP.', keywords: 'antigravity profiles agy acp model quotascope' },
  { id: 'lead-complexity', category: 'orquestracao', title: 'Lead por complexidade', subtitle: 'Modelo e esforço do Lead para cada nível de complexidade.', keywords: 'lead bycomplexity trivial simple moderate complex model effort' },
  { id: 'router-order', category: 'roteamento', title: 'Ordem de preferência dos workers', subtitle: 'Prioridade de escolha para tarefas simples e padrão.', keywords: 'router order simple default workers preferencia' },
  { id: 'workers-catalog', category: 'roteamento', title: 'Overrides por worker', subtitle: 'Ajustes de catálogo (enabled, direct, cheapRepair, modelos, contexto).', keywords: 'workers catalog override direct cheaprepair simpleonly models' },
  { id: 'acp-workers', category: 'roteamento', title: 'Workers ACP customizados', subtitle: 'Agentes compatíveis com Agent Client Protocol.', keywords: 'acp workers custom executable pooled' },
  { id: 'dependency-sync-rules', category: 'reparo', title: 'Regras de sincronização de lockfiles', subtitle: 'Comandos executados após alteração em manifestos.', keywords: 'dependency sync rules manifest lockfile npm pnpm' },
  { id: 'mcp-servers', category: 'integracoes', title: 'Catálogo de servidores MCP', subtitle: 'Servidores HTTP, SSE ou Stdio compartilhados entre projetos.', keywords: 'mcp servers http sse stdio tools context7' },
  { id: 'notifiers', category: 'integracoes', title: 'Webhooks de notificação', subtitle: 'Envio de eventos de conclusão/falha para Discord, Slack ou JSON.', keywords: 'notifiers webhooks discord slack json' },
];

function renderStructuredEditor(id: StructuredEditorId, ctx: EditorContext) {
  switch (id) {
    case 'providers-list': return <ProvidersListEditor ctx={ctx} />;
    case 'router-order': return <RouterOrderEditor ctx={ctx} />;
    case 'lead-complexity': return <LeadComplexityEditor ctx={ctx} />;
    case 'antigravity-profiles': return <AntigravityProfilesEditor ctx={ctx} />;
    case 'workers-catalog': return <WorkersCatalogEditor ctx={ctx} />;
    case 'mcp-servers': return <McpServersEditor ctx={ctx} />;
    case 'acp-workers': return <AcpWorkersEditor ctx={ctx} />;
    case 'dependency-sync-rules': return <DependencySyncRulesEditor ctx={ctx} />;
    case 'notifiers': return <NotifiersEditor ctx={ctx} />;
  }
}

function parseFieldErrors(e: ApiError): Record<string, string[]> {
  try {
    const parsed = JSON.parse(e.body) as { errors?: Record<string, string[] | string> };
    if (!parsed.errors || typeof parsed.errors !== 'object') return {};
    const out: Record<string, string[]> = {};
    for (const [k, v] of Object.entries(parsed.errors)) {
      out[k] = Array.isArray(v) ? v.map(String) : [String(v)];
    }
    return out;
  } catch {
    return {};
  }
}

export function Settings() {
  const [view, setView] = useState<ConfigView | null>(null);
  const [caps, setCaps] = useState<MachineCapabilities | null>(null);
  const [loadErr, setLoadErr] = useState<string | null>(null);
  const [saveErr, setSaveErr] = useState<string | null>(null);
  const [fieldErrors, setFieldErrors] = useState<Record<string, string>>({});
  const [pending, setPending] = useState<Record<string, PendingChange>>({});
  const [category, setCategory] = useState<SettingsCategoryId>('geral');
  const [query, setQuery] = useState('');
  const [filterMode, setFilterMode] = useState<FilterMode>('all');
  const [showAdvanced, setShowAdvanced] = useState(false);
  const [reviewing, setReviewing] = useState(false);
  const [busy, setBusy] = useState(false);
  const [forbidden, setForbidden] = useState(!isLoopback());
  const [note, setNote] = useState<string | null>(null);
  const [diff, setDiff] = useState<string | null>(null);
  const [forceJobs, setForceJobs] = useState<number | null>(null);
  const contentRef = useRef<HTMLDivElement>(null);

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
  const metas = useMemo(() => {
    const map = new Map<string, SettingMeta>();
    for (const f of fields) map.set(f.path, metaFor(f));
    return map;
  }, [fields]);

  const readOnly = forbidden || busy;
  const pendingCount = Object.keys(pending).length;
  const restartPending = view?.pendingRestart === true;
  const baseWritable = view?.baseOrigin === 'repo';
  const byPath = (p: string) => fields.find((f) => f.path.toLowerCase() === p.toLowerCase());

  const fail = (e: unknown) => {
    if (e instanceof ApiError && e.status === 403) {
      setForbidden(true);
      setSaveErr('Escrita liberada só no computador onde o servidor roda (acesso remoto é somente leitura).');
      return;
    }
    if (e instanceof ApiError && e.status === 400) {
      const errs = parseFieldErrors(e);
      const nextFieldErrs: Record<string, string> = {};
      for (const [k, msgs] of Object.entries(errs)) nextFieldErrs[k] = msgs.join('; ');
      setFieldErrors(nextFieldErrs);
      const firstKey = Object.keys(nextFieldErrs)[0];
      if (firstKey) {
        const matched = byPath(firstKey);
        if (matched) {
          const m = metas.get(matched.path);
          if (m) {
            setCategory(m.category);
            if (m.tier !== 'essential') setShowAdvanced(true);
          }
        }
        requestAnimationFrame(() => {
          const el = contentRef.current?.querySelector(`[data-path="${CSS.escape(firstKey)}"]`) as HTMLElement | null;
          el?.scrollIntoView({ behavior: 'smooth', block: 'center' });
          el?.focus();
        });
      }
    }
    setSaveErr((e as Error).message);
  };

  const setPath = (path: string, v: unknown) => {
    setFieldErrors((prev) => {
      if (!(path in prev)) return prev;
      const copy = { ...prev };
      delete copy[path];
      return copy;
    });
    const f = byPath(path);
    setPending((p) => {
      const next = { ...p };
      if (f && !isSecretField(f) && isSameValue(v, currentOf(f, restartPending))) delete next[f.path];
      else next[f?.path ?? path] = { kind: 'set', value: v };
      return next;
    });
  };

  const revertField = (f: ConfigField) => setPending((p) => {
    const next = { ...p };
    if (f.machine === null || f.machine === undefined) delete next[f.path];
    else next[f.path] = { kind: 'remove' };
    return next;
  });

  const removePendingPrefix = (prefix: string) => setPending((p) => {
    const next = { ...p };
    const low = prefix.toLowerCase();
    for (const k of Object.keys(next)) {
      if (k.toLowerCase() === low || k.toLowerCase().startsWith(low + '.')) delete next[k];
    }
    return next;
  });

  const deletePath = (path: string) => setPending((p) => {
    const next = { ...p };
    const low = path.toLowerCase();
    for (const k of Object.keys(next)) {
      if (k.toLowerCase().startsWith(low + '.')) delete next[k];
    }
    next[path] = { kind: 'remove' };
    return next;
  });

  const run = async (fn: () => Promise<void>) => {
    setBusy(true); setSaveErr(null); setNote(null);
    try { await fn(); } catch (e) { fail(e); } finally { setBusy(false); }
  };

  const save = () => run(async () => {
    setFieldErrors({});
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

  const categoryCounts = useMemo(() => {
    const counts: Record<string, { modified: number; pending: number }> = {};
    for (const c of SETTINGS_CATEGORIES) counts[c.id] = { modified: 0, pending: 0 };
    for (const f of fields) {
      const m = metas.get(f.path);
      if (!m) continue;
      if (MODIFIED_ORIGINS.includes(f.origin)) counts[m.category].modified++;
      if (pending[f.path]) counts[m.category].pending++;
    }
    for (const p of Object.keys(pending)) {
      if (byPath(p)) continue;
      const fake = metaFor({ path: p, type: 'string', origin: 'machine' });
      counts[fake.category].pending++;
    }
    return counts;
  }, [fields, metas, pending]);

  const editorCtx: EditorContext = {
    fields, pending, restartPending, readOnly,
    onSet: setPath, onRevert: revertField, onRemovePending: removePendingPrefix, onDeletePath: deletePath,
  };

  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  const isGlobalView = words.length > 0 || filterMode !== 'all';

  const matchingFields = useMemo(() => {
    return fields.filter((f) => {
      const m = metas.get(f.path)!;
      if (!isGlobalView && m.structuredEditor) return false;
      if (!isGlobalView && m.category !== category) return false;
      if (filterMode === 'modified' && !MODIFIED_ORIGINS.includes(f.origin) && !pending[f.path]) return false;
      if (filterMode === 'pending' && !pending[f.path]) return false;
      if (words.length > 0) {
        const catTitle = SETTINGS_CATEGORIES.find((c) => c.id === m.category)?.title ?? '';
        const hay = `${f.path} ${m.label} ${m.description ?? ''} ${m.group} ${catTitle}`.toLowerCase();
        if (!words.every((w) => hay.includes(w))) return false;
      }
      return true;
    });
  }, [fields, metas, isGlobalView, category, filterMode, pending, words]);

  const essentialGroups = useMemo(() => {
    const groups = new Map<string, ConfigField[]>();
    for (const f of matchingFields) {
      const m = metas.get(f.path)!;
      if (!isGlobalView && m.tier !== 'essential') continue;
      const list = groups.get(m.group) ?? [];
      list.push(f);
      groups.set(m.group, list);
    }
    return groups;
  }, [matchingFields, metas, isGlobalView]);

  const advancedFields = useMemo(() => {
    if (isGlobalView) return [];
    return matchingFields.filter((f) => metas.get(f.path)!.tier !== 'essential');
  }, [matchingFields, metas, isGlobalView]);

  const advancedHasPendingOrError = advancedFields.some((f) => !!pending[f.path] || !!fieldErrors[f.path]);

  const matchingStructured = useMemo(() => {
    if (filterMode !== 'all') return [];
    if (words.length > 0) {
      return STRUCTURED_CARDS.filter((sc) => {
        const hay = `${sc.title} ${sc.subtitle} ${sc.keywords}`.toLowerCase();
        return words.every((w) => hay.includes(w));
      });
    }
    return STRUCTURED_CARDS.filter((sc) => sc.category === category);
  }, [category, filterMode, words]);

  const currentCat = SETTINGS_CATEGORIES.find((c) => c.id === category)!;

  return (
    <main class="stats settings" aria-label="Configurações">
      <div class="stats-inner cfg-shell">
        <div class="stats-head">
          <h1>Configurações</h1>
          <button type="button" class="btn" disabled={readOnly || !view} onClick={prune}
            title="Tira da máquina o que já é igual ao que a base e a detecção dão">Limpar redundâncias</button>
          <button type="button" class="btn" onClick={() => load()}>Atualizar</button>
        </div>

        <search class="cfg-toolbar" aria-label="Filtrar configurações">
          <input class="field cfg-search" type="search" placeholder="Buscar configuração por nome, chave ou descrição…"
            aria-label="Buscar configuração" value={query} onInput={(e) => setQuery(e.currentTarget.value)} />
          <div class="cfg-filter-pills" role="group" aria-label="Filtro de alterações">
            <button type="button" class={`chip${filterMode === 'all' ? ' sel' : ''}`} onClick={() => setFilterMode('all')}>Todas</button>
            <button type="button" class={`chip${filterMode === 'modified' ? ' sel' : ''}`} onClick={() => setFilterMode('modified')}>Modificadas</button>
            <button type="button" class={`chip${filterMode === 'pending' ? ' sel' : ''}`} onClick={() => setFilterMode('pending')}>
              Pendentes{pendingCount > 0 ? ` (${pendingCount})` : ''}
            </button>
          </div>
          {!isGlobalView && (
            <label class="cfg-check">
              <input type="checkbox" checked={showAdvanced} onChange={(e) => setShowAdvanced(e.currentTarget.checked)} />
              Mostrar avançados
            </label>
          )}
        </search>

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
            <button type="button" class="btn btn-primary btn-sm" disabled={readOnly} onClick={() => apply(true, true)}>Aplicar agora</button>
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

        <div class="cfg-layout">
          <nav class="cfg-nav" aria-label="Categorias de configuração">
            {SETTINGS_CATEGORIES.map((c) => {
              const cnt = categoryCounts[c.id];
              const active = !isGlobalView && category === c.id;
              return (
                <button key={c.id} type="button" class={`cfg-nav-item${active ? ' sel' : ''}`}
                  aria-current={active ? 'page' : undefined}
                  onClick={() => { setCategory(c.id); setQuery(''); setFilterMode('all'); }}>
                  <span class="cfg-nav-title">{c.title}</span>
                  <span class="cfg-nav-badges">
                    {cnt?.pending > 0 && <span class="badge-pill t-warn" title="Alterações pendentes">{cnt.pending}</span>}
                    {cnt?.modified > 0 && !cnt.pending && <span class="cfg-nav-dot" title={`${cnt.modified} configurada(s)`} />}
                  </span>
                </button>
              );
            })}
          </nav>

          <div class="cfg-content" ref={contentRef}>
            {!view && !loadErr && <p class="muted" role="status">Carregando…</p>}

            {view && !isGlobalView && (
              <header class="cfg-cat-head">
                <h2>{currentCat.title}</h2>
                <p class="muted">{currentCat.subtitle}</p>
              </header>
            )}

            {view && isGlobalView && (
              <header class="cfg-cat-head">
                <h2>{words.length > 0 ? `Resultados para "${query}"` : filterMode === 'pending' ? 'Alterações pendentes' : 'Configurações modificadas'}</h2>
                <p class="muted">{matchingFields.length + matchingStructured.length} item(ns) encontrado(s) em todas as categorias e níveis.</p>
              </header>
            )}

            {view && !isGlobalView && category === 'sistema' && (
              <MachineDiagnostics caps={caps} fields={fields} view={view} />
            )}

            {view && Array.from(essentialGroups.entries()).map(([groupName, groupFields]) => (
              <section key={groupName} class="cfg-card">
                <h3>{groupName}</h3>
                <div class="cfg-fields">
                  {groupFields.map((f) => (
                    <FieldRow key={f.path} f={f} meta={metas.get(f.path)!} pending={pending[f.path]}
                      error={fieldErrors[f.path]} readOnly={readOnly} canPromote={baseWritable}
                      restartPending={restartPending} showBreadcrumb={isGlobalView}
                      onEdit={(v) => setPath(f.path, v)} onRevert={() => revertField(f)} onPromote={() => promote(f)} />
                  ))}
                </div>
              </section>
            ))}

            {view && matchingStructured.map((sc) => (
              <section key={sc.id} class="cfg-card">
                <h3>{sc.title}</h3>
                <p class="muted cfg-card-sub">{sc.subtitle}</p>
                {renderStructuredEditor(sc.id, editorCtx)}
              </section>
            ))}

            {view && !isGlobalView && advancedFields.length > 0 && (
              <details class="cfg-advanced" open={showAdvanced || advancedHasPendingOrError}>
                <summary>
                  Configurações avançadas & especialista ({advancedFields.length})
                </summary>
                <div class="cfg-card cfg-advanced-body">
                  <div class="cfg-fields">
                    {advancedFields.map((f) => (
                      <FieldRow key={f.path} f={f} meta={metas.get(f.path)!} pending={pending[f.path]}
                        error={fieldErrors[f.path]} readOnly={readOnly} canPromote={baseWritable}
                        restartPending={restartPending}
                        onEdit={(v) => setPath(f.path, v)} onRevert={() => revertField(f)} onPromote={() => promote(f)} />
                    ))}
                  </div>
                </div>
              </details>
            )}

            {view && isGlobalView && matchingFields.length === 0 && matchingStructured.length === 0 && (
              <p class="muted">Nenhuma configuração encontrada.</p>
            )}
          </div>
        </div>

        {pendingCount > 0 && (
          <div class="cfg-savebar" role="region" aria-label="Alterações pendentes">
            {reviewing && (
              <table class="cfg-review" aria-label="Resumo das alterações">
                <thead><tr><th>Opção</th><th>De</th><th>Para</th></tr></thead>
                <tbody>
                  {Object.entries(pending).map(([path, p]) => {
                    const f = byPath(path);
                    const secret = !!f && isSecretField(f);
                    return (
                      <tr key={path}>
                        <td><code>{path}</code></td>
                        <td>{secret ? 'oculto' : formatValue(f ? currentOf(f, restartPending) : null)}</td>
                        <td>{secret ? 'oculto' : p.kind === 'set' ? formatValue(p.value) : `${formatValue(f ? fallbackOf(f) : null)} (volta pra base)`}</td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            )}
            <div class="cfg-savebar-row">
              <span><strong>{pendingCount}</strong> alteração(ões) pendente(s)</span>
              <button type="button" class="btn" disabled={busy}
                onClick={() => { setPending({}); setFieldErrors({}); setReviewing(false); }}>Descartar</button>
              <button type="button" class="btn" onClick={() => setReviewing(!reviewing)}>
                {reviewing ? 'Ocultar detalhes' : 'Ver alterações'}
              </button>
              <button type="button" class="btn btn-primary" disabled={readOnly} onClick={save}>
                {busy ? 'Salvando…' : 'Salvar na máquina'}
              </button>
            </div>
          </div>
        )}
      </div>
    </main>
  );
}
