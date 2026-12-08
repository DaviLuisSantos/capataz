import { signal } from '@preact/signals';
import { useState } from 'preact/hooks';
import { ApiError } from './api';
import { statusOf } from './derive';
import { clip, dec2, usd2, whenAhead, whenLong, whenShort } from './fmt';
import {
  activeProject, addFolder, antigravityUsage, budget, claudeUsage, codexUsage,escalatedFrom, focused, health, liveSummary, newSession, openSession, panes, pickFolder,
  projectInfo, projectList, saveCommands, ensureProject, statsOpen, STATS_HASH,
} from './store';
import type { ClaudeUsageStatus, ClaudeUsageWindow, Thread } from './types';
import { Dot, Icon } from './ui';

const collapsed = signal<Record<string, boolean>>(JSON.parse(localStorage.getItem('capataz.collapsed') || '{}'));
const toggle = (path: string) => {
  collapsed.value = { ...collapsed.value, [path]: !collapsed.value[path] };
  try { localStorage.setItem('capataz.collapsed', JSON.stringify(collapsed.value)); } catch { /* ignore */ }
};

export const sideOpen = signal(false);

function ThreadRow({ t }: { t: Thread }) {
  const last = liveSummary(t.last);
  const st = statusOf(last, !!escalatedFrom.value[last.id]);
  const visible = panes.value.includes(t.rootId);
  const sel = !statsOpen.value && focused.value === t.rootId;
  return (
    <button
      type="button"
      class={`thread${visible ? ' vis' : ''}${sel ? ' sel' : ''}`}
      title={`${t.jobs[0].prompt}\n${st.text}`}
      aria-current={sel ? 'true' : undefined}
      onClick={(e) => { openSession(t.rootId, e.shiftKey || e.ctrlKey || e.metaKey); sideOpen.value = false; }}
    >
      <Dot tone={st.tone} />
      <span class="thread-text">{clip(t.jobs[0].prompt, 60)}</span>
      <small>{whenShort(t.last.createdAt)}</small>
    </button>
  );
}

function CommandsEditor({ path, onDone }: { path: string; onDone: () => void }) {
  const info = projectInfo(path);
  const [test, setTest] = useState(info?.testCommand ?? '');
  const [build, setBuild] = useState(info?.buildCommand ?? '');
  const [err, setErr] = useState('');
  const save = async () => {
    try { await saveCommands(path, test, build); onDone(); } catch (e) { setErr((e as Error).message); }
  };
  const onKey = (e: KeyboardEvent) => {
    if (e.key === 'Enter') { e.preventDefault(); save(); }
    else if (e.key === 'Escape') { e.preventDefault(); onDone(); }
  };
  return (
    <div class="cmd-editor">
      <input class="field mono" value={build} placeholder="Comando de build (opcional)" aria-label="Comando de build"
        spellcheck={false} onInput={(e) => setBuild(e.currentTarget.value)} onKeyDown={onKey} />
      <input class="field mono" value={test} placeholder="Comando de testes (vazio = sem testes)" aria-label="Comando de testes"
        spellcheck={false} onInput={(e) => setTest(e.currentTarget.value)} onKeyDown={onKey} />
      {err && <p class="field-err" role="alert">{err}</p>}
      <div class="row-btns">
        <button type="button" class="btn btn-primary btn-sm" onClick={save}>Salvar</button>
        <button type="button" class="btn btn-sm" onClick={onDone}>Cancelar</button>
      </div>
    </div>
  );
}

function AddProject() {
  const [text, setText] = useState(false);
  const [path, setPath] = useState('');
  const [msg, setMsg] = useState('');

  const submit = async (p: string) => {
    if (!p.trim()) { setMsg('Digite o caminho da pasta.'); return; }
    try {
      const info = await addFolder(p.trim());
      setText(false); setPath(''); setMsg('');
      if (!info.isRepo) setMsg('Esta pasta não é um repositório git.');
      else newSession(info.path);
    } catch (e) { setMsg((e as Error).message); }
  };
  const pick = async () => {
    setMsg('');
    try {
      const info = await pickFolder();
      if (info) { if (!info.isRepo) setMsg('Esta pasta não é um repositório git.'); else newSession(info.path); }
    } catch (e) {
      if (e instanceof ApiError && (e.status === 501 || e.status === 403)) { setText(true); setMsg(e.message); }
      else setMsg((e as Error).message);
    }
  };

  return (
    <>
      <button type="button" class="icon-btn" title="Adicionar projeto (escolher pasta)" aria-label="Adicionar projeto" onClick={pick}>
        <Icon name="plus" />
      </button>
      {text && (
        <div class="add-text">
          <input class="field mono" value={path} placeholder="Caminho da pasta do projeto" aria-label="Caminho da pasta do projeto"
            spellcheck={false} autoFocus onInput={(e) => setPath(e.currentTarget.value)}
            onKeyDown={(e) => { if (e.key === 'Enter') { e.preventDefault(); submit(path); } else if (e.key === 'Escape') setText(false); }} />
          <button type="button" class="btn btn-primary btn-sm" onClick={() => submit(path)}>OK</button>
        </div>
      )}
      {msg && <p class="side-msg" role="status">{msg}</p>}
    </>
  );
}

const USAGE_WARN_PERCENT = 75;

function windowName(w: ClaudeUsageWindow): string {
  if (w.kind === 'session') return `5 h${w.scope ? ` (${w.scope})` : ''}`;
  if (w.kind === 'week') return `semana${w.scope ? ` (${w.scope})` : ''}`;
  return w.resetsText || (w.kind === 'primary' ? 'principal' : 'secundária');
}

/** Whether there is anything to show: without Antigravity configured there are no windows and no error. */
export const hasUsage = (u: ClaudeUsageStatus | null) => !!u && (u.windows.length > 0 || !!u.error);

export function Usage({ name, u }: { name: string; u: ClaudeUsageStatus | null }) {
  if (!u || u.windows.length === 0) {
    return <div class="foot-line" title={u?.error ?? undefined}><span>Uso do {name}</span><span>{u ? 'indisponível' : 'verificando'}</span></div>;
  }
  return (
    <>
      {u.windows.map((w) => {
        const label = `${name} · ${windowName(w)}`;
        // For Codex `resetsText` is the window length, not a reset moment.
        const codex = w.kind === 'primary' || w.kind === 'secondary';
        const resets = w.resetsAt ? whenAhead(w.resetsAt) : codex ? null : w.resetsText;
        const pct = Math.min(100, Math.max(0, w.usedPercent));
        return (
          <div class="usage" key={`${w.kind}:${w.scope ?? ''}`} title={u.error ? `Última leitura ${whenLong(u.fetchedAt)}. ${u.error}` : undefined}>
            <div class="foot-line"><span>{label}</span><span class="mono">{Math.round(w.usedPercent)}%{u.error ? ' (antigo)' : ''}</span></div>
            <div class="bar" role="meter" aria-label={label} aria-valuemin={0} aria-valuemax={100} aria-valuenow={pct}>
              <div class={`bar-fill${pct >= 100 ? ' full' : pct >= USAGE_WARN_PERCENT ? ' warn' : ''}`} style={{ width: `${pct}%` }} />
            </div>
            {resets && <small>zera {resets}</small>}
          </div>
        );
      })}
    </>
  );
}

export function Sidebar() {
  const [editing, setEditing] = useState<string | null>(null);
  const b = budget.value;
  const spent = b?.moneySpentUsd ?? 0;
  const limit = b?.moneyLimitUsd ?? 0;
  const frac = limit > 0 ? Math.min(1, spent / limit) : 0;
  const h = health.value;

  return (
    <aside class={`side${sideOpen.value ? ' open' : ''}`} aria-label="Projetos e sessões">
      <div class="brand">
        <span class="brand-name">capataz</span>
        <span class="brand-tag">HARNESS</span>
      </div>

      <button type="button" class="new-btn" onClick={() => { newSession(); sideOpen.value = false; }}>
        <Icon name="plus" /> <span>Nova sessão</span> <kbd aria-hidden="true">Ctrl+K</kbd>
      </button>

      <div class="side-head">
        <span>Projetos</span>
        <AddProject />
      </div>

      <nav class="projects" aria-label="Projetos">
        {projectList.value.length === 0 && <p class="side-empty">Nenhum projeto ainda. Adicione uma pasta com o +.</p>}
        {projectList.value.map((p) => {
          const open = !collapsed.value[p.path];
          const active = activeProject.value === p.path;
          return (
            <div class="project" key={p.path}>
              <div class={`project-row${active ? ' active' : ''}`}>
                <button type="button" class="project-main" aria-expanded={open}
                  title={p.path}
                  onClick={() => { activeProject.value = p.path; ensureProject(p.path); toggle(p.path); }}>
                  <span class={`chev${open ? ' open' : ''}`}><Icon name="chevron" size={14} /></span>
                  <Icon name="folder" />
                  <span class="project-name">{p.name}</span>
                  <span class="count">{p.threads.length}</span>
                </button>
                <button type="button" class="icon-btn" title="Comandos de build e teste" aria-label={`Comandos de ${p.name}`}
                  onClick={() => { ensureProject(p.path); setEditing(editing === p.path ? null : p.path); }}><Icon name="gear" size={14} /></button>
                <button type="button" class="icon-btn" title="Nova sessão neste projeto" aria-label={`Nova sessão em ${p.name}`}
                  onClick={() => { activeProject.value = p.path; newSession(p.path); sideOpen.value = false; }}><Icon name="plus" size={14} /></button>
              </div>
              {editing === p.path && <CommandsEditor path={p.path} onDone={() => setEditing(null)} />}
              {open && p.threads.map((t) => <ThreadRow key={t.rootId} t={t} />)}
              {open && p.threads.length === 0 && <p class="thread-empty">Sem sessões.</p>}
            </div>
          );
        })}
      </nav>

      <div class="side-foot">
        <a class={`side-link${statsOpen.value ? ' sel' : ''}`} href={STATS_HASH} aria-current={statsOpen.value ? 'page' : undefined}
          onClick={() => (sideOpen.value = false)}>
          <Icon name="chart" /> <span>Estatísticas</span>
        </a>
        <Usage name="Claude" u={claudeUsage.value} />
        <Usage name="Codex" u={codexUsage.value} />
        {hasUsage(antigravityUsage.value) && <Usage name="Antigravity" u={antigravityUsage.value} />}
        <div class="foot-line">
          <span>Orçamento do mês</span>
          <span class="mono">{limit > 0 ? `${usd2(spent)} / ${dec2(limit)}` : `${usd2(spent)} · sem limite`}</span>
        </div>
        <div class="bar" aria-hidden="true"><div class={`bar-fill${frac >= 1 ? ' full' : frac >= 0.8 ? ' warn' : ''}`} style={{ width: `${Math.max(frac > 0 ? 1 : 0, frac * 100)}%` }} /></div>
        <div class="foot-line">
          <span><span class={`dot ${h === 'down' ? 't-bad' : h ? 't-ok' : 't-muted'}`} /> {h === 'down' ? 'servidor fora do ar' : h ? `servidor no ar · ${Math.round(h.workingSetBytes / 1048576)} MB` : 'verificando'}</span>
        </div>
      </div>
    </aside>
  );
}
