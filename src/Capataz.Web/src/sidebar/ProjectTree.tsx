// The session list by project: workspaces, then loose sessions by folder and by group, with the project commands.
import type { ComponentChildren } from 'preact';
import { signal } from '@preact/signals';
import { useState } from 'preact/hooks';
import { norm } from '../fmt';
import { t as tr } from '../i18n';
import { sideOpen } from '../Sidebar';
import {
  activeProject, closeProjectPanel, createGroup, deleteGroup, dialog, ensureProject, groupOf, groups, moveToGroup,
  newSession, openPicker, projectInfo, projectList, projectPanel, renameGroup, saveCommands, threads,
  toggleProjectPanel, type ProjectEntry,
} from '../store';
import type { Thread, WorkspaceSummary } from '../types';
import { Icon } from '../ui';
import {
  filterWorkspacesAndSessions, isPaused, openCreateWorkspaceModal, openWorkspaceHub, threadMetaMap, workspaces,
} from '../workspaces';
import { SessionRow, overWorkspace, threadDropTarget } from './SessionRow';

function readCollapsed(): Record<string, boolean> {
  try {
    const value: unknown = JSON.parse(localStorage.getItem('capataz.collapsed') || '{}');
    return value && typeof value === 'object' ? value as Record<string, boolean> : {};
  } catch {
    return {};
  }
}

const collapsed = signal<Record<string, boolean>>(readCollapsed());
/** Flips the stored collapsed flag for `path`. When the effective open state is known (projects, whose default depends on their threads), pass it: the new collapsed flag is the previous open state. */
const toggle = (path: string, currentOpen?: boolean) => {
  collapsed.value = { ...collapsed.value, [path]: currentOpen ?? !collapsed.value[path] };
  try { localStorage.setItem('capataz.collapsed', JSON.stringify(collapsed.value)); } catch { /* ignore */ }
};

/** Path of the project being dragged to another group. */
const dragging = signal<string | null>(null);
/** Drop target under the pointer: a group name, or '' for "no group". */
const over = signal<string | null>(null);
const endDrag = () => { dragging.value = null; over.value = null; };
const groupKey = (name: string) => 'group:' + name;

const dropTarget = (name: string) => ({
  onDragOver: (e: DragEvent) => { if (dragging.value) { e.preventDefault(); over.value = name; } },
  onDragLeave: (e: DragEvent) => {
    if (over.value === name && !(e.currentTarget as Node).contains(e.relatedTarget as Node | null)) over.value = null;
  },
  onDrop: (e: DragEvent) => {
    const path = dragging.value;
    if (!path) return;
    e.preventDefault();
    endDrag();
    moveToGroup(path, name || null).catch(() => { /* announced by the store */ });
  },
});

function CommandsEditor({ path, onDone }: { path: string; onDone: () => void }) {
  const info = projectInfo(path);
  const [test, setTest] = useState(info?.testCommand ?? '');
  const [build, setBuild] = useState(info?.buildCommand ?? '');
  const [autoMerge, setAutoMerge] = useState(info?.autoMerge ?? false);
  const [err, setErr] = useState('');
  const save = async () => {
    try { await saveCommands(path, test, build, autoMerge); onDone(); } catch (e) { setErr((e as Error).message); }
  };
  const onKey = (e: KeyboardEvent) => {
    if (e.key === 'Enter') { e.preventDefault(); save(); }
    else if (e.key === 'Escape') { e.preventDefault(); onDone(); }
  };
  return (
    <div class="cmd-editor">
      <input class="field mono" value={build} placeholder={tr('shell.projectTree.buildPlaceholder')} aria-label={tr('shell.projectTree.build')}
        spellcheck={false} onInput={(e) => setBuild(e.currentTarget.value)} onKeyDown={onKey} />
      <input class="field mono" value={test} placeholder={tr('shell.projectTree.testPlaceholder')} aria-label={tr('shell.projectTree.test')}
        spellcheck={false} onInput={(e) => setTest(e.currentTarget.value)} onKeyDown={onKey} />
      <label class="card-meta" title={tr('shell.projectTree.autoMergeHint')}>
        <input type="checkbox" checked={autoMerge} onChange={(e) => setAutoMerge(e.currentTarget.checked)} /> {tr('shell.projectTree.autoMerge')}
      </label>
      {err && <p class="field-err" role="alert">{err}</p>}
      <div class="row-btns">
        <button type="button" class="btn btn-primary btn-sm" onClick={save}>{tr('shell.shared.save')}</button>
        <button type="button" class="btn btn-sm" onClick={onDone}>{tr('shell.shared.cancel')}</button>
      </div>
    </div>
  );
}

/** One-line input for a group's name: Enter saves, Esc cancels. */
function NameForm({ initial = '', label, onSave, onDone }: {
  initial?: string; label: string; onSave: (name: string) => Promise<void>; onDone: () => void;
}) {
  const [name, setName] = useState(initial);
  const [err, setErr] = useState('');
  const save = async () => {
    try { await onSave(name); onDone(); } catch (e) { setErr((e as Error).message); }
  };
  return (
    <form class="name-form" onSubmit={(e) => { e.preventDefault(); save(); }}>
      <input class="field" value={name} placeholder={label} aria-label={label} maxLength={60} autoFocus
        onInput={(e) => setName(e.currentTarget.value)}
        onKeyDown={(e) => { if (e.key === 'Escape') { e.preventDefault(); onDone(); } }} />
      <button type="submit" class="btn btn-primary btn-sm">{tr('shell.shared.save')}</button>
      {err && <p class="field-err" role="alert">{err}</p>}
    </form>
  );
}

/** The same move as dragging, for keyboard and touch. */
function GroupChooser({ path, onDone }: { path: string; onDone: () => void }) {
  const current = groupOf(path);
  const [err, setErr] = useState('');
  const move = async (name: string | null) => {
    try { await moveToGroup(path, name); onDone(); } catch (e) { setErr((e as Error).message); }
  };
  return (
    <div class="group-chooser" onKeyDown={(e) => { if (e.key === 'Escape') { e.preventDefault(); onDone(); } }}>
      {groups.value!.map((g) => (
        <button type="button" class="btn btn-sm" key={g.name} aria-pressed={g.name === current}
          onClick={() => move(g.name)}>{g.name}</button>
      ))}
      {current && <button type="button" class="btn btn-sm" onClick={() => move(null)}>{tr('shell.projectTree.noGroup')}</button>}
      <NameForm label={tr('shell.projectTree.newGroup')} onDone={onDone}
        onSave={async (name) => { if (!name.trim()) throw new Error(tr('shell.shared.nameGroup')); await moveToGroup(path, name); }} />
      {err && <p class="field-err" role="alert">{err}</p>}
    </div>
  );
}

function WorkspaceItem({ ws, searching }: { ws: WorkspaceSummary; searching: boolean }) {
  const id = ws.workspace.id;
  const savedCollapsed = collapsed.value[id];
  const open = searching || !(savedCollapsed ?? !(ws.activeThreads > 0));

  const sessions = Object.entries(threadMetaMap.value)
    .filter(([, meta]) => meta.workspaceId === id && (!meta.archived || searching))
    .map(([rootId, meta]) => {
      const thread = threads.value.find((t) => t.rootId === rootId);
      return thread ? { thread, meta } : null;
    })
    .filter((x): x is { thread: Thread; meta: NonNullable<(typeof threadMetaMap.value)[string]> } => x !== null)
    .sort((a, b) => {
      if (a.meta.pinned !== b.meta.pinned) return b.meta.pinned ? 1 : -1;
      return new Date(b.meta.updatedAt).getTime() - new Date(a.meta.updatedAt).getTime();
    });

  return (
    <div class={`ptree-ws${overWorkspace.value === id ? ' drop' : ''}`} {...threadDropTarget(id)}>
      <div class="ptree-row">
        <button type="button" class="ptree-chev" aria-expanded={open}
          title={open ? tr('shell.projectTree.collapse') : tr('shell.projectTree.expand')}
          aria-label={tr(open ? 'shell.projectTree.collapseNamed' : 'shell.projectTree.expandNamed', { name: ws.workspace.name })}
          onClick={() => toggle(id, open)}>
          <span class={`chev${open ? ' open' : ''}`}><Icon name="chevron" size={14} /></span>
        </button>
        <button type="button" class="ptree-main" title={ws.workspace.name}
          onClick={() => { openWorkspaceHub(id); sideOpen.value = false; }}>
          <Icon name="folder" size={15} />
          <span class="ptree-name">{ws.workspace.name}</span>
          {isPaused(ws.workspace) && <span class="ptree-pill">{tr('shell.projectTree.paused')}</span>}
          {ws.workspace.memoryMode === 'project_only' && <span class="ptree-pill">{tr('shell.projectTree.isolated')}</span>}
          <span class="count">{ws.activeThreads}</span>
        </button>
        <span class="side-actions">
          <button type="button" class="icon-btn" title={tr('shell.projectTree.newHere')} aria-label={tr('shell.projectTree.newIn', { name: ws.workspace.name })}
            onClick={() => {
              activeProject.value = ws.workspace.repoPath ?? '';
              newSession(ws.workspace.repoPath ?? undefined, { workspaceId: id });
              openWorkspaceHub(null);
              sideOpen.value = false;
            }}>
            <Icon name="plus" size={14} />
          </button>
        </span>
      </div>
      {open && (
        <div class="ptree-body">
          {sessions.length === 0
            ? <p class="ptree-empty">{tr('shell.projectTree.noSessions')}</p>
            : sessions.map(({ thread }) => <SessionRow key={thread.rootId} t={thread} />)}
        </div>
      )}
    </div>
  );
}

function ProjectItem({ p, searching }: { p: ProjectEntry; searching: boolean }) {
  const savedCollapsed = collapsed.value[p.path];
  const active = activeProject.value === p.path;
  const open = searching || !(savedCollapsed ?? (p.threads.length > 0 || active));
  const panel = projectPanel.value;
  const shown = panel?.path === p.path ? panel.kind : null;
  const flip = (kind: 'commands' | 'group') => toggleProjectPanel(p.path, kind);
  return (
    <div class="ptree-project">
      <div class={`ptree-row${active ? ' active' : ''}`} draggable={!!groups.value} onDragEnd={endDrag}
        onDragStart={(e) => {
          e.dataTransfer?.setData('text/plain', p.path);
          setTimeout(() => { dragging.value = p.path; }, 0);
        }}>
        <button type="button" class="ptree-main" aria-expanded={open} title={p.path}
          onClick={() => { activeProject.value = p.path; ensureProject(p.path); toggle(p.path, open); }}>
          <span class={`chev${open ? ' open' : ''}`}><Icon name="chevron" size={14} /></span>
          <Icon name="folder" size={15} />
          <span class="ptree-name">{p.name}</span>
          <span class="count">{p.threads.length}</span>
        </button>
        <span class="side-actions">
          {groups.value && (
            <button type="button" class="icon-btn" title={tr('shell.projectTree.moveToGroup')} aria-label={tr('shell.projectTree.moveNamed', { name: p.name })}
              aria-expanded={shown === 'group'} onClick={() => flip('group')}><Icon name="move" size={14} /></button>
          )}
          <button type="button" class="icon-btn" title={tr('shell.projectTree.commandsTitle')} aria-label={tr('shell.projectTree.commandsOf', { name: p.name })}
            aria-expanded={shown === 'commands'}
            onClick={() => { ensureProject(p.path); flip('commands'); }}><Icon name="gear" size={14} /></button>
          <button type="button" class="icon-btn" title={tr('shell.projectTree.newHere')} aria-label={tr('shell.projectTree.newIn', { name: p.name })}
            onClick={() => { activeProject.value = p.path; newSession(p.path); sideOpen.value = false; }}><Icon name="plus" size={14} /></button>
        </span>
      </div>
      {shown === 'commands' && <CommandsEditor path={p.path} onDone={() => closeProjectPanel()} />}
      {shown === 'group' && groups.value && <GroupChooser path={p.path} onDone={() => closeProjectPanel()} />}
      {open && (
        <div class="ptree-body">
          {p.threads.map((t) => <SessionRow key={t.rootId} t={t} />)}
          {p.threads.length === 0 && <p class="ptree-empty">{tr('shell.projectTree.noSessions')}</p>}
        </div>
      )}
    </div>
  );
}

function GroupSection({ name, items, searching }: { name: string; items: ProjectEntry[]; searching: boolean }) {
  const [renaming, setRenaming] = useState(false);
  const open = searching || !collapsed.value[groupKey(name)] || items.some((p) => projectPanel.value?.path === p.path);
  const remove = () => deleteGroup(name).catch(() => { /* announced by the store */ });
  const rename = async (to: string) => {
    const wasClosed = !open;
    await renameGroup(name, to);
    if (wasClosed && to.trim() !== name) toggle(groupKey(to.trim()));
  };
  return (
    <section class={`ptree-group${over.value === name ? ' drop' : ''}`} aria-label={tr('shell.projectTree.group', { name })} {...dropTarget(name)}>
      {renaming ? (
        <NameForm initial={name} label={tr('shell.projectTree.groupName')} onSave={rename} onDone={() => setRenaming(false)} />
      ) : (
        <div class="ptree-row">
          <button type="button" class="ptree-main ptree-group-main" aria-expanded={open} onClick={() => toggle(groupKey(name))}>
            <span class={`chev${open ? ' open' : ''}`}><Icon name="chevron" size={14} /></span>
            <span class="ptree-name">{name}</span>
            <span class="count">{items.length}</span>
          </button>
          <span class="side-actions">
            <button type="button" class="icon-btn" title={tr('shell.projectTree.renameGroup')} aria-label={tr('shell.projectTree.renameNamed', { name })}
              onClick={() => setRenaming(true)}><Icon name="pencil" size={14} /></button>
            <button type="button" class="icon-btn" title={tr('shell.projectTree.deleteGroup')} aria-label={tr('shell.projectTree.deleteNamed', { name })}
              onClick={() => {
                if (!items.length) remove();
                else dialog.value = { text: tr('shell.projectTree.deleteConfirm', { name }), okLabel: tr('shell.projectTree.deleteGroup'), danger: true, onOk: remove };
              }}><Icon name="close" size={14} /></button>
          </span>
        </div>
      )}
      {open && (
        <div class="ptree-group-body">
          {items.map((p) => <ProjectItem key={p.path} p={p} searching={searching} />)}
          {items.length === 0 && <p class="side-empty">{tr('shell.projectTree.dragHere')}</p>}
        </div>
      )}
    </section>
  );
}

export function ProjectTree({ words, children }: { words: string[]; children?: ComponentChildren }) {
  const [adding, setAdding] = useState(false);
  const searching = words.length > 0;

  // Sessions of a workspace are listed under it, and archived ones only come back through the filter.
  const list = projectList.value
    .map((p) => {
      let ts = p.threads.filter((t) => {
        const meta = threadMetaMap.value[t.rootId];
        return !meta?.workspaceId && (!meta?.archived || searching);
      });
      if (!searching) return { ...p, threads: ts };
      const nameHit = words.every((w) => p.name.toLowerCase().includes(w) || p.path.toLowerCase().includes(w));
      if (!nameHit) {
        ts = ts.filter((t) => words.every((w) => (threadMetaMap.value[t.rootId]?.title ?? '').toLowerCase().includes(w)
          || t.jobs.some((j) => j.prompt.toLowerCase().includes(w))));
      }
      return nameHit || ts.length > 0 ? { ...p, threads: ts } : null;
    })
    .filter((p): p is ProjectEntry => p !== null);

  const sections = (groups.value ?? []).map((g) => {
    const keys = new Set(g.projects.map(norm));
    return { name: g.name, items: list.filter((p) => keys.has(norm(p.path))) };
  }).filter((s) => !searching || s.items.length > 0);
  const grouped = new Set(sections.flatMap((s) => s.items.map((p) => norm(p.path))));
  const loose = list.filter((p) => !grouped.has(norm(p.path)));
  const draggingGrouped = !!dragging.value && !!groupOf(dragging.value);

  const active = workspaces.value.filter((ws) => !ws.workspace.archivedAt);
  const summaries = searching ? filterWorkspacesAndSessions(active, threads.value, threadMetaMap.value, words) : active;

  return (
    <nav class="slist ptree" aria-label={tr('shell.projectTree.label')}>
      <div class="ptree-head">
        <span>{tr('shell.shared.projects')}</span>
        <button type="button" class="icon-btn" title={tr('shell.projectTree.newProject')} aria-label={tr('shell.projectTree.newProject')}
          onClick={() => { openCreateWorkspaceModal(); sideOpen.value = false; }}>
          <Icon name="plus" />
        </button>
      </div>
      {summaries.length === 0 && (
        <p class="side-empty">{searching ? tr('shell.projectTree.noProjectFound') : tr('shell.projectTree.noProjects')}</p>
      )}
      {summaries.map((ws) => <WorkspaceItem key={ws.workspace.id} ws={ws} searching={searching} />)}

      <div class={`ptree-head${overWorkspace.value === '' ? ' drop' : ''}`} {...threadDropTarget('')}>
        <span>{tr('shell.shared.looseSessions')}</span>
        <span class="ptree-head-actions">
          {groups.value && (
            <button type="button" class="icon-btn" title={tr('shell.projectTree.newGroup')} aria-label={tr('shell.projectTree.newGroup')} aria-expanded={adding}
              onClick={() => setAdding(!adding)}><Icon name="folderPlus" /></button>
          )}
          <button type="button" class="icon-btn" title={tr('shell.projectTree.addFolder')} aria-label={tr('shell.projectTree.addFolder')}
            onClick={() => { sideOpen.value = false; openPicker(newSession); }}><Icon name="plus" /></button>
        </span>
      </div>
      {adding && <NameForm label={tr('shell.projectTree.groupName')} onSave={createGroup} onDone={() => setAdding(false)} />}
      {loose.length === 0 && sections.length === 0 && (
        <p class="side-empty">{searching ? tr('shell.projectTree.noFolderFound') : tr('shell.projectTree.noFolders')}</p>
      )}
      {sections.map((s) => <GroupSection key={s.name} name={s.name} items={s.items} searching={searching} />)}
      <div class={`ptree-ungrouped${over.value === '' ? ' drop' : ''}`} {...dropTarget('')}>
        {loose.map((p) => <ProjectItem key={p.path} p={p} searching={searching} />)}
        {draggingGrouped && <p class="drop-hint">{tr('shell.projectTree.dropUngroup')}</p>}
      </div>
      {children}
    </nav>
  );
}
