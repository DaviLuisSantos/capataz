import type { ComponentChildren } from 'preact';
import { useState } from 'preact/hooks';
import { callText, mcpCallInfo } from './activity';
import { mergeText, parseDiff } from './derive';
import { clip, dur, modelEffortLabel, plural, routeFor, stepLimited, upstreamLabel, usd4, whenLong, workerChain, workerShort } from './fmt';
import {
  announce, cancelJob, dialog, discardJob, escalatedFrom, executePlan, fetchDiff, isDiscarded, jobData, mergeJob, resumeJob, syncJobBase,
  threadOfJob,
} from './store';
import { zen } from './shell';
import { lastDelivered } from './panel/DiffTab';
import { threadRows } from './threadRows';
import type { JobBaseSyncResult, JobState, JobSummary, MergeResponse, PlanChoice, SubtaskState } from './types';
import { Elapsed, Icon } from './ui';
import { Timeline } from './Timeline';
import { ActivityPanel } from './job/Activity';
import { Answer, FileRefContext } from './job/Answer';
import { Approvals } from './job/Approvals';
import { FinalCard } from './job/Final';
import { InlineDiff } from './job/InlineDiff';
import { MessageActions } from './job/MessageActions';
import { Thread, threadVisible } from './job/Thread';

interface JobBlockProps {
  sum: JobSummary;
  /** The last request of the session: if it failed, its activity opens by itself. */
  isLast?: boolean;
  onDiff: (id: string, file?: string) => void;
  onError: (msg: string) => void;
  onRetryWithPlan?: (prompt: string, plan?: PlanChoice) => void;
  onAdjustPlan?: () => void;
  onEditPrompt?: (prompt: string) => void;
}

export function JobBlock({ sum, isLast, onDiff, onError, onRetryWithPlan, onAdjustPlan, onEditPrompt }: JobBlockProps) {
  const d = jobData.value[sum.id];
  const j = d?.j ?? null;
  const [selectedSub, setSelectedSub] = useState<string | null>(null);
  // Opening a finished request's activity reads its history: only a failure in the last request does it unasked.
  const [activityOpen, setActivityOpen] = useState<boolean>(() => !sum.isTerminal || (!!isLast && sum.status === 'failed'));
  const [detailsOpen, setDetailsOpen] = useState(false);
  const [toolOpen, setToolOpen] = useState(false);
  const [merge, setMerge] = useState<{ busy?: boolean; res?: MergeResponse } | null>(null);
  const [sync, setSync] = useState<{ busy?: boolean; res?: JobBaseSyncResult } | null>(null);
  const [executing, setExecuting] = useState(false);
  const [discardErr, setDiscardErr] = useState('');
  const replanned = !!escalatedFrom.value[sum.id];

  // Only while the subtask runs; a question stops showing it once the answer is there.
  // Workers like opencode emit tool calls only once finished, so fall back to the latest recorded call.
  const activityOf = (s: SubtaskState) => {
    if (s.status !== 'running' || (j?.question && j.answer)) return '';
    const list = d?.calls[s.id];
    if (!list || list.length === 0) return '';
    const current = [...list].reverse().find((c) => c.state === 'running') ?? list[list.length - 1];
    return current ? callText(current) : '';
  };

  const fail = (e: unknown) => onError((e as Error).message);

  const doMerge = async () => {
    setMerge({ busy: true });
    try {
      const res = await mergeJob(sum.id);
      setMerge({ res });
      announce(mergeText(res).text);
    } catch (e) { setMerge({ res: { status: 'error', message: (e as Error).message } }); }
  };

  // The sync runs in the server: the job's `syncing` and `lastSync` say how it is going.
  const doSync = async () => {
    setSync({ busy: true });
    try {
      const res = await syncJobBase(sum.id);
      // A good result shows as the job's `lastSync`; only a failure needs a message of its own.
      setSync(res.status === 'ok' ? null : { res });
      announce(res.reason || (res.status === 'ok' ? 'Base atualizada.' : 'Não consegui atualizar a base.'));
    } catch (e) { setSync({ res: { status: 'failed', repaired: false, reason: (e as Error).message } }); }
  };

  const doExecute = async () => {
    setExecuting(true);
    try {
      await executePlan(sum.id);
    } catch (e) {
      fail(e);
    } finally {
      setExecuting(false);
    }
  };

  const selectSub = (id: string | null) => {
    setSelectedSub(id);
    if (id) setActivityOpen(true);
  };

  const delivered = (job: JobState) => job.status === 'completed' && !!job.integrationBranch && !job.question && !job.noChanges
    && !isDiscarded(job.id);

  // An edit opens the diff at its file, once there is a diff to open.
  const openFile = (job: JobState) => (delivered(job) ? (file: string) => onDiff(job.id, file) : undefined);

  // A file cited in an answer: this delivery, or else the conversation's last one.
  const openRef = async (path: string) => {
    const id = j && delivered(j) ? j.id : lastDelivered(threadOfJob.value.get(sum.id) ?? null)?.id;
    if (!id) return false;
    const norm = (p: string) => p.replace(/\\/g, '/').replace(/^\.\//, '');
    const want = norm(path);
    const names = parseDiff(await fetchDiff(id)).map((f) => f.name);
    // The answer may cite a full path or only the end of one; two candidates are no answer.
    const near = names.filter((n) => n.endsWith(`/${want}`) || want.endsWith(`/${n}`));
    const name = names.find((n) => n === want) ?? (near.length === 1 ? near[0] : undefined);
    if (!name) return false;
    onDiff(id, name);
    return true;
  };

  const events = d?.events ?? [];
  const rows = j ? threadRows(j, events).filter(threadVisible) : [];
  const isNaturalAnswer = !!j && j.status === 'completed' && (!!j.question || !!j.noChanges);
  // A question or a chat keeps one container from the first token to the end, so nothing jumps when it finishes.
  // A failed or cancelled one goes to the thread, with retry and edit in its final box.
  const isAnswerTurn = !!j && (isNaturalAnswer || ((!!j.question || j.chat === true) && (j.status === 'completed' || !j.isTerminal)));

  // The name and the model shown in an assistant turn: the route of the answer, then the executed chain.
  const answerHeadInfo = (job: JobState) => {
    const { workers, hadSwap } = workerChain(job);
    const answerRoute = routeFor(job.routes, 'answer')
      ?? [...(job.routes ?? [])].reverse().find((r) => r.target !== 'lead')?.route
      ?? null;
    const workerId = answerRoute?.worker
      || workers[workers.length - 1]
      || job.subtasks.find((s) => s.status === 'succeeded')?.worker
      || job.subtasks[0]?.worker
      || job.decision?.worker
      || '';
    const answerModel = modelEffortLabel(answerRoute?.model ?? job.decision?.model, answerRoute?.effort ?? job.decision?.effort);
    const assistantName = workerId ? workerShort(workerId) : 'Capataz';
    return { workers, hadSwap, answerModel, assistantName };
  };

  const thread = (job: JobState, list: typeof rows, opts: { chat?: boolean; activity?: boolean; end?: ComponentChildren } = {}) => (
    <Thread j={job} rows={list} selectedSub={selectedSub} onSelectSub={selectSub} activityOf={activityOf}
      onRetryWithPlan={onRetryWithPlan} end={opts.end}>
      {opts.activity !== false && (
        <ActivityPanel job={job} sum={sum} open={activityOpen} onToggle={setActivityOpen}
          subtaskFilter={selectedSub} onClearFilter={() => setSelectedSub(null)} onOpenFile={openFile(job)}
          chatMode={opts.chat === true} />
      )}
      {opts.activity !== false && zen.value && delivered(job) && (
        <InlineDiff key={job.id} jobId={job.id} auto={isLast} onOpen={(file) => onDiff(job.id, file)} />
      )}
    </Thread>
  );

  // Redo, compare, keep and edit; empty while the request runs.
  const actions = (job: JobState, copy?: boolean) => (
    <MessageActions sum={sum} job={job} copy={copy} onDiff={(id) => onDiff(id)} onError={onError} />
  );

  // One turn for a question or a chat, live or done: the answer streams and stays in the same place.
  const renderAnswerTurn = (job: JobState) => {
    const done = job.status === 'completed';
    const chat = job.chat === true;
    const limited = done && stepLimited(job.warning);
    const { workers, hadSwap, answerModel, assistantName } = answerHeadInfo(job);
    const hasProcessDetails = rows.length > 0 || job.lastEventId > 0 || events.length > 0;
    const pill = !done ? null
      : job.partial
        ? { text: 'Parcial', cls: 'warn' }
        : limited
          ? { text: 'Com aviso', cls: 'warn' }
          : job.noChanges && !job.question
            ? { text: 'Sem alterações', cls: 'muted' }
            : null;
    const calls = !done && d ? Object.values(d.calls).flatMap((list) => list) : [];
    const active = [...calls].reverse().find((c) => c.state === 'running') ?? null;
    const mcp = active ? mcpCallInfo(active.tool) : null;
    const toolText = active
      ? (mcp ? `Usando [${mcp.server}] ${mcp.tool}` : callText(active))
      : calls.length ? plural(calls.length, 'ação executada', 'ações executadas') : '';
    const text = job.answer || (done ? '' : d?.draft ?? '');
    const decisionRows = chat ? [] : rows.filter((r) => r.kind === 'decision');
    const drawerRows = chat ? rows : rows.filter((r) => r.kind !== 'decision');

    const detailsButton = hasProcessDetails ? (
      <button type="button" class="act-btn" aria-expanded={detailsOpen} onClick={() => setDetailsOpen(!detailsOpen)}>
        <span>Detalhes</span>
        <span class={`chev${detailsOpen ? ' open' : ''}`}><Icon name="chevron" size={12} /></span>
      </button>
    ) : null;

    return (
      <div class="assistant-turn" role="group"
        aria-label={!done ? 'Resposta em andamento'
          : job.partial ? (job.noChanges ? 'Nada foi implementado' : 'Entregue parcialmente') : job.question ? 'Pergunta respondida' : 'Respondido sem alterar arquivos'}>
        <div class="assistant-head">
          <span class="assistant-badge" aria-hidden="true"><Icon name="spark" size={12} /></span>
          <span class="assistant-name">{assistantName}</span>
          {answerModel && (
            <span class="assistant-pill model mono" title="Modelo e esforço escolhidos para esta resposta">
              {answerModel}
            </span>
          )}
          {done && hadSwap && workers.length > 1 && (
            <span class="assistant-pill warn" title="O executor inicial falhou e houve troca automática">
              failover de {workerShort(workers[0])}
            </span>
          )}
          {pill && <span class={`assistant-pill ${pill.cls}`}>{pill.text}</span>}
          {!done && <span class="typing-dots" aria-hidden="true"><i /><i /><i /></span>}
          <span class="grow" />
          {done
            ? <span class="assistant-meta mono">{dur(job.durationMs)} · {usd4(job.estimatedCostUsd)}</span>
            : <span class="assistant-meta mono"><Elapsed since={job.createdAt} /></span>}
          {!done && <button type="button" class="btn btn-danger btn-sm" onClick={() => cancelJob(job.id).catch(fail)}>Parar</button>}
        </div>
        {decisionRows.length > 0 && thread(job, decisionRows, { activity: false })}
        {job.behind && <div class="warn-band">Quando este pedido foi criado, o repositório estava atrás de {upstreamLabel(job.behind)}.</div>}
        {job.contextCut && <div class="warn-band">A conversa anterior era grande demais: o trecho mais antigo foi cortado.</div>}
        {done && job.partial && <div class="warn-band">O executor informou que não terminou. Falta: {job.partial}</div>}
        {limited && <div class="warn-band">O executor atingiu o limite de passos; a resposta pode estar incompleta.</div>}
        {toolText && (
          <div class="activity-wrap">
            <div class="activity-bar">
              <button type="button" class="link-btn" aria-expanded={toolOpen} onClick={() => setToolOpen(!toolOpen)}>
                <span>{toolText}</span>
              </button>
            </div>
            {toolOpen && (
              <Timeline job={job} sum={sum} subtaskFilter={null} onClearFilter={() => { }} chatMode={chat} />
            )}
          </div>
        )}
        <Approvals jobId={job.id} pending={job.pendingApprovals} />
        {text ? (
          <Answer text={text} live={!done} footerExtra={<>{actions(job)}{detailsButton}</>} />
        ) : (
          <>
            <div class="card-meta">{done ? 'O executor não deixou uma resposta final.' : 'Pensando…'}</div>
            {(done || detailsButton) && <div class="answer-actions">{actions(job, true)}{detailsButton}</div>}
          </>
        )}
        {detailsOpen && hasProcessDetails && (
          <div class="process-drawer">{thread(job, drawerRows, { chat })}</div>
        )}
      </div>
    );
  };

  return (
    <FileRefContext.Provider value={openRef}>
    <section class="msg" id={`job-${sum.id}`} aria-label={`Pedido: ${clip(sum.prompt, 60)}`}>
      {replanned ? (
        <div class="sys-note">Replanejado pelo planejamento depois da falha</div>
      ) : (
        <div class="bubble-row">
          <div class="bubble">{sum.prompt}</div>
          <div class="bubble-meta">{whenLong(sum.createdAt)}{sum.continuesFrom ? ' · continuação' : ''}</div>
        </div>
      )}
      {!j ? <div class="sys-note">carregando…</div>
        : isAnswerTurn ? renderAnswerTurn(j)
          : (
            <>
              {thread(j, rows, {
                end: (
                  <FinalCard j={j} merge={merge} sync={sync} executing={executing} discardErr={discardErr}
                    showTestOutput={!rows.some((r) => r.id === 'tests')}
                    onDiff={() => onDiff(j.id)}
                    onSync={doSync}
                    onExecutePlan={doExecute}
                    onAdjustPlan={onAdjustPlan}
                    onMerge={() => dialog.value = {
                      text: `Juntar ${j.integrationBranch ?? 'a branch de integração'} na branch atual do seu repositório com git merge --no-ff? É a única ação do Capataz que altera a sua branch.`,
                      okLabel: 'Fazer merge', onOk: doMerge,
                    }}
                    onDiscard={() => dialog.value = {
                      text: 'Apagar as branches deste pedido? Isso não mexe na sua branch.', okLabel: 'Apagar', danger: true,
                      onOk: async () => { setDiscardErr(''); try { await discardJob(j.id); } catch (e) { setDiscardErr((e as Error).message); } },
                    }}
                    onCancel={() => cancelJob(j.id).catch(fail)}
                    onResume={() => resumeJob(j.id).catch(fail)}
                    onRetryWithPlan={onRetryWithPlan ? () => onRetryWithPlan(j.prompt, 'plan') : undefined}
                    onEditPrompt={onEditPrompt ? () => onEditPrompt(j.prompt) : undefined}
                  />
                ),
              })}
              {j.isTerminal && (
                // A failed or cancelled question shows its partial answer with a copy button already.
                <div class="answer-actions msg-actions">
                  {actions(j, !(j.question && j.answer && (j.status === 'failed' || j.status === 'cancelled')))}
                </div>
              )}
            </>
          )}
    </section>
    </FileRefContext.Provider>
  );
}
