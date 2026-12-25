// Development-only page (agentes.html): a made-up request played over time, to look at the drawings of the agents without a server.
import { batch, signal } from '@preact/signals';
import { render } from 'preact';
import { useEffect, useState } from 'preact/hooks';
import '@fontsource/barlow-condensed/latin-600.css';
import '@fontsource/ibm-plex-sans/latin-400.css';
import '@fontsource/ibm-plex-sans/latin-500.css';
import '@fontsource/ibm-plex-sans/latin-600.css';
import '@fontsource/ibm-plex-mono/latin-400.css';
import '@fontsource/ibm-plex-mono/latin-500.css';
import '@fontsource/inter/latin-400.css';
import '@fontsource/inter/latin-500.css';
import '@fontsource/inter/latin-600.css';
import '@fontsource/jetbrains-mono/latin-400.css';
import '@fontsource/jetbrains-mono/latin-500.css';
import '../styles.css';
import { summaryOf } from '../derive';
import { LANGS, lang, setLang } from '../i18n';
import { JobBlock } from '../Job';
import { BigOrbit } from '../panel/team/BigOrbit';
import { TeamTab } from '../panel/TeamTab';
import { openPanel } from '../panel';
import * as store from '../store';
import { PRESETS } from '../theme';
import type { JobEvent, JobState, RouteResolution, ScoutFinished, SubtaskState, ToolCall, ToolCallKind } from '../types';
import { setBigOrbit } from '../visualizer/state';

// Nothing here may reach the server: requests fail in place and no stream is opened.
window.fetch = () => Promise.reject(new Error('Página de desenvolvimento: sem servidor.'));
window.EventSource = undefined as unknown as typeof EventSource;

/** The time of the script goes from 0 to END; each unit stands for SCALE seconds of the request. */
const END = 30;
const DONE = 26.4;
const SCALE = 8;
const TICK_MS = 250;
const TIME_KEY = 'capataz.dev.agentes.t';

const MOMENTS: { label: string; t: number }[] = [
  { label: 'explorando', t: 2.5 },
  { label: 'partes em paralelo', t: 8.6 },
  { label: 'troca por cota', t: 10.6 },
  { label: 'pronto', t: 27 },
];

type Act = [at: number, kind: ToolCallKind, target: string];

interface Model { worker: string; model: string }

const CLAUDE: Model = { worker: 'claude', model: 'sonnet-5.6' };
const DEEPSEEK: Model = { worker: 'deepseek', model: 'v4-pro' };
const CODEX: Model = { worker: 'codex', model: 'gpt-5.3-codex' };
const GEMINI: Model = { worker: 'gemini', model: 'gemini-3.8-flash' };

interface Part {
  id: string;
  title: string;
  who: Model;
  start: number;
  end: number;
  acts: Act[];
  /** The quota of `who` ends at `out`, and `to` goes on with its work from `at`. */
  swap?: { out: number; at: number; to: Model };
}

/** The plan is asked for once the explorers are back, as the server does. */
const ASKED = 4.2;
const PLANNED = 6.2;

const EXPLORERS = [
  { id: 'explorer', worker: 'gemini', focus: 'change', start: 1.3, end: 3.3, files: 4 },
  { id: 'explorer-2', worker: 'deepseek', focus: 'usage', start: 1.6, end: 4.2, files: 7 },
  { id: 'explorer-3', worker: 'gemini', focus: 'tests', start: 1.9, end: 3.8, files: 3 },
];

const PARTS: Part[] = [
  {
    id: 'T1', title: 'Gerar o CSV no servidor', who: CLAUDE, start: 6.4, end: 13,
    acts: [[6.4, 'read', 'src/UsageReport.cs'], [8.6, 'edit', 'src/CsvExport.cs']],
  },
  {
    id: 'T2', title: 'Botão Exportar na tela de uso', who: DEEPSEEK, start: 6.8, end: 11.4,
    acts: [[6.8, 'read', 'web/Stats.tsx'], [8, 'edit', 'web/Stats.tsx'], [10.2, 'command', 'npm test']],
  },
  {
    id: 'T3', title: 'Textos em português e inglês', who: CODEX, start: 7.2, end: 17.6,
    swap: { out: 9.2, at: 10, to: GEMINI },
    acts: [[7.2, 'read', 'i18n/pt/shell.ts'], [12.6, 'edit', 'i18n/en/shell.ts'], [15.4, 'edit', 'i18n/pt/shell.ts']],
  },
];

const MORE_TITLES = [
  'Filtro por período', 'Testes da exportação', 'Documentar a rota de exportação', 'Exportar pela CLI',
  'Nome do arquivo com a data', 'Aviso quando não há dados', 'Atalho no teclado',
];

const TEN: Part[] = [
  ...PARTS,
  ...MORE_TITLES.map((title, i): Part => {
    const start = 7.4 + i * 0.5;
    return {
      id: `T${i + 4}`, title, who: [CLAUDE, DEEPSEEK, CODEX, GEMINI][i % 4], start,
      end: Math.min(17.4, start + 4 + (i % 3) * 2), acts: [[start, 'read', 'src/UsageReport.cs']],
    };
  }),
];

interface Scene {
  id: string;
  parts: Part[];
}

const SCENES: Scene[] = [
  { id: 'demo-wide', parts: PARTS },
  { id: 'demo-narrow', parts: PARTS },
  { id: 'demo-ten', parts: TEN },
  { id: 'demo-team', parts: PARTS },
];

interface Moment { at: number; type: string; subtaskId: string | null; payload: Record<string, unknown> }

/** The request of a scene as it is at `t`. `base` is the wall clock of its start, so running times are right. */
function snapshot({ id, parts }: Scene, t: number, base: number): store.JobData {
  const iso = (at: number) => new Date(base + at * SCALE * 1000).toISOString();
  const ms = (from: number, to: number) => Math.round((to - from) * SCALE * 1000);
  const done = t >= DONE;
  const planned = t >= PLANNED;

  const moments: Moment[] = [];
  const add = (at: number, type: string, payload: Record<string, unknown> = {}, subtaskId: string | null = null) => {
    if (at <= t) moments.push({ at, type, payload, subtaskId });
  };

  add(0, 'job.created');
  const scouts: ScoutFinished[] = [];
  for (const e of EXPLORERS) {
    add(e.start, 'scout.started', { subtaskId: e.id, worker: e.worker, focusKey: e.focus });
    const finished: ScoutFinished = {
      subtaskId: e.id, worker: e.worker, ok: true, files: e.files, costUsd: 0.002, durationMs: ms(e.start, e.end),
    };
    add(e.end, 'scout.finished', { ...finished });
    if (e.end <= t) scouts.push(finished);
  }
  add(ASKED, 'plan.requested', { attempt: 1, lead: 'claude' });
  add(PLANNED, 'plan.created');

  const route = (w: Model, reason: string, planned: Model = w): RouteResolution => ({
    role: 'worker', plannedWorker: planned.worker, plannedModel: planned.model, worker: w.worker, model: w.model, reason,
  });
  const routes: JobState['routes'] = [];
  if (t >= ASKED) {
    routes.push({ target: 'lead', route: { ...route({ worker: 'claude', model: 'opus-5.6' }, 'planned'), role: 'lead' } });
  }

  const calls: Record<string, ToolCall[]> = {};
  let seq = 0;
  const call = (key: string, at: number, kind: ToolCallKind, target: string, worker: string) => {
    if (at > t) return;
    const list = (calls[key] ??= []);
    const before = list[list.length - 1];
    if (before) before.state = 'ok';
    seq++;
    list.push({
      id: `${id}-c${seq}`, seq, taskId: `${id}-${key}`, subtaskId: key === 'lead' ? null : key, source: key === 'lead' ? 'lead' : 'worker',
      worker, kind, tool: kind, target, state: 'running', at: iso(at),
    });
  };
  call('lead', 4.3, 'read', 'src/UsageReport.cs', 'claude');

  const subtasks: SubtaskState[] = [];
  for (const p of parts) {
    if (!planned) break;
    const swap = p.swap;
    const swapped = !!swap && t >= swap.at;
    const out = !!swap && t >= swap.out && t < swap.at;
    const startedAt = swapped ? swap!.at : p.start;
    const status = t >= p.end ? 'succeeded' : t >= p.start ? 'running' : 'pending';

    if (t >= p.start) routes.push({ target: `subtask:${p.id}`, route: route(p.who, 'planned') });
    add(p.start, 'worker.started', { worker: p.who.worker, model: p.who.model }, p.id);
    if (swap) {
      add(swap.out, 'task.failed', { category: 'quota', reason: 'usage limit reached' }, p.id);
      add(swap.at, 'worker.started', { worker: swap.to.worker, model: swap.to.model }, p.id);
      if (swapped) routes.push({ target: `subtask:${p.id}`, route: route(swap.to, 'quota_swap', p.who) });
    }
    add(p.end, 'worker.finished', {}, p.id);
    add(p.end, 'task.completed', {}, p.id);
    for (const [at, kind, target] of p.acts) {
      call(p.id, at, kind, target, swap && at >= swap.at ? swap.to.worker : p.who.worker);
    }

    subtasks.push({
      id: p.id, title: p.title, worker: swapped ? swap!.to.worker : p.who.worker, dependsOn: [], status,
      files: [], durationMs: status === 'succeeded' ? ms(startedAt, p.end) : null,
      waiting: out ? { worker: p.who.worker, reason: 'usage limit reached', until: iso(swap!.out + 450) } : null,
      continuesFrom: swapped ? `${id}-${p.id}-partial` : null,
    });
  }

  add(18.2, 'job.verify.started', { command: 'dotnet test' });
  add(22, 'job.verify.finished', { passed: true });
  add(22.4, 'critic.started', { provider: CODEX.worker, model: CODEX.model });
  add(26, 'critic.finished', { approved: true });
  add(DONE, 'job.completed');

  const events: JobEvent[] = moments
    .sort((a, b) => a.at - b.at)
    .map((m, i) => ({ id: i + 1, type: m.type, at: iso(m.at), subtaskId: m.subtaskId, payload: m.payload }));

  const j: JobState = {
    id,
    status: done ? 'completed' : planned ? 'running' : 'planning',
    repoPath: 'D:\\Projetos\\loja',
    prompt: 'Coloca um botão para exportar o relatório de uso em CSV, com os textos em português e inglês.',
    estimatedCostUsd: 0.0482,
    durationMs: ms(0, Math.min(t, DONE)),
    createdAt: iso(0),
    isTerminal: done,
    testCommand: 'dotnet test',
    integrationBranch: done ? `capataz/${id}` : null,
    plan: planned
      ? { subtasks: parts.map((p) => ({ id: p.id, title: p.title, worker: p.who.worker, dependsOn: [] })) }
      : null,
    planAttempts: [{ provider: 'claude', model: 'opus-5.6' }],
    subtasks,
    scouts,
    routes,
    review: true,
    reviewResult: t >= 26
      ? { approved: true, summary: 'Aprovado.', findings: [], provider: CODEX.worker, durationMs: ms(22.4, 26) }
      : null,
    tokens: { inputTokens: 42_000, outputTokens: 6_100, totalTokens: 48_100 },
    costByRole: { lead: 0.011, workers: 0.0372, escalation: 0, repair: 0 },
    completedSubtasks: subtasks.filter((s) => s.status === 'succeeded').map((s) => s.id),
    lastTestOutput: [],
    lastEventId: events.length,
  };
  return { j, events, draft: '', calls, live: {}, raw: [], marks: [], history: 'ready' };
}

const readTime = (): number => {
  try {
    const v = Number(sessionStorage.getItem(TIME_KEY) ?? NaN);
    return v >= 0 && v <= END ? v : MOMENTS[1].t;
  } catch { return MOMENTS[1].t; }
};

const time = signal(readTime());

function seek(t: number): void {
  const next = Math.min(END, Math.max(0, t));
  const base = Date.now() - next * SCALE * 1000;
  const data = SCENES.map((s) => snapshot(s, next, base));
  batch(() => {
    time.value = next;
    store.jobData.value = Object.fromEntries(data.map((d) => [d.j!.id, d]));
    store.jobs.value = data.map((d) => summaryOf(d.j!));
  });
  // The language buttons reload the page: the moment on screen is kept.
  try { sessionStorage.setItem(TIME_KEY, String(next)); } catch { /* private mode */ }
}

store.jobsLoaded.value = true;
seek(time.peek());

const themes = PRESETS.map((p) => p.id);
const applyTheme = (id: (typeof themes)[number]) => store.setAppearance({ theme: id });

function Page() {
  const [playing, setPlaying] = useState(false);
  const [error, setError] = useState('');
  const t = time.value;

  useEffect(() => {
    if (!playing) return;
    const timer = setInterval(() => {
      seek(time.peek() + TICK_MS / 1000);
      if (time.peek() >= END) setPlaying(false);
    }, TICK_MS);
    return () => clearInterval(timer);
  }, [playing]);

  const play = () => {
    if (!playing && t >= END) seek(0);
    setPlaying(!playing);
  };

  const block = (id: string) => (
    <JobBlock k={id} sum={summaryOf(store.jobData.value[id].j!)} isLast
      onDiff={() => setError('O diff precisa do servidor.')} onError={setError}
      onRetryWithPlan={() => setError('Reenviar precisa do servidor.')}
      onAdjustPlan={() => setError('Ajustar o plano precisa do app.')}
      onEditPrompt={() => setError('Editar precisa do app.')} />
  );

  const conversation = (id: string, label: string, width: number) => (
    <section>
      <h2 class="mono" style={{ fontSize: '13px', margin: '32px 0 8px', color: 'var(--i3)' }}>{label}</h2>
      <div class="pane" style={{ width: `${width}px`, flex: 'none' }}>
        <div class="pane-inner">{block(id)}</div>
      </div>
    </section>
  );

  useEffect(() => openPanel('demo-team', { tab: 'team', jobId: 'demo-team' }), []);
  const teamSum = summaryOf(store.jobData.value['demo-team'].j!);
  const teamThread = { rootId: teamSum.id, jobs: [teamSum], last: teamSum };

  return (
    <div style={{ height: '100vh', overflow: 'auto', boxSizing: 'border-box', padding: '0 16px 64px' }}>
      <header style={{ position: 'sticky', top: 0, zIndex: 10, display: 'flex', gap: '8px', flexWrap: 'wrap', alignItems: 'center', padding: '10px 0', background: 'var(--g1)' }}>
        <button type="button" class="btn btn-sm" aria-pressed={playing} onClick={play}>{playing ? 'Pausar' : 'Tocar'}</button>
        <input type="range" min={0} max={END} step={0.1} value={t} aria-label="Instante do pedido"
          style={{ width: '240px' }} onInput={(e) => seek(Number(e.currentTarget.value))} />
        <span class="mono">{t.toFixed(1)}</span>
        {MOMENTS.map((m) => (
          <button key={m.label} type="button" class="btn btn-sm" onClick={() => { setPlaying(false); seek(m.t); }}>{m.label}</button>
        ))}
        <strong>Tema</strong>
        {themes.map((id) => (
          <button key={id} type="button" class="btn btn-sm" onClick={() => applyTheme(id)}>{id}</button>
        ))}
        <strong>Idioma</strong>
        {LANGS.map((l) => (
          <button key={l.id} type="button" class="btn btn-sm" aria-pressed={l.id === lang} onClick={() => setLang(l.id)}>{l.label}</button>
        ))}
        {error && <span class="msg-res t-bad" role="alert">{error}</span>}
      </header>
      <main>
        {conversation('demo-wide', 'conversa, 900 px', 900)}
        {conversation('demo-narrow', 'conversa, 420 px', 420)}
        {conversation('demo-ten', '10 partes, 900 px', 900)}
        <section>
          <h2 class="mono" style={{ fontSize: '13px', margin: '32px 0 8px', color: 'var(--i3)' }}>aba Equipe, 340 px (órbita ampliada sobre a conversa)</h2>
          <div style={{ display: 'flex', gap: '12px', alignItems: 'stretch', height: '720px' }}>
            <div class="pane" style={{ width: '900px', flex: 'none', position: 'relative', minHeight: '760px' }}>
              <div style={{ padding: '12px' }}>
                <button type="button" class="btn btn-sm" onClick={() => { openPanel('demo-team', { tab: 'team', jobId: 'demo-team' }); setBigOrbit('demo-team', true); }}>Ampliar órbita</button>
              </div>
              <BigOrbit k="demo-team" thread={teamThread} />
            </div>
            <div class="pane" style={{ width: '340px', flex: 'none' }}>
              <div style={{ overflowY: 'auto', minHeight: 0, padding: '12px' }}>
                <TeamTab k="demo-team" thread={teamThread} workspaceId={null} state={{ tab: 'team', jobId: 'demo-team' }} />
              </div>
            </div>
          </div>
        </section>
      </main>
    </div>
  );
}

render(<Page />, document.getElementById('app')!);
