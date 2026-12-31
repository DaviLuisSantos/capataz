import { useEffect, useRef, useState } from 'preact/hooks';
import { clip, dur, tokensLabel, upstreamLabel, usd4, workerShort } from './fmt';
import { locale, t, tn } from './i18n';
import {
  CMDS, acceptFolder, activeProject, checkPending, checkRemote, drafts, ensureProject, folderAccepted, isDraft, jobData, liveSummary, openPicker, pendingFolderChange, projectInfo, projectList,
  openProjectCommands, sessionFolder, setSessionFolder, workers, type QueuedPrompt,
  getPaneKind, setPaneKind, addAttachments, attachmentsProblem, getAttachments, markAttachmentSaved, removeAttachment, type DraftAttachment,
} from './store';
import { serverLine } from './serverText';
import { ATTACH_EXT } from './messageDocs';
import { parseInput, sessionCommands } from './commands';
import { TURN_MODES, toTurnMode, type TurnMode } from './modes';
import { workspaces, threadMetaMap, openWorkspaceHub, uploadWorkspaceFile } from './workspaces';
import type { ConfigView, JobState, ModeChoice, PlanChoice, RemoteBehind, RequestOptions, Thread, WorkerChoice } from './types';
import { Icon, MenuPill, startPointerResize } from './ui';
import { warmChat } from './warmup';
import { KINDS, continuedKind, needsTestCommand, type Kind } from './panel/previewState';
import { getJson, postJson } from './api';
import { fieldAt, view as configView } from './settings/state';

const REMOTE_DEBOUNCE_MS = 30_000;

let configFetch: Promise<void> | null = null;
function ensureConfigLoaded() {
  if (configView.value || configFetch) return;
  configFetch = getJson<ConfigView>('/config')
    .then((v) => { if (!configView.value) configView.value = v; })
    .catch(() => { /* offline or forbidden */ })
    .finally(() => { configFetch = null; });
}

interface TeamProfileChoice { name: string; mode: string; approval?: string | null }
interface ChatAccess {
  web: boolean;
  files: boolean;
  transcript: boolean;
  connectors: Record<string, 'auto' | 'read' | 'incompatible' | 'unavailable' | 'approval'>;
}

/** Common model names per worker, offered as shortcuts in the chat composer; any other name can be typed. */
const MODEL_SUGGESTIONS: Record<string, string[]> = {
  claude: ['haiku', 'sonnet', 'opus'],
  codex: ['gpt-6-luna', 'gpt-5.6-terra'],
  deepseek: ['deepseek-flash', 'deepseek-v4-pro'],
  gemini: ['gemini-4-hydrogen', 'gemini-4-carbon'],
};

interface Props {
  k: string;
  thread: Thread | null;
  value: string;
  onValue: (v: string) => void;
  onSubmit: (text?: string) => void;
  sending: boolean;
  live: boolean;
  /** Mode and plan the next Enter would send; the menu shows them as one choice. */
  mode: ModeChoice;
  plan: PlanChoice;
  onTurn: (t: TurnMode) => void;
  /** "Só conversar" is on for the session, not just for the command being typed. */
  locked: boolean;
  worker: WorkerChoice;
  onWorker: (w: WorkerChoice) => void;
  options?: RequestOptions;
  onOptions?: (patch: RequestOptions) => void;
  queued?: QueuedPrompt[];
  onEditQueued?: (index: number) => void;
  onClearQueued?: (index: number) => void;
  onPickProject: (path: string) => void;
  autoFocus?: boolean;
}

const EFFORT_OPTIONS: [string, string][] = [
  ['auto', t('session.composer.effortAuto')], ['low', t('session.composer.effortLow')], ['medium', t('session.composer.effortMedium')],
  ['high', t('session.composer.effortHigh')], ['xhigh', t('session.composer.effortXhigh')],
];

/** The slash-command menu opens while the text is "/word" and Enter runs the highlighted command. */
export function Composer({
  k, thread, value, onValue, onSubmit, sending, live, mode, plan, onTurn, locked, worker, onWorker,
  options = {}, onOptions,
  queued = [], onEditQueued, onClearQueued, onPickProject,
}: Props) {
  const ta = useRef<HTMLTextAreaElement>(null);
  const boxRef = useRef<HTMLDivElement>(null);
  const [idx, setIdx] = useState(0);
  const [slashOff, setSlashOff] = useState(false);
  const [moreOpen, setMoreOpen] = useState(false);
  const [manualH, setManualH] = useState<number | null>(null);
  const [customModel, setCustomModel] = useState(false);
  const fileInput = useRef<HTMLInputElement>(null);
  const [dropping, setDropping] = useState(false);
  const [refused, setRefused] = useState<string[]>([]);
  const [saving, setSaving] = useState<DraftAttachment | null>(null);
  const attachments = getAttachments(k);
  const tooBig = attachmentsProblem(attachments);
  useEffect(() => { setRefused([]); setDropping(false); }, [k]);

  const draft = isDraft(k) ? drafts.value[k] : null;
  // The folder decides, consistently with Pane and sendPrompt: without one the session is a conversation (chat).
  const folder = sessionFolder(k);
  const isChat = !folder;
  useEffect(() => {
    function reference(event: Event) {
      const detail = (event as CustomEvent<{ pane: string; reference: string }>).detail;
      if (locked || detail?.pane !== k || !detail.reference) return;
      onTurn('talk');
      onOptions?.({ profile: undefined, race: 0, reproTest: false, webSearch: false });
      onValue([detail.reference, value.trim()].filter(Boolean).join('\n\n') + '\n');
      ta.current?.focus();
    }
    window.addEventListener('capataz:scene-reference', reference);
    return () => window.removeEventListener('capataz:scene-reference', reference);
  }, [k, locked, value, onTurn, onOptions, onValue]);
  const [teamProfiles, setTeamProfiles] = useState<{ folder: string; profiles: TeamProfileChoice[] } | null>(null);
  useEffect(() => {
    let current = true;
    if (!folder) return;
    void getJson<{ profiles: TeamProfileChoice[] }>('/team-profiles?repoPath=' + encodeURIComponent(folder))
      .then((response) => { if (current) setTeamProfiles({ folder, profiles: response.profiles }); })
      .catch(() => { if (current) setTeamProfiles({ folder, profiles: [] }); });
    return () => { current = false; };
  }, [folder]);
  const profiles = teamProfiles?.folder === folder ? teamProfiles.profiles : [];
  const cmds = sessionCommands(CMDS, !!folder);

  const m = /^\/([^\s]*)$/.exec(value);
  const items = m && !slashOff ? cmds.filter((c) => c.name.startsWith(m[1].toLowerCase())) : [];
  const open = items.length > 0;
  const cur = Math.min(idx, Math.max(0, items.length - 1));

  useEffect(() => {
    const n = ta.current;
    if (!n) return;
    if (manualH != null) { n.style.height = manualH + 'px'; return; }
    n.style.height = 'auto';
    n.style.height = Math.min(n.scrollHeight, Math.min(window.innerHeight * 0.38, 340)) + 'px';
  }, [value, manualH]);

  const onComposerResize = (e: PointerEvent) => {
    const cur = manualH ?? ta.current?.getBoundingClientRect().height ?? 60;
    startPointerResize(e, {
      axis: 'y', initial: cur, min: 48, max: Math.min(window.innerHeight * 0.38, 340),
      invert: true, dragTarget: boxRef.current,
      onMove: (h) => setManualH(h), onReset: () => setManualH(null),
    });
  };

  useEffect(() => { if (!thread) ta.current?.focus(); }, [k]);

  const pick = (i: number, run: boolean) => {
    const c = items[i];
    if (!c) return;
    setSlashOff(false);
    if ('arg' in c && c.arg || !run) { onValue('/' + c.name + ('arg' in c && c.arg ? ' ' : '')); ta.current?.focus(); return; }
    onValue('/' + c.name);
    onSubmit('/' + c.name);
  };

  const attach = async (files: File[]) => {
    if (!files.length) return;
    setRefused([]);
    setRefused(await addAttachments(k, files));
    ta.current?.focus();
  };

  const onPaste = (e: ClipboardEvent) => {
    const data = e.clipboardData;
    // Text copied from an editor or a sheet may bring a picture of itself along: the text wins.
    if (!data?.files.length || data.getData('text/plain')) return;
    e.preventDefault();
    attach(Array.from(data.files));
  };

  const hasFiles = (e: DragEvent) => !!e.dataTransfer?.types.includes('Files');
  const onDragOver = (e: DragEvent) => { if (hasFiles(e)) { e.preventDefault(); setDropping(true); } };
  const onDragLeave = (e: DragEvent) => { if (!boxRef.current?.contains(e.relatedTarget as Node | null)) setDropping(false); };
  const onDrop = (e: DragEvent) => {
    if (!hasFiles(e) || !e.dataTransfer) return;
    e.preventDefault();
    setDropping(false);
    const { files, folder } = droppedFiles(e.dataTransfer);
    // A folder goes on to the document listener (desktop.ts), which opens it as a project.
    if (!folder) e.stopPropagation();
    attach(files);
  };

  const onKey = (e: KeyboardEvent) => {
    if (open) {
      if (e.key === 'ArrowDown') { e.preventDefault(); setIdx((cur + 1) % items.length); return; }
      if (e.key === 'ArrowUp') { e.preventDefault(); setIdx((cur + items.length - 1) % items.length); return; }
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); setSlashOff(true); return; }
      if (e.key === 'Tab') { e.preventDefault(); pick(cur, false); return; }
      if (e.key === 'Enter' && !e.shiftKey && !e.isComposing && value.trim().toLowerCase() !== '/' + items[cur].name) {
        e.preventDefault(); pick(cur, true); return;
      }
    }
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); onSubmit(); }
  };

  const projectPath = folder ?? undefined;
  const info = projectInfo(projectPath);
  const wsId = thread ? threadMetaMap.value[thread.rootId]?.workspaceId ?? null : draft?.workspaceId ?? null;
  const workspace = wsId ? workspaces.value.find((w) => w.workspace.id === wsId)?.workspace ?? null : null;
  const saveTo = wsId ?? thread?.last.workspaceId ?? null;
  // The first message of a new conversation waits for the CLI to start: the server starts it ahead of time, when the
  // conversation opens and when the text gets focus (warmChat sends at most once a minute per combination).
  const warm = () => { if (isChat && !thread) warmChat({ workspaceId: wsId, mcpServers: options.mcpServers, model: options.model, effort: options.effort }); };
  useEffect(warm, [k, isChat, !!thread, wsId, options.model, options.effort, options.mcpServers?.join('\u0000')]);
  const saveInProject = async (a: DraftAttachment) => {
    if (!saveTo) return;
    setSaving(a); setRefused([]);
    const created = await uploadWorkspaceFile(saveTo, a.name, a.text);
    setSaving(null);
    if (created) markAttachmentSaved(k, a);
    else setRefused([t('session.composer.saveFailed', { name: a.name })]);
  };

  // Checked when the folder is chosen and when the text gets focus; sending never waits for it.
  const [remote, setRemote] = useState<{ path: string; behind: RemoteBehind | null } | null>(null);
  const [pending, setPending] = useState<{ path: string; count: number } | null>(null);
  const askedAt = useRef<{ path: string; at: number } | null>(null);
  const askRemote = (onlyIfStale = false) => {
    const path = projectPath;
    if (!path) return;
    // Focusing the text again within 30 s of the last check does not ask the server again.
    const last = askedAt.current;
    if (onlyIfStale && last && last.path === path && Date.now() - last.at < REMOTE_DEBOUNCE_MS) return;
    askedAt.current = { path, at: Date.now() };
    checkRemote(path).then((behind) => setRemote({ path, behind }));
    checkPending(path).then((count) => setPending({ path, count }));
  };
  useEffect(() => askRemote(), [projectPath]);
  // An answer for a folder that is no longer selected is ignored.
  const behind = remote && remote.path === projectPath ? remote.behind : null;
  // A request from the folder takes the uncommitted changes along. Not one that builds on an earlier delivery or on
  // a branch the draft names: only there they are left out.
  const leavesPendingOut = thread
    ? pendingFolderChange(k) === undefined && !!liveSummary(thread.last).integrationBranch
    : !!draft?.baseRef && draft.baseRef !== 'HEAD';
  const pendingCount = pending && pending.path === projectPath && mode !== 'read' && !isChat && leavesPendingOut ? pending.count : 0;

  let placeholder = t('session.composer.placeholder');
  if (isChat) {
    placeholder = live
      ? t('session.composer.placeholderLive')
      : thread ? t('session.composer.placeholderContinueChat') : t('session.composer.placeholderChat');
  }
  else if (live) placeholder = t('session.composer.placeholderLive');
  else if (thread && liveSummary(thread.last).status === 'planned') placeholder = t('session.composer.placeholderPlanned');
  else if (thread) placeholder = t('session.composer.placeholderContinue');

  const workerList = workers.value;
  const workerOpts: [WorkerChoice, string, string?][] = [
    ['auto', t('session.composer.workerAuto'), t('session.composer.workerAutoHint')],
    ...workerList.map((w): [WorkerChoice, string, string?] => [
      w.name,
      `${workerShort(w.name)}${w.billing === 'money' ? ' ($)' : ''}${w.healthy === false ? ` ${t('session.composer.unavailable')}` : ''}`,
      `${w.description} (${w.billing === 'money' ? t('session.composer.paid') : t('session.composer.subscription')})`,
    ]),
  ];
  if (worker !== 'auto' && !workerList.some((w) => w.name === worker)) {
    workerOpts.push([worker, workerShort(worker)]);
  }
  const activeWorkerInfo = worker === 'auto' ? null : workerList.find((w) => w.name === worker);
  const workerTitle = activeWorkerInfo
    ? `${activeWorkerInfo.description} (${activeWorkerInfo.billing === 'money' ? t('session.composer.paid') : t('session.composer.subscription')})`
    : t('session.composer.workerAutoHint');
  const raceBlocked = mode === 'read' || plan === 'plan-only' || plan === 'plan';
  const optionsOn = !!options.race || !!options.reproTest || !!options.model?.trim() || !!options.effort;
  const willQueue = live && !!value.trim() && parseInput(value, cmds.map((c) => c.name)).kind === 'prompt';

  const modelSuggestionList = Array.from(new Set([
    ...(workspace?.defaultModel ? [workspace.defaultModel] : []),
    ...(worker !== 'auto'
      ? MODEL_SUGGESTIONS[worker] ?? []
      : workerList.flatMap((w) => MODEL_SUGGESTIONS[w.name] ?? [])),
    ...(options.model?.trim() ? [options.model.trim()] : []),
  ]));
  const modelOptions = [
    { value: '', label: t('session.composer.modelAuto') },
    ...modelSuggestionList.map((name) => ({ value: name, label: name })),
    { value: '__custom', label: t('session.composer.modelOther') },
  ];
  const mcpServers = workspace?.mcpServers ?? [];
  const turn = toTurnMode(mode, plan);
  // Without a folder the menu stays out of the way; it shows when a mode that needs a folder is picked, to undo it.
  const showTurn = !isChat || turn !== 'auto';
  useEffect(() => { ensureConfigLoaded(); }, []);
  const allowWebSearch = fieldAt('ClaudeWorker.AllowWebSearch')?.effective === true;
  const canWebSearch = !options.profile && (turn === 'talk' || (isChat && turn === 'auto'));
  const effectiveWorker = worker === 'auto' ? workspace?.defaultWorker || 'auto' : worker;
  const [access, setAccess] = useState<ChatAccess | null>(null);
  const [accessFailed, setAccessFailed] = useState(false);
  useEffect(() => {
    let current = true;
    setAccess(null);
    setAccessFailed(false);
    if (!canWebSearch) return;
    void postJson<ChatAccess>('/chat/access', { worker: effectiveWorker, workspaceId: saveTo, mcpServers })
      .then(a => { if (current) setAccess(a); })
      .catch(() => { if (current) setAccessFailed(true); });
    return () => { current = false; };
  }, [canWebSearch, effectiveWorker, saveTo, mcpServers.join('\u0000'), allowWebSearch]);
  const showWebSearch = canWebSearch && !!onOptions && (allowWebSearch || options.webSearch);
  const files = attachments.length || access?.files && (folder || saveTo);
  const required = options.mcpServers ?? [];
  useEffect(() => {
    if (!canWebSearch && options.webSearch && onOptions) {
      onOptions({ webSearch: false });
    }
  }, [canWebSearch, allowWebSearch, options.webSearch]);
  const continued = thread && pendingFolderChange(k) === undefined
    ? continuedKind(thread.jobs.map((s) => ({ question: s.question, kind: jobData.value[s.id]?.j?.kind }))) : null;
  const noTests = !isChat && mode !== 'read' && !!info && !info.testCommand && info.isRepo
    && needsTestCommand(getPaneKind(k), continued, info.kind);
  // The folder without git that still blocks the send; null once accepted, unless the server refuses it.
  const plain = !isChat && info && !info.isRepo && (info.refusal || !folderAccepted(info.path)) ? info : null;

  return (
    <div class="composer-wrap">
      {open && (
        <div class="slash" role="listbox" aria-label={t('session.composer.commands')}>
          {items.map((c, i) => (
            <div key={c.name} role="option" aria-selected={i === cur} class={`slash-item${i === cur ? ' sel' : ''}`}
              onMouseDown={(e) => { e.preventDefault(); pick(i, true); }}>
              <span class="slash-name">/{c.name}</span><span class="slash-desc">{c.desc}</span>
            </div>
          ))}
        </div>
      )}
      {behind && (
        <div class="warn-band composer-warn" role="status">
          <Icon name="alert" size={13} />
          <span class="composer-warn-text">{t('session.composer.behind', { upstream: upstreamLabel(behind) })}</span>
          <button type="button" class="link-btn" onClick={() => askRemote()}>{t('session.composer.checkAgain')}</button>
        </div>
      )}
      {pendingCount > 0 && (
        <div class="warn-band composer-warn" role="status">
          <Icon name="alert" size={13} />
          <span class="composer-warn-text">{tn('session.composer.leftOut', pendingCount, { why: thread ? t('session.composer.fromDelivery') : t('session.composer.fromBranch') })}</span>
          <button type="button" class="link-btn" onClick={() => askRemote()}>{t('session.composer.checkAgain')}</button>
        </div>
      )}
      {/* A new session is warned by the empty pane above; a thread only here. */}
      {thread && plain && (
        <div class="warn-band composer-warn" role="status">
          <Icon name="alert" size={13} />
          <span class="composer-warn-text">{t('session.empty.notRepo', { name: plain.name })} {plain.refusal ? serverLine(plain.refusal) : t('shell.shared.historyOutside')}</span>
          {!plain.refusal && <button type="button" class="link-btn" onClick={() => acceptFolder(plain.path)}>{t('shell.shared.useAnyway')}</button>}
        </div>
      )}
      {noTests && projectPath && (
        <div class="warn-band composer-warn" role="status">
          <Icon name="alert" size={13} />
          <span class="composer-warn-text">{t('session.composer.noTests')}</span>
          <button type="button" class="link-btn" onClick={() => openProjectCommands(projectPath)}>{t('session.shared.configureTest')}</button>
        </div>
      )}
      {queued.map((q, i) => (
        <div class="queue-band" role="status" key={i}>
          <Icon name="clock" size={13} />
          <span class="queue-text">{t('session.composer.queuedBand', { pos: i + 1, total: queued.length })} <b>{clip(q.text, 80)}</b>{q.attachments ? ` · ${tn('session.composer.attachments', q.attachments.length)}` : ''}</span>
          {onEditQueued && <button type="button" class="link-btn" onClick={() => onEditQueued(i)}>{t('session.shared.edit')}</button>}
          {onClearQueued && <button type="button" class="link-btn t-bad" onClick={() => onClearQueued(i)}>{t('session.shared.cancel')}</button>}
        </div>
      ))}
      {canWebSearch && (accessFailed || access) && (
        <div class="queue-band" role="status">
          <span class="queue-text">
            {accessFailed ? t('session.composer.checkFailed') : [
              access?.web ? t('session.composer.webReady') : t('session.composer.noWeb'),
              files ? t('session.composer.filesReady') : t('session.composer.contextOnly'),
              access?.transcript || attachments.some(a => /\.(srt|vtt)$/i.test(a.name)) || value.includes('-->')
                ? t('session.composer.transcript') : t('session.composer.noTranscript'),
            ].join(' · ')}
          </span>
          {allowWebSearch && !access?.web && workerList.some(w => w.name === 'claude') &&
            <button type="button" class="link-btn" onClick={() => onWorker('claude')}>{t('session.composer.chooseClaude')}</button>}
        </div>
      )}
      {locked && (
        <div class="lock-band" role="status">
          <LockIcon />
          <span class="composer-warn-text"><b>{t('session.composer.chatOnly')}</b> {t('session.composer.lockedHint')}</span>
          <button type="button" class="link-btn" title={t('session.composer.backToAuto')} onClick={() => { onTurn('auto'); ta.current?.focus(); }}>{t('session.composer.release')}</button>
        </div>
      )}
      {refused.length > 0 && (
        <div class="warn-band composer-warn" role="alert">
          <Icon name="alert" size={13} />
          <span class="composer-warn-text">{refused.map((why) => <div key={why}>{why}</div>)}</span>
          <button type="button" class="link-btn" onClick={() => setRefused([])}>{t('session.composer.dismiss')}</button>
        </div>
      )}
      {tooBig && (
        <div class="warn-band composer-warn" role="alert">
          <Icon name="alert" size={13} />
          <span class="composer-warn-text">{tooBig}</span>
        </div>
      )}
      <div class={`composer${dropping ? ' dropping' : ''}`} ref={boxRef}
        onDragOver={onDragOver} onDragLeave={onDragLeave} onDrop={onDrop}>
        <div class="composer-resizer" role="separator" aria-orientation="horizontal" aria-label={t('session.composer.resize')}
          title={t('session.composer.resizeTitle')}
          onPointerDown={onComposerResize} />
        {attachments.length > 0 && (
          <ul class="attach-list" aria-label={t('session.composer.attachmentList')}>
            {attachments.map((a, i) => (
              <li class="attach-tag" key={`${i}-${a.name}`}>
                <FileIcon />
                <span class="attach-name" title={a.name}>{a.name}</span>
                <span class="attach-size">{sizeLabel(a.text.length)}</span>
                {a.saved
                  ? <span class="attach-saved"><Icon name="check" size={11} /> {t('session.composer.saved')}</span>
                  : saveTo && (
                    <button type="button" class="link-btn" disabled={!!saving} onClick={() => saveInProject(a)}>
                      {saving === a ? t('session.composer.saving') : t('session.composer.save')}
                    </button>
                  )}
                <button type="button" class="attach-remove" title={t('session.composer.removeAttachment')} aria-label={t('session.composer.removeNamed', { name: a.name })}
                  onClick={() => { removeAttachment(k, a); ta.current?.focus(); }}>
                  <Icon name="close" size={11} />
                </button>
              </li>
            ))}
          </ul>
        )}
        <label class="sr-only" for={`ta-${k}`}>{t('session.composer.request')}</label>
        <textarea id={`ta-${k}`} ref={ta} rows={1} value={value} placeholder={placeholder} spellcheck={false}
          aria-expanded={open} onKeyDown={onKey} onFocus={() => { askRemote(true); warm(); }} onPaste={onPaste}
          onInput={(e) => { setSlashOff(false); setIdx(0); onValue(e.currentTarget.value); }} />
        <div class="composer-row">
          <div class="composer-controls">
            <button type="button" class="pill select attach-add" title={t('session.composer.attachTitle')}
              aria-label={t('session.composer.attach')} onClick={() => fileInput.current?.click()}>
              <Icon name="plus" size={14} />
            </button>
            <input ref={fileInput} type="file" multiple hidden accept={ATTACH_EXT.join(',')}
            onChange={(e) => {
              const files = Array.from(e.currentTarget.files ?? []);
              // Cleared so that picking the same file again fires the change.
              e.currentTarget.value = '';
              attach(files);
            }} />
          {thread ? (() => {
            // The folder is changed at the top of the session; here it only shows which one the next message uses.
            const change = pendingFolderChange(k) !== undefined;
            return (
              <span class="pill" title={projectPath ? (change ? t('session.composer.folderNext', { path: projectPath }) : projectPath) : t('session.shared.folderUnused')}>
                <Icon name="folder" size={13} /> {projectPath ? info?.name ?? projectPath.split(/[\\/]/).pop() : t('session.shared.noFolder')}{change ? ' •' : ''}
              </span>
            );
          })() : (() => {
            const selectedVal = draft?.workspaceId ? `workspace:${draft.workspaceId}` : draft?.noFolder || !projectPath ? '__none' : projectPath;
            return (
            <MenuPill label={t('session.composer.project')} value={selectedVal} placeholder={t('session.composer.chooseProject')}
              options={[
                { value: '__none', label: t('session.shared.noFolder'), hint: t('session.composer.noFolderHint') },
                ...projectList.value.map((p) => ({ value: p.path, label: p.name })),
                ...workspaces.value.map((ws) => ({ value: `workspace:${ws.workspace.id}`, label: t('session.composer.projectOption', { name: ws.workspace.name }) })),
                { value: '__add', label: t('session.composer.addFolder') },
              ]}
              onChange={(v) => {
                if (v === '__none') {
                  const cur = drafts.value[k];
                  if (cur) drafts.value = { ...drafts.value, [k]: { ...cur, workspaceId: null } };
                  setSessionFolder(k, null);
                }
                else if (v === '__add') openPicker((p) => {
                  const cur = drafts.value[k];
                  if (cur) drafts.value = { ...drafts.value, [k]: { ...cur, workspaceId: null, projectPath: p } };
                  onPickProject(p);
                });
                else if (v?.startsWith('workspace:')) {
                  const wsId = v.slice('workspace:'.length);
                  const ws = workspaces.value.find(w => w.workspace.id === wsId);
                  if (ws) {
                    const cur = drafts.value[k];
                    if (cur) {
                      drafts.value = {
                        ...drafts.value,
                        [k]: {
                          ...cur,
                          workspaceId: wsId,
                          projectPath: ws.workspace.repoPath ?? null,
                          noFolder: false,
                          defaultMode: ws.workspace.defaultMode ?? null,
                          baseRef: ws.workspace.defaultBaseRef ?? cur.baseRef ?? null,
                        },
                      };
                    }
                    if (ws.workspace.repoPath) {
                      activeProject.value = ws.workspace.repoPath;
                      ensureProject(ws.workspace.repoPath);
                    }
                  }
                } else {
                  const cur = drafts.value[k];
                  if (cur) drafts.value = { ...drafts.value, [k]: { ...cur, workspaceId: null, projectPath: v } };
                  onPickProject(v);
                }
              }} />
            );
          })()}
          {showTurn && (
            <Choice<TurnMode> label={t('session.composer.mode')} value={turn} onChange={onTurn}
              className={turn === 'talk' ? 'turn-talk' : undefined}
              title={TURN_MODES.find((m) => m.id === turn)?.hint ?? ''}
              options={TURN_MODES.map((m) => [m.id, m.id === 'auto' ? t('session.composer.modeAuto') : m.label, m.hint] as const)} />
          )}
          <Choice<WorkerChoice> label={t('session.composer.worker')} value={worker} onChange={onWorker}
            title={workerTitle}
            options={workerOpts} />
          {!isChat && onOptions && profiles.length > 0 && (
            <MenuPill label={t('session.composer.teamProfile')} value={options.profile ?? ''}
              className={options.profile ? 'on' : undefined}
              options={[
                { value: '', label: t('session.composer.noTeamProfile') },
                ...profiles.map((profile) => ({ value: profile.name, label: profile.name })),
              ]}
              onChange={(profile) => {
                onOptions({ profile: profile || undefined, approval: undefined, race: 0 });
                if (profile) onTurn('plan');
              }} />
          )}
          {!isChat && onOptions && options.profile && (
            <MenuPill label={t('session.composer.teamApproval')} value={options.approval ?? ''}
              options={[
                { value: '', label: t('session.composer.profileApproval') },
                { value: 'automatic', label: t('session.composer.automaticApproval') },
                { value: 'staged', label: t('session.composer.stagedApproval') },
              ]}
              onChange={(approval) => onOptions({ approval: approval === 'automatic' || approval === 'staged' ? approval : undefined })} />
          )}
          {isChat && onOptions && (
            <MenuPill label={t('session.composer.model')} value={options.model?.trim() ?? ''}
              className={options.model?.trim() ? 'on' : undefined}
              title={t('session.composer.chatModelTitle')}
              options={modelOptions}
              onChange={(v) => {
                if (v === '__custom') { setCustomModel(true); return; }
                setCustomModel(false);
                onOptions({ model: v || undefined });
              }} />
          )}
          {isChat && onOptions && customModel && (
            <input class={`pill select${options.model?.trim() ? ' on' : ''}`} aria-label={t('session.composer.customModel')}
              placeholder={t('session.composer.customModelPlaceholder')} spellcheck={false} size={14} value={options.model ?? ''}
              title={t('session.composer.customModelTitle')} onInput={(e) => onOptions({ model: e.currentTarget.value })} />
          )}
          {isChat && onOptions && (
            <Choice<string> label={t('session.composer.effort')} value={options.effort || 'auto'} onChange={(v) => onOptions({ effort: v === 'auto' ? undefined : v })}
              title={t('session.composer.effortTitle')}
              options={EFFORT_OPTIONS} />
          )}
          {showWebSearch && (
            <button type="button" class={`pill select${options.webSearch ? ' on' : ''}`}
              disabled={!access?.web && !options.webSearch}
              aria-pressed={!!options.webSearch}
              title={t('shell.composer.webSearchTitle')}
              onClick={() => onOptions({ webSearch: !options.webSearch })}>
              <Icon name="globe" size={13} /> {t('shell.composer.webSearch')}
            </button>
          )}
          {mcpServers.map((name) => (
            <button type="button" key={name} class={`pill select${required.includes(name) ? ' on' : ''}`}
              aria-pressed={required.includes(name)}
              title={canWebSearch ? t('session.composer.requireConnector') : t('session.composer.mcpTitle', { names: mcpServers.join(', ') })}
              onClick={() => {
                if (!canWebSearch || !onOptions) { if (wsId) openWorkspaceHub(wsId); return; }
                const next = required.includes(name) ? required.filter(n => n !== name) : [...required, name];
                onOptions({ mcpServers: next });
              }}>
              <Icon name="wrench" size={12} /> {name}
              {canWebSearch && access && ' · ' + t(`session.composer.connector.${access.connectors[name] ?? 'unavailable'}`)}
            </button>
          ))}
          {!isChat && mode !== 'read' && (
            <Choice<Kind> label={t('job.kind.label')} value={getPaneKind(k)} onChange={(v) => setPaneKind(k, v)}
              title={t('job.kind.title')}
              className={getPaneKind(k) === 'code' ? undefined : 'on'}
              options={KINDS.map((id) => [id, t(`job.kind.${id}`)] as const)} />
          )}
          {plain && <span class="pill bad">{t('session.composer.notRepo')}</span>}
          {!isChat && onOptions && (
            <button type="button" class={`pill select${optionsOn ? ' on' : ''}`} aria-expanded={moreOpen}
              title={t('session.composer.advancedTitle')}
              onClick={() => setMoreOpen((open) => !open)}>
              {t('session.composer.advanced')}
            </button>
          )}
          </div>
          <button type="button" class={`send${willQueue ? ' queue' : ''}`}
            title={willQueue ? t('session.composer.queueTitle') : t('session.composer.send')}
            aria-label={willQueue ? t('session.composer.queueLabel') : t('session.composer.send')}
            disabled={sending || !value.trim()} onClick={() => onSubmit()}>
            {willQueue && <Icon name="clock" size={14} />}
            {willQueue ? t('session.composer.queue') : t('session.composer.send')}
          </button>
        </div>
        {!isChat && onOptions && moreOpen && (
          <div class="composer-row" role="group" aria-label={t('session.composer.options')}>
            <MenuPill label={t('session.composer.race')} disabled={raceBlocked || !!options.model?.trim()}
              className={options.race ? 'on' : undefined}
              title={raceBlocked ? t('session.composer.raceNoPlan')
                : options.model?.trim() ? t('session.composer.raceFixedModel') : t('session.composer.raceTitle')}
              value={String(options.race ?? 0)}
              options={[
                { value: '0', label: t('session.composer.raceOff') },
                { value: '2', label: t('session.composer.race2'), hint: t('session.composer.race2Hint') },
                { value: '3', label: t('session.composer.race3'), hint: t('session.composer.race3Hint') },
              ]}
              onChange={(v) => onOptions({ race: Number(v) })} />
            <MenuPill label={t('session.composer.repro')} disabled={mode === 'read'}
              className={options.reproTest ? 'on' : undefined}
              title={t('session.composer.reproTitle')}
              value={String(options.reproTest)}
              options={[
                { value: 'false', label: t('session.composer.reproOff') },
                { value: 'true', label: t('session.composer.reproOn'), hint: t('session.composer.reproHint') },
              ]}
              onChange={(v) => onOptions({ reproTest: v === 'true' })} />
            <MenuPill label={t('session.composer.model')} value={options.model?.trim() ?? ''}
              className={options.model?.trim() ? 'on' : undefined}
              title={t('session.composer.forceModel')}
              options={modelOptions}
              onChange={(v) => {
                if (v === '__custom') {
                  // For advanced options, just set empty to indicate custom
                  onOptions({ model: '' });
                  return;
                }
                onOptions({ model: v || undefined });
              }} />
            <Choice<string> label={t('session.composer.effort')} value={options.effort || 'auto'} onChange={(v) => onOptions({ effort: v === 'auto' ? undefined : v })}
              title={t('session.composer.effortTitle')}
              options={EFFORT_OPTIONS} />
          </div>
        )}
      </div>
      <Metrics thread={thread} />
    </div>
  );
}

/** The files of a drop, and whether a folder came with them (folders are not attachments). */
function droppedFiles(data: DataTransfer): { files: File[]; folder: boolean } {
  const files: File[] = [];
  let folder = false;
  for (const item of Array.from(data.items)) {
    if (item.kind !== 'file') continue;
    if (item.webkitGetAsEntry?.()?.isDirectory) { folder = true; continue; }
    const file = item.getAsFile();
    if (file) files.push(file);
  }
  return { files, folder };
}

const sizeLabel = (chars: number) => chars < 1000
  ? tn('session.composer.chars', chars)
  : t('session.composer.thousandChars', { n: (chars / 1000).toLocaleString(locale(), { maximumFractionDigits: 1 }) });

/** A pill-shaped selector; highlighted when the choice is not "auto". */
function Choice<T extends string>({ label, title, value, options, onChange, className }: {
  label: string; title: string; value: T; options: readonly (readonly [T, string, string?])[]; onChange: (v: T) => void; className?: string;
}) {
  return (
    <MenuPill<T> label={label} title={title} value={value}
      className={[value !== 'auto' ? 'on' : '', className ?? ''].filter(Boolean).join(' ') || undefined}
      options={options.map(([v, text, hint]) => ({ value: v, label: text, hint }))}
      onChange={onChange} />
  );
}

function FileIcon() {
  return (
    <svg aria-hidden="true" width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor"
      stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round">
      <path d="M14 3H6v18h12V7zM14 3v4h4M9 12h6M9 16h6" />
    </svg>
  );
}

function LockIcon() {
  return (
    <svg aria-hidden="true" width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor"
      stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round">
      <path d="M6 11h12v10H6zM8.5 11V7.5a3.5 3.5 0 0 1 7 0V11" />
    </svg>
  );
}

function Metrics({ thread }: { thread: Thread | null }) {
  if (!thread) return <div class="metrics mono">{t('session.composer.keys')}</div>;
  const j: JobState | null = jobData.value[liveSummary(thread.last).id]?.j ?? null;
  if (!j) return null;
  const all = thread.jobs.map((s) => jobData.value[s.id]?.j).filter((x): x is JobState => !!x);
  const cost = all.reduce((a, x) => a + x.estimatedCostUsd, 0);
  const tokens = all.reduce((a, x) => a + (x.tokens?.totalTokens || 0), 0);
  const parts = [tn('session.composer.requests', thread.jobs.length), usd4(cost)];
  if (tokens > 0) parts.push(tokensLabel(tokens));
  parts.push(dur(all.reduce((a, x) => a + x.durationMs, 0)));
  return <div class="metrics mono">{parts.join(' · ')}</div>;
}
