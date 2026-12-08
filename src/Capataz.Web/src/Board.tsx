import { useState } from 'preact/hooks';
import { mergeText, statusOf } from './derive';
import { baseName, clip, dur, norm, plural, usd4, whenShort, workerShort } from './fmt';
import {
  addToGrid, announce, attentionMap, cancelJob, dialog, diffRequest, discardJob, escalatedFrom, liveSummary,
  mergeJob, openSession, projectList, resumeJob, threads,
} from './store';
import type { AttentionKind, Thread, Tone } from './types';
import { Dot, Elapsed, Icon } from './ui';

const COLS: { kind: AttentionKind; title: string; tone: Tone; empty: string }[] = [
  { kind: 'running', title: 'Rodando', tone: 'run', empty: 'Nenhuma execução em andamento.' },
  { kind: 'needs_attention', title: 'Precisa de você', tone: 'warn', empty: 'Nenhuma pendência ou falha.' },
  { kind: 'ready_merge', title: 'Pronto p/ merge', tone: 'ok', empty: 'Nenhuma branch aguardando merge.' },
  { kind: 'idle', title: 'Concluídas recentes', tone: 'muted', empty: 'Nenhuma sessão concluída.' },
];

function BoardCard({ t, kind }: { t: Thread; kind: AttentionKind }) {
  const last = liveSummary(t.last);
  const st = statusOf(last, !!escalatedFrom.value[last.id]);
  const proj = baseName(t.last.repoPath);
  const interrupted = last.status === 'failed' && /^interrupted/.test(last.reason || '');
  const costAll = t.jobs.reduce((a, s) => a + (liveSummary(s).estimatedCostUsd || 0), 0);
  const worker = last.decision?.worker ? workerShort(last.decision.worker) : null;

  const askMerge = () => {
    dialog.value = {
      text: `Juntar ${last.integrationBranch ?? 'a branch de integração'} na branch atual de ${proj} com git merge --no-ff?`,
      okLabel: 'Fazer merge',
      onOk: async () => {
        const res = await mergeJob(last.id);
        announce(mergeText(res).text);
      },
    };
  };

  const askDiscard = () => {
    dialog.value = {
      text: 'Apagar as branches deste pedido? Isso não mexe na sua branch.',
      okLabel: 'Apagar',
      danger: true,
      onOk: () => discardJob(last.id).catch(() => {}),
    };
  };

  return (
    <article class={`card board-card b-${st.tone}`}>
      <div class="card-top">
        <span class="chip">{proj}</span>
        <span class={`state t-${st.tone}`}>
          <Dot tone={st.tone} /> {st.text}
          {!last.isTerminal && <> · <Elapsed since={last.createdAt} /></>}
        </span>
      </div>
      <button type="button" class="board-prompt" title={t.jobs[0].prompt} onClick={() => openSession(t.rootId)}>
        {clip(t.jobs[0].prompt, 120)}
      </button>
      <div class="card-meta mono">
        {[worker, t.jobs.length > 1 ? plural(t.jobs.length, 'turno', 'turnos') : null, costAll > 0 ? usd4(costAll) : null, last.isTerminal && last.durationMs > 0 ? dur(last.durationMs) : null, whenShort(last.createdAt)].filter(Boolean).join(' · ')}
      </div>
      {last.reason && last.status === 'failed' && (
        <div class="card-meta t-bad">{clip(last.reason, 90)}</div>
      )}
      {last.partial && (
        <div class="card-meta t-warn">Falta: {clip(last.partial, 80)}</div>
      )}
      <div class="row-btns">
        <button type="button" class="btn btn-sm" onClick={() => openSession(t.rootId)}>Abrir</button>
        <button type="button" class="btn btn-sm" onClick={() => addToGrid(t.rootId)}>+ Grid</button>
        {kind === 'ready_merge' && (
          <>
            <button type="button" class="btn btn-sm" onClick={() => { openSession(t.rootId); diffRequest.value = { key: t.rootId, id: last.id }; }}>Diff</button>
            <button type="button" class="btn btn-green btn-sm" onClick={askMerge}>Merge</button>
            <button type="button" class="btn btn-sm" onClick={askDiscard}>Descartar</button>
          </>
        )}
        {kind === 'running' && (
          <button type="button" class="btn btn-danger btn-sm" onClick={() => cancelJob(last.id).catch(() => {})}>Cancelar</button>
        )}
        {interrupted && (
          <button type="button" class="btn btn-green btn-sm" onClick={() => resumeJob(last.id).catch(() => {})}>Retomar</button>
        )}
      </div>
    </article>
  );
}

export function Board() {
  const [query, setQuery] = useState('');
  const [projFilter, setProjFilter] = useState('');
  const att = attentionMap.value;
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);

  const filtered = threads.value.filter((t) => {
    if (projFilter && norm(t.last.repoPath) !== projFilter) return false;
    if (!words.length) return true;
    const hay = `${t.jobs.map((j) => j.prompt).join(' ')} ${baseName(t.last.repoPath)}`.toLowerCase();
    return words.every((w) => hay.includes(w));
  });

  return (
    <main class="board" aria-label="Quadro de sessões">
      <div class="board-inner">
        <div class="board-head">
          <h1>Quadro de sessões</h1>
          <div class="board-filters">
            <div class="search-box">
              <Icon name="search" size={14} />
              <input class="field" value={query} placeholder="Filtrar sessões…" aria-label="Filtrar sessões no quadro"
                onInput={(e) => setQuery(e.currentTarget.value)} />
            </div>
            <select class="field" aria-label="Filtrar por projeto" value={projFilter}
              onChange={(e) => setProjFilter(e.currentTarget.value)}>
              <option value="">Todos os projetos</option>
              {projectList.value.map((p) => <option key={p.path} value={norm(p.path)}>{p.name}</option>)}
            </select>
          </div>
        </div>
        <div class="board-cols">
          {COLS.map((col) => {
            const list = filtered.filter((t) => att[t.rootId] === col.kind);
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
                    : shown.map((t) => <BoardCard key={t.rootId} t={t} kind={col.kind} />)}
                </div>
              </section>
            );
          })}
        </div>
      </div>
    </main>
  );
}
