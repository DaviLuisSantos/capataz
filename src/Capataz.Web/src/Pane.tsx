import { useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { Composer } from './Composer';
import { JobBlock } from './Job';
import { PlanBar } from './PlanBar';
import { parseInput, sessionCommands } from './commands';
import { statusOf } from './derive';
import { baseName, clip, norm, plural, usd4 } from './fmt';
import {
  attentionMap, autoSending, cancelJob, closePane, dialog, discardJob, drafts,
  ensureProject, escalatedFrom, executePlan, focused, folderLock, getDraftText, getPaneMode, getPaneOptions, getSessionPlan, getPaneWorker, isDiscarded, isDraft,
  isMerged, jobData, jobsLoaded, layoutMode, liveSummary, markRead, maximizedPane, mergeJob, newSession, openDiff, openPicker, openProjectCommands, openSession, panes,
  paneErrors, pendingFolderChange, projectInfo, projectList, promotePane, queuePrompt, queuedPrompts, removeQueuedPrompt, resumeJob, sendPrompt, sessionFolder, setDraftText, setPaneError, setPaneMode,
  setPaneOptions, setPaneTurn, setPaneWorker, setSessionFolder, steerJob, syncJobBase, threadOfKey, threads, toggleMaximize, unread, CMDS, NEEDS_FOLDER,
  attachmentsProblem, getAttachments, setAttachments,
} from './store';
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
import { mergeText } from './derive';
import type { ModeChoice, PlanChoice, Thread, WorkspaceContextBudget } from './types';
import { Chip, Dot, Elapsed, Icon, MenuPill } from './ui';
import { closePanel, movePanel, openPanel, panels, type PanelTab } from './panel';
import { lastDelivered } from './panel/DiffTab';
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

  const last = thread ? liveSummary(thread.last) : null;
  const live = (!!last && !last.isTerminal) || !!autoSending.value[k];
  const lastJobState = thread ? (jobData.value[thread.jobs.at(-1)?.id ?? '']?.j ?? null) : null;
  // The folder the next message uses (a change picked at the top included); none makes the session a conversation.
  const projectPath = sessionFolder(k) ?? undefined;
  const cmds = sessionCommands(CMDS, !!projectPath);

  useEffect(() => { if (projectPath) ensureProject(projectPath); }, [projectPath]);

  // Follow the conversation while the reader is at the bottom; leave the scroll alone otherwise.
  const sig = thread ? thread.jobs.map((s) => {
    const d = jobData.value[s.id];
    const acts = d ? Object.values(d.calls).reduce((n, l) => n + l.length, 0) : 0;
    return `${s.id}:${d?.j?.status ?? ''}:${d?.events.length ?? 0}:${acts}:${d?.j?.subtasks.length ?? 0}`;
  }).join('|') : '';
  useLayoutEffect(() => {
    const n = scroller.current;
    if (n && near.current) n.scrollTop = n.scrollHeight;
  }, [sig]);
  useEffect(() => { near.current = true; const n = scroller.current; if (n) n.scrollTop = n.scrollHeight; }, [k]);

  const fail = (e: unknown) => setError((e as Error).message);

  const reset = () => { setText(''); setError(''); setNote(''); setPaneError(k, ''); };

  // What the menu shows follows what Enter would send: /pergunta means talk, the plan commands with text pick their plan.
  const typed = text.trim();
  const typedPlan = /^\/(planejar|sem-plano)\s+\S/i.exec(typed)?.[1].toLowerCase();
  const mode: ModeChoice = /^\/pergunta(\s|$)/i.test(typed) ? 'read'
    : typedPlan && modeChoice === 'read' ? 'auto'
      : modeChoice;
  const shownPlan: PlanChoice = typedPlan === 'planejar' ? 'plan-only' : typedPlan ? 'direct' : plan;

  const send = async (t: string, asMode: ModeChoice, planOverride?: PlanChoice, review?: boolean, keepDraft = false) => {
    setSending(true); setError(''); setNote(''); setPaneError(k, '');
    try {
      // A draft becomes its thread while sending: the preferences are already under the new key.
      // A request sent again (keepDraft) is not the message being written: the attachments stay with the draft.
      const key = await sendPrompt(k, t, asMode, planOverride, worker, review, undefined, keepDraft, keepDraft ? [] : getAttachments(k));
      movePanel(k, key);
      setPaneMode(key, modeAfterSend(getPaneMode(key)));
    } catch (e) { fail(e); } finally { setSending(false); }
  };

  const mergeNow = (id: string) => {
    dialog.value = {
      text: 'Juntar a branch de integração na branch atual do seu repositório com git merge --no-ff? É a única ação do Capataz que altera a sua branch.',
      okLabel: 'Fazer merge',
      onOk: async () => { const res = await mergeJob(id); const t = mergeText(res); announce(t.text); res.status === 'merged' ? setNote(t.text) : setError(t.text); },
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
    if (!cmds.some((c) => c.name === name)) { setError(`Comando desconhecido: /${name}. Digite / para ver a lista.`); return; }
    const noRun = () => setError('Não há pedido rodando nesta sessão.');
    const delivered = last && last.status === 'completed' && last.integrationBranch && !isDiscarded(last.id);
    switch (name) {
      case 'planejar': if (arg) { send(arg, mode, 'plan-only'); return; } setPaneTurn(k, 'plan-only'); reset(); setNote('Só planejar ligado: o Claude monta o plano e pergunta antes de executar.'); return;
      case 'executar':
        if (!last || last.status !== 'planned') { setError('O último pedido desta sessão não tem um plano aguardando aprovação.'); return; }
        reset(); executePlan(last.id).catch(fail); return;
      case 'sem-plano': if (arg) { send(arg, mode, 'direct'); return; } setPaneTurn(k, 'direct'); reset(); setNote('Sem plano ligado: execução direta.'); return;
      case 'pergunta': if (arg) { send(arg, 'read'); return; } setPaneTurn(k, 'talk'); reset(); setNote('Só conversar ligado: nenhum arquivo é alterado até você soltar.'); return;
      case 'revisar':
        if (!arg) { setError('Use /revisar seguido do pedido, ex.: /revisar corrigir validação'); return; }
        if (live) {
          // The review is kept with the message that waits for the running request.
          if (!enqueue({ text: arg, mode: mode === 'read' ? 'change' : mode, review: true, options: getPaneOptions(k),
            planOverride: plan === 'auto' ? undefined : plan, workerOverride: worker === 'auto' ? undefined : worker })) return;
          reset(); setNote('Mensagem na fila com revisão cross-model: será enviada assim que o pedido atual concluir.');
          return;
        }
        send(arg, mode === 'read' ? 'change' : mode, undefined, true); return;
      case 'novo': reset(); newSession(); return;
      case 'corrigir': {
        if (!live || !last) { noRun(); return; }
        // "/corrigir @T2 texto" picks the subtask; without it the server takes the running one scheduled last.
        const at = /^@(\S+)\s+([\s\S]+)$/.exec(arg);
        const fix = (at ? at[2] : arg).trim();
        if (!fix) { setError('Use /corrigir seguido da correção, ex.: /corrigir use a API nova em vez da antiga'); return; }
        reset();
        steerJob(last.id, fix, at ? at[1] : undefined)
          .then((res) => {
            const how = res.method === 'restart' ? 'o worker recomeça na mesma worktree, mantendo o que já fez'
              : res.method === 'turn_interrupt' ? 'turno interrompido, seguindo com a correção'
                : res.method === 'session_cancel' ? 'prompt cancelado, seguindo com a correção' : 'enviada';
            const msg = `Correção enviada para ${res.subtaskId}: ${how}.`;
            announce(msg); setNote(msg);
          })
          .catch(fail);
        return;
      }
      case 'cancelar': if (!live || !last) { noRun(); return; } reset(); cancelJob(last.id).catch(fail); return;
      case 'retomar':
        if (!last || !/^interrupted/.test(last.reason || '') || last.status !== 'failed') { setError('O último pedido desta sessão não foi interrompido pelo servidor.'); return; }
        reset(); resumeJob(last.id).catch(fail); return;
      case 'diff': if (!delivered || !last) { setError('O último pedido desta sessão não tem alterações para mostrar.'); return; } reset(); showDiff(last.id); return;
      case 'sincronizar':
        if (!delivered || !last) { setError('O último pedido desta sessão não tem branch para sincronizar.'); return; }
        reset();
        syncJobBase(last.id)
          .then((res) => {
            const ok = res.status === 'ok' || res.status === 'already_up_to_date';
            const msg = res.reason || (ok ? 'Sincronizado com o HEAD atual.' : 'Falha ao sincronizar com a base.');
            announce(msg);
            ok ? setNote(msg) : setError(msg);
          })
          .catch(fail);
        return;
      case 'merge':
        if (!delivered || !last) { setError('O último pedido desta sessão não tem branch para juntar.'); return; }
        if (isMerged(last.id)) { setError('O último pedido já foi juntado.'); return; }
        reset(); mergeNow(last.id); return;
      case 'descartar':
        if (!delivered || !last) { setError('O último pedido desta sessão não tem branches para descartar.'); return; }
        reset(); { const id = last.id; dialog.value = { text: 'Apagar as branches deste pedido? Isso não mexe na sua branch.', okLabel: 'Apagar', danger: true, onOk: () => discardJob(id).catch(fail) }; } return;
      case 'separar':
        if (!delivered || !last) { setError('Apenas sessões concluídas podem ser separadas.'); return; }
        reset();
        const seed = await splitThread(last.id);
        if (seed) {
          newSession(seed.repoPath ?? undefined, {
            workspaceId: seed.workspaceId ?? undefined,
            baseRef: seed.suggestedBaseRef ?? undefined,
            initialPrompt: seed.summaryCheckpoint || undefined,
          });
          setNote('Nova sessão criada com o resumo do contexto.');
        } else {
          setError('Não foi possível separar a sessão.');
        }
        return;
    }
  };

  const submit = (textOverride?: string) => {
    const t = (typeof textOverride === 'string' ? textOverride : text).trim();
    if (!t || sending) return;
    setError(''); setNote(''); setPaneError(k, '');
    const parsed = parseInput(t, cmds.map((c) => c.name));
    if (parsed.kind === 'command') { run(parsed.name, parsed.arg); return; }
    if (parsed.kind === 'unknown') { setError(`Comando desconhecido: /${parsed.name}. Digite / para ver a lista.`); return; }
    if (live) {
      if (!enqueue({
        text: t,
        mode,
        planOverride: plan === 'auto' ? undefined : plan,
        workerOverride: worker === 'auto' ? undefined : worker,
        options: getPaneOptions(k),
      })) return;
      setText('');
      setPaneMode(k, modeAfterSend(modeChoice));
      setNote('Mensagem na fila: será enviada assim que o pedido atual concluir.');
      return;
    }
    send(t, mode);
  };

  // header
  const st = last ? statusOf(last, !!escalatedFrom.value[last.id]) : null;
  const title = thread ? clip(threadDisplayTitle(thread), 80) : 'Nova sessão';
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

  useEffect(() => {
    if (!paneWorkspaceId) { setCtxBudget(null); return; }
    let alive = true;
    getWorkspaceContextBudget(paneWorkspaceId).then((b) => { if (alive) setCtxBudget(b); });
    return () => { alive = false; };
  }, [paneWorkspaceId]);

  const panelTab = panels.value[k]?.tab;
  const togglePanel = (tab: PanelTab) => (panelTab === tab ? closePanel(k) : openPanel(k, { tab }));
  // The diff opens in the side tab; full screen only when the tab has nothing to anchor on.
  const showDiff = (id: string, file?: string) =>
    (lastDelivered(thread) ? openPanel(k, { tab: 'diff', jobId: id, file }) : openDiff(k, id, file));

  return (
    <section class={`pane${isFocus && multi ? ' focus' : ''}${ringTone ? ` pane-ring-${ringTone}` : ''}${isMax ? ' maximized' : ''}${hiddenByMax ? ' hidden-by-max' : ''}${isSpotlightMain ? ' spotlight-main' : ''}`}
      aria-label={`Sessão: ${title}`} onMouseDown={() => { markRead(k); if (!isFocus) focused.value = k; }}>
        <header class="pane-head" onDblClick={(e) => {
        if ((e.target as HTMLElement).closest('button')) return;
        if (isSpotlightSub) promotePane(k);
        else if (multi) toggleMaximize(k);
      }}>
        <Dot tone={st?.tone ?? 'muted'} />
        {!single && <h2 title={thread?.jobs[0].prompt}>{title}</h2>}
        <FolderControl k={k} onLocked={(why) => { setNote(''); setError(why); }} />
        {pendingFolderChange(k) !== undefined && <span class="pane-folder-note">vale na próxima mensagem</span>}
        {/* Project badge */}
        {workspaceName && (
          <button type="button" class="pane-proj-badge" title="Abrir projeto" aria-label={`Abrir projeto ${workspaceName}`}
            onClick={() => { openWorkspaceHub(threadMeta?.workspaceId ?? null); }}>
            <Icon name="folderPlus" size={11} /> {workspaceName}
          </button>
        )}
        {/* Moved-from warning */}
        {movedFromName && (
          <span class="pane-moved-from" title={`Esta sessão foi movida de ${movedFromName}`}>
            <Icon name="move" size={11} /> Movida de {movedFromName}
          </span>
        )}
        <span class="grow" />
        {st && <Chip tone={st.tone}>{st.text}{live && last ? <> · <Elapsed since={last.createdAt} /></> : null}</Chip>}
        {thread && <Chip>{usd4(costAll)}</Chip>}
        {(paneWorkspaceId || projectPath) && (
          <button type="button" class={`btn btn-sm${panelTab === 'context' ? ' btn-primary' : ''}`}
            aria-pressed={panelTab === 'context'}
            title={!paneWorkspaceId ? 'Pasta, base e comandos' : ctxAlert ? 'Contexto do projeto (atenção: proposta pendente, item truncado ou em overflow)' : 'Contexto do projeto'}
            onClick={() => togglePanel('context')}>
            <Icon name="folder" size={12} /> Contexto{paneWorkspaceId ? ` (${ctxCount})` : ''}{ctxAlert && <span class="ctx-alert-dot" aria-hidden="true" />}
          </button>
        )}
        {thread && (
          <button type="button" class={`btn btn-sm${panelTab === 'decisions' ? ' btn-primary' : ''}`}
            aria-pressed={panelTab === 'decisions'}
            title="Ver decisões de modelo e roteamento de toda a conversa"
            onClick={() => togglePanel('decisions')}>
            Decisões
          </button>
        )}
        {isSpotlightSub && (
          <button type="button" class="icon-btn" title="Destacar no Spotlight" aria-label="Destacar painel no Spotlight" onClick={() => promotePane(k)}>
            <Icon name="star" size={14} />
          </button>
        )}
        {multi && (
          <button type="button" class="icon-btn" title={isMax ? 'Restaurar painel (Esc)' : 'Maximizar painel'}
            aria-label={isMax ? 'Restaurar painel' : 'Maximizar painel'} onClick={() => toggleMaximize(k)}>
            <Icon name={isMax ? 'compress' : 'expand'} size={14} />
          </button>
        )}
        {multi && <button type="button" class="icon-btn" title="Fechar o painel (a aba continua aberta)" aria-label="Fechar o painel" onClick={() => closePane(k)}><Icon name="close" /></button>}
      </header>

      <div class="pane-body" style={{ display: 'flex', flex: '1 1 auto', minHeight: 0 }}>
      <div class="pane-scroll" ref={scroller} style={{ flex: '1 1 0', minWidth: 0 }}
        onScroll={(e) => { const n = e.currentTarget; near.current = n.scrollHeight - n.scrollTop - n.clientHeight < 90; }}>
        <div class="pane-inner">
          {thread
            ? thread.jobs.map((s, i) => (
              <JobBlock key={s.id} sum={s} isLast={i === thread.jobs.length - 1} onDiff={showDiff} onError={setError}
                onRetryWithPlan={live ? undefined : (p, pMode) => send(p, 'change', pMode ?? 'plan-only', undefined, true)}
                onAdjustPlan={live ? undefined : () => {
                  setPaneTurn(k, 'plan-only');
                  setNote('Descreva o que deseja ajustar no plano acima e aperte Enter.');
                  document.getElementById(`ta-${k}`)?.focus();
                }}
                onEditPrompt={(p) => setText(p)} />
            ))
            : <Empty k={k} loading={!draft && !jobsLoaded.value} missing={!draft && jobsLoaded.value} />}
        </div>
      </div>
      <SidePanel k={k} thread={thread} workspaceId={paneWorkspaceId} />
      </div>

      {(error || paneErrors.value[k] || note) && (
        <p class={`pane-msg ${error || paneErrors.value[k] ? 't-bad' : 't-ok'}`} role={error || paneErrors.value[k] ? 'alert' : 'status'}>
          {error || paneErrors.value[k] || note}
          {(error || paneErrors.value[k]) === NEEDS_FOLDER && (
            <> <button type="button" class="link-btn" onClick={() => openPicker((p) => { setSessionFolder(k, p); setError(''); setPaneError(k, ''); })}>Escolher pasta</button></>
          )}
        </p>
      )}

      <PlanBar job={lastJobState} onSelectSubtask={(id) => {
        near.current = false;
        document.getElementById(`subtask-${id}`)?.scrollIntoView({ behavior: 'smooth', block: 'center' });
      }} />

      <Composer k={k} thread={thread} value={text} onValue={setText} onSubmit={submit} sending={sending} live={live}
        mode={mode} plan={shownPlan} locked={modeChoice === 'read'} onTurn={(t) => setPaneTurn(k, t)}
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
  const name = folder ? projectInfo(folder)?.name ?? baseName(folder) : 'Sem pasta';
  if (lock) {
    return (
      <button type="button" class="pill pane-folder locked" aria-disabled="true" title={lock}
        aria-label={`Pasta da sessão: ${name}. ${lock}`} onClick={() => onLocked(lock)}>
        <Icon name="folder" size={12} /> {name}
      </button>
    );
  }
  const others = projectList.value.filter((p) => !folder || norm(p.path) !== norm(folder)).slice(0, 8);
  const title = change !== undefined
    ? (change ? `A pasta muda para ${change} na próxima mensagem` : 'A pasta sai na próxima mensagem: a sessão vira conversa')
    : folder ?? 'Esta sessão não usa nenhuma pasta';
  return (
    <MenuPill<string> label={`Pasta da sessão: ${change !== undefined ? `${name} (vale na próxima mensagem)` : name}`} title={title} value="" placeholder={name}
      className={`pane-folder${folder ? '' : ' none'}${change !== undefined ? ' changed' : ''}`}
      options={[
        ...others.map((p) => ({ value: `path:${p.path}`, label: p.name, hint: p.path })),
        { value: '__add', label: folder ? 'Outra pasta…' : 'Escolher pasta…' },
        ...(folder ? [{ value: '__none', label: 'Tirar a pasta', hint: 'A sessão segue como conversa, sem pasta' }] : []),
        ...(change !== undefined ? [{ value: '__keep', label: 'Manter a pasta de antes', hint: 'Desfaz a troca ainda não enviada' }] : []),
      ]}
      onChange={(v) => {
        if (v === '__add') openPicker((p) => setSessionFolder(k, p));
        else if (v === '__none') setSessionFolder(k, null);
        else if (v === '__keep') setSessionFolder(k, threadOfKey(k)?.last.repoPath || null);
        else if (v.startsWith('path:')) setSessionFolder(k, v.slice('path:'.length));
      }} />
  );
}

function Empty({ k, loading, missing }: { k: string; loading: boolean; missing: boolean }) {
  if (loading) return <div class="empty"><p>Carregando…</p></div>;
  if (missing) return <div class="empty"><h1>Sessão não encontrada</h1><p>Ela pode ter sido apagada. Use + Nova sessão para começar outra.</p></div>;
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
      .map(([rootId]) => threads.value.find((t) => t.rootId === rootId))
      .filter((t): t is Thread => !!t)
      .slice(0, 3);
    return (
      <div class="empty project-welcome" style={{ margin: 'auto' }}>
        <h1>{workspace?.name ?? 'Projeto'}</h1>
        {workspace?.description && <p class="muted">{workspace.description}</p>}
        <div class="empty-chips">
          <span class={`chip${workspace?.instructions?.trim() ? '' : ' t-muted'}`}
            title={workspace?.instructions?.trim() ? 'As instruções do projeto entram em cada resposta' : 'O projeto ainda não tem instruções'}>
            {workspace?.instructions?.trim() ? 'Instruções ativas' : 'Sem instruções'}
          </span>
          <span class={`chip${contextCount > 0 ? '' : ' t-muted'}`}>
            {contextCount > 0 ? plural(contextCount, 'item de conhecimento', 'itens de conhecimento') : 'Sem conhecimento'}
          </span>
          <span class={`chip${mcpServers.length > 0 ? '' : ' t-muted'}`} title={mcpServers.length > 0 ? mcpServers.join(', ') : 'Nenhum servidor MCP configurado'}>
            {mcpServers.length > 0 ? `MCPs: ${mcpServers.join(', ')}` : 'Sem MCPs'}
          </span>
        </div>
        <p><button type="button" class="btn btn-sm" onClick={() => openWorkspaceHub(wsId)}>Abrir contexto do projeto</button></p>
        {!!workspace?.starterPrompts?.length && (
          <div class="project-recent">
            <p class="muted">Frases prontas</p>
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
            <p class="muted">Sessões recentes</p>
            <div class="empty-chips">
              {recent.map((t) => (
                <button type="button" key={t.rootId} class="btn btn-sm" title={t.jobs[0]?.prompt ?? ''}
                  onClick={() => openSession(t.rootId)}>
                  {clip(threadDisplayTitle(t), 40)}
                </button>
              ))}
            </div>
          </div>
        )}
        {path && info?.isRepo && !info.testCommand && !chat && (
          <p><button type="button" class="btn btn-sm" onClick={() => openProjectCommands(path)}>Configurar comando de teste</button></p>
        )}
        {path && info && !info.isRepo && !chat && <p class="t-warn">A pasta {info.name} não é um repositório git.</p>}
        <p class="muted">{chat
          ? 'Converse com o projeto: as instruções, o conhecimento e os MCPs acima entram em cada resposta. Escolha uma pasta no topo se quiser falar do código.'
          : 'Escreva o pedido e aperte Enter; os executores trabalham em cópias separadas; nada muda na sua pasta até você integrar.'} {plural(panes.value.length, 'painel aberto', 'painéis abertos')}.</p>
      </div>
    );
  }

  // Nothing was ever asked here: walk through the whole path once.
  if (jobsLoaded.value && threads.value.length === 0) return <Welcome k={k} />;

  if (!path) {
    return (
      <div class="empty" style={{ margin: 'auto' }}>
        <h1>No que você está pensando?</h1>
        <p><button type="button" class="btn btn-sm" onClick={pickFolder}><Icon name="folder" size={12} /> Escolher pasta</button></p>
        <p class="muted">Sem pasta, a sessão é só conversa. Digite <code>/</code> para ver os comandos.</p>
      </div>
    );
  }

  return (
    <div class="empty" style={{ margin: 'auto' }}>
      <h1>O que vamos fazer em {info?.name ?? baseName(path)}?</h1>
      <div class="empty-chips">
        <button type="button" class={`btn btn-sm${turn === 'plan-only' ? ' btn-primary' : ''}`} aria-pressed={turn === 'plan-only'}
          onClick={() => setPaneTurn(k, 'plan-only')}>/planejar</button>
        <button type="button" class={`btn btn-sm${turn === 'talk' ? ' btn-primary' : ''}`} aria-pressed={turn === 'talk'}
          onClick={() => setPaneTurn(k, 'talk')}>/pergunta</button>
        <button type="button" class={`btn btn-sm${turn === 'direct' ? ' btn-primary' : ''}`} aria-pressed={turn === 'direct'}
          onClick={() => setPaneTurn(k, 'direct')}>/sem-plano</button>
      </div>
      {info?.isRepo && !info.testCommand && (
        <p><button type="button" class="btn btn-sm" onClick={() => openProjectCommands(path)}>Configurar comando de teste</button></p>
      )}
      {info && !info.isRepo && <p class="t-warn">A pasta {info.name} não é um repositório git.</p>}
      <p class="muted">{turn === 'plan-only' ? 'O Capataz monta um plano e aguarda sua aprovação antes de executar.' : turn === 'plan' ? 'O Capataz monta um plano e já executa.' : turn === 'direct' ? 'Execução direta, sem plano (mais barato).' : turn === 'talk' ? 'Nada será alterado. Para liberar mudanças, troque o modo quando quiser.' : 'Escreva o pedido e aperte Enter; os executores trabalham em cópias separadas; nada muda na sua pasta até você integrar.'}</p>
    </div>
  );
}

const EXAMPLE_REQUEST = 'Valide o campo de e-mail do cadastro e escreva um teste para os casos inválidos.';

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
      <h1>Seu primeiro pedido em três passos</h1>
      {noProvider && (
        <div class="welcome-warn" role="status">
          <span>Nenhum provedor está pronto. Sem um, o pedido não roda.</span>
          <button type="button" class="btn btn-sm" onClick={() => { location.hash = basicHash('provedores'); }}>Configurar provedores</button>
        </div>
      )}
      <ol class="welcome-steps">
        <li>
          <h2>Escolha a pasta do projeto</h2>
          <p>{path ? <>Escolhida: <b>{info?.name ?? baseName(path)}</b>.</> : 'Sem pasta, a sessão é só conversa.'}</p>
          {info && !info.isRepo && <p class="t-warn">A pasta {info.name} não é um repositório git.</p>}
          <p>
            <button type="button" class="btn btn-sm" onClick={() => openPicker((p) => setSessionFolder(k, p))}><Icon name="folder" size={12} /> {path ? 'Trocar pasta' : 'Escolher pasta'}</button>
            {path && info?.isRepo && !info.testCommand && <> <button type="button" class="btn btn-sm" onClick={() => openProjectCommands(path)}>Configurar comando de teste</button></>}
          </p>
        </li>
        <li>
          <h2>Escreva o pedido</h2>
          <p>Diga o que quer no campo abaixo e aperte Enter. Para começar, clique no exemplo:</p>
          <button type="button" class="welcome-example" onClick={useExample}>{EXAMPLE_REQUEST}</button>
        </li>
        <li>
          <h2>Confira e integre</h2>
          <p>Veja o que mudou e faça o merge. Os executores trabalham em cópias separadas; nada muda na sua pasta até você integrar.</p>
        </li>
      </ol>
    </div>
  );
}
