import { useState } from 'preact/hooks';
import { whenLong, workerShort } from '../fmt';
import { t } from '../i18n';
import { announce, replyQuestion } from '../store';
import type { SubtaskState, WorkerQuestionAsked } from '../types';

/** One question of a running worker: who asked, what, the suggested answers and a free one. */
function QuestionCard({ jobId, ask, worker }: { jobId: string; ask: WorkerQuestionAsked; worker: string }) {
  const [text, setText] = useState('');
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState('');
  const who = worker ? t('job.questions.who', { subtask: ask.subtaskId, worker }) : ask.subtaskId;

  const answer = async (value: string) => {
    if (!value.trim() || busy) return;
    setBusy(true);
    setErr('');
    try {
      await replyQuestion(jobId, ask.questionId, value.trim());
      announce(t('job.questions.sent'));
    } catch (e) {
      setErr((e as Error).message);
      setBusy(false);
    }
  };

  return (
    <div class="approval-card" role="group" aria-label={t('job.questions.label', { who })}>
      <div class="approval-title">{t('job.questions.asks', { who })}</div>
      <div class="approval-input" tabIndex={0}>{ask.question}</div>
      {!!ask.options?.length && (
        <div class="approval-actions">
          {ask.options.map((option) => (
            <button key={option} type="button" class="btn btn-sm" disabled={busy} onClick={() => answer(option)}>{option}</button>
          ))}
        </div>
      )}
      <textarea class="question-answer" rows={2} value={text} disabled={busy}
        aria-label={t('job.questions.answer')} placeholder={t('job.questions.answer')}
        onInput={(e) => setText(e.currentTarget.value)}
        onKeyDown={(e) => { if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); answer(text); } }} />
      {err && <div class="warn-band" role="alert">{err}</div>}
      <div class="approval-actions">
        <button type="button" class="btn btn-vez btn-sm" disabled={busy || !text.trim()} onClick={() => answer(text)}>{t('job.questions.send')}</button>
        {ask.expiresAt && <span class="muted">{t('job.questions.deadline', { when: whenLong(ask.expiresAt) })}</span>}
      </div>
    </div>
  );
}

export function Questions({ jobId, pending, subtasks }: { jobId: string; pending?: WorkerQuestionAsked[]; subtasks: SubtaskState[] }) {
  if (!pending?.length) return null;
  return (
    <>
      {pending.map((ask) => {
        const worker = subtasks.find((s) => s.id === ask.subtaskId)?.worker;
        return <QuestionCard key={ask.questionId} jobId={jobId} ask={ask} worker={worker ? workerShort(worker) : ''} />;
      })}
    </>
  );
}
