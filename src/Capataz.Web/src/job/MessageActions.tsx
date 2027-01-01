// Actions of a message: redo, redo with another worker, compare, keep in the project and edit the question.
// Every new request branches from the previous turn and is another version of this one: the original stays.
import { useEffect, useRef, useState } from 'preact/hooks';
import { dur, routeFor, unique, usd4, workerShort } from '../fmt';
import { t, tn } from '../i18n';
import { suggestTitle } from '../messageDocs';
import { kindBody } from '../panel/previewState';
import {
  announce, canContinue, createRequest, dialog, ensureJob, ensureProject, folderAccepted, jobData, liveSummary, loadExtra, openJobSession, openSession,
  refreshJob, refreshJobs, setThreadPoint, threadOfJob, viewOfKey, workers,
} from '../store';
import type { JobBody, JobState, JobSummary } from '../types';
import { addWorkspaceContext, threadMetaMap, uploadWorkspaceFile } from '../workspaces';
import { CopyButton, MarkdownBody } from './Answer';

const BUSY_THREAD = t('job.messageActions.busy');
const CONFIRM_ALTERS = t('job.messageActions.confirmAlters');

const summaryById = (id: string) => threadOfJob.value.get(id)?.jobs.find((j) => j.id === id);

/** The nearest earlier turn a new request can continue from; null when there is none (first turn). */
function previousTurn(sum: JobSummary): string | null {
  const seen = new Set<string>();
  let id = sum.continuesFrom ?? null;
  while (id && !seen.has(id)) {
    seen.add(id);
    const turn = summaryById(id);
    // Not loaded: the server validates it.
    if (!turn) return id;
    const live = liveSummary(turn);
    // A replanned request was superseded: it is not a turn to build on.
    if (canContinue(live) && !live.escalatedTo) return id;
    id = turn.continuesFrom ?? null;
  }
  return null;
}

/** Creates the new request. `branch` says whether it is a version in this conversation. */
async function resend(sum: JobSummary, job: JobState, prompt: string, worker?: string) {
  const repo = job.repoPath || '';
  const chat = !!job.chat || !repo;
  const body: JobBody = { prompt, chat, origin: { channel: 'ui' } };
  // The new request keeps the kind of the original one.
  if (!chat) {
    Object.assign(body, kindBody((job as JobState & { kind?: string }).kind));
    if (job.question) body.question = true;
    else if (job.status === 'planned') Object.assign(body, { planOnly: true, skipPlan: false });
    else body.question = false;
  }
  if (job.review) body.review = true;
  else if (job.reviewOff) body.review = false;
  if (job.reproTest && !job.question) body.reproTest = true;
  if (worker) body.allowedWorkers = [worker];

  const previous = previousTurn(sum);
  if (previous) {
    body.continuesFrom = previous;
    if (repo) body.repoPath = repo;
    else if (summaryById(previous)?.repoPath) body.detachRepo = true;
  } else {
    const root = threadOfJob.value.get(sum.id)?.rootId ?? sum.id;
    const workspaceId = threadMetaMap.value[root]?.workspaceId ?? job.workspaceId ?? null;
    const baseRef = (job as JobState & { baseRef?: string | null }).baseRef;
    if (repo) body.repoPath = repo;
    if (repo && baseRef && baseRef !== 'HEAD') body.baseRef = baseRef;
    if (workspaceId) body.workspaceId = workspaceId;
    if (workspaceId && !repo) body.detachRepo = true;
    // The first request has nothing before it: this only says that both are versions of the same one.
    if (!sum.continuesFrom) body.versionOf = root;
  }
  // A folder without git the user accepted: the original request may have failed before adopting it.
  if (body.repoPath && folderAccepted(repo)) body.adoptFolder = true;
  if (repo && !chat && !job.question) {
    // The commands of the project may have been fixed since the original request.
    const info = await ensureProject(repo);
    const test = info?.testCommand || job.testCommand;
    const build = info?.buildCommand || job.buildCommand;
    if (test) body.testCommand = test;
    if (build) body.buildCommand = build;
  }

  const created = await createRequest('again:' + sum.id, body);
  await loadExtra(created.id);
  await ensureJob(created.id);
  await refreshJobs();
  return { id: created.id, branch: !!previous || !!body.versionOf };
}

const fileName = (title: string) => `${title.normalize('NFD').replace(/[̀-ͯ]/g, '').toLowerCase()
  .replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '') || t('job.messageActions.documentFile')}.md`;

function Side({ label, job, onDiff }: { label: string; job: JobState | null; onDiff: (id: string) => void }) {
  if (!job) return <div class="cmp-col"><span class="card-meta">{t('job.messageActions.loading')}</span></div>;
  const worker = routeFor(job.routes, 'answer')?.worker
    || job.subtasks.find((s) => s.status === 'succeeded')?.worker
    || job.subtasks[0]?.worker
    || job.decision?.worker;
  const text = job.answer || (job.isTerminal ? '' : jobData.value[job.id]?.draft ?? '');
  const files = unique(job.subtasks.flatMap((s) => s.files)).length;
  const fallback = !job.isTerminal ? t('job.messageActions.thinking')
    : job.status === 'failed' ? t('job.messageActions.failed', { reason: job.reason ?? '' })
      : job.status === 'cancelled' ? (job.paused ? t('job.messageActions.paused') : t('job.messageActions.cancelled'))
        : job.status === 'planned' ? job.plan?.summary || t('job.messageActions.planReady')
          : job.integrationBranch ? tn('job.messageActions.changedFiles', files)
            : t('job.messageActions.noAnswer');
  return (
    <div class="cmp-col" role="group" aria-label={label}>
      <div class="cmp-head">
        <strong>{label}</strong>
        <span>{worker ? workerShort(worker) : 'Capataz'}</span>
        <span class="assistant-meta mono">{job.isTerminal ? `${dur(job.durationMs)} · ${usd4(job.estimatedCostUsd)}` : t('job.messageActions.running')}</span>
      </div>
      {text ? <MarkdownBody text={text} /> : <p class="fbox-text">{fallback}</p>}
      {job.status === 'completed' && job.integrationBranch && (
        <button type="button" class="btn btn-sm" onClick={() => onDiff(job.id)}>{t('job.shared.viewDiff')}</button>
      )}
    </div>
  );
}

function Comparison({ job, otherId, onDiff }: { job: JobState; otherId: string; onDiff: (id: string) => void }) {
  const ref = useRef<HTMLDivElement>(null);
  const other = jobData.value[otherId]?.j ?? null;

  // The other request may belong to another session, whose stream is not kept open: poll until it ends.
  useEffect(() => {
    ref.current?.scrollIntoView({ block: 'nearest' });
    void ensureJob(otherId);
    const timer = setInterval(() => {
      if (!jobData.value[otherId]?.j?.isTerminal) void refreshJob(otherId);
    }, 3000);
    return () => clearInterval(timer);
  }, [otherId]);

  return (
    <div class="cmp" ref={ref}>
      <Side label={t('job.messageActions.original')} job={job} onDiff={onDiff} />
      <Side label={t('job.messageActions.newVersion')} job={other} onDiff={onDiff} />
    </div>
  );
}

interface ActionsProps {
  /** The session the request is shown in. */
  k: string;
  sum: JobSummary;
  job: JobState;
  /** For turns whose answer has no copy button of its own. */
  copy?: boolean;
  onDiff: (id: string) => void;
  onError: (msg: string) => void;
}

type Open = 'redo' | 'compare' | 'save' | 'edit' | null;

export function MessageActions({ k, sum, job, copy, onDiff, onError }: ActionsProps) {
  const [open, setOpen] = useState<Open>(null);
  const [busy, setBusy] = useState(false);
  const [picked, setPicked] = useState('');
  const [compareId, setCompareId] = useState<string | null>(null);
  const [text, setText] = useState(sum.prompt);
  const [saved, setSaved] = useState('');

  if (!job.isTerminal) return null;

  const thread = threadOfJob.value.get(sum.id);
  const running = !!thread?.jobs.some((s) => !liveSummary(s).isTerminal);
  const blocked = busy || running;
  const title = running ? BUSY_THREAD : undefined;
  const alters = !job.chat && !!job.repoPath && !job.question && !job.noChanges && job.status !== 'planned';
  const answer = job.answer ?? '';
  const workspaceId = (thread ? threadMetaMap.value[thread.rootId]?.workspaceId : null) ?? job.workspaceId ?? null;
  const worker = picked || workers.value[0]?.name || '';
  const view = viewOfKey(k);
  // The latest of the other versions with this same question.
  const sibling = [...(view?.versions[sum.id] ?? [])].reverse().filter((id) => id !== sum.id).map(summaryById)
    .find((s) => s?.prompt === sum.prompt);
  const leaf = view?.jobs.at(-1)?.id;
  const canBranch = !!leaf && leaf !== sum.id && canContinue(liveSummary(sum));

  const branch = () => {
    setThreadPoint(k, { id: sum.id, cut: true, back: leaf });
    document.getElementById(`ta-${k}`)?.focus();
  };

  const toggle = (next: Open) => { setSaved(''); setOpen(open === next ? null : next); };

  const start = (kind: 'redo' | 'compare' | 'edit', prompt: string, withWorker?: string) => {
    const go = async () => {
      setBusy(true);
      try {
        // Compared side by side, the original stays on the screen; otherwise the new version takes its place.
        if (kind === 'compare') setThreadPoint(k, { id: sum.id });
        const res = await resend(sum, job, prompt, withWorker);
        if (kind === 'compare') setCompareId(res.id);
        else {
          setOpen(null);
          if (res.branch) setThreadPoint(k, { id: res.id });
          else openSession(res.id);
        }
        announce(!res.branch ? t('job.messageActions.sentNew')
          : kind === 'compare' ? t('job.messageActions.sentCompare') : t('job.messageActions.sentHere'));
      } catch (e) {
        onError((e as Error).message);
      } finally {
        setBusy(false);
      }
    };
    if (alters) dialog.value = { text: CONFIRM_ALTERS, okLabel: t('job.messageActions.redo'), onOk: () => { void go(); } };
    else void go();
  };

  const save = async (as: 'note' | 'file') => {
    if (!workspaceId) return;
    setBusy(true);
    const name = suggestTitle(answer);
    const done = as === 'note'
      ? await addWorkspaceContext(workspaceId, { kind: 'note', label: name, value: answer })
      : await uploadWorkspaceFile(workspaceId, fileName(name), answer);
    setBusy(false);
    if (!done) { onError(t('job.messageActions.saveFailed')); return; }
    const msg = as === 'note' ? t('job.messageActions.savedNote') : t('job.messageActions.savedFile', { name: fileName(name) });
    setSaved(msg);
    announce(msg);
  };

  const picker = (
    <label class="msg-field">
      <span>{t('job.messageActions.executor')}</span>
      <select value={worker} onChange={(e) => setPicked(e.currentTarget.value)}>
        {workers.value.map((w) => (
          <option key={w.name} value={w.name}>
            {workerShort(w.name)}{w.billing === 'money' ? ' ($)' : ''}{w.healthy === false ? ` (${t('job.messageActions.unavailable')})` : ''}
          </option>
        ))}
      </select>
    </label>
  );

  return (
    <>
      {copy && (
        <CopyButton text={answer || sum.prompt} label={answer ? t('job.answer.copy') : t('job.messageActions.copyQuestion')}
          spoken={answer ? t('job.answer.copiedSpoken') : t('job.messageActions.questionCopied')} />
      )}
      <button type="button" class="act-btn" disabled={blocked} title={title} onClick={() => start('redo', sum.prompt)}>{t('job.messageActions.redo')}</button>
      <button type="button" class="act-btn" aria-expanded={open === 'redo'} disabled={blocked} title={title}
        onClick={() => toggle('redo')}>{t('job.messageActions.redoWith')}</button>
      <button type="button" class="act-btn" aria-expanded={open === 'compare'} onClick={() => toggle('compare')}>{t('job.messageActions.compare')}</button>
      {answer && (
        <button type="button" class="act-btn" aria-expanded={open === 'save'} onClick={() => toggle('save')}>{t('job.messageActions.save')}</button>
      )}
      <button type="button" class="act-btn" aria-expanded={open === 'edit'} disabled={blocked} title={title}
        onClick={() => { setText(sum.prompt); toggle('edit'); }}>{t('job.messageActions.editQuestion')}</button>
      {canBranch && (
        <button type="button" class="act-btn" disabled={blocked} title={title ?? t('job.messageActions.branchHint')}
          onClick={branch}>{t('job.messageActions.branch')}</button>
      )}

      {open === 'redo' && (
        <div class="msg-panel">
          <div class="msg-panel-row">
            {picker}
            <button type="button" class="btn btn-sm" disabled={blocked || !worker}
              onClick={() => start('redo', sum.prompt, worker)}>{t('job.messageActions.redoWithThis')}</button>
          </div>
        </div>
      )}

      {open === 'compare' && (
        <div class="msg-panel">
          <div class="msg-panel-row">
            {picker}
            <button type="button" class="btn btn-sm" disabled={blocked || !worker} title={title}
              onClick={() => start('compare', sum.prompt, worker)}>{busy ? t('job.messageActions.sending') : t('job.messageActions.generate')}</button>
            {sibling && sibling.id !== compareId && (
              <button type="button" class="btn btn-sm btn-quiet" onClick={() => setCompareId(sibling.id)}>{t('job.messageActions.seeExisting')}</button>
            )}
            {compareId && (
              <button type="button" class="btn btn-sm btn-quiet" onClick={() => void openJobSession(compareId)}>{t('job.messageActions.openNew')}</button>
            )}
          </div>
          {compareId && <Comparison job={job} otherId={compareId} onDiff={onDiff} />}
        </div>
      )}

      {open === 'save' && (
        <div class="msg-panel">
          {workspaceId ? (
            <div class="msg-panel-row">
              <button type="button" class="btn btn-sm" disabled={busy} onClick={() => save('note')}>{t('job.messageActions.asNote')}</button>
              <button type="button" class="btn btn-sm" disabled={busy} onClick={() => save('file')}>{t('job.messageActions.asFile')}</button>
              {saved && <span class="msg-res t-ok" role="status">{saved}</span>}
            </div>
          ) : (
            <p class="fbox-text">{t('job.messageActions.noProject')}</p>
          )}
        </div>
      )}

      {open === 'edit' && (
        <div class="msg-panel">
          <textarea class="msg-edit" aria-label={t('job.messageActions.editedQuestion')} rows={4} value={text} onInput={(e) => setText(e.currentTarget.value)} />
          <div class="msg-panel-row">
            <button type="button" class="btn btn-sm" disabled={blocked || !text.trim()} title={title}
              onClick={() => start('edit', text.trim())}>{busy ? t('job.messageActions.sending') : t('job.messageActions.sendBranch')}</button>
            <button type="button" class="btn btn-sm btn-quiet" onClick={() => setOpen(null)}>{t('job.shared.cancel')}</button>
          </div>
        </div>
      )}
    </>
  );
}
