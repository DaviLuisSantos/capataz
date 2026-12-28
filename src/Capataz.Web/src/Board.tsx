import type { ComponentChildren } from 'preact';
import { useState } from 'preact/hooks';
import { mergeText, statusOf } from './derive';
import { baseName, clip, dur, norm, usd4, whenShort, workerShort } from './fmt';
import { t, tn } from './i18n';
import { ATTENTION_LABEL } from './labels';
import { SpinIcon } from './Rail';
import { serverText } from './serverText';
import {
  addToGrid, announce, attentionMap, cancelJob, dialog, discardJob, escalatedFrom, executePlan, jobData, liveSummary,
  mergeJob, openDiff, openSession, projectList, resumeJob, syncJobBase, threads,
} from './store';
import type { AttentionKind, Thread, Tone } from './types';
import { Dot, Elapsed, Icon } from './ui';
import { threadMetaMap } from './workspaces';

const COLS: { kind: AttentionKind; title: string; tone: Tone; empty: string }[] = [
  { kind: 'running', title: ATTENTION_LABEL.running, tone: 'run', empty: t('boards.board.emptyRunning') },
  { kind: 'needs_attention', title: ATTENTION_LABEL.needs_attention, tone: 'warn', empty: t('boards.board.emptyNeedsAttention') },
  { kind: 'ready_merge', title: ATTENTION_LABEL.ready_merge, tone: 'ok', empty: t('boards.board.emptyReadyMerge') },
  { kind: 'idle', title: t('boards.board.recentDone'), tone: 'muted', empty: t('boards.board.emptyIdle') },
];

function IconAction(p: { label: string; danger?: boolean; disabled?: boolean; onClick: () => void; children: ComponentChildren }) {
  return (
    <button type="button" class={`icon-btn${p.danger ? ' danger' : ''}`} title={p.label} aria-label={p.label} disabled={p.disabled} onClick={p.onClick}>
      {p.children}
    </button>
  );
}

function BoardCard({ thread, kind }: { thread: Thread; kind: AttentionKind }) {
  const last = liveSummary(thread.last);
  const st = statusOf(last, !!escalatedFrom.value[last.id]);
  const proj = baseName(thread.last.repoPath);
  const interrupted = last.status === 'failed' && /^interrupted/.test(last.reason || '');
  const costAll = thread.jobs.reduce((a, s) => a + (liveSummary(s).estimatedCostUsd || 0), 0);
  const worker = last.decision?.worker ? workerShort(last.decision.worker) : null;
  const failure = last.status === 'failed' && last.reason ? serverText(last.reason) : null;
  const hasStep = kind === 'ready_merge' || kind === 'running' || last.status === 'planned' || interrupted;
  const partial = last.partial ? serverText(last.partial) : null;
  // A failed action stays on the card instead of vanishing.
  const [err, setErr] = useState('');
  const [busy, setBusy] = useState(false);
  const syncing = !!jobData.value[last.id]?.j?.syncing;
  const attempt = async (f: () => Promise<unknown>) => {
    setErr('');
    setBusy(true);
    try { await f(); } catch (e) { setErr((e as Error).message); } finally { setBusy(false); }
  };

  const askMerge = () => {
    dialog.value = {
      text: t('boards.board.mergeQuestion', { branch: last.integrationBranch ?? t('boards.board.integrationBranch'), project: proj }),
      okLabel: t('boards.board.mergeOk'),
      onOk: async () => {
        const res = await mergeJob(last.id);
        const merged = mergeText(res);
        announce(merged.text);
        setErr(merged.ok ? '' : merged.text);
      },
    };
  };

  const askDiscard = () => {
    dialog.value = {
      text: t('boards.board.discardQuestion'),
      okLabel: t('boards.board.discardOk'),
      danger: true,
      onOk: () => attempt(() => discardJob(last.id)),
    };
  };

  return (
    <article class="card board-card">
      <div class="card-top">
        <span class="board-proj" title={proj}>{proj}</span>
        <span class={`state t-${st.tone}`}>
          <Dot tone={st.tone} /> {st.text}
          {!last.isTerminal && <> · <Elapsed since={last.createdAt} /></>}
        </span>
      </div>
      <button type="button" class="board-prompt" title={thread.jobs[0].prompt} onClick={() => openSession(thread.rootId)}>
        {clip(thread.jobs[0].prompt, 120)}
      </button>
      <div class="card-meta">
        {[worker, thread.jobs.length > 1 ? tn('boards.board.turns', thread.jobs.length) : null, costAll > 0 ? usd4(costAll) : null, last.isTerminal && last.durationMs > 0 ? dur(last.durationMs) : null, whenShort(last.createdAt)].filter(Boolean).join(' · ')}
      </div>
      {failure && (
        <>
          {!st.text.includes(failure.text) && <div class="card-meta t-bad">{clip(failure.text, 90)}</div>}
          {failure.next && <div class="card-meta">{failure.next}</div>}
        </>
      )}
      {partial && (
        <>
          <div class="card-meta t-warn">{t('boards.board.missing', { text: clip(partial.text, 80) })}</div>
          {partial.next && partial.next !== failure?.next && <div class="card-meta">{partial.next}</div>}
        </>
      )}
      {err && <div class="card-meta t-bad" role="alert">{clip(err, 160)}</div>}
      {/* The step that moves the session forward has a name; the side actions are icons on the right. */}
      <div class={`board-actions${hasStep ? '' : ' bare'}`}>
        {kind === 'ready_merge' && (
          <>
            <button type="button" class="btn btn-green btn-sm" onClick={askMerge}>{t('boards.board.merge')}</button>
            <button type="button" class="btn btn-quiet btn-sm" onClick={() => openDiff(thread.rootId, last.id)}>{t('boards.board.diff')}</button>
          </>
        )}
        {last.status === 'planned' && (
          <button type="button" class="btn btn-green btn-sm" disabled={busy} onClick={() => attempt(() => executePlan(last.id))}>{t('boards.board.executePlan')}</button>
        )}
        {kind === 'running' && (
          <button type="button" class="btn btn-danger btn-sm" disabled={busy} onClick={() => attempt(() => cancelJob(last.id))}>{t('boards.board.cancel')}</button>
        )}
        {interrupted && (
          <button type="button" class="btn btn-green btn-sm" disabled={busy} onClick={() => attempt(() => resumeJob(last.id))}>{t('boards.board.resume')}</button>
        )}
        <span class="grow" />
        {kind === 'ready_merge' && (
          <>
            <IconAction label={syncing ? t('boards.board.syncing') : t('boards.board.sync')} disabled={busy || syncing}
              onClick={() => attempt(async () => {
                const res = await syncJobBase(last.id);
                if (res.status !== 'ok') throw new Error(res.reason || t('boards.board.syncFailed'));
                announce(res.reason || t('boards.board.synced'));
              })}>
              {syncing ? <SpinIcon size={15} /> : <Icon name="refresh" size={15} />}
            </IconAction>
            <IconAction label={t('boards.board.discard')} danger onClick={askDiscard}><Icon name="trash" size={15} /></IconAction>
          </>
        )}
        <IconAction label={t('boards.board.addToGrid')} onClick={() => addToGrid(thread.rootId)}><Icon name="split" size={15} /></IconAction>
      </div>
    </article>
  );
}

export function Board() {
  const [query, setQuery] = useState('');
  const [projFilter, setProjFilter] = useState('');
  const att = attentionMap.value;
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);

  const filtered = threads.value.filter((thread) => {
    if (threadMetaMap.value[thread.rootId]?.archived) return false;
    if (projFilter && norm(thread.last.repoPath) !== projFilter) return false;
    if (!words.length) return true;
    const hay = `${thread.jobs.map((j) => j.prompt).join(' ')} ${baseName(thread.last.repoPath)}`.toLowerCase();
    return words.every((w) => hay.includes(w));
  });

  return (
    <section class="board" aria-label={t('boards.board.title')}>
      <div class="board-inner">
        <div class="board-head">
          <h1>{t('boards.board.title')}</h1>
          <div class="board-filters">
            <div class="search-box">
              <Icon name="search" size={14} />
              <input class="field" value={query} placeholder={t('boards.board.filterPlaceholder')} aria-label={t('boards.board.filterAria')}
                onInput={(e) => setQuery(e.currentTarget.value)} />
            </div>
            <select class="field" aria-label={t('boards.board.projectFilterAria')} value={projFilter}
              onChange={(e) => setProjFilter(e.currentTarget.value)}>
              <option value="">{t('boards.board.allProjects')}</option>
              {projectList.value.map((p) => <option key={p.path} value={norm(p.path)}>{p.name}</option>)}
            </select>
          </div>
        </div>
        <div class="board-cols">
          {COLS.map((col) => {
            const list = filtered.filter((thread) => att[thread.rootId] === col.kind);
            const shown = col.kind === 'idle' ? list.slice(0, 20) : list;
            return (
              <section key={col.kind} class="board-col" aria-label={col.title}>
                <header class="board-col-head">
                  <Dot tone={col.tone} />
                  <h2>{col.title}</h2>
                  <span class="count">{list.length}</span>
                </header>
                <div class="board-col-body">
                  {shown.length === 0
                    ? <p class="side-empty">{col.empty}</p>
                    : shown.map((thread) => <BoardCard key={thread.rootId} thread={thread} kind={col.kind} />)}
                </div>
              </section>
            );
          })}
        </div>
      </div>
    </section>
  );
}
