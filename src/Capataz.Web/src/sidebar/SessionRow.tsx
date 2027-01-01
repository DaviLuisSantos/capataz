// One session in the list: glyph, title, reason, second line, running subtasks and the session menu.
import { signal } from '@preact/signals';
import { useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { getJson } from '../api';
import { statusOf } from '../derive';
import { baseName, whenShort, workerChain, workerShort } from '../fmt';
import { t as tr } from '../i18n';
import { REASON_LABEL, SUB_STATE_LABEL } from '../labels';
import { exportThread } from '../messageDocs';
import { notify } from '../notice';
import { ProviderMark } from '../ProviderMark';
import { sessionReason } from '../sessionList';
import { foldedGroups, toggleGroup } from '../shell';
import { sideOpen } from '../Sidebar';
import {
  MAX_PANES, addToGrid, attentionMap, boardOpen, escalatedFrom, focused, isMerged, jobData, liveSummary,
  newSession, openSession, panes, projectsOpen, settingsOpen, statsOpen, unread,
} from '../store';
import type { JobState, JobSummary, SubtaskState, SubtaskStatus, Thread } from '../types';
import { Icon } from '../ui';
import { patchThreadMeta, splitThread, threadDisplayTitle, threadMetaMap, workspaces } from '../workspaces';

/** Root id of the session being dragged to a project. */
export const draggingThread = signal<string | null>(null);
/** Drop target under the pointer: a workspace id, or '' for "sessões soltas". */
export const overWorkspace = signal<string | null>(null);
export const endThreadDrag = () => {
  draggingThread.value = null;
  overWorkspace.value = null;
};

/** Props of an element that receives a dragged session; an empty id takes the session out of its project. */
export const threadDropTarget = (workspaceId: string) => ({
  onDragOver: (e: DragEvent) => {
    if (!draggingThread.value) return;
    e.preventDefault();
    overWorkspace.value = workspaceId;
  },
  onDragLeave: (e: DragEvent) => {
    if (overWorkspace.value === workspaceId && !(e.currentTarget as Node).contains(e.relatedTarget as Node | null)) overWorkspace.value = null;
  },
  onDrop: (e: DragEvent) => {
    const id = draggingThread.value;
    if (!id) return;
    e.preventDefault();
    endThreadDrag();
    void patchThreadMeta(id, workspaceId ? { workspaceId } : { clearWorkspace: true });
  },
});

/** What the chip shows for each reason of sessionReason (the reason itself stays as the code). */
const REASON_WORD: Record<string, string> = {
  aprovar: tr('shell.sessionRow.reason.approve'),
  espera: tr('shell.sessionRow.reason.waiting'),
  plano: tr('shell.sessionRow.reason.plan'),
  parou: tr('shell.sessionRow.reason.stopped'),
  falhou: tr('shell.sessionRow.reason.failed'),
  parcial: tr('shell.sessionRow.reason.partial'),
  aviso: tr('shell.sessionRow.reason.warning'),
  merge: tr('shell.sessionRow.reason.merge'),
  responder: tr('shell.sessionRow.reason.answer'),
};

function Spinner() {
  return (
    <svg class="srow-spin" aria-hidden="true" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor"
      stroke-width="2" stroke-linecap="round"><path d="M12 3a9 9 0 1 1-8.500 6" /></svg>
  );
}

function sessionGlyph(last: JobSummary, turn: boolean, running: boolean, reason: string) {
  if (running) return { cls: 'run', node: <Spinner /> };
  if (last.partial) return { cls: 'turn', node: <Icon name="move" /> };
  if (turn) return { cls: 'turn', node: <Icon name={reason === 'falhou' ? 'close' : 'move'} /> };
  if (last.status === 'failed' && !last.escalatedTo) return { cls: 'bad', node: <Icon name="close" /> };
  if (last.chat || last.question) return { cls: 'idle', node: <Icon name="messageSquare" size={15} /> };
  if (last.status === 'completed') return { cls: 'idle', node: <Icon name="check" /> };
  return {
    cls: 'idle',
    node: (
      <svg aria-hidden="true" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.600">
        <circle cx="12" cy="12" r="6" />
      </svg>
    ),
  };
}

const SUB_CLASS: Record<SubtaskStatus, string> = {
  pending: 'idle', queued: 'idle', running: 'run', verifying: 'run', succeeded: 'ok', failed: 'bad', skipped: 'idle', cancelled: 'idle',
};

function subGlyph(status: SubtaskStatus) {
  switch (status) {
    case 'running':
    case 'verifying': return <Spinner />;
    case 'succeeded': return <Icon name="check" size={14} />;
    case 'failed': return <Icon name="close" size={14} />;
    default: return (
      <svg aria-hidden="true" width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.800" stroke-linecap="round">
        {status === 'skipped' || status === 'cancelled' ? <path d="M6 12h12" /> : <circle cx="12" cy="12" r="6" />}
      </svg>
    );
  }
}

const POLL_MS = 8000;

/** Subtasks of a running request. A pane streams its own state; the others are read here, without touching the store. */
function useSubtasks(jobId: string, running: boolean): SubtaskState[] {
  const [fetched, setFetched] = useState<JobState | null>(null);
  useEffect(() => {
    if (!running) return;
    let alive = true;
    const read = async () => {
      if (document.hidden) return;
      try {
        const j = await getJson<JobState>('/jobs/' + encodeURIComponent(jobId));
        if (alive) setFetched(j);
      } catch { /* offline: keep what we have */ }
    };
    void read();
    const timer = setInterval(read, POLL_MS);
    return () => { alive = false; clearInterval(timer); };
  }, [jobId, running]);
  if (!running) return [];
  const live = jobData.value[jobId]?.j;
  const own = fetched?.id === jobId ? fetched : null;
  if (own && (!live || own.lastEventId > live.lastEventId)) return own.subtasks ?? [];
  return live?.subtasks ?? [];
}

const open = (rootId: string, side: boolean) => {
  openSession(rootId, side);
  sideOpen.value = false;
};

/** Downloads the whole session as Markdown, reading every turn from the server (also the ones not on screen). */
export async function exportConversation(t: Thread): Promise<void> {
  try {
    const found = new Map<string, JobState>();
    const pending = t.jobs.map((j) => j.id);
    while (pending.length) {
      const id = pending.pop()!;
      if (found.has(id)) continue;
      const j = await getJson<JobState>('/jobs/' + encodeURIComponent(id));
      found.set(id, j);
      if (j.continuesFrom) pending.push(j.continuesFrom);
    }
    const title = threadDisplayTitle(t);
    const wsId = threadMetaMap.value[t.rootId]?.workspaceId;
    const project = workspaces.value.find((w) => w.workspace.id === wsId)?.workspace.name
      ?? (t.last.repoPath ? baseName(t.last.repoPath) : undefined);
    const turns = [...found.values()]
      .sort((a, b) => Date.parse(a.createdAt) - Date.parse(b.createdAt))
      .map((j) => ({ prompt: j.prompt, answer: j.answer || j.plan?.summary || '', at: j.createdAt }));
    const url = URL.createObjectURL(new Blob([exportThread({ title, project, turns })], { type: 'text/markdown;charset=utf-8' }));
    const a = document.createElement('a');
    a.href = url;
    a.download = `${title.replace(/[\\/:*?"<>|\u0000-\u001f]+/g, ' ').trim().slice(0, 60) || tr('shell.sessionRow.fileName')}.md`;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  } catch (e) {
    notify(tr('shell.sessionRow.exportFailed', { error: (e as Error).message }));
  }
}

interface MenuItem {
  key: string;
  label: string;
  run: () => void;
  keepOpen?: boolean;
}

function SessionMenu({ anchor, t, onClose }: { anchor: HTMLElement; t: Thread; onClose: (restoreFocus: boolean) => void }) {
  const meta = threadMetaMap.value[t.rootId];
  const ref = useRef<HTMLDivElement>(null);
  const [renaming, setRenaming] = useState(false);
  const [value, setValue] = useState(meta?.title ?? '');
  const [pos, setPos] = useState<{ top: number; left: number } | null>(null);

  useLayoutEffect(() => {
    const el = ref.current;
    if (!el) return;
    const a = anchor.getBoundingClientRect();
    const { width, height } = el.getBoundingClientRect();
    const left = Math.max(8, Math.min(a.right - width, window.innerWidth - width - 8));
    const below = a.bottom + 4;
    const top = below + height <= window.innerHeight - 8 ? below : Math.max(8, a.top - height - 4);
    setPos({ top, left });
  }, [anchor, renaming]);

  const ready = !!pos;
  useEffect(() => {
    if (ready && !renaming) ref.current?.querySelector<HTMLElement>('[role="menuitem"]')?.focus();
  }, [ready, renaming]);

  useEffect(() => {
    const onPointer = (e: Event) => {
      const target = e.target as Node;
      if (ref.current?.contains(target) || anchor.contains(target)) return;
      onClose(false);
    };
    const onScroll = (e: Event) => {
      // Only a scroll that moves the row detaches the menu from it; a streaming pane scrolls on its own.
      const target = e.target as Node;
      if (!ref.current?.contains(target) && target.contains?.(anchor)) onClose(false);
    };
    document.addEventListener('pointerdown', onPointer, true);
    window.addEventListener('scroll', onScroll, true);
    return () => {
      document.removeEventListener('pointerdown', onPointer, true);
      window.removeEventListener('scroll', onScroll, true);
    };
  }, [anchor, onClose]);

  const onKeyDown = (e: KeyboardEvent) => {
    // Keys handled here must not reach the app shortcuts (Escape would also close the drawer).
    if (e.key === 'Escape') {
      e.preventDefault();
      e.stopPropagation();
      if (renaming) setRenaming(false);
      else onClose(true);
      return;
    }
    if (renaming) return;
    if (e.key === 'Tab') { onClose(false); return; }
    const items = [...(ref.current?.querySelectorAll<HTMLElement>('[role="menuitem"]') ?? [])];
    const i = items.indexOf(document.activeElement as HTMLElement);
    let next = -1;
    if (e.key === 'ArrowDown') next = (i + 1) % items.length;
    else if (e.key === 'ArrowUp') next = (i - 1 + items.length) % items.length;
    else if (e.key === 'Home') next = 0;
    else if (e.key === 'End') next = items.length - 1;
    if (next < 0) return;
    e.preventDefault();
    e.stopPropagation();
    items[next]?.focus();
  };

  const rename = async () => {
    if (!value.trim()) return;
    await patchThreadMeta(t.rootId, { title: value.trim() });
    onClose(true);
  };
  const split = async () => {
    const seed = await splitThread(t.rootId);
    if (seed) {
      newSession(seed.repoPath ?? undefined, {
        workspaceId: seed.workspaceId ?? undefined,
        baseRef: seed.suggestedBaseRef ?? undefined,
        initialPrompt: seed.summaryCheckpoint || undefined,
      });
      sideOpen.value = false;
    } else notify(tr('session.pane.splitFailed'));
  };

  const canAdd = !panes.value.includes(t.rootId) && panes.value.length < MAX_PANES;
  const items: MenuItem[] = [
    ...(canAdd ? [{ key: 'side', label: tr('shell.sessionRow.openBeside'), run: () => { addToGrid(t.rootId); sideOpen.value = false; } }] : []),
    { key: 'rename', label: tr('shell.sessionRow.rename'), keepOpen: true, run: () => { setValue(meta?.title ?? ''); setRenaming(true); } },
    { key: 'pin', label: meta?.pinned ? tr('shell.sessionRow.unpin') : tr('shell.sessionRow.pin'), run: () => { void patchThreadMeta(t.rootId, { pinned: !meta?.pinned }); } },
    { key: 'loose', label: tr('shell.sessionRow.moveLoose'), run: () => { void patchThreadMeta(t.rootId, { clearWorkspace: true }); } },
    ...workspaces.value.map((ws) => ({
      key: 'ws:' + ws.workspace.id,
      label: tr('shell.sessionRow.moveTo', { name: ws.workspace.name }),
      run: () => { void patchThreadMeta(t.rootId, { workspaceId: ws.workspace.id }); },
    })),
    { key: 'remove', label: tr('shell.sessionRow.removeFromProject'), run: () => { void patchThreadMeta(t.rootId, { clearWorkspace: true }); } },
    { key: 'split', label: tr('shell.sessionRow.split'), run: () => { void split(); } },
    { key: 'export', label: tr('shell.shared.exportSession'), run: () => { void exportConversation(t); } },
    { key: 'archive', label: meta?.archived ? tr('shell.sessionRow.unarchive') : tr('shell.sessionRow.archive'), run: () => { void patchThreadMeta(t.rootId, { archived: !meta?.archived }); } },
  ];

  return (
    <div ref={ref} class="srow-menu" role={renaming ? 'dialog' : 'menu'} aria-label={tr('shell.sessionRow.actions')} onKeyDown={onKeyDown}
      style={{ top: `${pos?.top ?? 0}px`, left: `${pos?.left ?? 0}px`, visibility: pos ? 'visible' : 'hidden' }}>
      {renaming ? (
        <form class="name-form" onSubmit={(e) => { e.preventDefault(); void rename(); }}>
          <input class="field" value={value} placeholder={tr('shell.sessionRow.title')} aria-label={tr('shell.sessionRow.title')} maxLength={120} autoFocus
            onInput={(e) => setValue(e.currentTarget.value)} />
          <button type="submit" class="btn btn-primary btn-sm">{tr('shell.shared.save')}</button>
          <button type="button" class="btn btn-sm" onClick={() => setRenaming(false)}>{tr('shell.shared.cancel')}</button>
        </form>
      ) : items.map((it) => (
        <button type="button" role="menuitem" tabIndex={-1} key={it.key}
          onClick={() => { if (!it.keepOpen) onClose(true); it.run(); }}>
          {it.label}
        </button>
      ))}
    </div>
  );
}

function validWorker(w: string | null | undefined): string | null {
  const s = w?.trim();
  return s && s.toLowerCase() !== 'auto' ? s : null;
}

function primaryWorker(t: Thread, last: JobSummary, subtasks: SubtaskState[]): string | null {
  const full = jobData.value[last.id]?.j;
  if (full) {
    const chain = workerChain(full).workers;
    for (let i = chain.length - 1; i >= 0; i--) {
      const w = validWorker(chain[i]);
      if (w) return w;
    }
  }
  const sub = validWorker(
    subtasks.find((s) => s.status === 'running' || s.status === 'verifying')?.worker
      ?? subtasks.find((s) => s.status === 'succeeded')?.worker
      ?? subtasks[0]?.worker,
  );
  if (sub) return sub;
  const fromLast = validWorker(last.decision?.worker);
  if (fromLast) return fromLast;
  for (let i = t.jobs.length - 1; i >= 0; i--) {
    const w = validWorker(liveSummary(t.jobs[i]).decision?.worker);
    if (w) return w;
  }
  return null;
}

export function SessionRow({ t }: { t: Thread }) {
  const [menuOpen, setMenuOpen] = useState(false);
  const trigger = useRef<HTMLButtonElement>(null);
  const closeMenu = useRef((restoreFocus: boolean) => {
    setMenuOpen(false);
    if (restoreFocus) trigger.current?.focus();
  }).current;

  const last = liveSummary(t.last);
  const att = attentionMap.value[t.rootId];
  const meta = threadMetaMap.value[t.rootId];
  const st = statusOf(last, !!escalatedFrom.value[last.id]);
  const reason = sessionReason(last, att);
  const turn = att === 'needs_attention' || att === 'ready_merge';
  const running = att === 'running' || (!att && !last.isTerminal);
  const glyph = sessionGlyph(last, turn, running, reason);
  const screenOpen = statsOpen.value || boardOpen.value || settingsOpen.value || projectsOpen.value;
  const visible = panes.value.includes(t.rootId);
  const sel = !screenOpen && focused.value === t.rootId;
  const canAdd = !visible && panes.value.length < MAX_PANES;
  const isUnread = !!unread.value[t.rootId];
  const title = threadDisplayTitle(t);
  const movedFrom = meta?.movedFromWorkspaceId;
  const detail = [
    st.text,
    isMerged(last.id) ? tr('shell.sessionRow.merged') : null,
    last.repoPath ? baseName(last.repoPath) : null,
    whenShort(t.last.createdAt),
    movedFrom ? tr('shell.sessionRow.movedFrom', { id: movedFrom.slice(0, 8) }) : null,
  ].filter(Boolean).join(' · ');

  const subtasks = useSubtasks(last.id, running);
  const worker = primaryWorker(t, last, subtasks);
  const foldId = `sub:${t.rootId}`;
  const subOpen = !foldedGroups.value[foldId];

  const cls = ['srow', sel && 'sel', visible && 'vis', isUnread && 'unread', meta?.archived && 'archived', menuOpen && 'menu-open']
    .filter(Boolean).join(' ');

  return (
    <div class="srow-wrap">
      <div class={cls} draggable={!menuOpen}
        onDragStart={(e) => {
          e.dataTransfer?.setData('text/plain', t.rootId);
          if (e.dataTransfer) e.dataTransfer.effectAllowed = 'move';
          // Deferred: changing the DOM inside dragstart can cancel the drag.
          setTimeout(() => { draggingThread.value = t.rootId; }, 0);
        }}
        onDragEnd={endThreadDrag}
        onContextMenu={(e) => { e.preventDefault(); setMenuOpen(true); }}>
        <button type="button" class="srow-main" aria-current={sel ? 'true' : undefined}
          title={`${t.jobs[0]?.prompt ?? title}\n${st.text}`}
          onClick={(e) => open(t.rootId, e.shiftKey || e.ctrlKey || e.metaKey)}>
          <span class={`srow-glyph ${glyph.cls}`} title={st.text}>{glyph.node}</span>
          <span class="srow-body">
            <span class="srow-line">
              {worker && (
                <span class="srow-provider" title={workerShort(worker)}
                  style={{ display: 'inline-flex', alignItems: 'center', flex: 'none', alignSelf: 'center', color: 'var(--i3)', opacity: 0.85 }}>
                  <ProviderMark worker={worker} size={12} />
                  <span class="sr-only">{workerShort(worker)} </span>
                </span>
              )}
              <span class="srow-title">{title}</span>
              {isUnread && <span class="srow-unread" title={tr('shell.sessionRow.unread')}><span aria-hidden="true">●</span><span class="sr-only">{tr('shell.sessionRow.unreadText')}</span></span>}
              {meta?.pinned && <span class="srow-pin" title={tr('shell.sessionRow.pinned')}><Icon name="star" size={11} /><span class="sr-only">{tr('shell.sessionRow.pinnedText')}</span></span>}
              {reason && <span class="srow-reason" title={REASON_LABEL[reason] ?? reason}>{REASON_WORD[reason] ?? reason}</span>}
            </span>
            <span class="srow-detail">{detail}</span>
            {!reason && <span class="sr-only">, {st.text}</span>}
          </span>
        </button>
        {subtasks.length > 0 && (
          <button type="button" class="icon-btn srow-fold" aria-expanded={subOpen}
            title={subOpen ? tr('shell.sessionRow.collapseSubtasks') : tr('shell.sessionRow.showSubtasks')}
            aria-label={tr(subOpen ? 'shell.sessionRow.collapseSubtasksOf' : 'shell.sessionRow.showSubtasksOf', { title })}
            onClick={() => toggleGroup(foldId)}>
            <span class={`chev${subOpen ? ' open' : ''}`}><Icon name="chevron" size={13} /></span>
          </button>
        )}
        <span class="srow-actions">
          {canAdd && (
            <button type="button" class="icon-btn" title={tr('shell.sessionRow.openBeside')} aria-label={tr('shell.sessionRow.openNamedBeside', { title })}
              onClick={() => { addToGrid(t.rootId); sideOpen.value = false; }}>
              <Icon name="layoutGrid" size={13} />
            </button>
          )}
          <button type="button" ref={trigger} class="icon-btn" title={tr('shell.sessionRow.actions')} aria-label={tr('shell.sessionRow.actionsOf', { title })}
            aria-haspopup="menu" aria-expanded={menuOpen} onClick={() => setMenuOpen(!menuOpen)}>
            <svg aria-hidden="true" width="14" height="14" viewBox="0 0 24 24" fill="currentColor">
              <circle cx="5" cy="12" r="1.800" /><circle cx="12" cy="12" r="1.800" /><circle cx="19" cy="12" r="1.800" />
            </svg>
          </button>
        </span>
        {menuOpen && trigger.current && <SessionMenu anchor={trigger.current} t={t} onClose={closeMenu} />}
      </div>
      {subOpen && subtasks.length > 0 && (
        <ul class="srow-subs" aria-label={tr('shell.sessionRow.subtasksOf', { title })}>
          {subtasks.map((s) => {
            const text = SUB_STATE_LABEL[s.status] ?? SUB_STATE_LABEL.pending;
            const tone = SUB_CLASS[s.status] ?? SUB_CLASS.pending;
            return (
              <li key={s.id}>
                <button type="button" class="srow-sub" title={`${s.id} ${s.title}\n${workerShort(s.worker)} · ${text}`}
                  onClick={(e) => open(t.rootId, e.shiftKey || e.ctrlKey || e.metaKey)}>
                  <span class="srow-sub-worker"><ProviderMark worker={s.worker} /><span class="sr-only">{workerShort(s.worker)}</span></span>
                  <span class="srow-sub-title">{s.id} {s.title}</span>
                  <span class={`srow-glyph ${tone}`}>{subGlyph(s.status)}<span class="sr-only">{text}</span></span>
                </button>
              </li>
            );
          })}
        </ul>
      )}
    </div>
  );
}
