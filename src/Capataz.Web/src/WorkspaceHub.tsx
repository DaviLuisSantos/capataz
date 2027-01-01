// Workspace Hub (Project Hub) — tela dedicada ao projeto: contexto, configurações e sessões.
import { useEffect, useRef, useState } from 'preact/hooks';
import {
  loadWorkspaceDetail,
  updateWorkspace,
  deleteWorkspace,
  addWorkspaceContext,
  removeWorkspaceContext,
  refreshWorkspaceInstructions,
  acceptWorkspaceInstructions,
  discardWorkspaceInstructions,
  revertWorkspaceInstructions,
  uploadWorkspaceFile,
  loadMcpServers,
  patchThreadMeta,
  splitThread,
  threadMetaMap,
  threadDisplayTitle,
  openWorkspaceHub,
  isPaused,
  setWorkspacePause,
} from './workspaces';
import { PauseProjectModal } from './PauseProjectModal';
import {
  threads,
  attentionMap,
  liveSummary,
} from './store';
import { SpinIcon } from './Rail';
import { groupSessions, type SessionEntry } from './sessionList';
import { REASON_LABEL } from './labels';
import { locale, t, tn } from './i18n';
import type {
  WorkspaceDetail, WorkspaceStarterPrompt,
  WorkspaceContextItem,
  Thread,
  ThreadMetadata,
  InstructionsMode,
  McpServerCatalogItem,
  WorkspaceMode,
  ModeChoice,
  PlanChoice,
  WorkerChoice,
} from './types';
import { TURN_MODES, fromTurnMode, type TurnMode } from './modes';
import { Icon, MenuPill } from './ui';
import { focused, newSession, openPicker, sendPrompt, setPaneError, openSession } from './store';
import { markdownHtml, enhanceMarkdown } from './markdown';
import { MemoryPanel } from './MemoryPanel';

const WORKSPACE_HASH_PREFIX = '#/projeto/';

/** Renders sanitized Markdown HTML and applies progressive enhancement (code highlighting, copy buttons, scrollable tables). */
function MarkdownView({ html }: { html: string }) {
  const ref = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const el = ref.current;
    if (el) enhanceMarkdown(el);
  }, [html]);
  return <div class="hub-markdown" ref={ref} dangerouslySetInnerHTML={{ __html: html }} />;
}

/**
 * Maps the quick composer choices to the draft kind and the sendPrompt arguments.
 * Without a folder the session is a chat. With one, the turn mode decides; an empty
 * draft has no request to carry the mode, so "talk" opens it as a chat.
 */
export function buildQuickComposerArgs(
  turn: TurnMode,
  worker: WorkerChoice,
  hasRepo: boolean,
  hasPrompt: boolean,
): { defaultMode: WorkspaceMode; mode: ModeChoice; planOverride: PlanChoice; workerOverride?: WorkerChoice } {
  if (!hasRepo || (turn === 'talk' && !hasPrompt)) return { defaultMode: 'chat', mode: 'auto', planOverride: 'auto' };
  const { mode, plan } = fromTurnMode(turn);
  return { defaultMode: 'code', mode, planOverride: plan, ...(worker !== 'auto' ? { workerOverride: worker } : {}) };
}

function SyncHash({ id }: { id: string | null }) {
  useEffect(() => {
    if (id) {
      history.replaceState(null, '', WORKSPACE_HASH_PREFIX + encodeURIComponent(id));
    } else if (location.hash.startsWith(WORKSPACE_HASH_PREFIX)) {
      history.replaceState(null, '', location.pathname + location.search);
    }
  }, [id]);
  return null;
}

function Badge({ text }: { text: string }) {
  return <span class="hub-badge">{text}</span>;
}

function TabButton({ active, label, onClick, count }: { active: boolean; label: string; onClick: () => void; count?: number }) {
  return (
    <button type="button" class={`hub-tab${active ? ' active' : ''}`} onClick={onClick}>
      {label}
      {count !== undefined && <span class="hub-tab-count">{count}</span>}
    </button>
  );
}

function ContextItemRow({ item, onRemove }: { item: WorkspaceContextItem; onRemove: () => void }) {
  const kindIcon = item.kind === 'repo_path' ? 'folder' : item.kind === 'file' ? 'paperclip' : 'note';
  const kindName = item.kind === 'repo_path' ? t('boards.hub.kindRepoPath') : item.kind === 'file' ? t('boards.hub.kindFile') : t('boards.hub.kindNote');
  return (
    <div class="hub-context-item">
      <span class="hub-context-kind" title={kindName}><Icon name={kindIcon} /></span>
      <div class="hub-context-main">
        <strong>{item.label}{item.pinned && <span class="hub-pin" role="img" aria-label={t('boards.hub.pinned')} title={t('boards.hub.pinned')}><Icon name="pin" size={13} /></span>}</strong>
        <span class="muted">{item.value}</span>
      </div>
      <button type="button" class="icon-btn" title={t('boards.hub.remove')} onClick={onRemove}><Icon name="close" size={13} /></button>
    </div>
  );
}

const INSTRUCTIONS_MODE_LABEL: Record<InstructionsMode, string> = {
  manual: t('boards.hub.modeOptionManual'),
  suggest: t('boards.hub.modeOptionSuggest'),
  auto: t('boards.hub.modeOptionAuto'),
};

const EXTERNAL_FILE_ACCEPT = '.md,.txt,.json,.yaml,.yml,.csv,.xml,.sql,.cs,.ts,.js,.py,.svg,.png,.jpg,.jpeg,.webp,.gif,.pdf,.wav,.mp3,.m4a,.ogg,.mp4,.webm,.ttf,.otf,.woff2';

function formatDate(value?: string | null): string {
  if (!value) return '';
  const d = new Date(value);
  return Number.isNaN(d.getTime()) ? '' : d.toLocaleString(locale());
}

function SessionRow({ entry, meta, onOpen, onPin, onArchive, onRemoveFromProject, onSplit }: {
  entry: SessionEntry;
  meta: ThreadMetadata;
  onOpen: () => void;
  onPin: () => void;
  onArchive: () => void;
  onRemoveFromProject: () => void;
  onSplit: () => void;
}) {
  const { thread, group, reason, tone } = entry;
  const title = threadDisplayTitle(thread);
  const isPinned = meta.pinned;
  const isArchived = meta.archived;
  const movedFrom = meta.movedFromWorkspaceId;
  const [editingTitle, setEditingTitle] = useState(false);
  const [titleDraft, setTitleDraft] = useState('');
  const inputRef = useRef<HTMLInputElement>(null);

  const startRename = () => {
    setTitleDraft(title);
    setEditingTitle(true);
    setTimeout(() => inputRef.current?.focus(), 0);
  };

  const saveRename = async () => {
    const trimmed = titleDraft.trim();
    if (trimmed && trimmed !== title) {
      await patchThreadMeta(thread.rootId, { title: trimmed });
    }
    setEditingTitle(false);
  };

  const cancelRename = () => {
    setEditingTitle(false);
    setTitleDraft('');
  };

  const handleKeyDown = (e: KeyboardEvent) => {
    if (e.key === 'Enter') {
      e.preventDefault();
      saveRename();
    } else if (e.key === 'Escape') {
      e.preventDefault();
      cancelRename();
    }
  };

  return (
    <div class={`hub-session-row${isPinned ? ' pinned' : ''}${isArchived ? ' archived' : ''}`} draggable={true}>
      <div class="hub-session-main" onClick={editingTitle ? undefined : onOpen}>
        <span class={`hub-session-mark ${group}${tone === 'bad' ? ' bad' : ''}`} aria-hidden="true">
          {group === 'running'
            ? <SpinIcon size={14} />
            : <Icon name={tone === 'bad' ? 'close' : group === 'turn' ? 'move' : 'check'} size={14} />}
        </span>
        {editingTitle ? (
          <input
            ref={inputRef}
            type="text"
            class="hub-session-title-edit"
            value={titleDraft}
            onInput={e => setTitleDraft(e.currentTarget.value)}
            onKeyDown={handleKeyDown}
            onBlur={saveRename}
          />
        ) : (
          <span class="hub-session-title">{title}</span>
        )}
        {movedFrom && <span class="hub-moved-from" title={t('boards.hub.movedFrom', { id: movedFrom })}>← {movedFrom.slice(0, 8)}</span>}
      </div>
      {reason && <span class="hub-session-reason">{REASON_LABEL[reason] ?? reason}</span>}
      <div class="hub-session-actions">
        <button type="button" class="btn btn-sm" onClick={onPin}>{isPinned ? t('boards.hub.unpin') : t('boards.hub.pin')}</button>
        <button type="button" class="btn btn-sm" onClick={onArchive}>{isArchived ? t('boards.hub.unarchive') : t('boards.hub.archive')}</button>
        <button type="button" class="icon-btn" title={t('boards.hub.rename')} onClick={startRename}><Icon name="pencil" size={13} /></button>
        <button type="button" class="icon-btn" title={t('boards.hub.split')} onClick={onSplit}><Icon name="split" size={13} /></button>
        <button type="button" class="icon-btn" title={t('boards.hub.removeFromProject')} onClick={onRemoveFromProject}><Icon name="close" size={13} /></button>
      </div>
    </div>
  );
}

// Same limits the server enforces.
const STARTER_MAX = 12;
const STARTER_TITLE_MAX = 60;
const STARTER_PROMPT_MAX = 4000;

function StarterPromptsEditor({ saved, onSave }: {
  saved: WorkspaceStarterPrompt[];
  onSave: (list: WorkspaceStarterPrompt[]) => Promise<boolean>;
}) {
  const [draft, setDraft] = useState<WorkspaceStarterPrompt[] | null>(null);
  const [problem, setProblem] = useState('');
  const [busy, setBusy] = useState(false);
  const change = (i: number, patch: Partial<WorkspaceStarterPrompt>) =>
    setDraft((draft ?? []).map((s, n) => (n === i ? { ...s, ...patch } : s)));
  const save = async () => {
    const list = (draft ?? []).map((s) => ({ title: s.title.trim(), prompt: s.prompt.trim() })).filter((s) => s.title || s.prompt);
    if (list.some((s) => !s.title || !s.prompt)) { setProblem(t('boards.hub.starterIncomplete')); return; }
    setProblem(''); setBusy(true);
    const ok = await onSave(list);
    setBusy(false);
    if (ok) setDraft(null);
    else setProblem(t('boards.hub.starterSaveFailed'));
  };

  return (
    <div class="hub-settings-group">
      <h4>{t('boards.hub.starterTitle')}</h4>
      {draft ? (
        <div class="hub-settings-grid">
          {draft.map((s, i) => (
            <div key={i}>
              <label class="field-label" for={`starter-title-${i}`}>{t('boards.hub.starterNameLabel', { n: i + 1 })}</label>
              <input id={`starter-title-${i}`} class="field" value={s.title} maxLength={STARTER_TITLE_MAX}
                onInput={(e) => change(i, { title: e.currentTarget.value })} />
              <textarea class="field" rows={3} value={s.prompt} maxLength={STARTER_PROMPT_MAX} aria-label={t('boards.hub.starterTextAria', { n: i + 1 })}
                onInput={(e) => change(i, { prompt: e.currentTarget.value })} />
              <button type="button" class="btn btn-sm" onClick={() => setDraft(draft.filter((_, n) => n !== i))}>{t('boards.hub.remove')}</button>
            </div>
          ))}
          <div class="hub-panel-actions">
            <button type="button" class="btn" disabled={draft.length >= STARTER_MAX}
              onClick={() => setDraft([...draft, { title: '', prompt: '' }])}>{t('boards.hub.starterAdd')}</button>
            <button type="button" class="btn" onClick={() => { setDraft(null); setProblem(''); }}>{t('boards.hub.cancel')}</button>
            <button type="button" class="btn btn-primary" disabled={busy} onClick={() => { void save(); }}>{t('boards.hub.save')}</button>
          </div>
        </div>
      ) : (
        <div class="hub-settings-row">
          <div class="hub-defaults-summary">
            {saved.length ? saved.map((s, i) => <span key={i} title={s.prompt}>{s.title}</span>) : <span class="muted">{t('boards.hub.starterNone')}</span>}
          </div>
          <button type="button" class="btn btn-sm"
            onClick={() => setDraft(saved.length ? saved.map((s) => ({ ...s })) : [{ title: '', prompt: '' }])}>{t('boards.hub.edit')}</button>
        </div>
      )}
      {problem && <p class="t-bad" role="alert">{problem}</p>}
      <p class="muted hub-settings-desc">{t('boards.hub.starterHelp')}</p>
    </div>
  );
}

export function WorkspaceHub({ id }: { id: string }) {
  const [detail, setDetail] = useState<WorkspaceDetail | null>(null);
  const [loading, setLoading] = useState(true);
  const [activeTab, setActiveTab] = useState<'instructions' | 'knowledge' | 'memory' | 'settings' | 'sessions'>('instructions');
  const [sessionsFilter, setSessionsFilter] = useState<'active' | 'pinned' | 'archived'>('active');
  const [sessionsSearch, setSessionsSearch] = useState('');
  const [editName, setEditName] = useState(false);
  const [nameDraft, setNameDraft] = useState('');
  const [editDesc, setEditDesc] = useState(false);
  const [descDraft, setDescDraft] = useState('');
  const [editInstructions, setEditInstructions] = useState(false);
  const [instructionsDraft, setInstructionsDraft] = useState('');
  const [instructionsModeDraft, setInstructionsModeDraft] = useState<InstructionsMode>('manual');
  const [refreshing, setRefreshing] = useState(false);
  const [instructionsBusy, setInstructionsBusy] = useState(false);
  const [newContextKind, setNewContextKind] = useState<'repo_path' | 'note' | 'file'>('repo_path');
  const [newContextLabel, setNewContextLabel] = useState('');
  const [newContextValue, setNewContextValue] = useState('');
  const [uploadName, setUploadName] = useState('');
  const [uploadContent, setUploadContent] = useState('');
  const [uploading, setUploading] = useState(false);
  const [editMemoryMode, setEditMemoryMode] = useState(false);
  const [memoryModeDraft, setMemoryModeDraft] = useState<'inherit' | 'project_only'>('inherit');
  const [editDefaults, setEditDefaults] = useState(false);
  const [editInstructionsMode, setEditInstructionsMode] = useState(false);
  const [defaultWorkerDraft, setDefaultWorkerDraft] = useState('');
  const [defaultModelDraft, setDefaultModelDraft] = useState('');
  const [testCommandDraft, setTestCommandDraft] = useState('');
  const [buildCommandDraft, setBuildCommandDraft] = useState('');
  const [autoMergeDraft, setAutoMergeDraft] = useState(false);
  const [defaultBaseRefDraft, setDefaultBaseRefDraft] = useState('');
  const [defaultModeDraft, setDefaultModeDraft] = useState<WorkspaceMode>('code');
  const [mcpServersDraft, setMcpServersDraft] = useState<string[]>([]);
  const [mcpCatalog, setMcpCatalog] = useState<McpServerCatalogItem[]>([]);
  const [showDeleteConfirm, setShowDeleteConfirm] = useState(false);
  const [showPause, setShowPause] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [success, setSuccess] = useState<string | null>(null);

  // Composer fields for new session in this workspace
  const [composerText, setComposerText] = useState('');
  const [composerTurn, setComposerTurn] = useState<TurnMode>('auto');
  const [composerWorker, setComposerWorker] = useState<string>('auto');

  useEffect(() => {
    const load = async () => {
      setLoading(true);
      const d = await loadWorkspaceDetail(id);
      setDetail(d);
      setLoading(false);
    };
    load();
  }, [id]);

  useEffect(() => {
    loadMcpServers().then(setMcpCatalog).catch(() => setMcpCatalog([]));
  }, []);

  useEffect(() => {
    if (detail) {
      setNameDraft(detail.workspace.name ?? '');
      setDescDraft(detail.workspace.description ?? '');
      setInstructionsDraft(detail.workspace.instructions ?? '');
      setInstructionsModeDraft((detail.workspace.instructionsMode as InstructionsMode) ?? 'manual');
      setMemoryModeDraft((detail.workspace.memoryMode as 'inherit' | 'project_only') ?? 'inherit');
      setDefaultWorkerDraft(detail.workspace.defaultWorker ?? '');
      setDefaultModelDraft(detail.workspace.defaultModel ?? '');
      setTestCommandDraft(detail.workspace.testCommand ?? '');
      setBuildCommandDraft(detail.workspace.buildCommand ?? '');
      setAutoMergeDraft(detail.workspace.autoMerge ?? false);
      setDefaultBaseRefDraft(detail.workspace.defaultBaseRef ?? '');
      setDefaultModeDraft((detail.workspace.defaultMode as WorkspaceMode) ?? 'code');
      setMcpServersDraft(detail.workspace.mcpServers ?? []);
      setComposerTurn(detail.workspace.defaultMode === 'chat' ? 'talk' : 'auto');
    }
  }, [detail]);

  // Close hub when navigating away
  useEffect(() => {
    const onHashChange = () => {
      if (!location.hash.startsWith(WORKSPACE_HASH_PREFIX + encodeURIComponent(id))) {
        openWorkspaceHub(null);
      }
    };
    window.addEventListener('hashchange', onHashChange);
    return () => window.removeEventListener('hashchange', onHashChange);
  }, [id]);

  const clearMessages = () => {
    setError(null);
    setSuccess(null);
    setTimeout(() => { setError(null); setSuccess(null); }, 3000);
  };

  const handleSaveName = async () => {
    if (!detail || !nameDraft.trim()) return;
    const updated = await updateWorkspace(id, { ...detail.workspace, name: nameDraft.trim() });
    if (updated) {
      setDetail(updated);
      setEditName(false);
      setSuccess(t('boards.hub.nameSaved'));
    } else {
      setError(t('boards.hub.nameFailed'));
    }
    clearMessages();
  };

  const handleSaveDesc = async () => {
    if (!detail) return;
    const updated = await updateWorkspace(id, { ...detail.workspace, description: descDraft.trim() || null });
    if (updated) {
      setDetail(updated);
      setEditDesc(false);
      setSuccess(t('boards.hub.descSaved'));
    } else {
      setError(t('boards.hub.descFailed'));
    }
    clearMessages();
  };

  const handleSaveInstructions = async () => {
    if (!detail) return;
    const updated = await updateWorkspace(id, { ...detail.workspace, instructions: instructionsDraft.trim() || null });
    if (updated) {
      setDetail(updated);
      setEditInstructions(false);
      setSuccess(t('boards.hub.instructionsSaved'));
    } else {
      setError(t('boards.hub.instructionsFailed'));
    }
    clearMessages();
  };

  const handleSaveInstructionsMode = async () => {
    if (!detail) return;
    const updated = await updateWorkspace(id, {
      ...detail.workspace,
      instructionsMode: instructionsModeDraft,
    });
    if (updated) {
      setDetail(updated);
      setEditInstructionsMode(false);
      setSuccess(t('boards.hub.instructionsModeSaved'));
    } else {
      setError(t('boards.hub.instructionsModeFailed'));
    }
    clearMessages();
  };

  const handleRefreshInstructions = async () => {
    setRefreshing(true);
    try {
      const result = await refreshWorkspaceInstructions(id, false);
      if (!result) {
        setError(t('boards.hub.refreshFailed'));
      } else if (result.updated) {
        setDetail(result.workspace);
        setSuccess(result.applied ? t('boards.hub.refreshApplied') : t('boards.hub.refreshProposed'));
      } else {
        setSuccess(result.reason ?? t('boards.hub.refreshNotNeeded'));
      }
    } finally {
      setRefreshing(false);
      clearMessages();
    }
  };

  const handleInstructionsAction = async (action: 'accept' | 'discard' | 'revert') => {
    setInstructionsBusy(true);
    try {
      const updated = action === 'accept'
        ? await acceptWorkspaceInstructions(id)
        : action === 'discard'
          ? await discardWorkspaceInstructions(id)
          : await revertWorkspaceInstructions(id);
      if (updated) {
        setDetail(updated);
        setSuccess(
          action === 'accept' ? t('boards.hub.proposalApplied') : action === 'discard' ? t('boards.hub.proposalDiscarded') : t('boards.hub.instructionsReverted')
        );
      } else {
        setError(t('boards.hub.instructionsActionFailed'));
      }
    } finally {
      setInstructionsBusy(false);
      clearMessages();
    }
  };

  const handleSaveMemoryMode = async () => {
    if (!detail) return;
    const updated = await updateWorkspace(id, { ...detail.workspace, memoryMode: memoryModeDraft });
    if (updated) {
      setDetail(updated);
      setEditMemoryMode(false);
      setSuccess(t('boards.hub.memoryModeSaved'));
    } else {
      setError(t('boards.hub.memoryModeFailed'));
    }
    clearMessages();
  };

  const handleSaveDefaults = async () => {
    if (!detail) return;
    const updated = await updateWorkspace(id, {
      ...detail.workspace,
      defaultWorker: defaultWorkerDraft.trim() || null,
      defaultModel: defaultModelDraft.trim() || null,
      testCommand: testCommandDraft.trim() || null,
      buildCommand: buildCommandDraft.trim() || null,
      autoMerge: autoMergeDraft,
      defaultBaseRef: defaultBaseRefDraft.trim() || null,
      defaultMode: defaultModeDraft,
      mcpServers: mcpServersDraft,
    });
    if (updated) {
      setDetail(updated);
      setEditDefaults(false);
      setSuccess(t('boards.hub.defaultsSaved'));
    } else {
      setError(t('boards.hub.defaultsFailed'));
    }
    clearMessages();
  };

  const toggleMcpServer = (name: string) => {
    setMcpServersDraft(prev => prev.includes(name) ? prev.filter(n => n !== name) : [...prev, name]);
  };

  const handleAddContext = async () => {
    if (!detail || !newContextLabel.trim() || !newContextValue.trim()) return;
    const item = await addWorkspaceContext(id, { kind: newContextKind, label: newContextLabel.trim(), value: newContextValue.trim() });
    if (item) {
      setDetail({ ...detail, contextItems: [...detail.contextItems, item] });
      setNewContextLabel('');
      setNewContextValue('');
      setSuccess(t('boards.hub.contextAdded'));
    } else {
      setError(t('boards.hub.contextAddFailed'));
    }
    clearMessages();
  };

  const handleUploadFile = async (file: File) => {
    setUploading(true);
    try {
      const item = await uploadWorkspaceFile(id, file.name, file);
      if (item) {
        setDetail(d => (d ? { ...d, contextItems: [...d.contextItems, item] } : d));
        setSuccess(t('boards.hub.fileAdded', { name: file.name }));
      } else {
        setError(t('boards.hub.fileSendFailed', { name: file.name }));
      }
    } catch {
      setError(t('boards.hub.fileReadFailed'));
    } finally {
      setUploading(false);
      clearMessages();
    }
  };

  const handleAddTextFile = async () => {
    if (!uploadName.trim() || !uploadContent.trim()) return;
    setUploading(true);
    try {
      const item = await uploadWorkspaceFile(id, uploadName.trim(), uploadContent);
      if (item) {
        setDetail(d => (d ? { ...d, contextItems: [...d.contextItems, item] } : d));
        setUploadName('');
        setUploadContent('');
        setSuccess(t('boards.hub.textFileAdded'));
      } else {
        setError(t('boards.hub.textFileFailed'));
      }
    } finally {
      setUploading(false);
      clearMessages();
    }
  };

  const handleRemoveContext = async (itemId: string) => {
    if (!detail) return;
    const ok = await removeWorkspaceContext(id, itemId);
    if (ok) {
      setDetail({ ...detail, contextItems: detail.contextItems.filter(i => i.id !== itemId) });
      setSuccess(t('boards.hub.contextRemoved'));
    } else {
      setError(t('boards.hub.contextRemoveFailed'));
    }
    clearMessages();
  };

  const handleArchive = async () => {
    if (!detail) return;
    const archived = !detail.workspace.archivedAt;
    const updated = await updateWorkspace(id, { ...detail.workspace, archived: archived });
    if (updated) {
      setDetail(updated);
      setSuccess(archived ? t('boards.hub.projectArchived') : t('boards.hub.projectUnarchived'));
    } else {
      setError(t('boards.hub.archiveFailed'));
    }
    clearMessages();
  };

  const handleResume = async () => {
    try {
      setDetail(await setWorkspacePause(id, null));
      setSuccess(t('boards.hub.pauseResumed'));
    } catch {
      setError(t('boards.hub.pauseFailed'));
    }
    clearMessages();
  };

  const handleDelete = async () => {
    const ok = await deleteWorkspace(id);
    if (ok) {
      openWorkspaceHub(null);
      history.replaceState(null, '', location.pathname + location.search);
      setSuccess(t('boards.hub.projectDeleted'));
    } else {
      setError(t('boards.hub.deleteFailed'));
    }
    clearMessages();
  };

  const handleNewSession = async () => {
    if (!detail) return;
    const promptText = composerText.trim();
    const args = buildQuickComposerArgs(composerTurn, composerWorker as WorkerChoice, !!detail.workspace.repoPath, !!promptText);
    newSession(detail.workspace.repoPath ?? undefined, {
      workspaceId: id,
      baseRef: detail.workspace.defaultBaseRef ?? undefined,
      initialPrompt: promptText || undefined,
      defaultMode: args.defaultMode,
    });
    openWorkspaceHub(null);
    setComposerText('');
    if (promptText) {
      const sessionKey = focused.value;
      sendPrompt(sessionKey, promptText, args.mode, args.planOverride, args.workerOverride).catch((e) => setPaneError(sessionKey, (e as Error).message));
    }
    clearMessages();
  };

  const handleComposerKeyDown = (e: KeyboardEvent) => {
    if (e.key === 'Enter' && !e.shiftKey) {
      e.preventDefault();
      handleNewSession();
    }
  };

  // Sessions list - filter by workspace
  const storeThreads = threads.value;

  // Compute sessions for this workspace from threadMetaMap
  const sessions = Object.entries(threadMetaMap.value as Record<string, ThreadMetadata>)
    .filter(([, meta]) => meta.workspaceId === id)
    .map(([rootId, meta]) => {
      const thread = storeThreads.find(item => item.rootId === rootId);
      return thread ? { thread, meta } : null;
    })
    .filter((x): x is { thread: Thread; meta: ThreadMetadata } => x !== null);

  const filteredSessions = sessions
    .filter(({ meta }) => {
      if (sessionsFilter === 'pinned') return meta.pinned;
      if (sessionsFilter === 'archived') return meta.archived;
      return !meta.archived;
    })
    .filter(({ thread }) => {
      if (!sessionsSearch) return true;
      const title = threadDisplayTitle(thread).toLowerCase();
      return title.includes(sessionsSearch.toLowerCase());
    });

  // The filter already chose the sessions, so the archived flag is dropped: groupSessions would hide them.
  const groups = groupSessions(
    filteredSessions.map(s => s.thread),
    Object.fromEntries(filteredSessions.map(s => [s.thread.rootId, { ...s.meta, archived: false }])),
    attentionMap.value,
    { live: liveSummary },
  );
  const metaOf = new Map(filteredSessions.map(s => [s.thread.rootId, s.meta]));

  const activeCount = sessions.filter(s => !s.meta.archived && !s.meta.pinned).length;
  const pinnedCount = sessions.filter(s => s.meta.pinned).length;
  const archivedCount = sessions.filter(s => s.meta.archived).length;

  if (loading) {
    return (
      <div role="region" class="hub hub-loading" aria-label={t('boards.hub.loadingAria')}>
        <div class="hub-spinner" aria-busy="true">{t('boards.hub.loading')}</div>
      </div>
    );
  }

  if (!detail) {
    return (
      <div role="region" class="hub" aria-label={t('boards.hub.notFound')}>
        <div class="hub-empty">
          <h2>{t('boards.hub.notFound')}</h2>
          <p class="muted">{t('boards.hub.notFoundHelp')}</p>
        </div>
      </div>
    );
  }

  const ws = detail.workspace;
  const isArchived = !!ws.archivedAt;
  const paused = isPaused(ws);

  return (
    <>
      <SyncHash id={id} />
      <div role="region" class="hub" aria-label={t('boards.hub.projectAria', { name: ws.name })}>
        <header class="hub-header">
          <div class="hub-header-main">
            {editName ? (
              <input class="hub-name-input" value={nameDraft} onInput={e => setNameDraft(e.currentTarget.value)}
                onKeyDown={e => e.key === 'Enter' && handleSaveName()} onBlur={handleSaveName} autoFocus />
            ) : (
              <h1 class="hub-name" onDblClick={() => setEditName(true)}>{ws.name}</h1>
            )}
            {ws.description && !editDesc ? (
              <p class="hub-desc" onDblClick={() => { setDescDraft(ws.description ?? ''); setEditDesc(true); }}>{ws.description}</p>
            ) : editDesc && (
              <textarea class="hub-desc-input" value={descDraft} onInput={e => setDescDraft(e.currentTarget.value)}
                onKeyDown={e => e.key === 'Enter' && !e.shiftKey && handleSaveDesc()} onBlur={handleSaveDesc} autoFocus />
            )}
            <div class="hub-meta">
              {ws.repoPath && (
                <span class="hub-repo">
                  <Icon name="folder" size={14} />
                  <span onClick={() => openPicker(() => { /* update repo path */ })} class="hub-repo-path" title={t('boards.hub.changeRepo')}>{ws.repoPath}</span>
                </span>
              )}
              {ws.defaultBaseRef && <span class="hub-branch"><Icon name="gitMerge" size={14} /> {t('boards.hub.base', { ref: ws.defaultBaseRef })}</span>}
              <span class={`hub-memory-mode ${ws.memoryMode === 'project_only' ? 'project-only' : ''}`}>
                {t('boards.hub.memory', { mode: ws.memoryMode === 'project_only' ? t('boards.hub.memoryIsolated') : t('boards.hub.memoryInherit') })}
              </span>
              <Badge text={tn('boards.hub.contextItems', detail.contextItems.length)} />
            </div>
          </div>
          <div class="hub-header-actions">
            {paused
              ? <button type="button" class="btn btn-primary" onClick={handleResume}>{t('boards.hub.pauseResume')}</button>
              : <button type="button" class="btn" onClick={() => setShowPause(true)}>{t('boards.hub.pause')}</button>}
            <button type="button" class="btn" onClick={handleArchive}>
              {isArchived ? t('boards.hub.unarchive') : t('boards.hub.archive')}
            </button>
            <button type="button" class="btn btn-danger" onClick={() => setShowDeleteConfirm(true)}>{t('boards.hub.delete')}</button>
          </div>
        </header>

        {paused && (
          <p class="hub-paused" role="status">
            <strong>{ws.pause?.until ? t('boards.hub.pausedUntil', { when: formatDate(ws.pause.until) }) : t('boards.hub.pausedOpen')}</strong>
            {ws.pause?.reason && <> {ws.pause.reason}</>}
            <span class="muted"> {t('boards.hub.pausedHelp')}</span>
          </p>
        )}

        {showPause && (
          <PauseProjectModal id={id} onClose={() => setShowPause(false)}
            onPaused={(d) => { setDetail(d); setShowPause(false); }} />
        )}

        {showDeleteConfirm && (
          <div class="modal-back" onClick={() => setShowDeleteConfirm(false)}>
            <div class="modal" onClick={e => e.stopPropagation()}>
              <h3>{t('boards.hub.deleteQuestion')}</h3>
              <p class="muted">{t('boards.hub.deleteHelp')}</p>
              <div class="modal-btns">
                <button type="button" class="btn" onClick={() => setShowDeleteConfirm(false)}>{t('boards.hub.cancel')}</button>
                <button type="button" class="btn btn-danger" onClick={handleDelete}>{t('boards.hub.deleteConfirm')}</button>
              </div>
            </div>
          </div>
        )}

        {/* Quick composer */}
        <section class="hub-composer" aria-label={t('boards.hub.composerTitle')}>
          <div class="hub-composer-row">
            <textarea class="hub-composer-text" aria-label={t('boards.hub.composerTitle')} placeholder={t('boards.hub.composerPlaceholder')}
              value={composerText} onInput={e => setComposerText(e.currentTarget.value)} onKeyDown={handleComposerKeyDown} rows={2} />
            <div class="hub-composer-foot">
            <div class="hub-composer-pills">
              {ws.repoPath ? (
                <MenuPill
                  value={composerTurn}
                  options={TURN_MODES.map(m => ({ value: m.id, label: m.label, hint: m.hint }))}
                  onChange={setComposerTurn}
                  label={t('boards.hub.turnMode')}
                  title={t('boards.hub.turnMode')}
                />
              ) : (
                <span class="muted hub-composer-note">{t('boards.hub.noFolder')}</span>
              )}
              <MenuPill
                value={composerWorker}
                options={[
                  { value: 'auto', label: t('boards.hub.workerAuto') },
                  { value: 'dsh', label: 'dsh' },
                  { value: 'opencode', label: 'opencode' },
                  { value: 'codex', label: 'codex' },
                  { value: 'claude', label: 'claude' },
                ]}
                onChange={setComposerWorker}
                label={t('boards.hub.worker')}
                aria-label={t('boards.hub.worker')}
              />
            </div>
            <button type="button" class="btn btn-primary" onClick={handleNewSession}>{t('boards.hub.newSession')}</button>
            </div>
          </div>
        </section>

        {/* Context tabs */}
        <nav class="hub-tabs" role="tablist" aria-label={t('boards.hub.tabsAria')}>
          <TabButton active={activeTab === 'instructions'} label={t('boards.hub.tabInstructions')} onClick={() => setActiveTab('instructions')} />
          <TabButton active={activeTab === 'knowledge'} label={t('boards.hub.tabKnowledge')} onClick={() => setActiveTab('knowledge')} count={detail.contextItems.length} />
          <TabButton active={activeTab === 'memory'} label={t('boards.hub.tabMemory')} onClick={() => setActiveTab('memory')} />
          <TabButton active={activeTab === 'settings'} label={t('boards.hub.tabSettings')} onClick={() => setActiveTab('settings')} />
          <TabButton active={activeTab === 'sessions'} label={t('boards.hub.tabSessions')} onClick={() => setActiveTab('sessions')} count={sessions.length} />
        </nav>

        {activeTab === 'instructions' && (
          <section class="hub-panel" aria-label={t('boards.hub.instructionsAria')}>
            <div class="hub-settings-group">
              <h4>{t('boards.hub.instructionsMode')}</h4>
              {editInstructionsMode ? (
                <div class="hub-settings-row">
                  <label class="hub-radio"><input type="radio" name="instructionsMode" value="manual" checked={instructionsModeDraft === 'manual'} onChange={() => setInstructionsModeDraft('manual')} /> {t('boards.hub.manual')}</label>
                  <label class="hub-radio"><input type="radio" name="instructionsMode" value="suggest" checked={instructionsModeDraft === 'suggest'} onChange={() => setInstructionsModeDraft('suggest')} /> {t('boards.hub.suggest')}</label>
                  <label class="hub-radio"><input type="radio" name="instructionsMode" value="auto" checked={instructionsModeDraft === 'auto'} onChange={() => setInstructionsModeDraft('auto')} /> {t('boards.hub.auto')}</label>
                  <div class="hub-panel-actions">
                    <button type="button" class="btn" onClick={() => { setInstructionsModeDraft((ws.instructionsMode as InstructionsMode) ?? 'manual'); setEditInstructionsMode(false); }}>{t('boards.hub.cancel')}</button>
                    <button type="button" class="btn btn-primary" onClick={handleSaveInstructionsMode}>{t('boards.hub.save')}</button>
                  </div>
                </div>
              ) : (
                <div class="hub-settings-row">
                  <span class="hub-current-value">{(INSTRUCTIONS_MODE_LABEL[(ws.instructionsMode as InstructionsMode) ?? 'manual'] ?? ws.instructionsMode ?? t('boards.hub.manual'))}</span>
                  <button type="button" class="btn btn-sm" onClick={() => { setInstructionsModeDraft((ws.instructionsMode as InstructionsMode) ?? 'manual'); setEditInstructionsMode(true); }}>{t('boards.hub.edit')}</button>
                </div>
              )}
              <p class="muted hub-settings-desc">
                <strong>{t('boards.hub.manualLead')}</strong> {t('boards.hub.manualHelp')}<br/>
                <strong>{t('boards.hub.suggestLead')}</strong> {t('boards.hub.suggestHelp')}<br/>
                <strong>{t('boards.hub.autoLead')}</strong> {t('boards.hub.autoHelp')}
              </p>
              <div class="hub-panel-actions">
                <button type="button" class="btn" disabled={refreshing} onClick={handleRefreshInstructions}>
                  {refreshing ? t('boards.hub.refreshing') : t('boards.hub.refresh')}
                </button>
                {ws.previousInstructions != null && (
                  <button type="button" class="btn" disabled={instructionsBusy} onClick={() => handleInstructionsAction('revert')}>{t('boards.hub.revert')}</button>
                )}
                <span class="muted hub-settings-desc">
                  {tn('boards.hub.sinceUpdate', ws.jobsSinceInstructionsUpdate ?? 0)}
                  {ws.instructionsUpdatedAt ? ` · ${formatDate(ws.instructionsUpdatedAt)}` : ''}
                </span>
              </div>
            </div>

            {ws.pendingInstructions != null && (
              <div class="hub-settings-group hub-instructions-pending">
                <h4>{t('boards.hub.pending')}</h4>
                {ws.pendingInstructionsReason && <p class="muted">{ws.pendingInstructionsReason}</p>}
                {ws.pendingInstructionsAt && <p class="muted hub-settings-desc">{t('boards.hub.generatedAt', { date: formatDate(ws.pendingInstructionsAt) })}</p>}
                <MarkdownView html={markdownHtml(ws.pendingInstructions)} />
                <div class="hub-panel-actions">
                  <button type="button" class="btn" disabled={instructionsBusy} onClick={() => handleInstructionsAction('discard')}>{t('boards.hub.discard')}</button>
                  <button type="button" class="btn btn-primary" disabled={instructionsBusy} onClick={() => handleInstructionsAction('accept')}>{t('boards.hub.applyProposal')}</button>
                </div>
              </div>
            )}

            <div class="hub-settings-group">
              <h4>{t('boards.hub.activeInstructions')}</h4>
              {editInstructions ? (
              <div class="hub-edit-instructions">
                <textarea class="hub-instructions-text" value={instructionsDraft} onInput={e => setInstructionsDraft(e.currentTarget.value)}
                  placeholder={t('boards.hub.instructionsPlaceholder')} rows={12} />
                <div class="hub-panel-actions">
                  <button type="button" class="btn" onClick={() => { setInstructionsDraft(ws.instructions ?? ''); setEditInstructions(false); }}>{t('boards.hub.cancel')}</button>
                  <button type="button" class="btn btn-primary" onClick={handleSaveInstructions}>{t('boards.hub.save')}</button>
                </div>
              </div>
            ) : (
              <div class="hub-instructions-view">
                {ws.instructions ? (
                  <MarkdownView html={markdownHtml(ws.instructions)} />
                ) : (
                  <p class="muted">{t('boards.hub.noInstructions')}</p>
                )}
                <button type="button" class="btn btn-sm" onClick={() => { setInstructionsDraft(ws.instructions ?? ''); setEditInstructions(true); }}>{t('boards.hub.edit')}</button>
              </div>
            )}
            </div>
          </section>
        )}

        {activeTab === 'knowledge' && (
          <section class="hub-panel" aria-label={t('boards.hub.knowledgeAria')}>
            <div class="hub-knowledge-add">
              <h4>{t('boards.hub.externalFile')}</h4>
              <div class="hub-file-drop">
                <input type="file" accept={EXTERNAL_FILE_ACCEPT} disabled={uploading}
                  onChange={e => { const file = e.currentTarget.files?.[0]; if (file) void handleUploadFile(file); e.currentTarget.value = ''; }} />
                <span class="muted">{uploading ? t('boards.hub.sending') : t('boards.hub.sendHelp')}</span>
              </div>
              <div class="hub-knowledge-form">
                <input class="field" placeholder={t('boards.hub.fileNamePlaceholder')} value={uploadName} onInput={e => setUploadName(e.currentTarget.value)} />
                <textarea class="field" placeholder={t('boards.hub.fileContentPlaceholder')} rows={4} value={uploadContent} onInput={e => setUploadContent(e.currentTarget.value)} />
                <button type="button" class="btn" disabled={uploading} onClick={handleAddTextFile}>{t('boards.hub.addText')}</button>
              </div>
            </div>
            <div class="hub-knowledge-add">
              <h4>{t('boards.hub.addKnowledge')}</h4>
              <div class="hub-knowledge-form">
                <select class="field" value={newContextKind} onChange={e => setNewContextKind(e.currentTarget.value as any)}>
                  <option value="repo_path">{t('boards.hub.optionRepoPath')}</option>
                  <option value="note">{t('boards.hub.optionNote')}</option>
                  <option value="file">{t('boards.hub.optionFile')}</option>
                </select>
                <input class="field" placeholder={t('boards.hub.labelPlaceholder')} value={newContextLabel} onInput={e => setNewContextLabel(e.currentTarget.value)} />
                <input class="field" placeholder={newContextKind === 'repo_path' ? t('boards.hub.repoPathPlaceholder') : t('boards.hub.notePlaceholder')} value={newContextValue} onInput={e => setNewContextValue(e.currentTarget.value)} />
                <button type="button" class="btn btn-primary" onClick={handleAddContext}>{t('boards.hub.add')}</button>
              </div>
            </div>
            <div class="hub-knowledge-list">
              {detail.contextItems.length === 0 ? (
                <p class="muted">{t('boards.hub.noKnowledge')}</p>
              ) : (
                detail.contextItems
                  .sort((a, b) => (b.pinned ? 1 : 0) - (a.pinned ? 1 : 0) || a.sortOrder - b.sortOrder)
                  .map(item => (
                    <ContextItemRow key={item.id} item={item} onRemove={() => handleRemoveContext(item.id)} />
                  ))
              )}
            </div>
          </section>
        )}

        {activeTab === 'memory' && <MemoryPanel key={ws.id} repoPath={ws.repoPath} workspaceId={ws.id} />}

        {activeTab === 'settings' && (
          <section class="hub-panel" aria-label={t('boards.hub.settingsAria')}>
            <div class="hub-settings-group">
              <h4>{t('boards.hub.memoryMode')}</h4>
              {editMemoryMode ? (
                <div class="hub-settings-row">
                  <label class="hub-radio"><input type="radio" name="memoryMode" value="inherit" checked={memoryModeDraft === 'inherit'} onChange={() => setMemoryModeDraft('inherit')} /> {t('boards.hub.memoryOptionInherit')}</label>
                  <label class="hub-radio"><input type="radio" name="memoryMode" value="project_only" checked={memoryModeDraft === 'project_only'} onChange={() => setMemoryModeDraft('project_only')} /> {t('boards.hub.memoryOptionProjectOnly')}</label>
                  <div class="hub-panel-actions">
                    <button type="button" class="btn" onClick={() => { setMemoryModeDraft(ws.memoryMode as 'inherit' | 'project_only'); setEditMemoryMode(false); }}>{t('boards.hub.cancel')}</button>
                    <button type="button" class="btn btn-primary" onClick={handleSaveMemoryMode}>{t('boards.hub.save')}</button>
                  </div>
                </div>
              ) : (
                <div class="hub-settings-row">
                  <span class="hub-current-value">{ws.memoryMode === 'project_only' ? t('boards.hub.memoryOptionProjectOnly') : t('boards.hub.memoryOptionInherit')}</span>
                  <button type="button" class="btn btn-sm" onClick={() => setEditMemoryMode(true)}>{t('boards.hub.edit')}</button>
                </div>
              )}
              <p class="muted hub-settings-desc">
                <strong>inherit:</strong> {t('boards.hub.memoryInheritHelp')}<br/>
                <strong>project_only:</strong> {t('boards.hub.memoryProjectOnlyHelp')}
              </p>
            </div>

            <div class="hub-settings-group">
              <h4>{t('boards.hub.defaults')}</h4>
              {editDefaults ? (
                <div class="hub-settings-grid">
                  <div>
                    <label class="field-label">{t('boards.hub.defaultWorker')}</label>
                    <input class="field" value={defaultWorkerDraft} onInput={e => setDefaultWorkerDraft(e.currentTarget.value)} placeholder={t('boards.hub.defaultWorkerPlaceholder')} />
                  </div>
                  <div>
                    <label class="field-label">{t('boards.hub.defaultModel')}</label>
                    <input class="field" value={defaultModelDraft} onInput={e => setDefaultModelDraft(e.currentTarget.value)} placeholder={t('boards.hub.defaultModelPlaceholder')} />
                  </div>
                  <div>
                    <label class="field-label">{t('boards.hub.defaultBaseRef')}</label>
                    <input class="field" value={defaultBaseRefDraft} onInput={e => setDefaultBaseRefDraft(e.currentTarget.value)} placeholder={t('boards.hub.defaultBaseRefPlaceholder')} />
                  </div>
                  <div>
                    <label class="field-label">{t('boards.hub.testCommand')}</label>
                    <input class="field" value={testCommandDraft} onInput={e => setTestCommandDraft(e.currentTarget.value)} placeholder={t('boards.hub.testCommandPlaceholder')} />
                  </div>
                  <div>
                    <label class="field-label">{t('boards.hub.buildCommand')}</label>
                    <input class="field" value={buildCommandDraft} onInput={e => setBuildCommandDraft(e.currentTarget.value)} placeholder={t('boards.hub.buildCommandPlaceholder')} />
                  </div>
                  <div class="hub-checkbox-row">
                    <label class="hub-checkbox"><input type="checkbox" checked={autoMergeDraft} onChange={e => setAutoMergeDraft(e.currentTarget.checked)} /> {t('boards.hub.autoMerge')}</label>
                  </div>
                  <div class="hub-checkbox-row">
                    <label class="hub-checkbox"><input type="checkbox" checked={defaultModeDraft === 'chat'} onChange={e => setDefaultModeDraft(e.currentTarget.checked ? 'chat' : 'code')} /> {t('boards.hub.startInTalk')}</label>
                  </div>
                  <div>
                    <label class="field-label">{t('boards.hub.mcpServers')}</label>
                    {mcpCatalog.length === 0 ? (
                      <p class="muted">{t('boards.hub.noMcpServers')}</p>
                    ) : (
                      <div class="hub-checkbox-row" style={{ flexDirection: 'column', alignItems: 'flex-start', gap: '4px' }}>
                        {mcpCatalog.map(s => (
                          <label key={s.name} class="hub-checkbox">
                            <input type="checkbox" checked={mcpServersDraft.includes(s.name)} onChange={() => toggleMcpServer(s.name)} />
                            {s.name} <span class="muted">({s.type}{s.url ? `: ${s.url}` : s.command ? `: ${s.command}` : ''})</span>
                          </label>
                        ))}
                      </div>
                    )}
                    <p class="muted">{t('boards.hub.mcpHelp')}</p>
                  </div>
                  <div class="hub-panel-actions">
                    <button type="button" class="btn" onClick={() => {
                      setDefaultWorkerDraft(ws.defaultWorker ?? '');
                      setDefaultModelDraft(ws.defaultModel ?? '');
                      setDefaultBaseRefDraft(ws.defaultBaseRef ?? '');
                      setTestCommandDraft(ws.testCommand ?? '');
                      setBuildCommandDraft(ws.buildCommand ?? '');
                      setAutoMergeDraft(ws.autoMerge ?? false);
                      setDefaultModeDraft((ws.defaultMode as WorkspaceMode) ?? 'code');
                      setMcpServersDraft(ws.mcpServers ?? []);
                      setEditDefaults(false);
                    }}>{t('boards.hub.cancel')}</button>
                    <button type="button" class="btn btn-primary" onClick={handleSaveDefaults}>{t('boards.hub.save')}</button>
                  </div>
                </div>
              ) : (
                <div class="hub-settings-row">
                  <div class="hub-defaults-summary">
                    {ws.defaultWorker && <span><strong>{t('boards.hub.summaryWorker')}</strong> {ws.defaultWorker}</span>}
                    {ws.defaultModel && <span><strong>{t('boards.hub.summaryModel')}</strong> {ws.defaultModel}</span>}
                    {ws.defaultBaseRef && <span><strong>{t('boards.hub.summaryBaseRef')}</strong> {ws.defaultBaseRef}</span>}
                    {ws.testCommand && <span><strong>{t('boards.hub.summaryTest')}</strong> {ws.testCommand}</span>}
                    {ws.buildCommand && <span><strong>{t('boards.hub.summaryBuild')}</strong> {ws.buildCommand}</span>}
                    {ws.autoMerge && <span><strong>{t('boards.hub.summaryAutoMerge')}</strong> {t('boards.hub.on')}</span>}
                    <span><strong>{t('boards.hub.summaryStartsIn')}</strong> {ws.defaultMode === 'chat' ? t('boards.hub.talkOnly') : t('boards.hub.modeAuto')}</span>
                    {ws.mcpServers && ws.mcpServers.length > 0 && <span><strong>{t('boards.hub.summaryMcp')}</strong> {ws.mcpServers.join(', ')}</span>}
                  </div>
                  <button type="button" class="btn btn-sm" onClick={() => setEditDefaults(true)}>{t('boards.hub.edit')}</button>
                </div>
              )}
            </div>

            <StarterPromptsEditor key={ws.id} saved={ws.starterPrompts ?? []}
              onSave={async (starterPrompts) => {
                const updated = await updateWorkspace(id, { ...ws, starterPrompts });
                if (updated) setDetail(updated);
                return !!updated;
              }} />

            <div class="hub-settings-group">
              <h4>{t('boards.hub.linkedRepo')}</h4>
              <div class="hub-settings-row">
                {ws.repoPath ? (
                  <span class="hub-repo-path">{ws.repoPath}</span>
                ) : (
                  <span class="muted">{t('boards.hub.noLinkedRepo')}</span>
                )}
                <button type="button" class="btn btn-sm" onClick={() => openPicker(async (path) => {
                  if (!detail) return;
                  const updated = await updateWorkspace(id, { ...detail.workspace, repoPath: path });
                  if (updated) setDetail(updated);
                })}>
                  <Icon name="folder" size={14} /> {ws.repoPath ? t('boards.hub.change') : t('boards.hub.choose')}
                </button>
              </div>
            </div>
          </section>
        )}

        {activeTab === 'sessions' && (
          <section class="hub-panel" aria-label={t('boards.hub.sessionsAria')}>
            <div class="hub-sessions-toolbar">
              <input class="field hub-search" type="search" placeholder={t('boards.hub.filterPlaceholder')} value={sessionsSearch} onInput={e => setSessionsSearch(e.currentTarget.value)} />
              <div class="hub-sessions-filter" role="tablist" aria-label={t('boards.hub.filterAria')}>
                <button type="button" role="tab" class={`chip${sessionsFilter === 'active' ? ' sel' : ''}`} onClick={() => setSessionsFilter('active')}>{t('boards.hub.filterActive', { n: activeCount })}</button>
                <button type="button" role="tab" class={`chip${sessionsFilter === 'pinned' ? ' sel' : ''}`} onClick={() => setSessionsFilter('pinned')}>{t('boards.hub.filterPinned', { n: pinnedCount })}</button>
                <button type="button" role="tab" class={`chip${sessionsFilter === 'archived' ? ' sel' : ''}`} onClick={() => setSessionsFilter('archived')}>{t('boards.hub.filterArchived', { n: archivedCount })}</button>
              </div>
            </div>
            <div class="hub-sessions-list">
              {filteredSessions.length === 0 ? (
                <p class="muted">{t('boards.hub.noSessions')}</p>
              ) : (
                groups.map(group => (
                  <div class="hub-sessions-group" key={group.id}>
                    <h4>{group.title}</h4>
                    {group.items.map(entry => {
                      const { thread } = entry;
                      const meta = metaOf.get(thread.rootId)!;
                      return (
                        <SessionRow
                          key={thread.rootId}
                          entry={entry}
                          meta={meta}
                          onOpen={() => { openSession(thread.rootId); openWorkspaceHub(null); }}
                          onPin={() => patchThreadMeta(thread.rootId, { pinned: !meta.pinned })}
                          onArchive={() => patchThreadMeta(thread.rootId, { archived: !meta.archived })}
                          onRemoveFromProject={() => patchThreadMeta(thread.rootId, { clearWorkspace: true })}
                          onSplit={async () => {
                            const seed = await splitThread(thread.rootId);
                            if (seed && detail) {
                              newSession(detail.workspace.repoPath ?? undefined, {
                                workspaceId: id,
                                baseRef: seed.suggestedBaseRef ?? detail.workspace.defaultBaseRef ?? undefined,
                                initialPrompt: seed.summaryCheckpoint || undefined,
                                defaultMode: detail.workspace.repoPath ? detail.workspace.defaultMode : 'chat',
                              });
                              openWorkspaceHub(null);
                            }
                          }}
                        />
                      );
                    })}
                  </div>
                ))
              )}
            </div>
          </section>
        )}

        {error && <div class="hub-error" role="alert">{error}</div>}
        {success && <div class="hub-success" role="status">{success}</div>}
      </div>
    </>
  );
}
