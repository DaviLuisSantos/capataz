import { useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { Composer } from './Composer';
import { JobBlock, showAgent } from './Job';
import { PlanBar } from './PlanBar';
import { parseInput, sessionCommands } from './commands';
import { statusOf } from './derive';
import { baseName, clip, norm, usd4 } from './fmt';
import { t, tn } from './i18n';
import {
  acceptFolder, folderAccepted, attentionMap, autoSending, cancelJob, closePane, dialog, discardJob, drafts,
  ensureProject, escalatedFrom, executePlan, focused, folderLock, revealed, shownThread, threadLeaf, viewOfKey, getDraftText, getPaneMode, getPaneOptions, getSessionPlan, getPaneWorker, isDiscarded, isDraft,
  isMerged, jobData, jobsLoaded, layoutMode, liveSummary, markRead, maximizedPane, mergeJob, newSession, openDiff, openPicker, openProjectCommands, openSession, panes,
  paneErrors, pendingFolderChange, projectInfo, projectList, promotePane, queuePrompt, queuedPrompts, removeQueuedPrompt, resumeJob, sendPrompt, sessionFolder, setDraftText, setPaneError, setPaneMode,
  setPaneOptions, setPaneTurn, setPaneWorker, setSessionFolder, steerJob, syncJobBase, threadOfKey, threads, toggleMaximize, unread, CMDS, NEEDS_FOLDER,
  attachmentsProblem, getAttachments, setAttachments,
} from './store';
import { serverLine } from './serverText';
import { basicHash } from './settings/route';
import { PROVIDERS, liveFields, pendingAwareGet, providerInUse, providerStatus } from './settings/providers';
import { caps, load as loadConfig, pending, readPath, view } from './settings/state';
import { modeAfterSend, toTurnMode } from './modes';
import {
  workspaces,
  workspaceDetails,
  threadMetaMap,
  openWorkspaceHub,
  splitThread,
  threadDisplayTitle,
  getWorkspaceContextBudget,
} from './workspaces';
import { announce } from './store';
import { mergeText, syncText } from './derive';
import type { ModeChoice, PlanChoice, ProjectInfo, Thread, WorkspaceContextBudget } from './types';
import { Chip, Dot, Elapsed, Icon, MenuPill } from './ui';
import { closePanel, movePanel, openPanel, panels, type PanelTab } from './panel';
import { lastDelivered } from './panel/DiffTab';
import { wordRange } from './answerSearch';
import { BranchNotice, VersionSwitch } from './job/Versions';
import { BigOrbit } from './panel/team/BigOrbit';
import { SidePanel } from './SidePanel';

export function Pane({ k }: { k: string }) {
  const draft = isDraft(k) ? drafts.value[k] : null;
  const thread = threadOfKey(k);
  const text = getDraftText(k);
  const setText = (v: string) => setDraftText(k, v);
  const [error, setError] = useState('');
  const [note, setNote] = useState('');
  const [sending, setSending] = useState(false);
  const [ctxBudget, setCtxBudget] = useState<WorkspaceContextBudget | null>(null);
  const modeChoice = getPaneMode(k);
  const plan = getSessionPlan(k);
  const worker = getPaneWorker(k);
  const queued = queuedPrompts.value[k] ?? [];
  const scroller = useRef<HTMLDivElement>(null);
  const near = useRef(true);
  const multi = panes.value.length > 1;
  const isFocus = focused.value === k;
  const idx = panes.value.indexOf(k);
  const isMax = maximizedPane.value === k;
  const hiddenByMax = !!maximizedPane.value && panes.value.includes(maximizedPane.value) && !isMax;
  const isSpotlightSub = layoutMode.value === 'spotlight' && multi && idx > 0;
  const isSpotlightMain = layoutMode.value === 'spotlight' && multi && idx === 0;

  // What is on the screen: one line of the conversation. Another version may be the one running.
  const view = viewOfKey(k);
  const shown = shownThread(k);
  const newest = thread ? liveSummary(thread.last) : null;
  const leaf = view?.jobs.at(-1);
  const last = newest && !newest.isTerminal ? newest : leaf ? liveSummary(leaf) : null;
  const live = (!!last && !last.isTerminal) || !!autoSending.value[k];
  const lastJobState = thread ? (jobData.value[leaf?.id ?? '']?.j ?? null) : null;
  // The folder the next message uses (a change picked at the top included); none makes the session a conversation.
  const projectPath = sessionFolder(k) ?? undefined;
  const cmds = sessionCommands(CMDS, !!projectPath);

  useEffect(() => { if (projectPath) ensureProject(projectPath); }, [projectPath]);

  const pin = useRef<typeof revealed.value>(null);
  const showPin = () => {
    const n = scroller.current;
    const block = pin.current && document.getElementById(`job-${pin.current.id}`);
    if (!n || !block) return;
    const word = wordRange(block, pin.current!.words);
    if (typeof Highlight !== 'undefined') {
      if (word) CSS.highlights.set('found', new Highlight(word)); else CSS.highlights.delete('found');
    }
    const top = (word ?? block).getBoundingClientRect().top - n.getBoundingClientRect().top;
    n.scrollTop += top - (word ? n.clientHeight / 3 : 12);
  };

  // Follow the conversation while the reader is at the bottom; leave the scroll alone otherwise.
  const sig = view ? view.jobs.map((s) => {
    const d = jobData.value[s.id];
    const acts = d ? Object.values(d.calls).reduce((n, l) => n + l.length, 0) : 0;
    return `${s.id}:${d?.j?.status ?? ''}:${d?.events.length ?? 0}:${acts}:${d?.j?.subtasks.length ?? 0}`;
  }).join('|') : '';
  useLayoutEffect(() => {
    const n = scroller.current;
    if (pin.current) showPin();
    else if (n && near.current) n.scrollTop = n.scrollHeight;
  }, [sig]);
  useEffect(() => { near.current = true; const n = scroller.current; if (n) n.scrollTop = n.scrollHeight; }, [k]);

  // A request somebody asked to see (a search, another version) stays in place while the ones above it load, until the reader moves.
  const asked = revealed.value?.k === k ? revealed.value : null;
  useEffect(() => {
    if (!asked) return;
    pin.current = asked;
    near.current = false;
    showPin();
    if (asked.words.length) document.getElementById(`job-${asked.id}`)?.focus({ preventScroll: true });
  }, [asked]);
  const letGo = () => {
    if (!pin.current) return;
    pin.current = null;
    if (revealed.value?.k === k) revealed.value = null;
  };

  const fail = (e: unknown) => setError((e as Error).message);

  const reset = () => { setText(''); setError(''); setNote(''); setPaneError(k, ''); };

  // What the menu shows follows what Enter would send: /pergunta means talk, the plan commands with text pick their plan.
  const typed = text.trim();
  const typedPlan = /^\/(planejar|sem-plano)\s+\S/i.exec(typed)?.[1].toLowerCase();
  const mode: ModeChoice = /^\/pergunta(\s|$)/i.test(typed) ? 'read'
    : typedPlan && modeChoice === 'read' ? 'auto'
      : modeChoice;
  const shownPlan: PlanChoice = typedPlan === 'planejar' ? 'plan-only' : typedPlan ? 'direct' : plan;

  const send = async (message: string, asMode: ModeChoice, planOverride?: PlanChoice, review?: boolean, keepDraft = false) => {
    setSending(true); setError(''); setNote(''); setPaneError(k, '');
    try {
      // A draft becomes its thread while sending: the preferences are already under the new key.
      // A request sent again (keepDraft) is not the message being written: the attachments stay with the draft.
      const key = await sendPrompt(k, message, asMode, planOverride, worker, review, undefined, keepDraft, keepDraft ? [] : getAttachments(k));
      movePanel(k, key);
      setPaneMode(key, modeAfterSend(getPaneMode(key)));
    } catch (e) { fail(e); } finally { setSending(false); }
  };

  const mergeNow = (id: string) => {
    dialog.value = {
      text: t('session.shared.mergeConfirmOnly', { branch: t('session.shared.integrationBranch') }),
      okLabel: t('session.shared.mergeOk'),
      onOk: async () => {
        try {
          const out = mergeText(await mergeJob(id));
          announce(out.text);
          out.ok ? setNote(out.text) : setError(out.text);
        } catch (e) { fail(e); }
      },
    };
  };

  /** Queues the message being written with its attachments; false (and nothing lost) when they do not fit. */
  const enqueue = (item: Parameters<typeof queuePrompt>[1]) => {
    const files = getAttachments(k);
    const tooBig = attachmentsProblem(files);
    if (tooBig) { setError(tooBig); return false; }
    queuePrompt(k, files.length ? { ...item, attachments: files } : item);
    setAttachments(k, []);
    return true;
  };

  const run = async (name: string, arg: string) => {
    if (!cmds.some((c) => c.name === name)) { setError(t('session.pane.unknownCommand', { name })); return; }
    const noRun = () => setError(t('session.pane.noRunning'));
    const delivered = last && last.status === 'completed' && last.integrationBranch && !isDiscarded(last.id);
    switch (name) {
      case 'planejar': if (arg) { send(arg, mode, 'plan-only'); return; } setPaneTurn(k, 'plan-only'); reset(); setNote(t('session.pane.planOnlyOn')); return;
      case 'executar':
        if (!last || last.status !== 'planned') { setError(t('session.pane.noPendingPlan')); return; }
        reset(); executePlan(last.id).catch(fail); return;
      case 'sem-plano': if (arg) { send(arg, mode, 'direct'); return; } setPaneTurn(k, 'direct'); reset(); setNote(t('session.pane.directOn')); return;
      case 'pergunta': if (arg) { send(arg, 'read'); return; } setPaneTurn(k, 'talk'); reset(); setNote(t('session.pane.talkOn')); return;
      case 'revisar':
        if (!arg) { setError(t('session.pane.reviewUsage')); return; }
        if (live) {
          // The review is kept with the message that waits for the running request.
          if (!enqueue({ text: arg, mode: mode === 'read' ? 'change' : mode, review: true, options: getPaneOptions(k),
            planOverride: plan === 'auto' ? undefined : plan, workerOverride: worker === 'auto' ? undefined : worker })) return;
          reset(); setNote(t('session.pane.queuedReview'));
          return;
        }
        send(arg, mode === 'read' ? 'change' : mode, undefined, true); return;
      case 'novo': reset(); newSession(); return;
      case 'corrigir': {
        if (!live || !last) { noRun(); return; }
        // "/corrigir @T2 texto" picks the subtask; without it the server takes the running one scheduled last.
        const at = /^@(\S+)\s+([\s\S]+)$/.exec(arg);
        const fix = (at ? at[2] : arg).trim();
        if (!fix) { setError(t('session.pane.steerUsage')); return; }
        reset();
        steerJob(last.id, fix, at ? at[1] : undefined)
          .then((res) => {
            const how = res.method === 'restart' ? t('session.pane.steerRestart')
              : res.method === 'turn_interrupt' ? t('session.pane.steerInterrupted')
                : res.method === 'session_cancel' ? t('session.pane.steerCancelled') : t('session.pane.steerSent');
            const msg = t('session.pane.steered', { id: res.subtaskId, how });
            announce(msg); setNote(msg);
          })
          .catch(fail);
        return;
      }
      case 'cancelar': if (!live || !last) { noRun(); return; } reset(); cancelJob(last.id).catch(fail); return;
      case 'retomar':
        if (!last || !/^interrupted/.test(last.reason || '') || last.status !== 'failed') { setError(t('session.pane.notInterrupted')); return; }
        reset(); resumeJob(last.id).catch(fail); return;
      case 'diff': if (!delivered || !last) { setError(t('session.pane.noDiff')); return; } reset(); showDiff(last.id); return;
      case 'sincronizar':
        if (!delivered || !last) { setError(t('session.pane.noSyncBranch')); return; }
        reset();
        syncJobBase(last.id)
          .then((res) => {
            const synced = syncText(res);
            announce(synced.text);
            synced.ok ? setNote(synced.text) : setError(synced.text);
          })
          .catch(fail);
        return;
      case 'merge':
        if (!delivered || !last) { setError(t('session.pane.noMergeBranch')); return; }
        if (isMerged(last.id)) { setError(t('session.pane.alreadyMerged')); return; }
        reset(); mergeNow(last.id); return;
      case 'descartar':
        if (!delivered || !last) { setError(t('session.pane.noDiscardBranches')); return; }
        reset(); { const id = last.id; dialog.value = { text: t('session.shared.discardConfirm'), okLabel: t('session.shared.delete'), danger: true, onOk: () => discardJob(id).catch(fail) }; } return;
      case 'separar':
        if (!delivered || !last) { setError(t('session.pane.onlyDoneSplit')); return; }
        reset();
        const seed = await splitThread(last.id);
        if (seed) {
          newSession(seed.repoPath ?? undefined, {
            workspaceId: seed.workspaceId ?? undefined,
            baseRef: seed.suggestedBaseRef ?? undefined,
            initialPrompt: seed.summaryCheckpoint || undefined,
          });
          setNote(t('session.pane.splitDone'));
        } else {
          setError(t('session.pane.splitFailed'));
        }
        return;
    }
  };

  const submit = (textOverride?: string) => {
    const message = (typeof textOverride === 'string' ? textOverride : text).trim();
    if (!message || sending) return;
    setError(''); setNote(''); setPaneError(k, '');
    const parsed = parseInput(message, cmds.map((c) => c.name));
    if (parsed.kind === 'command') { run(parsed.name, parsed.arg); return; }
    if (parsed.kind === 'unknown') { setError(t('session.pane.unknownCommand', { name: parsed.name })); return; }
    if (live) {
      if (!enqueue({
        text: message,
        mode,
        planOverride: plan === 'auto' ? undefined : plan,
        workerOverride: worker === 'auto' ? undefined : worker,
        options: getPaneOptions(k),
      })) return;
      setText('');
      setPaneMode(k, modeAfterSend(modeChoice));
      setNote(t('session.pane.queued'));
      return;
    }
    send(message, mode);
  };

  // header
  const st = last ? statusOf(last, !!escalatedFrom.value[last.id]) : null;
  const title = thread ? clip(threadDisplayTitle(thread), 80) : t('session.pane.newSession');
  const costAll = thread ? thread.jobs.reduce((a, s) => a + (liveSummary(s).estimatedCostUsd || 0), 0) : 0;
  const unreadTone = unread.value[k];
  const att = thread ? attentionMap.value[thread.rootId] : 'idle';
  const ringTone = !isFocus ? (unreadTone ?? (att === 'needs_attention' ? 'warn' : att === 'ready_merge' ? 'ok' : null)) : null;
  const single = panes.value.length === 1;

  // Thread metadata for project badge and moved-from warning
  const threadMeta = thread ? threadMetaMap.value[thread.rootId] : null;
  const workspaceName = threadMeta?.workspaceId ? workspaces.value.find(w => w.workspace.id === threadMeta.workspaceId)?.workspace.name : null;
  const movedFromName = threadMeta?.movedFromWorkspaceId ? workspaces.value.find(w => w.workspace.id === threadMeta.movedFromWorkspaceId)?.workspace.name : null;

  const paneWorkspaceId = draft?.workspaceId ?? threadMeta?.workspaceId ?? thread?.last.workspaceId ?? null;
  const wsSummary = paneWorkspaceId ? workspaces.value.find(w => w.workspace.id === paneWorkspaceId) ?? null : null;
  const ctxCount = ctxBudget?.items.length ?? wsSummary?.contextItemCount ?? 0;
  const ctxAlert = !!wsSummary?.workspace.pendingInstructions
    || !!(paneWorkspaceId ? workspaceDetails.value[paneWorkspaceId]?.workspace.pendingInstructions : null)
    || !!ctxBudget?.instructionsTruncated
    || !!ctxBudget?.items.some((i) => i.truncated || i.overflow);

  // The drawer adds and removes items: the count of the button follows them.
  const ctxItems = paneWorkspaceId ? workspaceDetails.value[paneWorkspaceId]?.contextItems.length : undefined;
  useEffect(() => {
    if (!paneWorkspaceId) { setCtxBudget(null); return; }
    let alive = true;
    getWorkspaceContextBudget(paneWorkspaceId).then((b) => { if (alive) setCtxBudget(b); });
    return () => { alive = false; };
  }, [paneWorkspaceId, ctxItems]);

  const panelTab = panels.value[k]?.tab;
  const togglePanel = (tab: PanelTab) => (panelTab === tab ? closePanel(k) : openPanel(k, { tab }));
  // The diff opens in the side tab; full screen only when the tab has nothing to anchor on.
  const showDiff = (id: string, file?: string, line?: number) =>
    (lastDelivered(shown) ? openPanel(k, { tab: 'diff', jobId: id, file, line }) : openDiff(k, id, file, line));

  return (
    <section class={`pane${isFocus && multi ? ' focus' : ''}${ringTone ? ` pane-ring-${ringTone}` : ''}${isMax ? ' maximized' : ''}${hiddenByMax ? ' hidden-by-max' : ''}${isSpotlightMain ? ' spotlight-main' : ''}`}
      aria-label={t('session.pane.label', { title })} onMouseDown={() => { markRead(k); if (!isFocus) focused.value = k; }}>
        <header class="pane-head" onDblClick={(e) => {
        if ((e.target as HTMLElement).closest('button')) return;
        if (isSpotlightSub) promotePane(k);
        else if (multi) toggleMaximize(k);
      }}>
        <Dot tone={st?.tone ?? 'muted'} />
        {!single && <h2 title={thread?.jobs[0].prompt}>{title}</h2>}
        <FolderControl k={k} onLocked={(why) => { setNote(''); setError(why); }} />
        {pendingFolderChange(k) !== undefined && <span class="pane-folder-note">{t('session.pane.appliesNext')}</span>}
        {/* Project badge */}
        {workspaceName && (
          <button type="button" class="pane-proj-badge" title={t('session.pane.openProject')} aria-label={t('session.pane.openProjectNamed', { name: workspaceName })}
            onClick={() => { openWorkspaceHub(threadMeta?.workspaceId ?? null); }}>
            <Icon name="folderPlus" size={11} /> {workspaceName}
          </button>
        )}
        {/* Moved-from warning */}
        {movedFromName && (
          <span class="pane-moved-from" title={t('session.pane.movedFromTitle', { name: movedFromName })}>
            <Icon name="move" size={11} /> {t('session.pane.movedFrom', { name: movedFromName })}
          </span>
        )}
        <span class="grow" />
        {st && <Chip tone={st.tone}>{st.text}{live && last ? <> · <Elapsed since={last.createdAt} /></> : null}</Chip>}
        {thread && <Chip>{usd4(costAll)}</Chip>}
        {(paneWorkspaceId || projectPath) && (
          <button type="button" class={`btn btn-sm${panelTab === 'context' ? ' btn-primary' : ''}`}
            aria-pressed={panelTab === 'context'}
            title={!paneWorkspaceId ? t('session.pane.contextNoProject') : ctxAlert ? t('session.pane.contextAlert') : t('session.pane.contextTitle')}
            onClick={() => togglePanel('context')}>
            <Icon name="folder" size={12} /> {t('session.pane.context')}{paneWorkspaceId ? ` (${ctxCount})` : ''}{ctxAlert && <span class="ctx-alert-dot" aria-hidden="true" />}
          </button>
        )}
        {thread && (
          <button type="button" class={`btn btn-sm${panelTab === 'decisions' ? ' btn-primary' : ''}`}
            aria-pressed={panelTab === 'decisions'}
            title={t('session.pane.decisionsTitle')}
            onClick={() => togglePanel('decisions')}>
            {t('session.pane.decisions')}
          </button>
        )}
        {isSpotlightSub && (
          <button type="button" class="icon-btn" title={t('session.pane.spotlight')} aria-label={t('session.pane.spotlightLabel')} onClick={() => promotePane(k)}>
            <Icon name="star" size={14} />
          </button>
        )}
        {multi && (
          <button type="button" class="icon-btn" title={isMax ? t('session.pane.restoreEsc') : t('session.pane.maximize')}
            aria-label={isMax ? t('session.pane.restore') : t('session.pane.maximize')} onClick={() => toggleMaximize(k)}>
            <Icon name={isMax ? 'compress' : 'expand'} size={14} />
          </button>
        )}
        {multi && <button type="button" class="icon-btn" title={t('session.pane.closeTitle')} aria-label={t('session.pane.close')} onClick={() => closePane(k)}><Icon name="close" /></button>}
      </header>

      <div class="pane-body" style={{ display: 'flex', flex: '1 1 auto', minHeight: 0 }}>
      <div class="pane-scroll" ref={scroller} style={{ flex: '1 1 0', minWidth: 0 }}
        onScroll={(e) => { const n = e.currentTarget; near.current = n.scrollHeight - n.scrollTop - n.clientHeight < 90; }}
        onWheel={letGo} onTouchMove={letGo} onPointerDown={letGo} onKeyDown={letGo}>
        <div class="pane-inner">
          {thread
            ? view!.jobs.flatMap((s, i) => [
              view!.versions[s.id] && (
                <VersionSwitch key={`versions-${view!.jobs[i - 1]?.id ?? ''}`} k={k} id={s.id} versions={view!.versions[s.id]}
                  onSwitch={() => { near.current = false; letGo(); }} />
              ),
              <JobBlock key={s.id} k={k} sum={s} isLast={i === view!.jobs.length - 1} onDiff={showDiff} onError={setError}
                onShowAgent={() => { near.current = false; }}
                onRetryWithPlan={live ? undefined : (p, pMode) => send(p, 'change', pMode ?? 'plan-only', undefined, true)}
                onAdjustPlan={live ? undefined : () => {
                  setPaneTurn(k, 'plan-only');
                  setNote(t('session.pane.adjustPlan'));
                  document.getElementById(`ta-${k}`)?.focus();
                }}
                onEditPrompt={(p) => setText(p)} />,
            ])
            : <Empty k={k} loading={!draft && !jobsLoaded.value} missing={!draft && jobsLoaded.value} />}
        </div>
      </div>
      <SidePanel k={k} thread={shown} workspaceId={paneWorkspaceId} />
      <BigOrbit k={k} thread={shown} />
      </div>

      <BranchNotice k={k} />
      {(error || paneErrors.value[k] || note) && (
        <p class={`pane-msg ${error || paneErrors.value[k] ? 't-bad' : 't-ok'}`} role={error || paneErrors.value[k] ? 'alert' : 'status'}>
          {error || paneErrors.value[k] || note}
          {(error || paneErrors.value[k]) === NEEDS_FOLDER && (
            <> <button type="button" class="link-btn" onClick={() => openPicker((p) => { setSessionFolder(k, p); setError(''); setPaneError(k, ''); })}>{t('session.shared.chooseFolder')}</button></>
          )}
        </p>
      )}

      <PlanBar k={k} job={lastJobState} onSelectSubtask={(id) => {
        near.current = false;
        showAgent(lastJobState!.id, id);
      }} />

      <Composer k={k} thread={thread} value={text} onValue={setText} onSubmit={submit} sending={sending} live={live}
        mode={mode} plan={shownPlan} locked={modeChoice === 'read'} onTurn={(turn) => setPaneTurn(k, turn)}
        worker={worker} onWorker={(w) => setPaneWorker(k, w)}
        options={getPaneOptions(k)} onOptions={(o) => setPaneOptions(k, o)}
        queued={queued}
        onEditQueued={(i) => {
          const item = queued[i];
          if (!item) return;
          setText(text.trim() ? `${text.replace(/\s+$/, '')}\n\n${item.text}` : item.text);
          if (item.attachments) setAttachments(k, [...getAttachments(k), ...item.attachments]);
          removeQueuedPrompt(k, i);
        }}
        onClearQueued={(i) => removeQueuedPrompt(k, i)}
        onPickProject={(p) => setSessionFolder(k, p)} />
    </section>
  );
}

/**
 * The folder of the session, at the top: pick, change or take it out. On a thread the change goes with the next
 * message; with a delivery not merged nor discarded it is locked, and a click says why.
 */
function FolderControl({ k, onLocked }: { k: string; onLocked: (why: string) => void }) {
  const folder = sessionFolder(k);
  const change = pendingFolderChange(k);
  const lock = folderLock(k);
  const name = folder ? projectInfo(folder)?.name ?? baseName(folder) : t('session.shared.noFolder');
  if (lock) {
    return (
      <button type="button" class="pill pane-folder locked" aria-disabled="true" title={lock}
        aria-label={t('session.folder.locked', { name, why: lock })} onClick={() => onLocked(lock)}>
        <Icon name="folder" size={12} /> {name}
      </button>
    );
  }
  const others = projectList.value.filter((p) => !folder || norm(p.path) !== norm(folder)).slice(0, 8);
  const title = change !== undefined
    ? (change ? t('session.folder.changes', { path: change }) : t('session.folder.leaves'))
    : folder ?? t('session.shared.folderUnused');
  return (
    <MenuPill<string> label={t('session.folder.label', { name: change !== undefined ? t('session.folder.nextName', { name }) : name })} title={title} value="" placeholder={name}
      className={`pane-folder${folder ? '' : ' none'}${change !== undefined ? ' changed' : ''}`}
      options={[
        ...others.map((p) => ({ value: `path:${p.path}`, label: p.name, hint: p.path })),
        { value: '__add', label: folder ? t('session.folder.other') : t('session.folder.pick') },
        ...(folder ? [{ value: '__none', label: t('session.folder.remove'), hint: t('session.folder.removeHint') }] : []),
        ...(change !== undefined ? [{ value: '__keep', label: t('session.folder.keep'), hint: t('session.folder.keepHint') }] : []),
      ]}
      onChange={(v) => {
        if (v === '__add') openPicker((p) => setSessionFolder(k, p));
        else if (v === '__none') setSessionFolder(k, null);
        else if (v === '__keep') setSessionFolder(k, threadLeaf(k)?.repoPath || null);
        else if (v.startsWith('path:')) setSessionFolder(k, v.slice('path:'.length));
      }} />
  );
}

function Empty({ k, loading, missing }: { k: string; loading: boolean; missing: boolean }) {
  if (loading) return <div class="empty"><p>{t('session.empty.loading')}</p></div>;
  if (missing) return <div class="empty"><h1>{t('session.empty.notFound')}</h1><p>{t('session.empty.notFoundHint')}</p></div>;
  const draft = drafts.value[k];
  const wsId = draft?.workspaceId ?? null;
  // The folder the first message uses: without one the session is a conversation.
  const path = sessionFolder(k) ?? undefined;
  const info = projectInfo(path);
  const turn = toTurnMode(getPaneMode(k), getSessionPlan(k));
  const pickFolder = () => openPicker((p) => setSessionFolder(k, p));

  if (wsId) {
    const summary = workspaces.value.find((w) => w.workspace.id === wsId) ?? null;
    const workspace = summary?.workspace ?? null;
    const contextCount = summary?.contextItemCount ?? 0;
    const mcpServers = workspace?.mcpServers ?? [];
    const chat = !path;
    const recent = Object.entries(threadMetaMap.value)
      .filter(([, meta]) => meta.workspaceId === wsId && !meta.archived)
      .sort((a, b) => Date.parse(b[1].updatedAt) - Date.parse(a[1].updatedAt))
      .map(([rootId]) => threads.value.find((x) => x.rootId === rootId))
      .filter((x): x is Thread => !!x)
      .slice(0, 3);
    return (
      <div class="empty project-welcome" style={{ margin: 'auto' }}>
        <h1>{workspace?.name ?? t('session.empty.project')}</h1>
        {workspace?.description && <p class="muted">{workspace.description}</p>}
        <div class="empty-chips">
          <span class={`chip${workspace?.instructions?.trim() ? '' : ' t-muted'}`}
            title={workspace?.instructions?.trim() ? t('session.empty.instructionsUsed') : t('session.empty.noInstructionsYet')}>
            {workspace?.instructions?.trim() ? t('session.empty.instructionsOn') : t('session.empty.noInstructions')}
          </span>
          <span class={`chip${contextCount > 0 ? '' : ' t-muted'}`}>
            {contextCount > 0 ? tn('session.empty.knowledge', contextCount) : t('session.empty.noKnowledge')}
          </span>
          <span class={`chip${mcpServers.length > 0 ? '' : ' t-muted'}`} title={mcpServers.length > 0 ? mcpServers.join(', ') : t('session.empty.noMcpConfigured')}>
            {mcpServers.length > 0 ? t('session.empty.mcps', { names: mcpServers.join(', ') }) : t('session.empty.noMcps')}
          </span>
        </div>
        <p><button type="button" class="btn btn-sm" onClick={() => openWorkspaceHub(wsId)}>{t('session.empty.openContext')}</button></p>
        {!!workspace?.starterPrompts?.length && (
          <div class="project-recent">
            <p class="muted">{t('session.empty.starters')}</p>
            <div class="empty-chips" style={{ flexWrap: 'wrap' }}>
              {workspace.starterPrompts.map((s, i) => (
                <button type="button" key={i} class="btn btn-sm" title={s.prompt}
                  onClick={() => {
                    // Fills the message, never sends; what was already written stays.
                    const cur = getDraftText(k).replace(/\s+$/, '');
                    setDraftText(k, cur ? `${cur}\n\n${s.prompt}` : s.prompt);
                    document.getElementById(`ta-${k}`)?.focus();
                  }}>
                  {s.title}
                </button>
              ))}
            </div>
          </div>
        )}
        {!chat && (
          <div class="empty-chips">
            <button type="button" class={`btn btn-sm${turn === 'plan-only' ? ' btn-primary' : ''}`} aria-pressed={turn === 'plan-only'}
              onClick={() => setPaneTurn(k, 'plan-only')}>/planejar</button>
            <button type="button" class={`btn btn-sm${turn === 'talk' ? ' btn-primary' : ''}`} aria-pressed={turn === 'talk'}
              onClick={() => setPaneTurn(k, 'talk')}>/pergunta</button>
            <button type="button" class={`btn btn-sm${turn === 'direct' ? ' btn-primary' : ''}`} aria-pressed={turn === 'direct'}
              onClick={() => setPaneTurn(k, 'direct')}>/sem-plano</button>
          </div>
        )}
        {recent.length > 0 && (
          <div class="project-recent">
            <p class="muted">{t('session.empty.recent')}</p>
            <div class="empty-chips">
              {recent.map((x) => (
                <button type="button" key={x.rootId} class="btn btn-sm" title={x.jobs[0]?.prompt ?? ''}
                  onClick={() => openSession(x.rootId)}>
                  {clip(threadDisplayTitle(x), 40)}
                </button>
              ))}
            </div>
          </div>
        )}
        {path && info?.isRepo && !info.testCommand && !chat && (
          <p><button type="button" class="btn btn-sm" onClick={() => openProjectCommands(path)}>{t('session.shared.configureTest')}</button></p>
        )}
        {path && info && !chat && <PlainFolderNotice info={info} />}
        <p class="muted">{chat ? t('session.empty.chatHint') : t('session.empty.requestHint')} {tn('session.empty.openPanes', panes.value.length)}.</p>
      </div>
    );
  }

  // Nothing was ever asked here: walk through the whole path once.
  if (jobsLoaded.value && threads.value.length === 0) return <Welcome k={k} />;

  if (!path) {
    return (
      <div class="empty" style={{ margin: 'auto' }}>
        <h1>{t('session.empty.onYourMind')}</h1>
        <p><button type="button" class="btn btn-sm" onClick={pickFolder}><Icon name="folder" size={12} /> {t('session.shared.chooseFolder')}</button></p>
        <p class="muted">{t('session.empty.noFolderChat')} {t('session.empty.typeBefore')} <code>/</code> {t('session.empty.typeAfter')}</p>
      </div>
    );
  }

  return (
    <div class="empty" style={{ margin: 'auto' }}>
      <h1>{t('session.empty.whatIn', { name: info?.name ?? baseName(path) })}</h1>
      <div class="empty-chips">
        <button type="button" class={`btn btn-sm${turn === 'plan-only' ? ' btn-primary' : ''}`} aria-pressed={turn === 'plan-only'}
          onClick={() => setPaneTurn(k, 'plan-only')}>/planejar</button>
        <button type="button" class={`btn btn-sm${turn === 'talk' ? ' btn-primary' : ''}`} aria-pressed={turn === 'talk'}
          onClick={() => setPaneTurn(k, 'talk')}>/pergunta</button>
        <button type="button" class={`btn btn-sm${turn === 'direct' ? ' btn-primary' : ''}`} aria-pressed={turn === 'direct'}
          onClick={() => setPaneTurn(k, 'direct')}>/sem-plano</button>
      </div>
      {info?.isRepo && !info.testCommand && (
        <p><button type="button" class="btn btn-sm" onClick={() => openProjectCommands(path)}>{t('session.shared.configureTest')}</button></p>
      )}
      {info && <PlainFolderNotice info={info} />}
      <p class="muted">{turn === 'plan-only' ? t('session.empty.hintPlanOnly') : turn === 'plan' ? t('session.empty.hintPlan')
        : turn === 'direct' ? t('session.empty.hintDirect') : turn === 'talk' ? t('session.empty.hintTalk') : t('session.empty.requestHint')}</p>
    </div>
  );
}

/** The warning of a folder without git, with the action that releases the send. Nothing for a repository. */
function PlainFolderNotice({ info }: { info: ProjectInfo }) {
  if (info.isRepo) return null;
  if (info.refusal) return <p class="t-warn">{serverLine(info.refusal)}</p>;
  if (folderAccepted(info.path)) return null;
  return (
    <div>
      <p class="t-warn">{t('session.empty.notRepo', { name: info.name })}</p>
      <p><button type="button" class="btn btn-sm" onClick={() => acceptFolder(info.path)}>{t('shell.shared.useAnyway')}</button></p>
      <p class="muted">{t('shell.shared.historyOutside')}</p>
    </div>
  );
}

const EXAMPLE_REQUEST = t('session.welcome.example');

/** The first opening, before any session exists: the three steps, with a warning first when no provider can answer. */
function Welcome({ k }: { k: string }) {
  const path = sessionFolder(k) ?? undefined;
  const info = projectInfo(path);
  // The settings screen may not have been opened yet: read what it would, to know whether someone can do the work.
  useEffect(() => { if (!view.value || !caps.value) void loadConfig(); }, []);
  const get = pendingAwareGet(readPath, pending.value);
  const fields = liveFields(view.value?.fields ?? [], pending.value);
  // Without both reads nothing can be asserted, so no warning.
  const noProvider = !!view.value && !!caps.value && !PROVIDERS.some((p) =>
    providerInUse(p.id, get, fields) && providerStatus(p.id, get, caps.value, fields).tone === 'ok');
  const useExample = () => {
    // Fills the message, never sends; what was already written stays.
    const cur = getDraftText(k).replace(/\s+$/, '');
    setDraftText(k, cur ? `${cur}\n\n${EXAMPLE_REQUEST}` : EXAMPLE_REQUEST);
    document.getElementById(`ta-${k}`)?.focus();
  };

  return (
    <div class="empty welcome">
      <h1>{t('session.welcome.title')}</h1>
      {noProvider && (
        <div class="welcome-warn" role="status">
          <span>{t('session.welcome.noProvider')}</span>
          <button type="button" class="btn btn-sm" onClick={() => { location.hash = basicHash('provedores'); }}>{t('session.welcome.setupProviders')}</button>
        </div>
      )}
      <ol class="welcome-steps">
        <li>
          <h2>{t('session.welcome.step1')}</h2>
          <p>{path ? <>{t('session.welcome.chosen')} <b>{info?.name ?? baseName(path)}</b>.</> : t('session.empty.noFolderChat')}</p>
          {info && <PlainFolderNotice info={info} />}
          <p>
            <button type="button" class="btn btn-sm" onClick={() => openPicker((p) => setSessionFolder(k, p))}><Icon name="folder" size={12} /> {path ? t('session.welcome.changeFolder') : t('session.shared.chooseFolder')}</button>
            {path && info?.isRepo && !info.testCommand && <> <button type="button" class="btn btn-sm" onClick={() => openProjectCommands(path)}>{t('session.shared.configureTest')}</button></>}
          </p>
        </li>
        <li>
          <h2>{t('session.welcome.step2')}</h2>
          <p>{t('session.welcome.step2Hint')}</p>
          <button type="button" class="welcome-example" onClick={useExample}>{EXAMPLE_REQUEST}</button>
        </li>
        <li>
          <h2>{t('session.welcome.step3')}</h2>
          <p>{t('session.welcome.step3Hint')}</p>
        </li>
      </ol>
    </div>
  );
}
