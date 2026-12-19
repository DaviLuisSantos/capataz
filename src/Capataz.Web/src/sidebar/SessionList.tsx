// The session list by state: "Sua vez", "Rodando", "Fixadas" and "Recentes".
import { groupSessions } from '../sessionList';
import { foldedGroups, toggleGroup } from '../shell';
import { attentionMap, jobsLoaded, liveSummary, threads } from '../store';
import type { Thread } from '../types';
import { Icon } from '../ui';
import { threadDisplayTitle, threadMetaMap, threadWorkspaceId, workspaces } from '../workspaces';
import { SessionRow, draggingThread, overWorkspace, threadDropTarget } from './SessionRow';

/** What the filter searches besides the prompts: title, folder and project name. */
function searchText(t: Thread): string {
  const wsId = threadWorkspaceId(t);
  const ws = wsId ? workspaces.value.find((w) => w.workspace.id === wsId)?.workspace.name : null;
  return [threadDisplayTitle(t), t.last.repoPath || '', ws || ''].join('\n');
}

function Section({ id, title, items, searching }: { id: string; title: string; items: Thread[]; searching: boolean }) {
  const open = searching || !foldedGroups.value[id];
  return (
    <section class={`sgroup g-${id}`} aria-label={title}>
      <button type="button" class="sgroup-head" aria-expanded={open} onClick={() => toggleGroup(id)}>
        <span class="sgroup-title">{title}</span>
        <span class={`chev sgroup-chev${open ? ' open' : ''}`}><Icon name="chevron" size={13} /></span>
        <span class="sgroup-count">{items.length}</span>
      </button>
      {open && items.map((t) => <SessionRow key={t.rootId} t={t} />)}
    </section>
  );
}

/** Where a dragged session can be dropped while the projects are not on screen. */
function DropTray() {
  if (!draggingThread.value) return null;
  const over = overWorkspace.value;
  return (
    <div class="sdrop" role="group" aria-label="Soltar em um projeto">
      <p>Soltar em</p>
      {workspaces.value.filter((ws) => !ws.workspace.archivedAt).map((ws) => (
        <div key={ws.workspace.id} class={`sdrop-target${over === ws.workspace.id ? ' drop' : ''}`} {...threadDropTarget(ws.workspace.id)}>
          <Icon name="folder" size={14} /> {ws.workspace.name}
        </div>
      ))}
      <div class={`sdrop-target${over === '' ? ' drop' : ''}`} {...threadDropTarget('')}>
        <Icon name="messageSquare" size={14} /> Sessões soltas
      </div>
    </div>
  );
}

export function SessionList({ words }: { words: string[] }) {
  const searching = words.length > 0;
  const groups = groupSessions(threads.value, threadMetaMap.value, attentionMap.value, {
    words, live: liveSummary, title: searchText,
  });
  // Archived sessions only come back through the filter, so they can be unarchived.
  const archived = searching
    ? threads.value.filter((t) => {
      if (!threadMetaMap.value[t.rootId]?.archived) return false;
      const hay = [searchText(t), ...t.jobs.map((j) => j.prompt)].join('\n').toLowerCase();
      return words.every((w) => hay.includes(w));
    })
    : [];
  return (
    <>
      <nav class="slist" aria-label="Sessões por estado">
        {groups.length === 0 && archived.length === 0 && (
          <p class="side-empty">{!jobsLoaded.value ? 'Carregando sessões…' : searching ? 'Nenhuma sessão encontrada.' : 'Nenhuma sessão ainda.'}</p>
        )}
        {groups.map((g) => (
          <Section key={g.id} id={g.id} title={g.title} items={g.items.map((e) => e.thread)} searching={searching} />
        ))}
        {archived.length > 0 && <Section id="archived" title="Arquivadas" items={archived} searching={searching} />}
      </nav>
      <DropTray />
    </>
  );
}
