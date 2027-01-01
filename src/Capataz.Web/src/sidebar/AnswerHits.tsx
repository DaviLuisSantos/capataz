// Under the filtered list: the answers that have the words typed, each opening its conversation at that answer.
import { useEffect, useState } from 'preact/hooks';
import { MIN_SEARCH, searchAnswers, searchWords, type AnswerHit } from '../answerSearch';
import { whenShort } from '../fmt';
import { t } from '../i18n';
import { sideOpen } from '../Sidebar';
import { notify } from '../notice';
import { openJobSession, threadOfJob } from '../store';
import { threadDisplayTitle } from '../workspaces';

const WAIT_MS = 250;

export function AnswerHits({ query }: { query: string }) {
  const [found, setFound] = useState<{ query: string; hits: AnswerHit[] | null } | null>(null);
  const asked = query.trim();
  const words = searchWords(asked);
  const enough = words.join('').length >= MIN_SEARCH;

  useEffect(() => {
    if (!enough) return;
    const stop = new AbortController();
    const timer = setTimeout(() => {
      searchAnswers(asked, stop.signal)
        .then((hits) => setFound({ query: asked, hits }))
        .catch(() => { if (!stop.signal.aborted) setFound({ query: asked, hits: null }); });
    }, WAIT_MS);
    return () => { clearTimeout(timer); stop.abort(); };
  }, [asked, enough]);

  if (!enough) return null;
  const current = found?.query === asked ? found : null;
  const open = async (id: string) => {
    sideOpen.value = false;
    if (!await openJobSession(id, words)) notify(t('shell.shared.requestNotFound'));
  };
  return (
    <section class="sgroup answer-hits" aria-label={t('shell.answerHits.title')}>
      <h2>{t('shell.answerHits.title')}</h2>
      <p class="side-empty" role="status">
        {!current ? t('shell.answerHits.searching')
          : !current.hits ? t('shell.answerHits.failed')
            : !current.hits.length ? t('shell.answerHits.none') : ''}
      </p>
      {current?.hits?.map((h) => {
        const thread = threadOfJob.value.get(h.jobId);
        return (
          <button key={h.jobId} type="button" class="answer-hit" onClick={() => void open(h.jobId)}>
            <span class="answer-hit-head">
              <span class="answer-hit-title">{thread ? threadDisplayTitle(thread) : t('shell.answerHits.older')}</span>
              <span class="count">{whenShort(h.at)}</span>
            </span>
            <span class="answer-hit-text">{h.snippet}</span>
          </button>
        );
      })}
    </section>
  );
}
