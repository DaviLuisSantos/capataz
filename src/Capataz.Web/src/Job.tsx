import type { ComponentChildren } from 'preact';
import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { callText, mcpCallInfo } from './activity';
import { integrationInfo, mergeText, pipeline, testInfo } from './derive';
import {
  clip, decisionLine, dur, excludedLine, modelEffortLabel, plural, providerModelLabel, routeFor, routeReasonLabel,
  routeSourceLabel, routeTargetLabel, secs, stepLimited, tokensLabel, unique, upstreamLabel, usd4, whenLong,
  workerChain, workerFull, workerShort,
} from './fmt';
import {
  announce, cancelJob, dialog, discardJob, escalatedFrom, executePlan, isDiscarded, isMerged, jobData, mergeJob, planWorkers,
  projectInfo, resumeJob, setPlanWorker, setProjectAutoMerge, syncJobBase, workers,
} from './store';
import type { JobBaseSyncResult, JobState, JobSummary, MergeResponse, PlanChoice, RouteResolution, SubtaskState, Tone } from './types';
import { Dot, Elapsed, Icon } from './ui';
import { enhanceMarkdown, markdownHtml } from './markdown';
import { Timeline } from './Timeline';

const SUB_STATE: Record<string, [string, Tone]> = {
  succeeded: ['aprovada', 'ok'], running: ['rodando', 'run'], verifying: ['verificando', 'run'], failed: ['falhou', 'bad'],
  skipped: ['ignorada', 'muted'], cancelled: ['cancelada', 'muted'], pending: ['aguardando', 'muted'], queued: ['na fila', 'muted'],
};

function subtaskMeta(s: SubtaskState, hasRouteModel: boolean): string {
  const parts: string[] = [];
  if (!hasRouteModel) parts.push(workerFull(s.worker));
  if (s.durationMs != null) parts.push(secs(s.durationMs));
  const tk = s.tokens ? s.tokens.totalTokens || s.tokens.inputTokens + s.tokens.outputTokens : 0;
  if (tk > 0) parts.push(tokensLabel(tk));
  if (s.files.length) parts.push(plural(s.files.length, 'arquivo', 'arquivos'));
  if (s.reason && s.status !== 'succeeded') parts.push(s.reason);
  return parts.join(' · ');
}

function SubtaskCard({
  s, route, note, activity, selected, onSelect,
}: {
  s: SubtaskState; route?: RouteResolution | null; note: string; activity: string; selected: boolean; onSelect: () => void;
}) {
  const [label, tone] = SUB_STATE[s.status] ?? [s.status, 'muted' as Tone];
  const provider = route?.worker || s.worker;
  const modelText = modelEffortLabel(route?.model, route?.effort);
  const diverged = !!route?.diverged;
  const plannedLabel = diverged
    ? `Planejado: ${providerModelLabel(route?.plannedWorker, route?.plannedModel, route?.plannedEffort)}`
    : undefined;
  const meta = subtaskMeta(s, !!modelText);
  return (
    <button type="button" id={`subtask-${s.id}`} class={`card card-btn b-${tone}${selected ? ' selected' : ''}`}
      aria-pressed={selected} aria-label={`Subtarefa ${s.id}: ${label}`} onClick={onSelect}>
      <div class="card-top"><span class="mono accent">{s.id}</span><span class={`state t-${tone}`}><Dot tone={tone} /> {label}</span></div>
      <div class="card-title">{s.title}</div>
      <div class="sub-route" title={plannedLabel}>
        <span class="route-pill provider" title={workerFull(provider)}>{workerShort(provider)}</span>
        {modelText && <span class="route-pill model mono">{modelText}</span>}
        {diverged && <span class="route-pill warn">{routeReasonLabel(route?.reason) || 'troca'}</span>}
      </div>
      {activity && <div class="card-activity" title={activity}>{activity}</div>}
      {meta && <div class="card-meta mono">{meta}</div>}
      {note && <div class="card-meta t-info">{note}</div>}
      {selected && s.files.length > 0 && (
        <ul class="sub-files mono" aria-label="Arquivos da subtarefa">
          {s.files.map((f) => <li key={f}>{f}</li>)}
        </ul>
      )}
    </button>
  );
}

function SimpleCard({ title, text, line, tone, mono }: { title: string; text: string; line?: string | null; tone: Tone; mono?: boolean }) {
  return (
    <div class={`card slim b-${tone}`} role="group" aria-label={`${title}: ${text}`}>
      <div class="card-top"><span class="card-title">{title}</span><span class={`state t-${tone}`}><Dot tone={tone} /> {text}</span></div>
      {line && <div class={`card-meta${mono ? ' mono' : ''}`}>{line}</div>}
    </div>
  );
}

function ActivityPanel({
  job, sum, open, onToggle, subtaskFilter, onClearFilter, onOpenFile, chatMode,
}: {
  job: JobState;
  sum: JobSummary;
  open: boolean;
  onToggle: (v: boolean) => void;
  subtaskFilter: string | null;
  onClearFilter: () => void;
  onOpenFile?: (file: string) => void;
  chatMode?: boolean;
}) {
  const running = !job.isTerminal;
  const succeeded = job.status === 'completed';
  const wasRunning = useRef(running);
  // The reader's own choice is never undone: the panel only opens and closes by itself until the reader touches it.
  const touched = useRef(false);

  useEffect(() => {
    if (!touched.current) {
      if (!wasRunning.current && running) onToggle(true);
      else if (wasRunning.current && !running && succeeded) onToggle(false);
    }
    wasRunning.current = running;
  }, [running, succeeded]);

  return (
    <div class="activity-wrap">
      <div class="activity-bar">
        <button type="button" class="link-btn" aria-expanded={open} onClick={() => { touched.current = true; onToggle(!open); }}>
          {open ? 'Esconder atividade' : 'Ver atividade'}
        </button>
      </div>
      {open && <Timeline job={job} sum={sum} subtaskFilter={subtaskFilter} onClearFilter={onClearFilter} onOpenFile={onOpenFile} chatMode={chatMode} />}
    </div>
  );
}

type DetailKind = 'plan' | 'integration' | 'tests' | 'review';

function Pipeline({ j, detail, onToggle }: { j: JobState; detail: DetailKind | null; onToggle: (k: DetailKind) => void }) {
  const evs = jobData.value[j.id]?.events ?? [];
  const steps = pipeline(j, evs);
  const keyOf = (label: string): DetailKind | null => {
    if (label === 'plano' && !j.skipPlan) return 'plan';
    if (label === 'integração' && integrationInfo(j, evs)) return 'integration';
    if (label === 'verificação' && testInfo(j, evs)) return 'tests';
    if (label.startsWith('revisão') && (j.reviewResult || j.reviewSkipped)) return 'review';
    return null;
  };
  return (
    <ol class="pipeline" aria-label="Etapas do pedido">
      {steps.map((s, i) => {
        const dk = keyOf(s.label);
        const text = s.state === 'done' ? `${s.label} ✓` : s.label;
        return (
          <li key={s.label} class={`step s-${s.state}`}>
            {dk ? (
              <button type="button" class={`step-btn${detail === dk ? ' active' : ''}`} aria-pressed={detail === dk}
                title="Mostrar ou esconder detalhes desta etapa" onClick={() => onToggle(dk)}>
                {text}
              </button>
            ) : <span>{text}</span>}
            {i < steps.length - 1 && <i aria-hidden="true" />}
          </li>
        );
      })}
    </ol>
  );
}

function repairNote(j: JobState, id: string): string {
  const evs = jobData.value[j.id]?.events ?? [];
  let n = 0, last: any = null, esc: any = null;
  const tgt = (p: any) => String(p?.target || '').replace('subtask:', '');
  evs.forEach((e) => {
    if (e.type === 'repair.started' && tgt(e.payload) === id) { n++; last = e.payload; }
    if (e.type === 'escalation.started' && tgt(e.payload) === id) esc = e.payload;
  });
  const parts: string[] = [];
  if (n) parts.push(plural(n, 'reparo', 'reparos') + (last?.worker ? ` · último com ${workerShort(last.worker)}` : ''));
  if (esc) parts.push(`escalonado para ${workerShort(esc.worker)}`);
  return parts.join(' · ');
}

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

function DecisionSection({ j, onRetryWithPlan }: { j: JobState; onRetryWithPlan?: (prompt: string, plan?: PlanChoice) => void }) {
  const [open, setOpen] = useState(false);
  if (!j.decision && (!j.routes || j.routes.length === 0) && !j.advice) return null;

  const { workers, hadSwap } = workerChain(j);
  const summary = j.decision
    ? decisionLine(j.decision, j.routes)
    : workers.map(workerShort).join(' → ');
  const srcLabel = j.decision ? routeSourceLabel(j.decision.source) : 'Pipeline';
  const swapRoutes = (j.routes ?? []).filter((r) =>
    r.route.diverged || ['worker_fallback', 'budget_swap', 'cross_model_repair', 'lead_fallback', 'escalation_model'].includes(r.route.reason));

  return (
    <div class="decision-wrap">
      <button type="button" class={`decision-pill${open ? ' open' : ''}`} aria-expanded={open}
        onClick={() => setOpen(!open)} title="Ver o porquê da escolha de modelo e modo">
        <span class="mono">{summary}</span>
        <span class="decision-tag">{srcLabel}</span>
        {(hadSwap || swapRoutes.length > 0) && <span class="decision-tag warn">troca/failover</span>}
        <span class="grow" />
        <span class="decision-toggle">{open ? 'Ocultar ▴' : 'Por que? ▾'}</span>
      </button>
      {open && (
        <div class="decision-card" role="region" aria-label="Tomada de decisão deste pedido">
          {j.decision && (
            <div class="decision-block">
              <div class="decision-lbl">Por que essa decisão</div>
              <div class="decision-reason">{j.decision.reason || 'Sem justificativa registrada.'}</div>
              <div class="decision-meta mono">
                {[
                  `decisor: ${srcLabel}`,
                  j.decision.usage?.model ? `modelo: ${j.decision.usage.model}` : null,
                  j.decision.usage?.durationMs != null ? dur(j.decision.usage.durationMs) : null,
                  j.decision.usage?.costUsd ? usd4(j.decision.usage.costUsd) : null,
                  j.decision.autoWorkers === true ? 'seleção automática' : j.decision.autoWorkers === false ? 'workers definidos no pedido' : null,
                ].filter(Boolean).join(' · ')}
              </div>
            </div>
          )}
          {j.decision?.excluded && j.decision.excluded.length > 0 && (
            <div class="decision-block">
              <div class="decision-lbl">Workers deixados de fora</div>
              <ul class="decision-excluded">
                {j.decision.excluded.map((e) => (
                  <li key={e.worker} class="decision-meta mono">{excludedLine(e)}</li>
                ))}
              </ul>
            </div>
          )}
          {j.routes && j.routes.length > 0 && (
            <div class="decision-block">
              <div class="decision-lbl">Trilha de modelos executados</div>
              <ul class="decision-trace">
                {j.routes.map((item, idx) => {
                  const r = item.route;
                  const workerChanged = r.plannedWorker.toLowerCase() !== r.worker.toLowerCase();
                  const modelChanged = (r.plannedModel || '').toLowerCase() !== (r.model || '').toLowerCase()
                    || (r.plannedEffort || '').toLowerCase() !== (r.effort || '').toLowerCase();
                  const changed = workerChanged || modelChanged;
                  const plannedBits = modelEffortLabel(r.plannedModel, r.plannedEffort);
                  const modelBits = modelEffortLabel(r.model, r.effort);
                  const isFallback = ['worker_fallback', 'budget_swap', 'cross_model_repair', 'lead_fallback', 'escalation_model'].includes(r.reason);
                  return (
                    <li key={`${item.target}-${idx}`} class="decision-step">
                      <span class="decision-step-target mono">{routeTargetLabel(item.target)}</span>
                      <span class="decision-step-route">
                        {changed ? (
                          <>
                            <span class="muted">{workerShort(r.plannedWorker)}{plannedBits ? ` (${plannedBits})` : ''}</span>
                            <span> → </span>
                            <b>{workerShort(r.worker)}</b>
                          </>
                        ) : (
                          <b>{workerShort(r.worker)}</b>
                        )}
                        {modelBits && <span class="route-pill model mono">{modelBits}</span>}
                      </span>
                      <span class={`decision-tag${isFallback ? ' warn' : ''}`}>{routeReasonLabel(r.reason)}</span>
                    </li>
                  );
                })}
              </ul>
            </div>
          )}
          {j.advice && (
            <div class="decision-meta mono">
              assessor de regras: {j.advice.exit} · {workerShort(j.advice.worker)} ({j.advice.rule}{j.advice.confidence ? `, confiança ${j.advice.confidence}` : ''})
            </div>
          )}
          {j.decision && (j.question || !j.decision.plan) && onRetryWithPlan && (
            <div class="decision-actions">
              <button type="button" class="btn btn-sm" onClick={() => onRetryWithPlan(j.prompt, 'plan-only')}>
                Reenviar com plano (Lead)
              </button>
            </div>
          )}
        </div>
      )}
    </div>
  );
}

/** The critic did not review (it did not run or failed): the reason, instead of an approval that never happened. */
function ReviewCards({ j }: { j: JobState }) {
  if (j.reviewSkipped) return <SimpleCard title="Revisão cross-model" text="ignorada" line={j.reviewSkipped} tone="muted" />;
  return j.reviewResult ? <CriticCard review={j.reviewResult} /> : null;
}

const RACE_STATUS: Record<string, string> = {
  passed: 'passou', failed_build: 'não compilou', failed_tests: 'testes falharam', no_changes: 'sem alterações', not_run: 'não rodou',
  race_no_winner: 'sem vencedor',
};

/** The race between model families: who ran, who won and what happened to the others. */
function RaceCard({ j }: { j: JobState }) {
  if (!j.race && !j.raceSize) return null;
  if (!j.race) {
    return <SimpleCard title="Corrida entre modelos" text="rodando" line={`${j.raceSize} concorrentes`} tone="run" />;
  }
  const r = j.race;
  return (
    <div class={`card slim b-${r.winner ? 'ok' : 'warn'}`} role="group" aria-label="Corrida entre modelos">
      <div class="card-top">
        <span class="card-title">Corrida entre modelos</span>
        <span class={`state t-${r.winner ? 'ok' : 'warn'}`}>{r.winner ? `vencedor: ${workerShort(r.winner)}` : 'sem vencedor'}</span>
      </div>
      {r.reason && <div class="card-meta">{r.reason}</div>}
      <ul class="plan-list">
        {r.entries.map((e) => {
          const er = routeFor(j.routes, `subtask:${e.subtaskId}`);
          const em = modelEffortLabel(er?.model, er?.effort);
          return (
            <li key={e.subtaskId} class="plan-item">
              <div class="plan-item-head">
                <span class="mono accent">{e.subtaskId}</span>
                <strong>{workerShort(e.worker)}</strong>
                {em && <span class="route-pill model mono">{em}</span>}
                <span class="decision-tag">{RACE_STATUS[e.status] ?? e.status}</span>
                {e.worker === r.winner && <span class="decision-tag">escolhido</span>}
              </div>
              {e.detail && <div class="plan-item-meta">{clip(e.detail, 160)}</div>}
            </li>
          );
        })}
      </ul>
    </div>
  );
}

const REPRO_LABEL: Record<string, [string, Tone]> = {
  reproduced: ['reproduzido', 'ok'], not_reproduced: ['não reproduzido', 'warn'], compile_error: ['não compilou', 'warn'],
  no_tests: ['sem teste', 'warn'], error: ['erro', 'bad'],
};

/** The check that the reproduction test fails before the fix. */
function ReproCard({ j }: { j: JobState }) {
  if (!j.repro) return null;
  const [text, tone] = REPRO_LABEL[j.repro.outcome] ?? [j.repro.outcome, 'info' as Tone];
  return <SimpleCard title="Teste de reprodução" text={text} line={[j.repro.message, j.repro.testFiles.join(', ')].filter(Boolean).join(' · ')} tone={tone} />;
}

function CriticCard({ review }: { review: NonNullable<JobState['reviewResult']> }) {
  const tone: Tone = review.approved ? 'ok' : 'warn';
  return (
    <div class={`card slim b-${tone}`} role="group" aria-label="Revisão cross-model">
      <div class="card-top">
        <span class="card-title">Revisão cross-model ({workerShort(review.provider)})</span>
        <span class={`state t-${tone}`}>{review.approved ? 'Aprovado' : `${plural(review.findings.length, 'achado', 'achados')}`} · {dur(review.durationMs)}</span>
      </div>
      {review.summary && <div class="card-meta">{review.summary}</div>}
      {review.findings.length > 0 && (
        <ul class="critic-list">
          {review.findings.map((f, i) => (
            <li key={i} class="critic-item">
              <span class={`critic-badge ${f.severity}`}>{f.severity}</span>
              <span>{f.file ? <code class="mono">{f.file}</code> : null}{f.file ? ': ' : ''}{f.message}</span>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

function PlanCard({ j, open, onToggle }: { j: JobState; open: boolean; onToggle: () => void }) {
  if (j.skipPlan) return <SimpleCard title="Plano" text="sem plano" line="execução direta pelo worker" tone="muted" />;
  if (!j.plan) {
    if (j.status === 'failed') return <SimpleCard title="Plano" text="falhou" line={j.reason} tone="bad" />;
    if (j.status === 'cancelled') return <SimpleCard title="Plano" text="cancelado" tone="muted" />;
    const rejected = (jobData.value[j.id]?.events ?? []).some((e) => e.type === 'plan.rejected');
    return <SimpleCard title="Plano" text="planejando" tone="run"
      line={rejected ? 'plano rejeitado, tentando de novo' : 'o lead está lendo o repositório e montando as subtarefas'} />;
  }
  const subs = j.plan.subtasks || [];
  const swaps = planWorkers.value[j.id] ?? {};
  const canSwap = j.status === 'planned' && workers.value.length > 1;
  const n = subs.length || j.subtasks.length;
  const att = j.planAttempts.slice(-1)[0];
  const leadRoute = routeFor(j.routes, 'lead');
  const leadProvider = att?.provider || leadRoute?.worker;
  const leadModel = att?.model || leadRoute?.model;
  const leadLabel = providerModelLabel(leadProvider, leadModel, leadRoute?.effort);
  const meta = [plural(n, 'subtarefa', 'subtarefas')];
  if (j.plan.atomic) meta.push('atômico');
  if (leadLabel) meta.push(`lead ${leadLabel}`);
  if (j.costByRole.lead > 0) meta.push(usd4(j.costByRole.lead));
  return (
    <div class="card slim b-ok" role="group" aria-label={`Plano: ${plural(n, 'subtarefa', 'subtarefas')}`}>
      <div class="card-top"><span class="card-title">Plano</span><span class="state t-ok"><Dot tone="ok" /> pronto</span></div>
      <div class="card-meta">{meta.join(' · ')}</div>
      {subs.length > 0 && j.status !== 'planned' && (
        <button type="button" class="link-btn" aria-expanded={open} onClick={onToggle}>{open ? 'Esconder subtarefas' : 'Ver subtarefas'}</button>
      )}
      {open && (
        <>
          {j.plan.summary && <div class="card-sum">{j.plan.summary}</div>}
          <ul class="plan-list">
            {subs.map((s) => (
              <li key={s.id} class="plan-item">
                <div class="plan-item-head">
                  <span class="mono accent">{s.id}</span>
                  <strong>{s.title}</strong>
                  {canSwap ? (
                    <select class={`pill select${swaps[s.id] ? ' on' : ''}`} aria-label={`Executor da subtarefa ${s.id}`}
                      title="Trocar o executor desta subtarefa antes de executar o plano" value={swaps[s.id] ?? s.worker}
                      onChange={(e) => setPlanWorker(j.id, s.id, e.currentTarget.value === s.worker ? null : e.currentTarget.value)}>
                      {unique([s.worker, ...workers.value.map((w) => w.name)]).map((name) => (
                        <option key={name} value={name}>{workerShort(name)}{name === s.worker ? ' (plano)' : ''}</option>
                      ))}
                    </select>
                  ) : (
                    <>
                      <span class="decision-tag">{workerShort(s.worker)}</span>
                      {(() => {
                        const sr = routeFor(j.routes, `subtask:${s.id}`);
                        const sm = modelEffortLabel(sr?.model, sr?.effort);
                        return sm ? <span class="route-pill model mono">{sm}</span> : null;
                      })()}
                    </>
                  )}
                  {s.dependsOn && s.dependsOn.length > 0 && (
                    <span class="plan-item-meta mono">depende de: {s.dependsOn.join(', ')}</span>
                  )}
                </div>
                {s.files && s.files.length > 0 && (
                  <div class="plan-item-files mono">{s.files.join(' · ')}</div>
                )}
                {s.description && <div class="plan-item-desc">{s.description}</div>}
                {s.acceptance && <div class="plan-item-meta"><b>Critério:</b> {s.acceptance}</div>}
              </li>
            ))}
          </ul>
        </>
      )}
    </div>
  );
}

function MarkdownBody({ text }: { text: string }) {
  const ref = useRef<HTMLDivElement>(null);
  const html = useMemo(() => markdownHtml(text), [text]);

  useEffect(() => {
    if (ref.current) enhanceMarkdown(ref.current, () => announce('Código copiado'));
  }, [html]);

  return <div ref={ref} class="answer md" tabIndex={0} aria-label="Resposta" dangerouslySetInnerHTML={{ __html: html }} />;
}

function Answer({ text, footerExtra }: { text: string; footerExtra?: ComponentChildren }) {
  const [copied, setCopied] = useState<'ok' | 'bad' | null>(null);
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);

  useEffect(() => () => { if (timer.current) clearTimeout(timer.current); }, []);

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text);
      setCopied('ok');
      announce('Resposta copiada');
      if (timer.current) clearTimeout(timer.current);
      timer.current = setTimeout(() => setCopied(null), 1800);
    } catch {
      setCopied('bad');
    }
  };

  return (
    <>
      <MarkdownBody text={text} />
      <div class="answer-actions">
        <button type="button" class={`act-btn${copied === 'ok' ? ' copied' : ''}`} onClick={copy}>
          <Icon name={copied === 'ok' ? 'check' : 'copy'} size={13} />
          <span>{copied === 'ok' ? 'Copiado' : 'Copiar'}</span>
        </button>
        {footerExtra}
        {copied === 'bad' && <span class="msg-res t-bad" role="alert">Não consegui copiar; selecione o texto.</span>}
      </div>
    </>
  );
}

interface FinalProps {
  j: JobState;
  merge: { busy?: boolean; res?: MergeResponse } | null;
  sync: { busy?: boolean; res?: JobBaseSyncResult } | null;
  executing?: boolean;
  discardErr: string;
  onDiff: () => void;
  onSync: () => void;
  onExecutePlan: () => void;
  onAdjustPlan?: () => void;
  onMerge: () => void;
  onDiscard: () => void;
  onCancel: () => void;
  onResume: () => void;
  onRetryWithPlan?: () => void;
  onEditPrompt?: () => void;
}

function FinalCard({ j, merge, sync, executing, discardErr, onDiff, onSync, onExecutePlan, onAdjustPlan, onMerge, onDiscard, onCancel, onResume, onRetryWithPlan, onEditPrompt }: FinalProps) {
  const [branchCopied, setBranchCopied] = useState(false);
  const [autoMergeBusy, setAutoMergeBusy] = useState(false);
  const cost = usd4(j.estimatedCostUsd);
  const time = dur(j.durationMs);

  if (!j.isTerminal) {
    return (
      <div class="card b-run run-bar" role="group" aria-label="Pedido em andamento">
        <span class="typing-dots" aria-hidden="true"><i /><i /><i /></span>
        <span class="t-run">{j.deferred ? 'aguardando cota ociosa' : j.status === 'preparing' ? 'preparando o repositório' : j.status === 'planning' ? 'planejando' : 'rodando'}</span>
        <span class="mono muted"><Elapsed since={j.createdAt} /></span>
        <span class="mono muted">{cost}</span>
        <span class="grow" />
        <button type="button" class="btn btn-danger" onClick={onCancel}>Cancelar</button>
      </div>
    );
  }

  const limited = stepLimited(j.warning);
  // Partial is what the worker declared left undone; the step limit is a separate warning.
  const partialNote = j.partial && <div class="warn-band">O worker informou que não terminou. Falta: {j.partial}</div>;

  if (j.status === 'completed' && (j.question || j.noChanges)) {
    return (
      <div class={`card final ${limited || j.partial ? 'b-warn' : 'b-ok'}`} role="group"
        aria-label={j.partial ? (j.noChanges ? 'Nada foi implementado' : 'Entregue parcialmente') : j.question ? 'Pergunta respondida' : 'Respondido sem alterar arquivos'}>
        <div class={`final-title ${limited || j.partial ? 't-warn' : 't-ok'}`}>{j.partial ? (j.noChanges ? 'Nada foi implementado' : 'Entregue parcialmente') : limited ? 'Entregue com aviso' : 'Respondido'}</div>
        <div class="card-meta mono">{time} · {cost}</div>
        {j.noChanges && <div class="card-meta">Nenhum arquivo foi alterado.</div>}
        {partialNote}
        {limited && <div class="warn-band">O worker atingiu o limite de passos; a resposta pode estar incompleta.</div>}
        {j.answer ? <Answer text={j.answer} /> : <div class="card-meta">O worker não deixou uma resposta final.</div>}
      </div>
    );
  }

  const stepWarning = limited && <div class="warn-band">O worker atingiu o limite de passos; o trabalho feito foi entregue. Revise o diff.</div>;

  if (j.status === 'completed' && j.integrationBranch) {
    if (isDiscarded(j.id)) {
      return (
        <div class="card b-info final" role="group" aria-label="Branches descartadas">
          <div class="final-title t-info">Branches descartadas</div>
          <div class="card-meta">As alterações deste pedido foram apagadas; sua branch não foi tocada.</div>
        </div>
      );
    }
    const files = unique(j.subtasks.flatMap((s) => s.files));
    const merged = j.merged || isMerged(j.id) || merge?.res?.status === 'merged';
    const autoMergeOn = !!projectInfo(j.repoPath)?.autoMerge;
    const warn = limited || !!j.unverified || !!j.partial;
    const title = j.partial ? 'Entregue parcialmente' : limited ? 'Entregue com aviso' : j.unverified ? 'Concluído sem verificação' : 'Entregue';
    const mt = merge?.res ? mergeText(merge.res) : null;
    return (
      <div class={`card final ${warn ? 'b-warn' : 'b-ok'}`} role="group" aria-label={title === 'Entregue' ? 'Pedido entregue' : title}>
        <div class={`final-title ${warn ? 't-warn' : 't-ok'}`}>{title}</div>
        <div class="card-meta mono">{[files.length ? plural(files.length, 'arquivo', 'arquivos') : null, time, cost].filter(Boolean).join(' · ')}</div>
        {partialNote}
        {stepWarning}
        {j.unverified && <div class="card-meta t-warn">Nada foi testado: este projeto não tem comando de teste. Confira o diff antes de juntar.</div>}
        <div class="branch-row">
          <code class="branch">{j.integrationBranch}</code>
          <button type="button" class="btn btn-sm" title="Copiar nome da branch"
            onClick={async () => {
              try {
                await navigator.clipboard.writeText(j.integrationBranch!);
                setBranchCopied(true);
                announce('Nome da branch copiado');
                setTimeout(() => setBranchCopied(false), 1800);
              } catch { /* ignore */ }
            }}>
            {branchCopied ? 'Copiada' : 'Copiar branch'}
          </button>
        </div>
        <div class="card-meta">{merged ? 'Sua branch recebeu este pedido.' : 'Sua branch não foi tocada. O merge junta com git merge --no-ff.'}</div>
        {!merged && j.autoMerge && <div class="card-meta t-warn">Merge automático não feito. {j.autoMerge.message}</div>}
        {!merged && !j.autoMerge && autoMergeOn && <div class="card-meta">Merge automático ativado para os próximos pedidos.</div>}
        <div class="row-btns">
          <button type="button" class="btn" onClick={onDiff}>Ver diff</button>
          {!merged && (
            <>
              <button type="button" class="btn" disabled={!!sync?.busy || !!j.syncing} onClick={onSync}>{sync?.busy || j.syncing ? 'Sincronizando…' : 'Atualizar base'}</button>
              <button type="button" class="btn btn-green" disabled={!!merge?.busy} onClick={onMerge}>{merge?.busy ? 'Juntando…' : 'Merge'}</button>
              {!autoMergeOn && (
                <button type="button" class="btn" disabled={autoMergeBusy}
                  title="Ativa o merge automático para os próximos pedidos deste projeto (quando os testes passarem e a entrega estiver completa)"
                  onClick={async () => {
                    setAutoMergeBusy(true);
                    try { await setProjectAutoMerge(j.repoPath, true); }
                    catch (e) { announce((e as Error).message); }
                    finally { setAutoMergeBusy(false); }
                  }}>
                  {autoMergeBusy ? 'Ativando…' : 'Ativar merge automático'}
                </button>
              )}
            </>
          )}
          <button type="button" class="btn" onClick={onDiscard}>Descartar</button>
        </div>
        {sync?.res && <p class="msg-res t-bad" role="alert">{sync.res.reason || sync.res.status}</p>}
        {!sync?.res && !j.syncing && j.lastSync && (
          <p class={`msg-res ${j.lastSync.verified || !j.lastSync.reason ? 't-ok' : 't-warn'}`} role="status">
            {j.lastSync.reason || (j.lastSync.repaired ? 'Base atualizada com reparo.' : 'Base atualizada com o HEAD atual.')}
          </p>
        )}
        {mt && <p class={`msg-res ${mt.ok ? 't-ok' : 't-bad'}`} role="status">{mt.text}</p>}
        {!mt && merged && <p class="msg-res t-ok">Merge feito.</p>}
        {discardErr && <p class="msg-res t-bad" role="alert">{discardErr}</p>}
      </div>
    );
  }

  if (j.status === 'completed') {
    return (
      <div class={`card ${j.partial ? 'b-warn' : 'b-info'} final`} role="group" aria-label={j.partial ? 'Entregue parcialmente' : 'Concluído sem alterações'}>
        <div class={`final-title ${j.partial ? 't-warn' : 't-info'}`}>{j.partial ? 'Entregue parcialmente' : j.unverified ? 'Concluído sem verificação' : 'Concluído'}</div>
        <div class="card-meta">Este pedido não deixou alterações para juntar. {time} · {cost}</div>
        {partialNote}
        {stepWarning}
      </div>
    );
  }
  if (j.status === 'planned') {
    return (
      <div class="card b-info final" role="group" aria-label="Plano pronto para revisão">
        <div class="final-title t-info">Plano pronto — pronto para implementar?</div>
        <div class="card-meta">Revise o plano acima. Você pode aprovar e executar essas subtarefas agora (sem replanejar) ou ajustar o plano abaixo. {time} · {cost}</div>
        <div class="row-btns">
          <button type="button" class="btn btn-green" disabled={executing} onClick={onExecutePlan}>
            {executing ? 'Iniciando execução…' : 'Executar plano'}
          </button>
          {onAdjustPlan && (
            <button type="button" class="btn" disabled={executing} onClick={onAdjustPlan}>Ajustar plano</button>
          )}
        </div>
      </div>
    );
  }
  if (j.status === 'failed' && j.escalatedTo) {
    return (
      <div class="card b-info final" role="group" aria-label="Pedido replanejado">
        <div class="final-title t-info">Replanejado</div>
        <div class="card-meta">{j.reason ? j.reason + '. ' : ''}O Capataz abriu um pedido novo com o lead para refazer o trabalho; ele aparece logo abaixo.</div>
      </div>
    );
  }
  if (j.status === 'failed') {
    const interrupted = /^interrupted/.test(j.reason || '');
    const kept = j.completedSubtasks.length;
    const total = j.subtasks.length;
    const title = interrupted ? 'Interrompido'
      : 'Falhou' + (j.failureKind === 'needs_human' ? ' · precisa de você' : j.failureKind === 'budget_exceeded' ? ' · orçamento'
        : j.failureKind === 'worker_out_of_credit' ? ' · worker sem saldo' : '');
    const out = (j.lastTestOutput || []).slice(-12);
    return (
      <div class={`card final ${interrupted ? 'b-warn' : 'b-bad'}`} role="group" aria-label="Motivo da falha">
        <div class={`final-title ${interrupted ? 't-warn' : 't-bad'}`}>{title}</div>
        {j.reason && <div class="card-meta">{j.reason}</div>}
        <div class="card-meta mono">{time} · {cost}</div>
        {j.question && j.answer && (
          <>
            <div class="card-meta">Resposta parcial:</div>
            <Answer text={j.answer} />
          </>
        )}
        {out.length > 0 && <pre class="fail-out" tabIndex={0} aria-label="Final da saída dos testes">{out.join('\n')}</pre>}
        {interrupted ? (
          <>
            <div class="card-meta">
              {total
                ? `O servidor parou no meio. ${kept} de ${total} ${total === 1 ? 'subtarefa' : 'subtarefas'} já estava pronta e será mantida.`
                : 'O servidor parou antes do plano ficar pronto.'}
            </div>
            <div class="row-btns"><button type="button" class="btn btn-green" onClick={onResume}>Retomar</button></div>
          </>
        ) : !j.escalatedTo && (onRetryWithPlan || onEditPrompt) && (
          <div class="row-btns">
            {onRetryWithPlan && !j.question && <button type="button" class="btn btn-primary btn-sm" onClick={onRetryWithPlan}>Tentar com plano</button>}
            {onEditPrompt && <button type="button" class="btn btn-sm" onClick={onEditPrompt}>Editar e reenviar</button>}
          </div>
        )}
      </div>
    );
  }
  return (
    <div class="card b-muted final" role="group" aria-label="Cancelado">
      <div class="final-title t-muted">Cancelado</div>
      {j.reason && <div class="card-meta">{j.reason}</div>}
      {j.question && j.answer && <Answer text={j.answer} />}
    </div>
  );
}

