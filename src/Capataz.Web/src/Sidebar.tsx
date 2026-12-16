import { signal } from '@preact/signals';
import { useState } from 'preact/hooks';
import { statusOf } from './derive';
import { baseName, clip, norm, whenShort } from './fmt';
import { QuotaRings } from './Quotas';
import {
  BOARD_HASH, MAX_PANES, SETTINGS_HASH, STATS_HASH, settingsOpen, activeProject, addToGrid, attentionMap, attentionThreads, boardOpen,
  closeProjectPanel, createGroup, deleteGroup, dialog, ensureProject, escalatedFrom, focused, groupOf, groups, health, isMerged,
  liveSummary, moveToGroup, newSession, notifyEnabled, openPicker, openSession, paletteOpen, panes, projectInfo,
  projectList, projectPanel, renameGroup, saveCommands, statsOpen, themeIsLight, toggleLightDark, toggleNotify, toggleProjectPanel, unread, type ProjectEntry,
  threads,
} from './store';
import {
  threadMetaMap,
  threadDisplayTitle,
  patchThreadMeta,
  splitThread,
  workspaces,
  openWorkspaceHub,
  openCreateWorkspaceModal,
  filterWorkspacesAndSessions,
} from './workspaces';
import type { AttentionKind, HealthInfo, Thread, ThreadMetadata, WorkspaceSummary } from './types';
import { Dot, Icon } from './ui';

const GB = 1073741824;
const MB = 1048576;

function fmtRam(bytes: number): string {
  if (bytes >= GB) return `${(bytes / GB).toFixed(1).replace('.', ',')} GB`;
  return `${Math.round(bytes / MB)} MB`;
}

function healthLabel(h: HealthInfo | 'down' | null): string {
  if (h === 'down') return 'servidor fora do ar';
  if (!h) return 'verificando';
  const parts = [`servidor ${fmtRam(h.workingSetBytes)}`];
  const workerCount = h.workers?.length ?? 0;
  if (workerCount > 0 || (h.workersBytes ?? 0) > 0) {
    parts.push(`workers ${fmtRam(h.workersBytes ?? 0)} (${workerCount})`);
  }
  if (h.systemTotalBytes && h.systemAvailableBytes != null) {
    const usedGb = ((h.systemTotalBytes - h.systemAvailableBytes) / GB).toFixed(1).replace('.', ',');
    const totalGb = Math.round(h.systemTotalBytes / GB);
    parts.push(`sistema ${usedGb}/${totalGb} GB`);
  }
  return parts.join(' · ');
}

function healthTooltip(h: HealthInfo | 'down' | null): string | undefined {
  if (!h || h === 'down') return undefined;
  const lines = [`Servidor: ${fmtRam(h.workingSetBytes)}`];
  if (h.workersBytes != null) lines.push(`Workers: ${fmtRam(h.workersBytes)}`);
  if (h.totalBytes != null) lines.push(`Total processo: ${fmtRam(h.totalBytes)}`);
  if (h.systemTotalBytes && h.systemAvailableBytes != null) {
    lines.push(`Sistema: ${fmtRam(h.systemTotalBytes - h.systemAvailableBytes)} / ${fmtRam(h.systemTotalBytes)} (${fmtRam(h.systemAvailableBytes)} livre)`);
  }
  if (h.workers && h.workers.length > 0) {
    lines.push('---');
    for (const w of h.workers) lines.push(`${w.name} (pid ${w.pid}): ${fmtRam(w.bytes)}`);
  }
  return lines.join('\n');
}

const collapsed = signal<Record<string, boolean>>(JSON.parse(localStorage.getItem('capataz.collapsed') || '{}'));
/** Flips the stored collapsed flag for `path`. When the effective open state is known (projects, whose default depends on their threads), pass it: the new collapsed flag is the previous open state. */
const toggle = (path: string, currentOpen?: boolean) => {
  collapsed.value = { ...collapsed.value, [path]: currentOpen ?? !collapsed.value[path] };
  try { localStorage.setItem('capataz.collapsed', JSON.stringify(collapsed.value)); } catch { /* ignore */ }
};

export const sideOpen = signal(false);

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

// Workspace drag-and-drop state
const draggingThread = signal<string | null>(null); // rootJobId
const overWorkspace = signal<string | null>(null); // workspaceId
const hoverTimer = signal<number | null>(null);
const endThreadDrag = () => {
  draggingThread.value = null;
  overWorkspace.value = null;
  if (hoverTimer.value) { clearTimeout(hoverTimer.value); hoverTimer.value = null; }
};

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
      <input class="field mono" value={build} placeholder="Comando de build (opcional)" aria-label="Comando de build"
        spellcheck={false} onInput={(e) => setBuild(e.currentTarget.value)} onKeyDown={onKey} />
      <input class="field mono" value={test} placeholder="Comando de testes (vazio = sem testes)" aria-label="Comando de testes"
        spellcheck={false} onInput={(e) => setTest(e.currentTarget.value)} onKeyDown={onKey} />
      <label class="card-meta" title="Só quando os testes passam e a entrega está completa">
        <input type="checkbox" checked={autoMerge} onChange={(e) => setAutoMerge(e.currentTarget.checked)} /> Merge automático
      </label>
      {err && <p class="field-err" role="alert">{err}</p>}
      <div class="row-btns">
        <button type="button" class="btn btn-primary btn-sm" onClick={save}>Salvar</button>
        <button type="button" class="btn btn-sm" onClick={onDone}>Cancelar</button>
      </div>
    </div>
  );
}

function AddProject() {
  return (
    <button type="button" class="icon-btn" title="Adicionar projeto" aria-label="Adicionar projeto"
      onClick={() => { sideOpen.value = false; openPicker(newSession); }}>
      <Icon name="plus" />
    </button>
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
      <button type="submit" class="btn btn-primary btn-sm">Salvar</button>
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
      {current && <button type="button" class="btn btn-sm" onClick={() => move(null)}>Sem grupo</button>}
      <NameForm label="Novo grupo" onDone={onDone}
        onSave={async (name) => { if (!name.trim()) throw new Error('Dê um nome ao grupo.'); await moveToGroup(path, name); }} />
      {err && <p class="field-err" role="alert">{err}</p>}
    </div>
  );
}

// ---- Workspace (Project) section components ----

// Thread row with drag-and-drop and context menu
function ThreadRow({ t, meta }: { t: Thread; meta: ThreadMetadata }) {
  const last = liveSummary(t.last);
  const st = statusOf(last, !!escalatedFrom.value[last.id]);
  const screenOpen = statsOpen.value || boardOpen.value || settingsOpen.value;
  const visible = panes.value.includes(t.rootId);
  const sel = !screenOpen && focused.value === t.rootId;
  const canAdd = !visible && panes.value.length < MAX_PANES;
  const att = attentionMap.value[t.rootId];
  const unreadTone = unread.value[t.rootId];
  const merged = isMerged(last.id);
  const isPinned = meta.pinned;
  const isArchived = meta.archived;
  const movedFrom = meta.movedFromWorkspaceId;
  const [menuOpen, setMenuOpen] = useState(false);
  const [renaming, setRenaming] = useState(false);
  const [renameValue, setRenameValue] = useState(meta.title ?? '');

  const threadDragHandlers = {
    onDragStart: (e: DragEvent) => {
      e.dataTransfer?.setData('text/plain', t.rootId);
      draggingThread.value = t.rootId;
      e.dataTransfer!.effectAllowed = 'move';
    },
    onDragEnd: endThreadDrag,
  };

  const handleRename = async () => {
    if (!renameValue.trim()) return;
    await patchThreadMeta(t.rootId, { title: renameValue.trim() });
    setRenaming(false);
  };

  const handlePin = async () => {
    await patchThreadMeta(t.rootId, { pinned: !isPinned });
  };

  const handleArchive = async () => {
    await patchThreadMeta(t.rootId, { archived: !isArchived });
  };

  const handleRemoveFromProject = async () => {
    await patchThreadMeta(t.rootId, { clearWorkspace: true });
  };

  const handleSplit = async () => {
    const seed = await splitThread(t.rootId);
    if (seed) {
      newSession(seed.repoPath ?? undefined, {
        workspaceId: seed.workspaceId ?? undefined,
        baseRef: seed.suggestedBaseRef ?? undefined,
        initialPrompt: seed.summaryCheckpoint || undefined,
      });
    }
  };

  const handleMoveToWorkspace = async (workspaceId: string | null) => {
    if (workspaceId) {
      await patchThreadMeta(t.rootId, { workspaceId });
    } else {
      await patchThreadMeta(t.rootId, { clearWorkspace: true });
    }
    setMenuOpen(false);
  };

  const title = threadDisplayTitle(t);

  return (
    <div class={`thread-row${visible ? ' vis' : ''}${sel ? ' sel' : ''}${unreadTone ? ' unread' : ''}${isPinned ? ' pinned' : ''}${isArchived ? ' archived' : ''}`}
         draggable={true} {...threadDragHandlers}
         onDragOver={(e) => { e.preventDefault(); e.dataTransfer!.dropEffect = 'move'; }}
         onDragEnter={(e) => { e.preventDefault(); }}
         onDragLeave={(e) => { e.preventDefault(); }}
    >
      <button
        type="button"
        class="thread"
        title={`${t.jobs[0].prompt}\n${st.text}`}
        aria-current={sel ? 'true' : undefined}
        onClick={(e) => { openSession(t.rootId, e.shiftKey || e.ctrlKey || e.metaKey); sideOpen.value = false; }}
      >
        <Dot tone={unreadTone ?? st.tone} />
        <span class="thread-text">{title}</span>
        {movedFrom && <span class="hub-moved-from" title={`Movida de ${movedFrom}`}>← {movedFrom.slice(0, 8)}</span>}
        {att === 'ready_merge' && <span class="t-badge ok">merge</span>}
        {att === 'needs_attention' && <span class="t-badge warn">!</span>}
        {merged && <span class="t-badge muted">ok</span>}
        <small>{whenShort(t.last.createdAt)}</small>
      </button>
      {canAdd && (
        <button type="button" class="icon-btn thread-add" title="Abrir no grid"
          aria-label={`Abrir ${clip(t.jobs[0].prompt, 40)} no grid`}
          onClick={() => { addToGrid(t.rootId); sideOpen.value = false; }}>
          <Icon name="layoutGrid" size={13} />
        </button>
      )}
      {/* Context menu */}
      <div class="thread-menu-trigger" onClick={(e) => { e.stopPropagation(); setMenuOpen(!menuOpen); }}>
        <Icon name="menu" size={14} />
      </div>
      {menuOpen && (
        <div class="thread-menu" role="menu">
          {renaming ? (
            <form class="name-form" onSubmit={(e) => { e.preventDefault(); handleRename(); }}>
              <input class="field" value={renameValue} placeholder="Título da sessão" aria-label="Título da sessão" maxLength={120} autoFocus
                onInput={(e) => setRenameValue(e.currentTarget.value)}
                onKeyDown={(e) => { if (e.key === 'Escape') { e.preventDefault(); setRenaming(false); } }} />
              <button type="submit" class="btn btn-primary btn-sm">Salvar</button>
              <button type="button" class="btn btn-sm" onClick={() => setRenaming(false)}>Cancelar</button>
            </form>
          ) : (
            <>
              <div role="menuitem" onClick={() => { setRenameValue(meta.title ?? ''); setRenaming(true); }}>Renomear</div>
              <div role="menuitem" onClick={() => handleMoveToWorkspace(null)}>Mover para Sessões soltas</div>
              {workspaces.value.map(ws => (
                <div key={ws.workspace.id} role="menuitem" onClick={() => handleMoveToWorkspace(ws.workspace.id)}>
                  Mover para: {ws.workspace.name}
                </div>
              ))}
              <div role="menuitem" onClick={handlePin}>
                {isPinned ? 'Desafixar' : 'Fixar'}
              </div>
              <div role="menuitem" onClick={handleArchive}>
                {isArchived ? 'Desarquivar' : 'Arquivar'}
              </div>
              <div role="menuitem" onClick={handleRemoveFromProject}>Remover do projeto</div>
              <div role="menuitem" onClick={() => { handleSplit(); setMenuOpen(false); }}>Separar sessão</div>
            </>
          )}
        </div>
      )}
    </div>
  );
}

// Workspace item in the Projects section
function WorkspaceItem({ ws, searching = false }: { ws: WorkspaceSummary; searching?: boolean }) {
  const savedCollapsed = collapsed.value[ws.workspace.id];
  const defaultOpen = ws.activeThreads > 0;
  const open = searching || !(savedCollapsed ?? !defaultOpen);

  // Get sessions for this workspace
  const sessions = Object.entries(threadMetaMap.value)
    .filter(([, meta]) => meta.workspaceId === ws.workspace.id && (!meta.archived || searching))
    .map(([rootId, meta]) => {
      const thread = threads.value.find(t => t.rootId === rootId);
      return thread ? { thread, meta } : null;
    })
    .filter((x): x is { thread: Thread; meta: ThreadMetadata } => x !== null)
    .sort((a, b) => {
      if (a.meta.pinned !== b.meta.pinned) return b.meta.pinned ? 1 : -1;
      return new Date(b.meta.updatedAt).getTime() - new Date(a.meta.updatedAt).getTime();
    });

  return (
    <div class="workspace-item">
      <div class={`workspace-row${overWorkspace.value === ws.workspace.id ? ' drop' : ''}`} draggable={false}
           onDragOver={(e) => {
             if (draggingThread.value) { e.preventDefault(); overWorkspace.value = ws.workspace.id; }
           }}
           onDragLeave={(e) => {
             if (overWorkspace.value === ws.workspace.id && !(e.currentTarget as Node).contains(e.relatedTarget as Node | null)) overWorkspace.value = null;
           }}
           onDrop={(e) => {
             if (draggingThread.value) {
               e.preventDefault();
               patchThreadMeta(draggingThread.value, { workspaceId: ws.workspace.id });
               endThreadDrag();
             }
           }}
      >
        <button type="button" class="workspace-chevron" aria-expanded={open} aria-label={open ? `Recolher ${ws.workspace.name}` : `Expandir ${ws.workspace.name}`}
          onClick={(e) => { e.stopPropagation(); toggle(ws.workspace.id, open); }}>
          <span class={`chev${open ? ' open' : ''}`}><Icon name="chevron" size={14} /></span>
        </button>
        <button type="button" class="workspace-main" aria-expanded={open}
          title={ws.workspace.name}
          onClick={() => { openWorkspaceHub(ws.workspace.id); sideOpen.value = false; }}>
          <Icon name="folderPlus" size={14} />
          <span class="workspace-name">{ws.workspace.name}</span>
          <span class="count">{ws.activeThreads}</span>
          {ws.workspace.memoryMode === 'project_only' && <span class="badge-pill t-warn">isolado</span>}
        </button>
        <span class="side-actions">
          <button type="button" class="icon-btn" title="Nova sessão neste projeto" aria-label={`Nova sessão em ${ws.workspace.name}`}
            onClick={(e) => { e.stopPropagation(); activeProject.value = ws.workspace.repoPath ?? ''; newSession(ws.workspace.repoPath ?? undefined, { workspaceId: ws.workspace.id }); openWorkspaceHub(null); sideOpen.value = false; }}>
            <Icon name="plus" size={14} />
          </button>
        </span>
      </div>
      {open && (
        <div class="workspace-body">
          {sessions.length === 0 ? (
            <p class="thread-empty">Sem sessões.</p>
          ) : (
            sessions.map(({ thread, meta }) => <ThreadRow key={thread.rootId} t={thread} meta={meta} />)
          )}
        </div>
      )}
    </div>
  );
}

function ProjectItem({ p, searching = false }: { p: ProjectEntry; searching?: boolean }) {
  const savedCollapsed = collapsed.value[p.path];
  const active = activeProject.value === p.path;
  const defaultOpen = p.threads.length > 0 || active;
  const open = searching || !(savedCollapsed ?? !defaultOpen);
  const panel = projectPanel.value;
  const shown = panel?.path === p.path ? panel.kind : null;
  const flip = (kind: 'commands' | 'group') => toggleProjectPanel(p.path, kind);
  return (
    <div class="project">
      <div class={`project-row${active ? ' active' : ''}`} draggable={!!groups.value} onDragEnd={endDrag}
        onDragStart={(e) => {
          e.dataTransfer?.setData('text/plain', p.path);
          dragging.value = p.path;
        }}>
        <button type="button" class="project-main" aria-expanded={open}
          title={p.path}
          onClick={() => { activeProject.value = p.path; ensureProject(p.path); toggle(p.path, open); }}>
          <span class={`chev${open ? ' open' : ''}`}><Icon name="chevron" size={14} /></span>
          <Icon name="folder" />
          <span class="project-name">{p.name}</span>
          <span class="count">{p.threads.length}</span>
        </button>
        <span class="side-actions">
          {groups.value && (
            <button type="button" class="icon-btn" title="Mover para um grupo" aria-label={`Mover ${p.name} para um grupo`}
              aria-expanded={shown === 'group'} onClick={() => flip('group')}><Icon name="move" size={14} /></button>
          )}
          <button type="button" class="icon-btn" title="Comandos de build, teste e merge automático" aria-label={`Comandos de ${p.name}`}
            onClick={() => { ensureProject(p.path); flip('commands'); }}><Icon name="gear" size={14} /></button>
          <button type="button" class="icon-btn" title="Nova sessão neste projeto" aria-label={`Nova sessão em ${p.name}`}
            onClick={() => { activeProject.value = p.path; newSession(p.path); sideOpen.value = false; }}><Icon name="plus" size={14} /></button>
        </span>
      </div>
      {shown === 'commands' && <CommandsEditor path={p.path} onDone={() => closeProjectPanel()} />}
      {shown === 'group' && groups.value && <GroupChooser path={p.path} onDone={() => closeProjectPanel()} />}
      {open && p.threads.map((t) => {
        const meta = threadMetaMap.value[t.rootId];
        return <ThreadRow key={t.rootId} t={t} meta={meta ?? { rootJobId: t.rootId, workspaceId: null, title: null, pinned: false, archived: false, movedFromWorkspaceId: null, summaryCheckpoint: null, createdAt: t.last.createdAt, updatedAt: t.last.createdAt }} />;
      })}
      {open && p.threads.length === 0 && <p class="thread-empty">Sem sessões.</p>}
    </div>
  );
}

function GroupSection({ name, items, searching = false }: {
  name: string; items: ProjectEntry[]; searching?: boolean;
}) {
  const [renaming, setRenaming] = useState(false);
  const open = searching || !collapsed.value[groupKey(name)];
  const remove = () => deleteGroup(name).catch(() => { /* announced by the store */ });
  const rename = async (to: string) => {
    const wasClosed = !open;
    await renameGroup(name, to);
    if (wasClosed && to.trim() !== name) toggle(groupKey(to.trim()));
  };
  return (
    <section class={`group${over.value === name ? ' drop' : ''}`} aria-label={`Grupo ${name}`} {...dropTarget(name)}>
      {renaming ? (
        <NameForm initial={name} label="Nome do grupo" onSave={rename} onDone={() => setRenaming(false)} />
      ) : (
        <div class="group-row">
          <button type="button" class="group-main" aria-expanded={open} onClick={() => toggle(groupKey(name))}>
            <span class={`chev${open ? ' open' : ''}`}><Icon name="chevron" size={14} /></span>
            <span class="project-name">{name}</span>
            <span class="count">{items.length}</span>
          </button>
          <span class="side-actions">
            <button type="button" class="icon-btn" title="Renomear grupo" aria-label={`Renomear o grupo ${name}`}
              onClick={() => setRenaming(true)}><Icon name="pencil" size={14} /></button>
            <button type="button" class="icon-btn" title="Excluir grupo" aria-label={`Excluir o grupo ${name}`}
              onClick={() => {
                if (!items.length) remove();
                else dialog.value = { text: `Excluir o grupo "${name}"? Os projetos continuam na lista, sem grupo.`, okLabel: 'Excluir grupo', danger: true, onOk: remove };
              }}><Icon name="close" size={14} /></button>
          </span>
        </div>
      )}
      {open && (
        <div class="group-body">
          {items.map((p) => <ProjectItem key={p.path} p={p} searching={searching} />)}
          {items.length === 0 && <p class="side-empty">Arraste um projeto para cá.</p>}
        </div>
      )}
    </section>
  );
}

type InboxFilter = 'all' | Exclude<AttentionKind, 'idle'>;

function InboxSection({ filter, onFilter }: { filter: InboxFilter; onFilter: (f: InboxFilter) => void }) {
  const att = attentionThreads.value;
  const total = att.running.length + att.needsAttention.length + att.readyMerge.length;
  if (total === 0) return null;

  const shown = filter === 'running' ? att.running
    : filter === 'needs_attention' ? att.needsAttention
      : filter === 'ready_merge' ? att.readyMerge
        : [...att.needsAttention, ...att.readyMerge, ...att.running].slice(0, 6);

  return (
    <section class="inbox" aria-label="Atenção">
      <div class="inbox-pills" role="group" aria-label="Filtrar por estado">
        <button type="button" class={`inbox-pill${filter === 'all' ? ' on' : ''}`} onClick={() => onFilter('all')}>
          Atenção <span class="count">{total}</span>
        </button>
        {att.running.length > 0 && (
          <button type="button" class={`inbox-pill run${filter === 'running' ? ' on' : ''}`} onClick={() => onFilter(filter === 'running' ? 'all' : 'running')}>
            Rodando <span class="count">{att.running.length}</span>
          </button>
        )}
        {att.needsAttention.length > 0 && (
          <button type="button" class={`inbox-pill warn${filter === 'needs_attention' ? ' on' : ''}`} onClick={() => onFilter(filter === 'needs_attention' ? 'all' : 'needs_attention')}>
            Ação <span class="count">{att.needsAttention.length}</span>
          </button>
        )}
        {att.readyMerge.length > 0 && (
          <button type="button" class={`inbox-pill ok${filter === 'ready_merge' ? ' on' : ''}`} onClick={() => onFilter(filter === 'ready_merge' ? 'all' : 'ready_merge')}>
            Merge <span class="count">{att.readyMerge.length}</span>
          </button>
        )}
      </div>
      {shown.length > 0 && (
        <div class="inbox-list">
          {shown.map((t) => {
            const last = liveSummary(t.last);
            const st = statusOf(last, !!escalatedFrom.value[last.id]);
            const sel = !statsOpen.value && !boardOpen.value && focused.value === t.rootId;
            return (
              <div key={t.rootId} class={`inbox-row${sel ? ' sel' : ''}`}>
                <button type="button" class="inbox-item" title={`${baseName(t.last.repoPath)} · ${t.jobs[0].prompt}\n${st.text}`}
                  onClick={(e) => { openSession(t.rootId, e.shiftKey || e.ctrlKey || e.metaKey); sideOpen.value = false; }}>
                  <Dot tone={st.tone} />
                  <span class="inbox-proj">{baseName(t.last.repoPath)}</span>
                  <span class="thread-text">{clip(t.jobs[0].prompt, 44)}</span>
                </button>
                {!panes.value.includes(t.rootId) && panes.value.length < MAX_PANES && (
                  <button type="button" class="icon-btn thread-add" title="Abrir no grid" aria-label="Abrir no grid"
                    onClick={() => { addToGrid(t.rootId); sideOpen.value = false; }}>
                    <Icon name="layoutGrid" size={12} />
                  </button>
                )}
              </div>
            );
          })}
        </div>
      )}
    </section>
  );
}

export function Sidebar() {
  const [adding, setAdding] = useState(false);
  const [query, setQuery] = useState('');
  const [inboxFilter, setInboxFilter] = useState<InboxFilter>('all');
  const h = health.value;
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  const list = words.length
    ? projectList.value
      .map((p) => {
        const nameHit = words.every((w) => p.name.toLowerCase().includes(w) || p.path.toLowerCase().includes(w));
        const ts = nameHit
          ? p.threads
          : p.threads.filter((t) => words.every((w) => t.jobs.some((j) => j.prompt.toLowerCase().includes(w))));
        return nameHit || ts.length > 0 ? { ...p, threads: ts } : null;
      })
      .filter((p): p is ProjectEntry => p !== null)
    : projectList.value;

  // Filter out threads that belong to workspaces or are archived from loose sessions
  const loose = list.map(p => ({
    ...p,
    threads: p.threads.filter(t => {
      const meta = threadMetaMap.value[t.rootId];
      return !meta?.workspaceId && !meta?.archived;
    })
  })).filter(p => p.threads.length > 0 || words.length === 0);

  const sections = (groups.value ?? []).map((g) => {
    const keys = new Set(g.projects.map(norm));
    return { name: g.name, items: list.filter((p) => keys.has(norm(p.path))) };
  }).filter((s) => !words.length || s.items.length > 0);
  const draggingGrouped = !!dragging.value && !!groupOf(dragging.value);
  const att = attentionThreads.value;
  const attBadge = att.needsAttention.length + att.readyMerge.length;

  // Workspaces for the Projects section
  const workspaceSummaries = words.length
    ? filterWorkspacesAndSessions(workspaces.value.filter(ws => !ws.workspace.archivedAt), threads.value, threadMetaMap.value, words)
    : workspaces.value.filter(ws => !ws.workspace.archivedAt);

  return (
    <aside class={`side${sideOpen.value ? ' open' : ''}`} aria-label="Projetos e sessões">
      <div class="brand">
        <span class="brand-name">capataz</span>
        <span class="brand-tag">HARNESS</span>
      </div>

      <div class="side-new-row">
        <button type="button" class="new-btn" onClick={() => { newSession(); sideOpen.value = false; }}>
          <Icon name="plus" /> <span>Nova sessão</span> <kbd aria-hidden="true">Alt+N</kbd>
        </button>
        <button type="button" class="icon-btn palette-shortcut" title="Buscar / comandos (Ctrl+K)" aria-label="Buscar / comandos (Ctrl+K)"
          onClick={() => { sideOpen.value = false; paletteOpen.value = true; }}>
          <kbd aria-hidden="true">Ctrl+K</kbd>
        </button>
      </div>

      <InboxSection filter={inboxFilter} onFilter={setInboxFilter} />

      <div class="side-filter">
        <Icon name="search" size={13} />
        <input class="field" value={query} placeholder="Filtrar projetos e sessões…" aria-label="Filtrar projetos e sessões"
          onInput={(e) => setQuery(e.currentTarget.value)} />
      </div>

      {/* Projects (Workspaces) section */}
      <div class="side-head">
        <span>Projetos</span>
        <span class="side-actions">
          <button type="button" class="icon-btn" title="Novo projeto" aria-label="Novo projeto"
            onClick={() => { openCreateWorkspaceModal(); sideOpen.value = false; }}>
            <Icon name="folderPlus" />
          </button>
        </span>
      </div>

      <nav class="workspaces" aria-label="Projetos (Workspaces)">
        {workspaceSummaries.length === 0 && (
          <p class="side-empty">Nenhum projeto ainda. Use Ctrl+K → Novo projeto para criar.</p>
        )}
        {workspaceSummaries.map(ws => <WorkspaceItem key={ws.workspace.id} ws={ws} searching={words.length > 0} />)}
      </nav>

      {/* Repositories / Loose sessions section */}
      <div class="side-head">
        <span>Sessões soltas</span>
        <span class="side-actions">
          {groups.value && (
            <button type="button" class="icon-btn" title="Novo grupo" aria-label="Novo grupo" aria-expanded={adding}
              onClick={() => setAdding(!adding)}><Icon name="folderPlus" /></button>
          )}
          <AddProject />
        </span>
      </div>
      {adding && <NameForm label="Nome do grupo" onSave={createGroup} onDone={() => setAdding(false)} />}

      <nav class="projects" aria-label="Projetos (repositórios)">
        {loose.length === 0 && sections.length === 0 && (
          <p class="side-empty">{words.length ? 'Nenhum projeto ou sessão encontrada.' : 'Nenhum projeto ainda. Adicione uma pasta com o +.'}</p>
        )}
        {sections.map((s) => <GroupSection key={s.name} name={s.name} items={s.items} searching={words.length > 0} />)}
        <div class={`ungrouped${over.value === '' ? ' drop' : ''}`} {...dropTarget('')}>
          {loose.map((p) => <ProjectItem key={p.path} p={p} searching={words.length > 0} />)}
          {draggingGrouped && <p class="drop-hint">Solte aqui para tirar do grupo</p>}
        </div>
      </nav>

      <div class="side-foot">
        <a class={`side-link${boardOpen.value ? ' sel' : ''}`} href={BOARD_HASH} aria-current={boardOpen.value ? 'page' : undefined}
          onClick={() => (sideOpen.value = false)}>
          <Icon name="board" /> <span>Quadro</span>
          {attBadge > 0 && <span class="badge-pill">{attBadge}</span>}
        </a>
        <a class={`side-link${statsOpen.value ? ' sel' : ''}`} href={STATS_HASH} aria-current={statsOpen.value ? 'page' : undefined}
          onClick={() => (sideOpen.value = false)}>
          <Icon name="chart" /> <span>Estatísticas</span>
        </a>
        <a class={`side-link${settingsOpen.value ? ' sel' : ''}`} href={SETTINGS_HASH} aria-current={settingsOpen.value ? 'page' : undefined}
          onClick={() => (sideOpen.value = false)}>
          <Icon name="gear" /> <span>Configurações</span>
        </a>
        <QuotaRings />
        <div class="foot-line">
          <span title={healthTooltip(h)}><span class={`dot ${h === 'down' ? 't-bad' : h ? 't-ok' : 't-muted'}`} /> {healthLabel(h)}</span>
          <span class="side-actions">
            <button type="button" class="icon-btn"
              title={themeIsLight.value ? 'Usar o tema escuro (Prumo)' : 'Usar o tema claro (Cal)'}
              aria-label={themeIsLight.value ? 'Usar o tema escuro (Prumo)' : 'Usar o tema claro (Cal)'}
              onClick={toggleLightDark}>
              <Icon name={themeIsLight.value ? 'sun' : 'moon'} size={14} />
            </button>
            <button type="button" class={`icon-btn${notifyEnabled.value ? ' t-info' : ''}`}
              title={notifyEnabled.value ? 'Notificações do navegador ligadas' : 'Ligar notificações do navegador'}
              aria-label={notifyEnabled.value ? 'Desativar notificações do navegador' : 'Ativar notificações do navegador'}
              aria-pressed={notifyEnabled.value}
              onClick={toggleNotify}>
              <Icon name={notifyEnabled.value ? 'bell' : 'bellOff'} size={14} />
            </button>
          </span>
        </div>
      </div>
    </aside>
  );
}
