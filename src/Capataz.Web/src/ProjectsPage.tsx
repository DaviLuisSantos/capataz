// Page with every project: workspaces, folders with loose sessions and the archived ones (#/projetos).
import { useEffect, useState } from 'preact/hooks';
import { getJson } from './api';
import { yourTurn } from './attention';
import { baseName, whenLong } from './fmt';
import { t, tn } from './i18n';
import { yourTurnText } from './labels';
import { SpinIcon } from './Rail';
import { groupSessions } from './sessionList';
import { attentionMap, liveSummary, newSession, openPicker, projectList, projectsOpen, threads } from './store';
import type { Thread, WorkspaceSummary } from './types';
import { Icon } from './ui';
import { isPaused, openCreateWorkspaceModal, openWorkspaceHub, threadMetaMap, threadWorkspaceId, workspaces } from './workspaces';

const DAYS = 14;

/** Requests per day over the last two weeks, oldest first. */
function perDay(list: Thread[]): number[] {
  const today = new Date().setHours(0, 0, 0, 0);
  const days = new Array<number>(DAYS).fill(0);
  for (const thread of list) {
    for (const j of thread.jobs) {
      const ago = Math.round((today - new Date(j.createdAt).setHours(0, 0, 0, 0)) / 86_400_000);
      if (ago >= 0 && ago < DAYS) days[DAYS - 1 - ago]++;
    }
  }
  return days;
}

function Row({ name, path, list, paused, onOpen }: {
  name: string; path: string | null | undefined; list: Thread[]; paused?: boolean; onOpen: () => void;
}) {
  const groups = groupSessions(list, threadMetaMap.value, attentionMap.value, { live: liveSummary });
  const count = (id: string) => groups.find((g) => g.id === id)?.items.length ?? 0;
  const turn = yourTurn(list, threadMetaMap.value, attentionMap.value).total;
  const running = count('running');
  const rest = count('pinned') + count('recent');
  const state = [
    paused ? t('boards.projects.paused') : '',
    turn > 0 ? yourTurnText(turn) : '',
    running > 0 ? t('boards.projects.running', { n: running }) : '',
    turn + running === 0 ? (rest > 0 ? tn('boards.projects.idle', rest) : t('boards.projects.noSessions')) : '',
  ].filter(Boolean).join(', ');
  const last = list.reduce((max, thread) => (thread.last.createdAt > max ? thread.last.createdAt : max), '');
  const days = perDay(list);
  const max = Math.max(1, ...days);
  const total = list.reduce((n, thread) => n + thread.jobs.length, 0);

  return (
    <li>
      <button type="button" class="projects-row" onClick={onOpen}>
        <span class="projects-mark" aria-hidden="true">{name.slice(0, 2).toUpperCase()}</span>
        <span class="projects-cell">
          <span class="projects-name">{name}</span>
          <span class="projects-path">{path || t('boards.projects.noRepo')}</span>
        </span>
        <span class="projects-cell">
          <span class="projects-state">
            {turn > 0 && <Icon name="move" size={13} />}
            {turn === 0 && running > 0 && <SpinIcon size={13} />}
            {state}
          </span>
          {last && <span class="projects-sub">{t('boards.projects.lastRequest', { when: whenLong(last) })}</span>}
        </span>
        <span class="projects-cell">
          <span class="projects-bars" aria-hidden="true">
            {days.map((n, i) => <i key={i} style={{ height: `${(n / max) * 100}%` }} />)}
          </span>
          <span class="projects-sub">
            {t('boards.projects.totals', { requests: tn('boards.projects.requests', total), sessions: tn('boards.projects.sessions', list.length) })}
          </span>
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

  const ofWorkspace = (id: string) => threads.value.filter((thread) => threadWorkspaceId(thread) === id);
  const loose = projectList.value
    .map((p) => ({ ...p, threads: p.threads.filter((thread) => !threadWorkspaceId(thread)) }))
    .filter((p) => p.threads.length > 0);
  const open = (id: string) => {
    projectsOpen.value = false;
    openWorkspaceHub(id);
  };
  const row = ({ workspace: w }: WorkspaceSummary) => (
    <Row key={w.id} name={w.name} path={w.repoPath} list={ofWorkspace(w.id)} paused={isPaused(w)} onOpen={() => open(w.id)} />
  );
  const current = active.filter((w) => !w.workspace.archivedAt);

  return (
    <div class="projects">
      <div class="projects-inner">
        <header class="projects-head">
          <div>
            <h1>{t('boards.projects.title')}</h1>
            <p>{t('boards.projects.intro')}</p>
          </div>
          <div class="projects-actions">
            <button type="button" class="btn" onClick={() => openPicker(newSession)}>{t('boards.projects.addFolder')}</button>
            <button type="button" class="btn btn-primary" onClick={openCreateWorkspaceModal}>{t('boards.projects.newProject')}</button>
          </div>
        </header>
        <section aria-label={t('boards.projects.title')}>
          {current.length > 0
            ? <ul class="projects-list">{current.map(row)}</ul>
            : (
              <div class="projects-empty">
                <Icon name="folder" size={22} />
                <strong>{t('boards.projects.none')}</strong>
                <p>{t('boards.projects.noneHint')}</p>
              </div>
            )}
        </section>
        {loose.length > 0 && (
          <section>
            <h2>{t('boards.projects.loose')}</h2>
            <p>{t('boards.projects.looseIntro')}</p>
            <ul class="projects-list">
              {loose.map((p) => (
                <Row key={p.path} name={baseName(p.path)} path={p.path} list={p.threads} onOpen={() => newSession(p.path)} />
              ))}
            </ul>
          </section>
        )}
        {archived.length > 0 && (
          <details>
            <summary>{t('boards.projects.archived', { n: archived.length })}</summary>
            <ul class="projects-list">{archived.map(row)}</ul>
          </details>
        )}
        {current.length + loose.length + archived.length > 0 && <p class="projects-note">{t('boards.projects.barsNote')}</p>}
      </div>
    </div>
  );
}
