import { useState } from 'preact/hooks';
import { mergeText, statusOf } from './derive';
import { baseName, clip, dur, norm, plural, usd4, whenShort, workerShort } from './fmt';
import { ATTENTION_LABEL } from './labels';
import { serverText } from './serverText';
import {
  addToGrid, announce, attentionMap, cancelJob, dialog, discardJob, escalatedFrom, executePlan, jobData, liveSummary,
  mergeJob, openDiff, openSession, projectList, resumeJob, syncJobBase, threads,
} from './store';
import type { AttentionKind, Thread, Tone } from './types';
import { Dot, Elapsed, Icon } from './ui';
import { threadMetaMap } from './workspaces';

const COLS: { kind: AttentionKind; title: string; tone: Tone; empty: string }[] = [
  { kind: 'running', title: ATTENTION_LABEL.running, tone: 'run', empty: 'Nenhuma execução em andamento.' },
  { kind: 'needs_attention', title: ATTENTION_LABEL.needs_attention, tone: 'warn', empty: 'Nenhuma pendência ou falha.' },
  { kind: 'ready_merge', title: ATTENTION_LABEL.ready_merge, tone: 'ok', empty: 'Nenhuma branch aguardando merge.' },
  { kind: 'idle', title: 'Concluídas recentes', tone: 'muted', empty: 'Nenhuma sessão concluída.' },
];

function BoardCard({ t, kind }: { t: Thread; kind: AttentionKind }) {
  const last = liveSummary(t.last);
  const st = statusOf(last, !!escalatedFrom.value[last.id]);
  const proj = baseName(t.last.repoPath);
  const interrupted = last.status === 'failed' && /^interrupted/.test(last.reason || '');
  const costAll = t.jobs.reduce((a, s) => a + (liveSummary(s).estimatedCostUsd || 0), 0);
  const worker = last.decision?.worker ? workerShort(last.decision.worker) : null;
  const failure = last.status === 'failed' && last.reason ? serverText(last.reason) : null;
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
      text: `Juntar ${last.integrationBranch ?? 'a branch de integração'} na branch atual de ${proj} com git merge --no-ff?`,
      okLabel: 'Fazer merge',
      onOk: async () => {
        const res = await mergeJob(last.id);
        const t = mergeText(res);
        announce(t.text);
        setErr(t.ok ? '' : t.text);
      },
    };
  };

  const askDiscard = () => {
    dialog.value = {
      text: 'Apagar as branches deste pedido? Isso não mexe na sua branch.',
      okLabel: 'Apagar',
      danger: true,
      onOk: () => attempt(() => discardJob(last.id)),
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
      {failure && (
        <>
          <div class="card-meta t-bad">{clip(failure.text, 90)}</div>
          {failure.next && <div class="card-meta">{failure.next}</div>}
        </>
      )}
      {partial && (
        <>
          <div class="card-meta t-warn">Falta: {clip(partial.text, 80)}</div>
          {partial.next && partial.next !== failure?.next && <div class="card-meta">{partial.next}</div>}
        </>
      )}
      {err && <div class="card-meta t-bad" role="alert">{clip(err, 160)}</div>}
      <div class="row-btns">
        <button type="button" class="btn btn-sm" onClick={() => openSession(t.rootId)}>Abrir</button>
        <button type="button" class="btn btn-sm" onClick={() => addToGrid(t.rootId)}>+ Grid</button>
        {kind === 'ready_merge' && (
          <>
            <button type="button" class="btn btn-sm" onClick={() => openDiff(t.rootId, last.id)}>Diff</button>
            <button type="button" class="btn btn-sm" disabled={busy || syncing}
              onClick={() => attempt(async () => {
                const res = await syncJobBase(last.id);
                if (res.status !== 'ok') throw new Error(res.reason || 'Não consegui atualizar a base.');
                announce(res.reason || 'Base atualizada.');
              })}>
              {syncing ? 'Sincronizando…' : 'Sincronizar'}
            </button>
            <button type="button" class="btn btn-green btn-sm" onClick={askMerge}>Merge</button>
            <button type="button" class="btn btn-sm" onClick={askDiscard}>Descartar</button>
          </>
        )}
        {last.status === 'planned' && (
          <button type="button" class="btn btn-green btn-sm" disabled={busy} onClick={() => attempt(() => executePlan(last.id))}>Executar plano</button>
        )}
        {kind === 'running' && (
          <button type="button" class="btn btn-danger btn-sm" disabled={busy} onClick={() => attempt(() => cancelJob(last.id))}>Cancelar</button>
        )}
        {interrupted && (
          <button type="button" class="btn btn-green btn-sm" disabled={busy} onClick={() => attempt(() => resumeJob(last.id))}>Retomar</button>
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
    if (threadMetaMap.value[t.rootId]?.archived) return false;
    if (projFilter && norm(t.last.repoPath) !== projFilter) return false;
    if (!words.length) return true;
    const hay = `${t.jobs.map((j) => j.prompt).join(' ')} ${baseName(t.last.repoPath)}`.toLowerCase();
    return words.every((w) => hay.includes(w));
  });

  return (
    <section class="board" aria-label="Quadro de sessões">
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
    </section>
  );
}
