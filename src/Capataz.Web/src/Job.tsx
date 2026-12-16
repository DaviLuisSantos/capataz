import { useState } from 'preact/hooks';
import { callText, mcpCallInfo } from './activity';
import { integrationInfo, mergeText, testInfo } from './derive';
import { clip, dur, modelEffortLabel, plural, routeFor, stepLimited, upstreamLabel, usd4, whenLong, workerChain, workerShort } from './fmt';
import {
  announce, cancelJob, dialog, discardJob, escalatedFrom, executePlan, isDiscarded, jobData, mergeJob, resumeJob, syncJobBase,
} from './store';
import type { JobBaseSyncResult, JobState, JobSummary, MergeResponse, PlanChoice, SubtaskState } from './types';
import { Elapsed, Icon } from './ui';
import { Timeline } from './Timeline';
import { ActivityPanel, Pipeline, type DetailKind } from './job/Activity';
import { Answer } from './job/Answer';
import { CriticCard, RaceCard, ReproCard, ReviewCards, SimpleCard, SubtaskCard, repairNote } from './job/Cards';
import { DecisionSection } from './job/Decision';
import { FinalCard } from './job/Final';
import { PlanCard } from './job/Plan';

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
  const [planOpen, setPlanOpen] = useState(false);
  const [detail, setDetail] = useState<DetailKind | null>(null);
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

  const toggleDetail = (k: DetailKind) => setDetail((cur) => (cur === k ? null : k));
  const selectSub = (id: string) => {
    setSelectedSub((cur) => {
      const next = cur === id ? null : id;
      if (next) setActivityOpen(true);
      return next;
    });
  };

  // An edit opens the diff at its file, once there is a diff to open.
  const openFile = (job: JobState) => (job.status === 'completed' && !!job.integrationBranch && !job.question && !job.noChanges && !isDiscarded(job.id)
    ? (file: string) => onDiff(job.id, file) : undefined);

  const collapseCompleted = j?.status === 'completed';
  const isNaturalAnswer = !!j && j.status === 'completed' && (!!j.question || !!j.noChanges);
  // A chat turn is a direct conversation: an explicit chat, or a question answered in place without a plan or a pipeline.
  const isChatTurn = !!j && (j.chat === true || (j.question === true && !j.plan && j.subtasks.length <= 1));
  const ig = j && !j.question && !j.noChanges ? integrationInfo(j, d?.events ?? []) : null;
  const ts = j && !j.question && !j.noChanges ? testInfo(j, d?.events ?? []) : null;
  const showPlan = j && !j.question && (!collapseCompleted || detail === 'plan');
  const showIg = ig && (!collapseCompleted || ig.tone === 'bad' || detail === 'integration');
  const showTs = ts && (!collapseCompleted || ts.tone === 'bad' || detail === 'tests');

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

  const renderNaturalAnswer = (job: JobState, opts: { chat?: boolean } = {}) => {
    const limited = stepLimited(job.warning);
    const { workers, hadSwap, answerModel, assistantName } = answerHeadInfo(job);
    const hasProcessDetails = !!job.decision || (job.routes?.length ?? 0) > 0 || job.subtasks.length > 0 || job.lastEventId > 0 || (d?.events.length ?? 0) > 0;
    const pill = job.partial
      ? { text: 'Parcial', cls: 'warn' }
      : limited
        ? { text: 'Com aviso', cls: 'warn' }
        : job.noChanges && !job.question
          ? { text: 'Sem alterações', cls: 'muted' }
          : null;

    const detailsButton = hasProcessDetails ? (
      <button type="button" class="act-btn" aria-expanded={detailsOpen} onClick={() => setDetailsOpen(!detailsOpen)}>
        <span>Detalhes</span>
        <span class={`chev${detailsOpen ? ' open' : ''}`}><Icon name="chevron" size={12} /></span>
      </button>
    ) : null;

    return (
      <div class="assistant-turn" role="group"
        aria-label={job.partial ? (job.noChanges ? 'Nada foi implementado' : 'Entregue parcialmente') : job.question ? 'Pergunta respondida' : 'Respondido sem alterar arquivos'}>
        <div class="assistant-head">
          <span class="assistant-badge" aria-hidden="true"><Icon name="spark" size={12} /></span>
          <span class="assistant-name">{assistantName}</span>
          {answerModel && (
            <span class="assistant-pill model mono" title="Modelo e esforço escolhidos para esta resposta">
              {answerModel}
            </span>
          )}
          {hadSwap && workers.length > 1 && (
            <span class="assistant-pill warn" title="Worker inicial falhou e houve troca automática">
              failover de {workerShort(workers[0])}
            </span>
          )}
          {pill && <span class={`assistant-pill ${pill.cls}`}>{pill.text}</span>}
          <span class="grow" />
          <span class="assistant-meta mono">{dur(job.durationMs)} · {usd4(job.estimatedCostUsd)}</span>
        </div>
        {!opts.chat && <DecisionSection j={job} onRetryWithPlan={onRetryWithPlan} />}
        {job.behind && <div class="warn-band">Quando este pedido foi criado, o repositório estava atrás de {upstreamLabel(job.behind)}.</div>}
        {job.contextCut && <div class="warn-band">A conversa anterior era grande demais: o trecho mais antigo foi cortado.</div>}
        {job.partial && <div class="warn-band">O worker informou que não terminou. Falta: {job.partial}</div>}
        {limited && <div class="warn-band">O worker atingiu o limite de passos; a resposta pode estar incompleta.</div>}
        {job.answer ? (
          <Answer text={job.answer} footerExtra={detailsButton} />
        ) : (
          <>
            <div class="card-meta">O worker não deixou uma resposta final.</div>
            {detailsButton && <div class="answer-actions">{detailsButton}</div>}
          </>
        )}
        {detailsOpen && hasProcessDetails && (
          <div class="process-drawer">
            {opts.chat && <DecisionSection j={job} onRetryWithPlan={onRetryWithPlan} />}
            <Pipeline j={job} detail={detail} onToggle={toggleDetail} />
            {detail === 'plan' && <PlanCard j={job} open={true} onToggle={() => setDetail(null)} />}
            {job.subtasks.length > 0 && (
              <div class="grid-cards">
                {job.subtasks.map((s) => (
                  <SubtaskCard key={s.id} s={s} route={routeFor(job.routes, `subtask:${s.id}`)}
                    note={repairNote(job, s.id)} activity={activityOf(s)}
                    selected={selectedSub === s.id} onSelect={() => selectSub(s.id)} />
                ))}
              </div>
            )}
            <ActivityPanel job={job} sum={sum} open={activityOpen} onToggle={setActivityOpen}
              subtaskFilter={selectedSub} onClearFilter={() => setSelectedSub(null)} onOpenFile={openFile(job)}
              chatMode={opts.chat === true} />
            {ig && detail === 'integration' && <SimpleCard title="Integração" text={ig.text} line={ig.line} tone={ig.tone} />}
            {ts && detail === 'tests' && <SimpleCard title="Testes" text={ts.text} line={ts.line} tone={ts.tone} mono />}
            {detail === 'review' && <ReviewCards j={job} />}
          </div>
        )}
      </div>
    );
  };

  // A conversational turn keeps the same assistant container while it streams and after it concludes.
  // Only a completed or in-progress turn comes here; a failed or cancelled one keeps the usual card with retry and edit.
  const renderChatTurn = (job: JobState) => {
    if (job.status === 'completed') return renderNaturalAnswer(job, { chat: job.chat === true });

    const { assistantName, answerModel } = answerHeadInfo(job);
    const calls = d ? Object.values(d.calls).flatMap((list) => list) : [];
    const active = [...calls].reverse().find((c) => c.state === 'running') ?? null;
    const mcp = active ? mcpCallInfo(active.tool) : null;
    const toolText = active
      ? (mcp ? `Usando [${mcp.server}] ${mcp.tool}` : callText(active))
      : calls.length ? plural(calls.length, 'ação executada', 'ações executadas') : '';
    const draft = d?.draft ?? '';

    return (
      <div class="assistant-turn" role="group" aria-label="Resposta em andamento">
        <div class="assistant-head">
          <span class="assistant-badge" aria-hidden="true"><Icon name="spark" size={12} /></span>
          <span class="assistant-name">{assistantName}</span>
          {answerModel && (
            <span class="assistant-pill model mono" title="Modelo e esforço escolhidos para esta resposta">
              {answerModel}
            </span>
          )}
          <span class="typing-dots" aria-hidden="true"><i /><i /><i /></span>
          <span class="mono muted"><Elapsed since={job.createdAt} /></span>
          <span class="grow" />
          <button type="button" class="btn btn-danger btn-sm" onClick={() => cancelJob(job.id).catch(fail)}>Parar</button>
        </div>
        {toolText && (
          <div class="activity-wrap">
            <div class="activity-bar">
              <button type="button" class="link-btn" aria-expanded={toolOpen} onClick={() => setToolOpen(!toolOpen)}>
                <span>{toolText}</span>
              </button>
            </div>
            {toolOpen && (
              <Timeline job={job} sum={sum} subtaskFilter={null} onClearFilter={() => { }} chatMode={job.chat === true} />
            )}
          </div>
        )}
        {draft ? <Answer text={draft} /> : <div class="card-meta">Pensando…</div>}
      </div>
    );
  };

  return (
    <section class="msg" id={`job-${sum.id}`} aria-label={`Pedido: ${clip(sum.prompt, 60)}`}>
      {replanned ? (
        <div class="sys-note">Replanejado com o lead depois da falha</div>
      ) : (
        <div class="bubble-row">
          <div class="bubble">{sum.prompt}</div>
          <div class="bubble-meta">{whenLong(sum.createdAt)}{sum.continuesFrom ? ' · continuação' : ''}</div>
        </div>
      )}
      {!j ? <div class="sys-note">carregando…</div>
        : isChatTurn && (j.status === 'completed' || !j.isTerminal) ? renderChatTurn(j)
          : isNaturalAnswer ? renderNaturalAnswer(j) : (
        <>
          <DecisionSection j={j} onRetryWithPlan={onRetryWithPlan} />
          {j.behind && <div class="warn-band">Quando este pedido foi criado, o repositório estava atrás de {upstreamLabel(j.behind)}.</div>}
          {j.contextCut && <div class="warn-band">A conversa anterior era grande demais: o trecho mais antigo foi cortado.</div>}
          <Pipeline j={j} detail={detail} onToggle={toggleDetail} />
          {j.question && !j.isTerminal && !j.answer && !!d?.draft && <Answer text={d?.draft ?? ''} />}
          {showPlan && <PlanCard j={j} open={j.status === 'planned' || planOpen || detail === 'plan'} onToggle={() => setPlanOpen(!planOpen)} />}
          {j.subtasks.length > 0 && j.status !== 'planned' && (
            <div class="grid-cards">
              {j.subtasks.map((s) => (
                <SubtaskCard key={s.id} s={s} route={routeFor(j.routes, `subtask:${s.id}`)}
                  note={repairNote(j, s.id)} activity={activityOf(s)}
                  selected={selectedSub === s.id} onSelect={() => selectSub(s.id)} />
              ))}
            </div>
          )}
          <ActivityPanel job={j} sum={sum} open={activityOpen} onToggle={setActivityOpen}
            subtaskFilter={selectedSub} onClearFilter={() => setSelectedSub(null)} onOpenFile={openFile(j)} />
          {showIg && <SimpleCard title="Integração" text={ig.text} line={ig.line} tone={ig.tone} />}
          {showTs && <SimpleCard title="Testes" text={ts.text} line={ts.line} tone={ts.tone} mono />}
          {j.reviewSkipped
            ? <ReviewCards j={j} />
            : j.reviewResult && (!collapseCompleted || !j.reviewResult.approved || detail === 'review' || j.reviewResult.findings.length > 0) && (
              <CriticCard review={j.reviewResult} />
            )}
          <RaceCard j={j} />
          <ReproCard j={j} />
          <FinalCard j={j} merge={merge} sync={sync} executing={executing} discardErr={discardErr}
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
        </>
      )}
    </section>
  );
}
