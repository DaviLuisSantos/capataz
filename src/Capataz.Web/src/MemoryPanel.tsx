// Memory tab of the project hub, and the line of a turn that says which memories went into it.
import { useEffect, useState } from 'preact/hooks';
import { t } from './i18n';
import {
  approveMemory, deleteMemory, editMemory, injectedMemories, loadMemories, memoryFiles, rejectMemory, MEMORY_STATUSES,
} from './memory';
import { loadExtra, loadHistory, openSession, threadOfJob } from './store';
import type { JobEvent, JobState, MemoryItem, MemoryKind, MemoryStatus } from './types';
import { Icon } from './ui';
import { openWorkspaceHub } from './workspaces';

const statusLabel = (s: MemoryStatus) => ({
  candidate: t('boards.memory.candidate'),
  active: t('boards.memory.active'),
  superseded: t('boards.memory.superseded'),
  rejected: t('boards.memory.rejected'),
}[s] ?? s);

const kindLabel = (k: MemoryKind) => ({
  fact: t('boards.memory.fact'),
  decision: t('boards.memory.decision'),
  pitfall: t('boards.memory.pitfall'),
}[k] ?? k);

function MemoryRow({ item, onAct, onDelete, onOpenJob }: {
  item: MemoryItem;
  onAct: (action: () => Promise<void>) => Promise<boolean>;
  onDelete: () => void;
  onOpenJob: () => void;
}) {
  const [draft, setDraft] = useState<string | null>(null);
  const files = memoryFiles(item);
  const save = async () => {
    const text = (draft ?? '').trim();
    if (!text || text === item.text || await onAct(() => editMemory(item.id, text))) setDraft(null);
  };

  return (
    <div class="hub-context-item">
      <div class="hub-context-main">
        <div>
          <span class="hub-badge">{statusLabel(item.status)}</span> <span class="hub-badge">{kindLabel(item.kind)}</span>
        </div>
        {draft === null ? (
          <strong>{item.text}</strong>
        ) : (
          <textarea class="field" rows={3} value={draft} aria-label={t('boards.memory.editLabel')}
            onInput={(e) => setDraft(e.currentTarget.value)} />
        )}
        {item.reason && <span class="muted">{item.reason}</span>}
        {files.length > 0 && <span class="muted">{t('boards.memory.files', { files: files.join(', ') })}</span>}
        <span class="muted">
          {item.origin && <>{t('boards.memory.origin', { origin: item.origin })} · </>}
          {item.sourceJobId && (
            <><button type="button" class="link-btn" onClick={onOpenJob}>{t('boards.memory.job', { id: item.sourceJobId.slice(0, 8) })}</button> · </>
          )}
          {t('boards.memory.counters', { helpful: item.helpful, harmful: item.harmful })}
        </span>
      </div>
      <div class="hub-session-actions">
        {draft === null ? (
          <>
            {item.status !== 'active' && (
              <button type="button" class="btn btn-sm" onClick={() => onAct(() => approveMemory(item.id))}>{t('boards.memory.approve')}</button>
            )}
            {item.status !== 'rejected' && (
              <button type="button" class="btn btn-sm" onClick={() => onAct(() => rejectMemory(item.id))}>{t('boards.memory.reject')}</button>
            )}
            <button type="button" class="icon-btn" title={t('boards.hub.edit')} onClick={() => setDraft(item.text)}><Icon name="pencil" size={13} /></button>
            <button type="button" class="icon-btn" title={t('boards.memory.delete')} onClick={onDelete}><Icon name="close" size={13} /></button>
          </>
        ) : (
          <>
            <button type="button" class="btn btn-sm" onClick={() => setDraft(null)}>{t('boards.hub.cancel')}</button>
            <button type="button" class="btn btn-sm btn-primary" onClick={save}>{t('boards.hub.save')}</button>
          </>
        )}
      </div>
    </div>
  );
}

export function MemoryPanel({ repoPath, workspaceId }: { repoPath?: string | null; workspaceId?: string | null }) {
  const [items, setItems] = useState<MemoryItem[] | null>(null);
  const [filter, setFilter] = useState<MemoryStatus | 'all'>('all');
  const [problem, setProblem] = useState('');
  const [deleting, setDeleting] = useState<MemoryItem | null>(null);

  const load = async () => {
    try {
      setItems(await loadMemories(repoPath, workspaceId));
    } catch {
      setItems((list) => list ?? []);
      setProblem(t('boards.memory.loadFailed'));
    }
  };

  useEffect(() => { void load(); }, [repoPath, workspaceId]);

  const act = async (action: () => Promise<void>) => {
    setProblem('');
    try {
      await action();
    } catch {
      setProblem(t('boards.memory.actionFailed'));
      return false;
    }
    await load();
    return true;
  };

  const openJob = async (id: string) => {
    setProblem('');
    if (!threadOfJob.value.has(id)) await loadExtra(id);
    const thread = threadOfJob.value.get(id);
    if (!thread) { setProblem(t('boards.memory.jobNotFound')); return; }
    openSession(thread.rootId);
    openWorkspaceHub(null);
  };

  const all = items ?? [];
  const shown = filter === 'all' ? all : all.filter((m) => m.status === filter);
  const chip = (value: MemoryStatus | 'all', label: string) => (
    <button key={value} type="button" role="tab" class={`chip${filter === value ? ' sel' : ''}`} onClick={() => setFilter(value)}>{label}</button>
  );

  return (
    <section class="hub-panel" aria-label={t('boards.memory.aria')}>
      {all.length > 0 && (
        <div class="hub-sessions-toolbar">
          <div class="hub-sessions-filter" role="tablist" aria-label={t('boards.memory.filterAria')}>
            {chip('all', t('boards.memory.all', { n: all.length }))}
            {MEMORY_STATUSES.map((s) => chip(s, `${statusLabel(s)} (${all.filter((m) => m.status === s).length})`))}
          </div>
        </div>
      )}
      {problem && <p class="t-bad" role="alert">{problem}</p>}
      <div class="mem-list">
        {items === null ? (
          <p class="muted">{t('boards.memory.loading')}</p>
        ) : shown.length === 0 ? (
          <p class="muted">{all.length === 0 ? t('boards.memory.empty') : t('boards.memory.emptyFilter')}</p>
        ) : (
          shown.map((m) => (
            <MemoryRow key={m.id} item={m} onAct={act} onDelete={() => setDeleting(m)} onOpenJob={() => { void openJob(m.sourceJobId); }} />
          ))
        )}
      </div>
      {deleting && (
        <div class="modal-back" onClick={() => setDeleting(null)}>
          <div class="modal" onClick={(e) => e.stopPropagation()}>
            <h3>{t('boards.memory.deleteQuestion')}</h3>
            <p class="muted">{deleting.text}</p>
            <p class="muted">{t('boards.memory.deleteHelp')}</p>
            <div class="modal-actions">
              <button type="button" class="btn" onClick={() => setDeleting(null)}>{t('boards.hub.cancel')}</button>
              <button type="button" class="btn btn-danger"
                onClick={() => { const { id } = deleting; setDeleting(null); void act(() => deleteMemory(id)); }}>{t('boards.memory.delete')}</button>
            </div>
          </div>
        </div>
      )}
    </section>
  );
}

/** The memories included in a request and why each one was; nothing when it had none. */
export function MemoryLine({ job, events }: { job: JobState; events: JobEvent[] }) {
  const { items, heldOut } = injectedMemories(events);
  // A finished answer shows its details without the activity, so its history may not have been read yet.
  const unread = !!(job.question || job.chat || job.noChanges) && job.isTerminal && job.lastEventId > 0;
  useEffect(() => { if (unread) void loadHistory(job.id); }, [job.id, unread]);

  if (!items.length) return heldOut ? <div class="mem-line">{t('job.memory.heldOut')}</div> : null;
  return (
    <div class="mem-line">
      <span>{t('job.memory.line')}</span>
      <ul>
        {items.map((i, n) => (
          <li key={n}>
            <span class="mono">{i.id}</span> · {i.why}
            {i.repair && <> ({t('job.memory.repair')})</>}
            {i.warning && <span class="t-bad"> · {i.warning}</span>}
          </li>
        ))}
      </ul>
    </div>
  );
}
