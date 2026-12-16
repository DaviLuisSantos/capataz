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
} from './workspaces';
import {
  threads,
  attentionMap,
  liveSummary,
} from './store';
import { SpinIcon } from './Rail';
import { groupSessions, type SessionEntry } from './sessionList';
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

function Badge({ count, label }: { count: number; label: string }) {
  return <span class="hub-badge">{count} {label}</span>;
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
  const kindLabel = item.kind === 'repo_path' ? '📁' : item.kind === 'file' ? '📎' : '📝';
  const kindName = item.kind === 'repo_path' ? 'Caminho do repositório' : item.kind === 'file' ? 'Arquivo externo' : 'Nota';
  return (
    <div class="hub-context-item">
      <span class="hub-context-kind" title={kindName}>{kindLabel}</span>
      <div class="hub-context-main">
        <strong>{item.label}</strong>
        <span class="muted">{item.value}</span>
        {item.pinned && <span class="hub-pin" title="Fixado">📌</span>}
      </div>
      <button type="button" class="icon-btn" title="Remover" onClick={onRemove}><Icon name="close" size={13} /></button>
    </div>
  );
}

const INSTRUCTIONS_MODE_LABEL: Record<InstructionsMode, string> = {
  manual: 'Manual — só muda quando você edita',
  suggest: 'Sugerir — a IA propõe e você aprova',
  auto: 'Automático — a IA aplica sozinha',
};

const EXTERNAL_FILE_ACCEPT = '.md,.txt,.json,.yaml,.yml,.csv,.xml,.sql,.cs,.ts,.js,.py';

function formatDate(value?: string | null): string {
  if (!value) return '';
  const d = new Date(value);
  return Number.isNaN(d.getTime()) ? '' : d.toLocaleString();
}

const REASON_LABEL: Record<string, string> = {
  espera: 'Aguardando cota ociosa',
  plano: 'Plano pronto para aprovar',
  parou: 'Interrompida',
  falhou: 'Falhou',
  parcial: 'Entregue parcialmente',
  aviso: 'Terminou com aviso',
  merge: 'Pronta para merge',
};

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
        {movedFrom && <span class="hub-moved-from" title={`Movida de ${movedFrom}`}>← {movedFrom.slice(0, 8)}</span>}
      </div>
      {reason && <span class="hub-session-reason">{REASON_LABEL[reason] ?? reason}</span>}
      <div class="hub-session-actions">
        <button type="button" class="btn btn-sm" onClick={onPin}>{isPinned ? 'Desafixar' : 'Fixar'}</button>
        <button type="button" class="btn btn-sm" onClick={onArchive}>{isArchived ? 'Desarquivar' : 'Arquivar'}</button>
        <button type="button" class="icon-btn" title="Renomear" onClick={startRename}><Icon name="pencil" size={13} /></button>
        <button type="button" class="icon-btn" title="Separar sessão" onClick={onSplit}><Icon name="split" size={13} /></button>
        <button type="button" class="icon-btn" title="Remover do projeto" onClick={onRemoveFromProject}><Icon name="close" size={13} /></button>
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
    if (list.some((s) => !s.title || !s.prompt)) { setProblem('Cada frase precisa de título e texto.'); return; }
    setProblem(''); setBusy(true);
    const ok = await onSave(list);
    setBusy(false);
    if (ok) setDraft(null);
    else setProblem('Não foi possível salvar as frases prontas.');
  };

  return (
    <div class="hub-settings-group">
      <h4>Frases prontas</h4>
      {draft ? (
        <div class="hub-settings-grid">
          {draft.map((s, i) => (
            <div key={i}>
              <label class="field-label" for={`starter-title-${i}`}>Título da frase {i + 1}</label>
              <input id={`starter-title-${i}`} class="field" value={s.title} maxLength={STARTER_TITLE_MAX}
                onInput={(e) => change(i, { title: e.currentTarget.value })} />
              <textarea class="field" rows={3} value={s.prompt} maxLength={STARTER_PROMPT_MAX} aria-label={`Texto da frase ${i + 1}`}
                onInput={(e) => change(i, { prompt: e.currentTarget.value })} />
              <button type="button" class="btn btn-sm" onClick={() => setDraft(draft.filter((_, n) => n !== i))}>Remover</button>
            </div>
          ))}
          <div class="hub-panel-actions">
            <button type="button" class="btn" disabled={draft.length >= STARTER_MAX}
              onClick={() => setDraft([...draft, { title: '', prompt: '' }])}>Adicionar frase</button>
            <button type="button" class="btn" onClick={() => { setDraft(null); setProblem(''); }}>Cancelar</button>
            <button type="button" class="btn btn-primary" disabled={busy} onClick={() => { void save(); }}>Salvar</button>
          </div>
        </div>
      ) : (
        <div class="hub-settings-row">
          <div class="hub-defaults-summary">
            {saved.length ? saved.map((s, i) => <span key={i} title={s.prompt}>{s.title}</span>) : <span class="muted">Nenhuma frase pronta</span>}
          </div>
          <button type="button" class="btn btn-sm"
            onClick={() => setDraft(saved.length ? saved.map((s) => ({ ...s })) : [{ title: '', prompt: '' }])}>Editar</button>
        </div>
      )}
      {problem && <p class="t-bad" role="alert">{problem}</p>}
      <p class="muted hub-settings-desc">Aparecem na tela vazia das sessões do projeto; o clique preenche a mensagem, sem enviar.</p>
    </div>
  );
}

export function WorkspaceHub({ id }: { id: string }) {
  const [detail, setDetail] = useState<WorkspaceDetail | null>(null);
  const [loading, setLoading] = useState(true);
  const [activeTab, setActiveTab] = useState<'instructions' | 'knowledge' | 'settings' | 'sessions'>('instructions');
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
      setSuccess('Nome salvo.');
    } else {
      setError('Falha ao salvar nome.');
    }
    clearMessages();
  };

  const handleSaveDesc = async () => {
    if (!detail) return;
    const updated = await updateWorkspace(id, { ...detail.workspace, description: descDraft.trim() || null });
    if (updated) {
      setDetail(updated);
      setEditDesc(false);
      setSuccess('Descrição salva.');
    } else {
      setError('Falha ao salvar descrição.');
    }
    clearMessages();
  };

  const handleSaveInstructions = async () => {
    if (!detail) return;
    const updated = await updateWorkspace(id, { ...detail.workspace, instructions: instructionsDraft.trim() || null });
    if (updated) {
      setDetail(updated);
      setEditInstructions(false);
      setSuccess('Instruções salvas.');
    } else {
      setError('Falha ao salvar instruções.');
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
      setSuccess('Modo das instruções salvo.');
    } else {
      setError('Falha ao salvar o modo das instruções.');
    }
    clearMessages();
  };

  const handleRefreshInstructions = async () => {
    setRefreshing(true);
    try {
      const result = await refreshWorkspaceInstructions(id, false);
      if (!result) {
        setError('Falha ao atualizar as instruções com IA.');
      } else if (result.updated) {
        setDetail(result.workspace);
        setSuccess(result.applied ? 'Instruções atualizadas e aplicadas.' : 'Nova proposta de instruções pronta para revisão.');
      } else {
        setSuccess(result.reason ?? 'Nenhuma atualização necessária.');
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
          action === 'accept' ? 'Proposta aplicada.' : action === 'discard' ? 'Proposta descartada.' : 'Instruções revertidas.'
        );
      } else {
        setError('Falha ao executar a ação de instruções.');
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
      setSuccess('Modo de memória salvo.');
    } else {
      setError('Falha ao salvar modo de memória.');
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
      setSuccess('Defaults salvos.');
    } else {
      setError('Falha ao salvar defaults.');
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
      setSuccess('Item de contexto adicionado.');
    } else {
      setError('Falha ao adicionar item.');
    }
    clearMessages();
  };

  const handleUploadFile = async (file: File) => {
    setUploading(true);
    try {
      const content = await file.text();
      const item = await uploadWorkspaceFile(id, file.name, content);
      if (item) {
        setDetail(d => (d ? { ...d, contextItems: [...d.contextItems, item] } : d));
        setSuccess(`Arquivo ${file.name} adicionado ao projeto.`);
      } else {
        setError(`Falha ao enviar ${file.name}.`);
      }
    } catch {
      setError('Falha ao ler o arquivo selecionado.');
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
        setSuccess('Arquivo de referência adicionado.');
      } else {
        setError('Falha ao adicionar o arquivo.');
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
      setSuccess('Item de contexto removido.');
    } else {
      setError('Falha ao remover item.');
    }
    clearMessages();
  };

  const handleArchive = async () => {
    if (!detail) return;
    const archived = !detail.workspace.archivedAt;
    const updated = await updateWorkspace(id, { ...detail.workspace, archived: archived });
    if (updated) {
      setDetail(updated);
      setSuccess(archived ? 'Projeto arquivado.' : 'Projeto desarquivado.');
    } else {
      setError('Falha ao arquivar/desarquivar.');
    }
    clearMessages();
  };

  const handleDelete = async () => {
    const ok = await deleteWorkspace(id);
    if (ok) {
      openWorkspaceHub(null);
      history.replaceState(null, '', location.pathname + location.search);
      setSuccess('Projeto excluído.');
    } else {
      setError('Falha ao excluir projeto.');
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
      const thread = storeThreads.find(t => t.rootId === rootId);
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
      <main class="hub hub-loading" aria-label="Carregando projeto">
        <div class="hub-spinner" aria-busy="true">Carregando projeto…</div>
      </main>
    );
  }

  if (!detail) {
    return (
      <main class="hub" aria-label="Projeto não encontrado">
        <div class="hub-empty">
          <h2>Projeto não encontrado</h2>
          <p class="muted">O projeto pode ter sido excluído ou o ID é inválido.</p>
        </div>
      </main>
    );
  }

  const ws = detail.workspace;
  const isArchived = !!ws.archivedAt;

  return (
    <>
      <SyncHash id={id} />
      <main class="hub" aria-label={`Projeto: ${ws.name}`}>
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
                  <span onClick={() => openPicker(() => { /* update repo path */ })} class="hub-repo-path" title="Clique para alterar">{ws.repoPath}</span>
                </span>
              )}
              {ws.defaultBaseRef && <span class="hub-branch"><Icon name="gitMerge" size={14} /> Base: {ws.defaultBaseRef}</span>}
              <span class={`hub-memory-mode ${ws.memoryMode === 'project_only' ? 'project-only' : ''}`}>
                Memória: {ws.memoryMode === 'project_only' ? 'Isolada no projeto' : 'Herda do repositório'}
              </span>
              <Badge count={detail.contextItems.length} label="itens de contexto" />
            </div>
          </div>
          <div class="hub-header-actions">
            <button type="button" class="btn" onClick={handleArchive}>
              {isArchived ? 'Desarquivar' : 'Arquivar'}
            </button>
            <button type="button" class="btn btn-danger" onClick={() => setShowDeleteConfirm(true)}>Excluir</button>
          </div>
        </header>

        {showDeleteConfirm && (
          <div class="modal-back" onClick={() => setShowDeleteConfirm(false)}>
            <div class="modal" onClick={e => e.stopPropagation()}>
              <h3>Excluir projeto?</h3>
              <p class="muted">Isso removerá o projeto e seus itens de contexto. As sessões vinculadas ficarão soltas (sem projeto).</p>
              <div class="modal-actions">
                <button type="button" class="btn" onClick={() => setShowDeleteConfirm(false)}>Cancelar</button>
                <button type="button" class="btn btn-danger" onClick={handleDelete}>Excluir definitivamente</button>
              </div>
            </div>
          </div>
        )}

        {/* Quick composer */}
        <section class="hub-composer">
          <h3>Iniciar sessão neste projeto</h3>
          <div class="hub-composer-row">
            <textarea class="hub-composer-text" placeholder="O que você quer fazer? (opcional — pode enviar vazio para abrir o painel)"
              value={composerText} onInput={e => setComposerText(e.currentTarget.value)} onKeyDown={handleComposerKeyDown} rows={2} />
            <div class="hub-composer-pills">
              {ws.repoPath ? (
                <MenuPill
                  value={composerTurn}
                  options={TURN_MODES.map(m => ({ value: m.id, label: m.label, hint: m.hint }))}
                  onChange={setComposerTurn}
                  label="Modo"
                  title="Modo"
                />
              ) : (
                <span class="muted hub-composer-note">Sem pasta: a sessão é só conversa.</span>
              )}
              <MenuPill
                value={composerWorker}
                options={[
                  { value: 'auto', label: 'Worker: Auto' },
                  { value: 'dsh', label: 'dsh' },
                  { value: 'opencode', label: 'opencode' },
                  { value: 'codex', label: 'codex' },
                  { value: 'claude', label: 'claude' },
                ]}
                onChange={setComposerWorker}
                label="Worker"
                aria-label="Worker"
              />
            </div>
          </div>
          <button type="button" class="btn btn-primary" onClick={handleNewSession}>Nova sessão</button>
        </section>

        {/* Context tabs */}
        <nav class="hub-tabs" role="tablist" aria-label="Abas de contexto do projeto">
          <TabButton active={activeTab === 'instructions'} label="Instruções" onClick={() => setActiveTab('instructions')} />
          <TabButton active={activeTab === 'knowledge'} label="Conhecimento" onClick={() => setActiveTab('knowledge')} count={detail.contextItems.length} />
          <TabButton active={activeTab === 'settings'} label="Configurações" onClick={() => setActiveTab('settings')} />
          <TabButton active={activeTab === 'sessions'} label="Sessões" onClick={() => setActiveTab('sessions')} count={sessions.length} />
        </nav>

        {activeTab === 'instructions' && (
          <section class="hub-panel" aria-label="Instruções do projeto">
            <div class="hub-settings-group">
              <h4>Modo das instruções</h4>
              {editInstructionsMode ? (
                <div class="hub-settings-row">
                  <label class="hub-radio"><input type="radio" name="instructionsMode" value="manual" checked={instructionsModeDraft === 'manual'} onChange={() => setInstructionsModeDraft('manual')} /> Manual</label>
                  <label class="hub-radio"><input type="radio" name="instructionsMode" value="suggest" checked={instructionsModeDraft === 'suggest'} onChange={() => setInstructionsModeDraft('suggest')} /> Sugerir</label>
                  <label class="hub-radio"><input type="radio" name="instructionsMode" value="auto" checked={instructionsModeDraft === 'auto'} onChange={() => setInstructionsModeDraft('auto')} /> Automático</label>
                  <div class="hub-panel-actions">
                    <button type="button" class="btn" onClick={() => { setInstructionsModeDraft((ws.instructionsMode as InstructionsMode) ?? 'manual'); setEditInstructionsMode(false); }}>Cancelar</button>
                    <button type="button" class="btn btn-primary" onClick={handleSaveInstructionsMode}>Salvar</button>
                  </div>
                </div>
              ) : (
                <div class="hub-settings-row">
                  <span class="hub-current-value">{(INSTRUCTIONS_MODE_LABEL[(ws.instructionsMode as InstructionsMode) ?? 'manual'] ?? ws.instructionsMode ?? 'Manual')}</span>
                  <button type="button" class="btn btn-sm" onClick={() => { setInstructionsModeDraft((ws.instructionsMode as InstructionsMode) ?? 'manual'); setEditInstructionsMode(true); }}>Editar</button>
                </div>
              )}
              <p class="muted hub-settings-desc">
                <strong>Manual:</strong> só muda quando você edita.<br/>
                <strong>Sugerir:</strong> a IA propõe uma nova versão e você aprova em “Proposta pendente”.<br/>
                <strong>Automático:</strong> a IA aplica a nova versão sozinha após as sessões.
              </p>
              <div class="hub-panel-actions">
                <button type="button" class="btn btn-primary" disabled={refreshing} onClick={handleRefreshInstructions}>
                  {refreshing ? 'Atualizando…' : 'Atualizar com IA'}
                </button>
                {ws.previousInstructions != null && (
                  <button type="button" class="btn" disabled={instructionsBusy} onClick={() => handleInstructionsAction('revert')}>Reverter</button>
                )}
                <span class="muted hub-settings-desc">
                  {ws.jobsSinceInstructionsUpdate ?? 0} sessão(ns) desde a última atualização
                  {ws.instructionsUpdatedAt ? ` · ${formatDate(ws.instructionsUpdatedAt)}` : ''}
                </span>
              </div>
            </div>

            {ws.pendingInstructions != null && (
              <div class="hub-settings-group hub-instructions-pending">
                <h4>Proposta pendente</h4>
                {ws.pendingInstructionsReason && <p class="muted">{ws.pendingInstructionsReason}</p>}
                {ws.pendingInstructionsAt && <p class="muted hub-settings-desc">Gerada em {formatDate(ws.pendingInstructionsAt)}</p>}
                <MarkdownView html={markdownHtml(ws.pendingInstructions)} />
                <div class="hub-panel-actions">
                  <button type="button" class="btn" disabled={instructionsBusy} onClick={() => handleInstructionsAction('discard')}>Descartar</button>
                  <button type="button" class="btn btn-primary" disabled={instructionsBusy} onClick={() => handleInstructionsAction('accept')}>Aplicar proposta</button>
                </div>
              </div>
            )}

            <div class="hub-settings-group">
              <h4>Instruções ativas</h4>
              {editInstructions ? (
              <div class="hub-edit-instructions">
                <textarea class="hub-instructions-text" value={instructionsDraft} onInput={e => setInstructionsDraft(e.currentTarget.value)}
                  placeholder="Instruções persistentes do projeto (Markdown) — system prompt compartilhado por todas as sessões" rows={12} />
                <div class="hub-panel-actions">
                  <button type="button" class="btn" onClick={() => { setInstructionsDraft(ws.instructions ?? ''); setEditInstructions(false); }}>Cancelar</button>
                  <button type="button" class="btn btn-primary" onClick={handleSaveInstructions}>Salvar</button>
                </div>
              </div>
            ) : (
              <div class="hub-instructions-view">
                {ws.instructions ? (
                  <MarkdownView html={markdownHtml(ws.instructions)} />
                ) : (
                  <p class="muted">Nenhuma instrução definida. Clique em Editar para adicionar.</p>
                )}
                <button type="button" class="btn btn-sm" onClick={() => { setInstructionsDraft(ws.instructions ?? ''); setEditInstructions(true); }}>Editar</button>
              </div>
            )}
            </div>
          </section>
        )}

        {activeTab === 'knowledge' && (
          <section class="hub-panel" aria-label="Conhecimento do projeto">
            <div class="hub-knowledge-add">
              <h4>Arquivo de referência externo</h4>
              <div class="hub-file-drop">
                <input type="file" accept={EXTERNAL_FILE_ACCEPT} disabled={uploading}
                  onChange={e => { const file = e.currentTarget.files?.[0]; if (file) void handleUploadFile(file); e.currentTarget.value = ''; }} />
                <span class="muted">{uploading ? 'Enviando…' : 'Envia um arquivo (Markdown, texto, código) para o contexto do projeto.'}</span>
              </div>
              <div class="hub-knowledge-form">
                <input class="field" placeholder="Nome do arquivo (ex: spec.md)" value={uploadName} onInput={e => setUploadName(e.currentTarget.value)} />
                <textarea class="field" placeholder="Conteúdo do arquivo" rows={4} value={uploadContent} onInput={e => setUploadContent(e.currentTarget.value)} />
                <button type="button" class="btn" disabled={uploading} onClick={handleAddTextFile}>Adicionar texto</button>
              </div>
            </div>
            <div class="hub-knowledge-add">
              <h4>Adicionar item de conhecimento</h4>
              <div class="hub-knowledge-form">
                <select class="field" value={newContextKind} onChange={e => setNewContextKind(e.currentTarget.value as any)}>
                  <option value="repo_path">Caminho do repositório (repo_path)</option>
                  <option value="note">Nota livre (note)</option>
                  <option value="file">Arquivo externo (file)</option>
                </select>
                <input class="field" placeholder="Rótulo (ex: src/routes.ts, Spec da API)" value={newContextLabel} onInput={e => setNewContextLabel(e.currentTarget.value)} />
                <input class="field" placeholder={newContextKind === 'repo_path' ? 'Caminho relativo no repo (ex: src/routes.ts)' : 'Conteúdo da nota (Markdown)'} value={newContextValue} onInput={e => setNewContextValue(e.currentTarget.value)} />
                <button type="button" class="btn btn-primary" onClick={handleAddContext}>Adicionar</button>
              </div>
            </div>
            <div class="hub-knowledge-list">
              {detail.contextItems.length === 0 ? (
                <p class="muted">Nenhum item de conhecimento. Adicione caminhos do repositório ou notas acima.</p>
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

        {activeTab === 'settings' && (
          <section class="hub-panel" aria-label="Configurações do projeto">
            <div class="hub-settings-group">
              <h4>Modo de memória</h4>
              {editMemoryMode ? (
                <div class="hub-settings-row">
                  <label class="hub-radio"><input type="radio" name="memoryMode" value="inherit" checked={memoryModeDraft === 'inherit'} onChange={() => setMemoryModeDraft('inherit')} /> Herda do repositório (inherit)</label>
                  <label class="hub-radio"><input type="radio" name="memoryMode" value="project_only" checked={memoryModeDraft === 'project_only'} onChange={() => setMemoryModeDraft('project_only')} /> Isolada neste projeto (project_only)</label>
                  <div class="hub-panel-actions">
                    <button type="button" class="btn" onClick={() => { setMemoryModeDraft(ws.memoryMode as 'inherit' | 'project_only'); setEditMemoryMode(false); }}>Cancelar</button>
                    <button type="button" class="btn btn-primary" onClick={handleSaveMemoryMode}>Salvar</button>
                  </div>
                </div>
              ) : (
                <div class="hub-settings-row">
                  <span class="hub-current-value">{ws.memoryMode === 'project_only' ? 'Isolada neste projeto (project_only)' : 'Herda do repositório (inherit)'}</span>
                  <button type="button" class="btn btn-sm" onClick={() => setEditMemoryMode(true)}>Editar</button>
                </div>
              )}
              <p class="muted hub-settings-desc">
                <strong>inherit:</strong> sessões do projeto leem memórias globais do repo + memórias do próprio projeto.<br/>
                <strong>project_only:</strong> sessões leem APENAS memórias criadas dentro deste projeto (isolamento total).
              </p>
            </div>

            <div class="hub-settings-group">
              <h4>Defaults operacionais</h4>
              {editDefaults ? (
                <div class="hub-settings-grid">
                  <div>
                    <label class="field-label">Worker padrão</label>
                    <input class="field" value={defaultWorkerDraft} onInput={e => setDefaultWorkerDraft(e.currentTarget.value)} placeholder="ex: dsh, opencode, codex, claude" />
                  </div>
                  <div>
                    <label class="field-label">Modelo padrão</label>
                    <input class="field" value={defaultModelDraft} onInput={e => setDefaultModelDraft(e.currentTarget.value)} placeholder="ex: gpt-4o, claude-3.5-sonnet" />
                  </div>
                  <div>
                    <label class="field-label">Branch base padrão</label>
                    <input class="field" value={defaultBaseRefDraft} onInput={e => setDefaultBaseRefDraft(e.currentTarget.value)} placeholder="ex: main, feat/v2" />
                  </div>
                  <div>
                    <label class="field-label">Comando de teste</label>
                    <input class="field" value={testCommandDraft} onInput={e => setTestCommandDraft(e.currentTarget.value)} placeholder="ex: npm test, dotnet test" />
                  </div>
                  <div>
                    <label class="field-label">Comando de build</label>
                    <input class="field" value={buildCommandDraft} onInput={e => setBuildCommandDraft(e.currentTarget.value)} placeholder="ex: npm run build, dotnet build" />
                  </div>
                  <div class="hub-checkbox-row">
                    <label class="hub-checkbox"><input type="checkbox" checked={autoMergeDraft} onChange={e => setAutoMergeDraft(e.currentTarget.checked)} /> Merge automático</label>
                  </div>
                  <div class="hub-checkbox-row">
                    <label class="hub-checkbox"><input type="checkbox" checked={defaultModeDraft === 'chat'} onChange={e => setDefaultModeDraft(e.currentTarget.checked ? 'chat' : 'code')} /> Começar em Só conversar</label>
                  </div>
                  <div>
                    <label class="field-label">Servidores MCP</label>
                    {mcpCatalog.length === 0 ? (
                      <p class="muted">Nenhum servidor MCP configurado no servidor.</p>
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
                    <p class="muted">Os MCPs ativados são injetados nas sessões de chat deste projeto.</p>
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
                    }}>Cancelar</button>
                    <button type="button" class="btn btn-primary" onClick={handleSaveDefaults}>Salvar</button>
                  </div>
                </div>
              ) : (
                <div class="hub-settings-row">
                  <div class="hub-defaults-summary">
                    {ws.defaultWorker && <span><strong>Worker:</strong> {ws.defaultWorker}</span>}
                    {ws.defaultModel && <span><strong>Modelo:</strong> {ws.defaultModel}</span>}
                    {ws.defaultBaseRef && <span><strong>Branch base:</strong> {ws.defaultBaseRef}</span>}
                    {ws.testCommand && <span><strong>Teste:</strong> {ws.testCommand}</span>}
                    {ws.buildCommand && <span><strong>Build:</strong> {ws.buildCommand}</span>}
                    {ws.autoMerge && <span><strong>Auto-merge:</strong> ligado</span>}
                    <span><strong>Começa em:</strong> {ws.defaultMode === 'chat' ? 'Só conversar' : 'Auto'}</span>
                    {ws.mcpServers && ws.mcpServers.length > 0 && <span><strong>MCP:</strong> {ws.mcpServers.join(', ')}</span>}
                  </div>
                  <button type="button" class="btn btn-sm" onClick={() => setEditDefaults(true)}>Editar</button>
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
              <h4>Repositório vinculado</h4>
              <div class="hub-settings-row">
                {ws.repoPath ? (
                  <span class="hub-repo-path">{ws.repoPath}</span>
                ) : (
                  <span class="muted">Nenhum repositório vinculado</span>
                )}
                <button type="button" class="btn btn-sm" onClick={() => openPicker(async (path) => {
                  if (!detail) return;
                  const updated = await updateWorkspace(id, { ...detail.workspace, repoPath: path });
                  if (updated) setDetail(updated);
                })}>
                  <Icon name="folder" size={14} /> {ws.repoPath ? 'Alterar' : 'Escolher'}
                </button>
              </div>
            </div>
          </section>
        )}

        {activeTab === 'sessions' && (
          <section class="hub-panel" aria-label="Sessões do projeto">
            <div class="hub-sessions-toolbar">
              <input class="field hub-search" type="search" placeholder="Filtrar sessões…" value={sessionsSearch} onInput={e => setSessionsSearch(e.currentTarget.value)} />
              <div class="hub-sessions-filter" role="tablist" aria-label="Filtro de sessões">
                <button type="button" role="tab" class={`chip${sessionsFilter === 'active' ? ' sel' : ''}`} onClick={() => setSessionsFilter('active')}>Ativas ({activeCount})</button>
                <button type="button" role="tab" class={`chip${sessionsFilter === 'pinned' ? ' sel' : ''}`} onClick={() => setSessionsFilter('pinned')}>Fixadas ({pinnedCount})</button>
                <button type="button" role="tab" class={`chip${sessionsFilter === 'archived' ? ' sel' : ''}`} onClick={() => setSessionsFilter('archived')}>Arquivadas ({archivedCount})</button>
              </div>
            </div>
            <div class="hub-sessions-list">
              {filteredSessions.length === 0 ? (
                <p class="muted">Nenhuma sessão neste filtro.</p>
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
      </main>
    </>
  );
}
