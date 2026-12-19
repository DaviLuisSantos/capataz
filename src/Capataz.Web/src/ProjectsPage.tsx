// Page with every project: workspaces, folders with loose sessions and the archived ones (#/projetos).
import { useEffect, useState } from 'preact/hooks';
import { getJson } from './api';
import { yourTurn } from './attention';
import { baseName, plural, whenLong } from './fmt';
import { yourTurnText } from './labels';
import { SpinIcon } from './Rail';
import { groupSessions } from './sessionList';
import { attentionMap, liveSummary, newSession, openPicker, projectList, projectsOpen, threads } from './store';
import type { Thread, WorkspaceSummary } from './types';
import { Icon } from './ui';
import { openCreateWorkspaceModal, openWorkspaceHub, threadMetaMap, threadWorkspaceId, workspaces } from './workspaces';

const DAYS = 14;

/** Requests per day over the last two weeks, oldest first. */
function perDay(list: Thread[]): number[] {
  const today = new Date().setHours(0, 0, 0, 0);
  const days = new Array<number>(DAYS).fill(0);
  for (const t of list) {
    for (const j of t.jobs) {
      const ago = Math.round((today - new Date(j.createdAt).setHours(0, 0, 0, 0)) / 86_400_000);
      if (ago >= 0 && ago < DAYS) days[DAYS - 1 - ago]++;
    }
  }
  return days;
}

function Row({ name, path, list, onOpen }: { name: string; path: string | null | undefined; list: Thread[]; onOpen: () => void }) {
  const groups = groupSessions(list, threadMetaMap.value, attentionMap.value, { live: liveSummary });
  const count = (id: string) => groups.find((g) => g.id === id)?.items.length ?? 0;
  const turn = yourTurn(list, threadMetaMap.value, attentionMap.value).total;
  const running = count('running');
  const rest = count('pinned') + count('recent');
  const state = [
    turn > 0 ? yourTurnText(turn) : '',
    running > 0 ? `${running} rodando` : '',
    turn + running === 0 ? (rest > 0 ? plural(rest, 'sessão parada', 'sessões paradas') : 'sem sessões') : '',
  ].filter(Boolean).join(', ');
  const last = list.reduce((max, t) => (t.last.createdAt > max ? t.last.createdAt : max), '');
  const days = perDay(list);
  const max = Math.max(1, ...days);
  const total = list.reduce((n, t) => n + t.jobs.length, 0);

  return (
    <li>
      <button type="button" class="projects-row" onClick={onOpen}>
        <span class="projects-mark" aria-hidden="true">{name.slice(0, 2).toUpperCase()}</span>
        <span class="projects-cell">
          <span class="projects-name">{name}</span>
          <span class="projects-path">{path || 'sem repositório'}</span>
        </span>
        <span class="projects-cell">
          <span class="projects-state">
            {turn > 0 && <Icon name="move" size={13} />}
            {turn === 0 && running > 0 && <SpinIcon size={13} />}
            {state}
          </span>
          {last && <span class="projects-sub">Último pedido: {whenLong(last)}</span>}
        </span>
        <span class="projects-cell">
          <span class="projects-bars" aria-hidden="true">
            {days.map((n, i) => <i key={i} style={{ height: `${(n / max) * 100}%` }} />)}
          </span>
          <span class="projects-sub">{plural(total, 'pedido', 'pedidos')} em {plural(list.length, 'sessão', 'sessões')}</span>
        </span>
      </button>
    </li>
  );
}

export function ProjectsPage() {
  const [archived, setArchived] = useState<WorkspaceSummary[]>([]);

  // The shared list leaves the archived ones out, so they are read apart, again whenever it changes.
  const active = workspaces.value;
  useEffect(() => {
    let alive = true;
    getJson<WorkspaceSummary[]>('/workspaces?includeArchived=true')
      .then((list) => { if (alive) setArchived((list ?? []).filter((w) => w.workspace.archivedAt)); })
      .catch(() => { /* keep what was read before */ });
    return () => { alive = false; };
  }, [active]);

  const ofWorkspace = (id: string) => threads.value.filter((t) => threadWorkspaceId(t) === id);
  const loose = projectList.value
    .map((p) => ({ ...p, threads: p.threads.filter((t) => !threadWorkspaceId(t)) }))
    .filter((p) => p.threads.length > 0);
  const open = (id: string) => {
    projectsOpen.value = false;
    openWorkspaceHub(id);
  };
  const row = ({ workspace: w }: WorkspaceSummary) => (
    <Row key={w.id} name={w.name} path={w.repoPath} list={ofWorkspace(w.id)} onOpen={() => open(w.id)} />
  );
  const current = active.filter((w) => !w.workspace.archivedAt);

  return (
    <div class="projects">
      <div class="projects-inner">
        <header class="projects-head">
          <h1>Projetos</h1>
          <div class="projects-actions">
            <button type="button" class="btn" onClick={() => openPicker(newSession)}>Adicionar pasta</button>
            <button type="button" class="btn" onClick={openCreateWorkspaceModal}>Novo projeto</button>
          </div>
        </header>
        <section>
          <h2>Projetos</h2>
          <p>Um nome para um trabalho, com instruções, arquivos e memória próprios.</p>
          {current.length > 0
            ? <ul class="projects-list">{current.map(row)}</ul>
            : <p class="projects-note">Nenhum projeto ainda.</p>}
        </section>
        {loose.length > 0 && (
          <section>
            <h2>Sessões soltas</h2>
            <p>Pastas com sessões, sem projeto em volta.</p>
            <ul class="projects-list">
              {loose.map((p) => (
                <Row key={p.path} name={baseName(p.path)} path={p.path} list={p.threads} onOpen={() => newSession(p.path)} />
              ))}
            </ul>
          </section>
        )}
        {archived.length > 0 && (
          <details>
            <summary>Arquivados ({archived.length})</summary>
            <ul class="projects-list">{archived.map(row)}</ul>
          </details>
        )}
        <p class="projects-note">As barras mostram os pedidos por dia nas últimas duas semanas.</p>
      </div>
    </div>
  );
}
