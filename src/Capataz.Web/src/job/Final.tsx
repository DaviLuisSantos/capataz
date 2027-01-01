import type { ComponentChildren } from 'preact';
import { useState } from 'preact/hooks';
import { SYNC_UP_TO_DATE, canContinue, doneOutside, mergeText, textCutSaid, textReviewSaid, unverifiedReason } from '../derive';
import { clip, dur, stepLimited, unique, usd4 } from '../fmt';
import { t, tn } from '../i18n';
import { notifyError } from '../notice';
import { renamedNotice, serverText } from '../serverText';
import { announce, isDiscarded, isMerged, jobs, projectInfo, setProjectAutoMerge } from '../store';
import { needsYou } from '../threadRows';
import type { JobBaseSyncResult, JobState, MergeResponse, Tone } from '../types';
import { Elapsed } from '../ui';
import { Answer } from './Answer';
import { BrowserWarning } from './Cards';
import { Glyph } from './Thread';

interface FinalProps {
  j: JobState;
  merge: { busy?: boolean; res?: MergeResponse } | null;
  sync: { busy?: boolean; res?: JobBaseSyncResult } | null;
  executing?: boolean;
  discardErr: string;
  /** False when the thread already shows the test output on its tests row. */
  showTestOutput?: boolean;
  onDiff: () => void;
  onSync: () => void;
  onExecutePlan: () => void;
  onAdjustPlan?: () => void;
  onMerge: () => void;
  onDiscard: () => void;
  onCancel: () => void;
  onPause: () => void;
  onRelease: () => void;
  onOpenPr: () => void;
  pr?: { busy?: boolean; error?: string } | null;
  onResume: () => void;
  onRetryWithPlan?: () => void;
  onEditPrompt?: () => void;
  /** Continues the job to fix the blocking findings left behind; absent when a later request already followed. */
  onFix?: () => void;
  fixing?: boolean;
}

const blockingFindings = (j: JobState) => (j.reviewResult?.findings ?? []).filter((f) => f.severity === 'blocking');

const findingLine = (f: { file: string; message: string }) => (f.file ? `${f.file}: ${f.message}` : f.message);

/** The request that continues a job to fix what its review left blocking. */
export function fixPrompt(j: JobState): string {
  const lines = blockingFindings(j).map((f) => `- ${findingLine(f)}`);
  return lines.length ? t('job.final.fixPrompt', { findings: lines.join('\n') }) : t('job.final.fixPromptNoList');
}

/** What a waiting job waits for: the requests of the other jobs, or their ids when the list does not have them. */
function waitText(wait: NonNullable<JobState['waitsFor']>): string {
  const names = wait.jobs.map((id) => {
    const job = jobs.value.find((x) => x.id === id);
    return job ? `“${clip(job.prompt, 60)}”` : id;
  }).join(', ');
  return t(wait.until === 'merged' ? 'job.final.waitsMerged' : wait.until === 'verified' ? 'job.final.waitsVerified' : 'job.final.waitsCompleted', { jobs: names });
}

/** The plumb line's weight: where the thread ends when the next move is the user's. */
function Prumo() {
  return (
    <svg class="prumo" viewBox="0 0 16 24" width="16" height="24" aria-hidden="true">
      <path d="M8 0v7M3 7h10L8 23z" />
    </svg>
  );
}

/**
 * The one box at the end of the thread. The striped ribbon and the amber weight appear only when the user decides
 * (`needsYou`); every other ending uses the same box without them.
 */
function Box({ tone, vez, label, title, meta, children }: {
  tone: Tone; vez: boolean; label: string; title: string; meta?: ComponentChildren; children?: ComponentChildren;
}) {
  return (
    <div class={`th-end${vez ? ' vez' : ''}`}>
      {vez && <Prumo />}
      <div class={`fbox${vez ? ' vez' : ''}`} role="group" aria-label={label}>
        <div class="fbox-head">
          <h3 class={`fbox-title t-${tone}`}>{title}</h3>
          {meta && <span class="fbox-meta mono">{meta}</span>}
        </div>
        {children}
      </div>
    </div>
  );
}

export function FinalCard({ j, merge, sync, executing, discardErr, showTestOutput = true, onDiff, onSync, onExecutePlan, onAdjustPlan, onMerge, onDiscard, onCancel, onPause, onRelease, onOpenPr, pr, onResume, onRetryWithPlan, onEditPrompt, onFix, fixing }: FinalProps) {
  const [branchCopied, setBranchCopied] = useState(false);
  const [autoMergeBusy, setAutoMergeBusy] = useState(false);
  const cost = usd4(j.estimatedCostUsd);
  const time = dur(j.durationMs);
  // Server reasons come in English; `next` goes on its own line below.
  const why = serverText(j.reason);
  const whyNext = why.next && <p class="fbox-text">{why.next}</p>;
  // What stopped it, when the reason above only says that it did.
  const detail = j.failureDetail && j.failureDetail !== j.reason ? serverText(j.failureDetail).text : '';
  const whyDetail = detail && <p class="fbox-text">{detail}</p>;

  if (!j.isTerminal) {
    return (
      <div class="th-end run">
        <div class="th-row th-running" role="group" aria-label={t('job.final.runningLabel')}>
          <Glyph name="spin" tone="run" spin />
          <div class="th-head">
            <span class="th-main">
              <span class="th-title t-run">{j.waitsFor ? t('job.final.waitingJob') : j.deferredReason === 'project_paused' ? t('job.final.waitingProject') : j.deferred ? t('job.final.waitingQuota') : j.status === 'preparing' ? t('job.final.preparing') : j.status === 'planning' ? t('job.final.planning') : t('job.final.running')}</span>
              <span class="th-sub mono"><Elapsed since={j.createdAt} /> · {cost}</span>
              {j.waitsFor && <span class="th-sub"> · {waitText(j.waitsFor)}</span>}
            </span>
            {j.waitsFor && <button type="button" class="btn btn-sm" title={t('job.final.releaseTitle')} onClick={onRelease}>{t('job.final.release')}</button>}
            <button type="button" class="btn btn-sm" onClick={onPause}>{t('job.final.pause')}</button>
            <button type="button" class="btn btn-danger btn-sm" onClick={onCancel}>{t('job.shared.cancel')}</button>
          </div>
        </div>
      </div>
    );
  }

  const merged = j.merged || isMerged(j.id) || merge?.res?.status === 'merged';
  const discarded = isDiscarded(j.id);
  const vez = needsYou(j, { merged, discarded });
  // One main button per box: amber only when the decision is the user's.
  const main = vez ? 'btn btn-vez' : 'btn';
  const limited = stepLimited(j.warning);
  // Partial is what the worker declared left undone; the step limit is a separate warning.
  const partialNote = j.partial && <div class="warn-band">{t(j.missing?.length ? 'job.final.missingNote' : 'job.final.partialNote', { missing: j.partial })}</div>;

  if (j.status === 'completed' && (j.question || j.noChanges)) {
    const outside = doneOutside(j);
    const title = j.partial ? (j.noChanges ? t('job.final.nothingImplemented') : t('job.final.partial')) : limited ? t('job.final.withWarning')
      : outside ? t('job.final.unverified') : t('job.final.answered');
    const warn = limited || !!j.partial || outside;
    return (
      <Box tone={warn ? 'warn' : 'ok'} vez={vez} title={title} meta={`${time} · ${cost}`}
        label={j.partial || outside ? title : j.question ? t('job.final.questionAnswered') : t('job.final.answeredNoChanges')}>
        {j.noChanges && <p class="fbox-text">{t(outside ? 'job.final.outside' : 'job.final.noFileChanged')}</p>}
        {partialNote}
        {limited && <div class="warn-band">{t('job.final.stepLimitAnswer')}</div>}
        {j.answer ? <Answer text={j.answer} /> : <p class="fbox-text">{t('job.final.noAnswer')}</p>}
      </Box>
    );
  }

  const stepWarning = limited && <div class="warn-band">{t('job.final.stepLimitWork')}</div>;

  if (j.status === 'completed' && j.integrationBranch) {
    if (discarded) {
      return (
        <Box tone="muted" vez={false} label={t('job.final.discarded')} title={t('job.final.discarded')}>
          <p class="fbox-text">{t('job.final.discardedText')}</p>
        </Box>
      );
    }
    const files = unique(j.subtasks.flatMap((s) => s.files));
    const autoMergeOn = !!projectInfo(j.repoPath)?.autoMerge;
    const blocking = j.unresolvedBlocking ?? 0;
    const fix = blocking > 0 ? onFix : undefined;
    const warn = limited || !!j.unverified || !!j.partial || blocking > 0;
    const title = j.partial ? t('job.final.partial') : limited || blocking > 0 ? t('job.final.withWarning') : j.unverified ? t('job.final.unverified') : t('job.final.delivered');
    const mt = merge?.res ? mergeText(merge.res) : null;
    const renamed = j.autoMerge?.status === 'merged' ? renamedNotice(j.autoMerge.message) : '';
    const held = !merged && j.autoMerge ? serverText(j.autoMerge.message) : null;
    // With a step-limit warning the diff comes first; otherwise the merge is the decision left.
    const diffFirst = merged || limited;
    const diffBtn = <button type="button" class={diffFirst && !fix ? main : 'btn'} onClick={onDiff}>{t('job.shared.viewDiff')}</button>;
    return (
      <Box tone={merged ? 'ok' : warn ? 'warn' : 'ok'} vez={vez} title={title}
        label={warn ? title : t('job.final.deliveredLabel')}
        meta={[files.length ? tn('job.shared.files', files.length) : null, time, cost].filter(Boolean).join(' · ')}>
        {partialNote}
        {stepWarning}
        {blocking > 0 && (
          <>
            <div class="warn-band">{tn('job.final.blockingLeft', blocking)}</div>
            {blockingFindings(j).map((f, i) => <p key={i} class="fbox-text">{findingLine(f)}</p>)}
          </>
        )}
        {j.unverified && <p class="fbox-text t-warn">{t(`job.final.${unverifiedReason(j)}`)}</p>}
        {j.unverified && textReviewSaid(j) && <p class="fbox-text">{textReviewSaid(j)}</p>}
        {j.voiceNotMade && <p class="fbox-text t-warn">{t('job.final.voiceNotMade')}</p>}
        {textCutSaid(j) && <p class="fbox-text t-warn">{textCutSaid(j)}</p>}
        <BrowserWarning j={j} />
        <p class="fbox-text">{merged ? t('job.final.branchMerged') : t('job.final.branchUntouched')}</p>
        {held && <p class="fbox-text t-warn">{t('job.final.autoMergeHeld', { reason: held.text })}</p>}
        {held?.next && <p class="fbox-text">{held.next}</p>}
        {!merged && !j.autoMerge && autoMergeOn && <p class="fbox-text">{t('job.final.autoMergeOn')}</p>}
        <div class="branch-row">
          <code class="branch">{j.integrationBranch}</code>
          <button type="button" class="btn btn-sm btn-quiet" title={t('job.final.copyBranchTitle')}
            onClick={async () => {
              try {
                await navigator.clipboard.writeText(j.integrationBranch!);
                setBranchCopied(true);
                announce(t('job.final.branchCopied'));
                setTimeout(() => setBranchCopied(false), 1800);
              } catch { /* ignore */ }
            }}>
            {branchCopied ? t('job.final.copied') : t('job.final.copyBranch')}
          </button>
        </div>
        <div class="row-btns">
          {fix && (
            <button type="button" class={main} disabled={!!fixing} onClick={fix}>{fixing ? t('job.final.starting') : t('job.final.fix')}</button>
          )}
          {diffFirst && diffBtn}
          {!merged && (
            <>
              <button type="button" class={diffFirst || fix ? 'btn' : main} disabled={!!merge?.busy} onClick={onMerge}>{merge?.busy ? t('job.final.merging') : t('job.final.merge')}</button>
              {!diffFirst && diffBtn}
              <button type="button" class="btn" disabled={!!sync?.busy || !!j.syncing} onClick={onSync}>{sync?.busy || j.syncing ? t('job.final.syncing') : t('job.final.updateBase')}</button>
              {!autoMergeOn && (
                <button type="button" class="btn btn-quiet" disabled={autoMergeBusy}
                  title={t('job.final.enableAutoMergeTitle')}
                  onClick={async () => {
                    setAutoMergeBusy(true);
                    try { await setProjectAutoMerge(j.repoPath, true); }
                    catch (e) { notifyError(e); }
                    finally { setAutoMergeBusy(false); }
                  }}>
                  {autoMergeBusy ? t('job.final.enabling') : t('job.final.enableAutoMerge')}
                </button>
              )}
            </>
          )}
          {!merged && canContinue(j) && (
            <button type="button" class="btn" title={t('job.final.runMissingTitle')} onClick={onResume}>{t('job.final.runMissing')}</button>
          )}
          {j.pullRequest ? (
            <a class="btn" href={j.pullRequest.url} target="_blank" rel="noreferrer">{t('job.final.prLink', { number: j.pullRequest.number })}</a>
          ) : !merged && (
            <button type="button" class="btn" disabled={!!pr?.busy} onClick={onOpenPr}>{pr?.busy ? t('job.final.openingPr') : t('job.final.openPr')}</button>
          )}
          <button type="button" class="btn btn-quiet" onClick={onDiscard}>{t('job.final.discard')}</button>
        </div>
        {sync?.res && <p class="msg-res t-bad" role="alert">{sync.res.reason || sync.res.status}</p>}
        {!sync?.res && !j.syncing && j.lastSync && (
          <p class={`msg-res ${j.lastSync.verified || !j.lastSync.reason || j.lastSync.reason === SYNC_UP_TO_DATE ? 't-ok' : 't-warn'}`} role="status">
            {j.lastSync.reason === SYNC_UP_TO_DATE ? t('session.derive.syncUpToDate') : j.lastSync.reason || (j.lastSync.repaired ? t('job.final.baseRepaired') : t('job.final.baseUpdated'))}
          </p>
        )}
        {mt && <p class={`msg-res ${mt.ok ? 't-ok' : 't-bad'}`} role="status">{mt.text}</p>}
        {!mt && merged && <p class="msg-res t-ok">{t('job.final.mergeDone')}{renamed && ` ${renamed}`}</p>}
        {pr?.error && <p class="msg-res t-bad" role="alert">{pr.error}</p>}
        {discardErr && <p class="msg-res t-bad" role="alert">{discardErr}</p>}
      </Box>
    );
  }

  if (j.status === 'completed') {
    const title = j.partial ? t('job.final.partial') : j.unverified ? t('job.final.unverified') : t('job.final.done');
    return (
      <Box tone={j.partial ? 'warn' : 'info'} vez={vez} title={title} meta={`${time} · ${cost}`}
        label={j.partial ? t('job.final.partial') : t('job.final.doneNoChanges')}>
        <p class="fbox-text">{t('job.final.nothingToMerge')}</p>
        {partialNote}
        {stepWarning}
        <BrowserWarning j={j} />
      </Box>
    );
  }
  if (j.status === 'planned') {
    return (
      <Box tone="info" vez={vez} label={t('job.final.planReadyLabel')} title={t('job.final.planReadyTitle')} meta={`${time} · ${cost}`}>
        <p class="fbox-text">{t('job.final.planReadyText')}</p>
        <div class="row-btns">
          <button type="button" class={main} disabled={executing} onClick={onExecutePlan}>
            {executing ? t('job.final.starting') : t('job.final.runPlan')}
          </button>
          {onAdjustPlan && (
            <button type="button" class="btn" disabled={executing} onClick={onAdjustPlan}>{t('job.final.adjustPlan')}</button>
          )}
        </div>
      </Box>
    );
  }
  if (j.status === 'failed' && j.escalatedTo) {
    return (
      <Box tone="info" vez={false} label={t('job.final.replannedLabel')} title={t('job.final.replanned')}>
        <p class="fbox-text">{why.text ? why.text.replace(/\.$/, '') + '. ' : ''}{t('job.final.replannedText')}</p>
        {whyDetail}
        {whyNext}
      </Box>
    );
  }
  if (j.status === 'failed') {
    const interrupted = /^interrupted/.test(j.reason || '');
    const kept = j.completedSubtasks.length;
    const total = j.subtasks.length;
    const title = interrupted ? t('job.final.interrupted')
      : t('job.final.failed') + (j.failureKind === 'needs_human' ? ` · ${t('job.final.yourTurn')}` : j.failureKind === 'budget_exceeded' ? ` · ${t('job.final.budget')}`
        : j.failureKind === 'worker_out_of_credit' ? ` · ${t('job.final.outOfCredit')}`
        : j.failureKind === 'privacy' ? ` · ${t('job.final.privacy')}` : '');
    const out = showTestOutput ? (j.lastTestOutput || []).slice(-12) : [];
    // One that never started waits again when it continues; a plan would not help it.
    const retry = onRetryWithPlan && !j.question && j.failureKind !== 'wait_failed';
    const go = canContinue(j);
    return (
      <Box tone={interrupted ? 'warn' : 'bad'} vez={vez} label={t('job.final.failureReason')} title={title} meta={`${time} · ${cost}`}>
        {why.text && <p class="fbox-text">{why.text}</p>}
        {whyDetail}
        {whyNext}
        <BrowserWarning j={j} />
        {j.question && j.answer && (
          <>
            <p class="fbox-text">{t('job.final.partialAnswer')}</p>
            <Answer text={j.answer} />
          </>
        )}
        {out.length > 0 && <pre class="fail-out" tabIndex={0} aria-label={t('job.shared.testOutput')}>{out.join('\n')}</pre>}
        {interrupted ? (
          <>
            <p class="fbox-text">
              {total
                ? tn('job.final.stoppedMidway', total, { kept })
                : t('job.final.stoppedBeforePlan')}
            </p>
            <div class="row-btns"><button type="button" class={main} onClick={onResume}>{t('job.final.resume')}</button></div>
          </>
        ) : (go || retry || onEditPrompt) && (
          <div class="row-btns">
            {go && <button type="button" class={main} onClick={onResume}>{t('job.final.continue')}</button>}
            {retry && <button type="button" class={go ? 'btn' : main} onClick={onRetryWithPlan}>{t('job.final.retryWithPlan')}</button>}
            {onEditPrompt && <button type="button" class={go || retry ? 'btn' : main} onClick={onEditPrompt}>{t('job.final.editResend')}</button>}
          </div>
        )}
      </Box>
    );
  }
  if (j.paused) {
    return (
      <Box tone="info" vez={false} label={t('job.final.paused')} title={t('job.final.paused')} meta={`${time} · ${cost}`}>
        <p class="fbox-text">{t('job.final.pausedText')}</p>
        {j.reason && j.reason !== 'cancelled' && <p class="fbox-text">{j.reason}</p>}
        {j.question && j.answer && <Answer text={j.answer} />}
        {canContinue(j) && (
          <div class="row-btns"><button type="button" class="btn" onClick={onResume}>{t('job.final.resume')}</button></div>
        )}
      </Box>
    );
  }
  return (
    <Box tone="muted" vez={false} label={t('job.final.cancelled')} title={t('job.final.cancelled')}>
      {why.text && <p class="fbox-text">{why.text}</p>}
      {whyNext}
      {j.question && j.answer && <Answer text={j.answer} />}
      {canContinue(j) && (
        <div class="row-btns"><button type="button" class="btn" onClick={onResume}>{t('job.final.continue')}</button></div>
      )}
    </Box>
  );
}
