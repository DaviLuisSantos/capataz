import { useEffect, useRef, useState } from 'preact/hooks';
import { clip, dur, plural, tokensLabel, upstreamLabel, usd4, workerShort } from './fmt';
import {
  CMDS, activeProject, checkRemote, drafts, isDraft, jobData, liveSummary, openPicker, projectInfo, projectList, workers,
  type QueuedPrompt,
} from './store';
import type { JobState, ModeChoice, PlanChoice, RemoteBehind, Thread, WorkerChoice } from './types';
import { Icon } from './ui';

interface Props {
  k: string;
  thread: Thread | null;
  value: string;
  onValue: (v: string) => void;
  onSubmit: () => void;
  sending: boolean;
  live: boolean;
  mode: ModeChoice;
  onMode: (m: ModeChoice) => void;
  plan: PlanChoice;
  onPlan: (p: PlanChoice) => void;
  worker: WorkerChoice;
  onWorker: (w: WorkerChoice) => void;
  queued?: QueuedPrompt | null;
  onEditQueued?: () => void;
  onClearQueued?: () => void;
  onPickProject: (path: string) => void;
  autoFocus?: boolean;
}

/** The slash-command menu opens while the text is "/word" and Enter runs the highlighted command. */
export function Composer({
  k, thread, value, onValue, onSubmit, sending, live, mode, onMode, plan, onPlan, worker, onWorker,
  queued, onEditQueued, onClearQueued, onPickProject,
}: Props) {
  const ta = useRef<HTMLTextAreaElement>(null);
  const [idx, setIdx] = useState(0);
  const [slashOff, setSlashOff] = useState(false);

  const m = /^\/([^\s]*)$/.exec(value);
  const items = m && !slashOff ? CMDS.filter((c) => c.name.startsWith(m[1].toLowerCase())) : [];
  const open = items.length > 0;
  const cur = Math.min(idx, Math.max(0, items.length - 1));

  useEffect(() => {
    const n = ta.current;
    if (!n) return;
    n.style.height = 'auto';
    n.style.height = Math.min(n.scrollHeight, 200) + 'px';
  }, [value]);

  useEffect(() => { if (!thread) ta.current?.focus(); }, [k]);

  const pick = (i: number, run: boolean) => {
    const c = items[i];
    if (!c) return;
    setSlashOff(false);
    if ('arg' in c && c.arg || !run) { onValue('/' + c.name + ('arg' in c && c.arg ? ' ' : '')); ta.current?.focus(); return; }
    onValue('/' + c.name);
    setTimeout(onSubmit, 0);
  };

  const onKey = (e: KeyboardEvent) => {
    if (open) {
      if (e.key === 'ArrowDown') { e.preventDefault(); setIdx((cur + 1) % items.length); return; }
      if (e.key === 'ArrowUp') { e.preventDefault(); setIdx((cur + items.length - 1) % items.length); return; }
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); setSlashOff(true); return; }
      if (e.key === 'Tab') { e.preventDefault(); pick(cur, false); return; }
      if (e.key === 'Enter' && !e.shiftKey && !e.isComposing && value.trim().toLowerCase() !== '/' + items[cur].name) {
        e.preventDefault(); pick(cur, true); return;
      }
    }
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); onSubmit(); }
  };

  const draft = isDraft(k) ? drafts.value[k] : null;
  const projectPath = thread ? thread.last.repoPath : draft?.projectPath ?? activeProject.value;
  const info = projectInfo(projectPath);

  // Checked when the folder is chosen and when the text gets focus; sending never waits for it.
  const [remote, setRemote] = useState<{ path: string; behind: RemoteBehind | null } | null>(null);
  const askRemote = () => {
    const path = projectPath;
    if (path) checkRemote(path).then((behind) => setRemote({ path, behind }));
  };
  useEffect(askRemote, [projectPath]);
  // An answer for a folder that is no longer selected is ignored.
  const behind = remote && remote.path === projectPath ? remote.behind : null;

  let placeholder = 'Diga o que você quer que seja feito. Enter envia, / mostra os comandos';
  if (live) placeholder = 'Pedido rodando: escreva a próxima mensagem para enfileirar ao terminar, ou /cancelar';
  else if (thread && liveSummary(thread.last).status === 'planned') placeholder = 'Plano pronto: clique em "Executar plano", use /executar ou escreva aqui para ajustar o plano';
  else if (thread) placeholder = 'Continue esta sessão: peça o próximo ajuste. Enter envia, / mostra os comandos';

  const workerList = workers.value;
  const workerOpts: [WorkerChoice, string][] = [
    ['auto', 'executor: auto'],
    ...workerList.map((w): [WorkerChoice, string] => [
      w.name,
      `${workerShort(w.name)}${w.billing === 'money' ? ' ($)' : ''}${w.healthy === false ? ' (indisponível)' : ''}`,
    ]),
  ];
  if (worker !== 'auto' && !workerList.some((w) => w.name === worker)) {
    workerOpts.push([worker, workerShort(worker)]);
  }
  const activeWorkerInfo = worker === 'auto' ? null : workerList.find((w) => w.name === worker);
  const workerTitle = activeWorkerInfo ? `${activeWorkerInfo.description} (${activeWorkerInfo.billing === 'money' ? 'pago por uso' : 'assinatura'})`
    : 'O Capataz escolhe o executor';
  const willQueue = live && !!value.trim() && !value.trim().startsWith('/');

  return (
    <div class="composer-wrap">
      {open && (
        <div class="slash" role="listbox" aria-label="Comandos">
          {items.map((c, i) => (
            <div key={c.name} role="option" aria-selected={i === cur} class={`slash-item${i === cur ? ' sel' : ''}`}
              onMouseDown={(e) => { e.preventDefault(); pick(i, true); }}>
              <span class="slash-name">/{c.name}</span><span class="slash-desc">{c.desc}</span>
            </div>
          ))}
        </div>
      )}
      {behind && (
        <div class="warn-band" role="status">
          O repositório está atrás de {upstreamLabel(behind)}. Atualize com git pull antes de enviar, se o pedido depender disso.
        </div>
      )}
      {queued && (
        <div class="queue-band" role="status">
          <Icon name="clock" size={13} />
          <span class="queue-text">Na fila para enviar ao terminar: <b>{clip(queued.text, 80)}</b></span>
          {onEditQueued && <button type="button" class="link-btn" onClick={onEditQueued}>Editar</button>}
          {onClearQueued && <button type="button" class="link-btn t-bad" onClick={onClearQueued}>Cancelar</button>}
        </div>
      )}
      <div class="composer">
        <label class="sr-only" for={`ta-${k}`}>Pedido</label>
        <textarea id={`ta-${k}`} ref={ta} rows={1} value={value} placeholder={placeholder} spellcheck={false}
          aria-expanded={open} onKeyDown={onKey} onFocus={askRemote}
          onInput={(e) => { setSlashOff(false); setIdx(0); onValue(e.currentTarget.value); }} />
        <div class="composer-row">
          {thread ? (
            <span class="pill" title={projectPath ?? ''}><Icon name="folder" size={13} /> {info?.name ?? projectPath?.split(/[\\/]/).pop()}</span>
          ) : (
            <select class="pill select" aria-label="Projeto desta sessão" value={projectPath ?? ''}
              onChange={(e) => {
                if (e.currentTarget.value === '__add') {
                  e.currentTarget.value = projectPath ?? '';
                  openPicker(onPickProject);
                } else onPickProject(e.currentTarget.value);
              }}>
              {!projectPath && <option value="">Escolher projeto…</option>}
              {projectList.value.map((p) => <option key={p.path} value={p.path}>{p.name}</option>)}
              <option value="__add">+ Adicionar pasta…</option>
            </select>
          )}
          <Choice label="Modo do pedido" value={mode} onChange={onMode}
            title={mode === 'read' ? 'Só responde, sem alterar arquivos' : mode === 'change' ? 'O pedido altera arquivos' : 'O Capataz decide se o pedido só lê ou altera'}
            options={[['auto', 'modo: auto'], ['read', 'só leitura'], ['change', 'alterar']]} />
          <Choice<PlanChoice> label="Plano" value={mode === 'read' ? 'auto' : plan} onChange={onPlan} disabled={mode === 'read'}
            title={mode === 'read' ? 'Leitura não usa essa escolha' : plan === 'plan-only' ? 'O Claude monta um plano e aguarda sua aprovação antes de executar' : plan === 'plan' ? 'O Claude monta um plano e já executa em seguida' : plan === 'direct' ? 'Execução direta, sem plano (mais barato)' : 'O Capataz decide se há plano'}
            options={[['auto', 'plano: auto'], ['plan-only', 'só planejar'], ['plan', 'planejar e executar'], ['direct', 'sem plano']]} />
          <Choice<WorkerChoice> label="Executor" value={worker} onChange={onWorker}
            title={workerTitle}
            options={workerOpts} />
          {mode !== 'read' && info && !info.testCommand && info.isRepo && <span class="pill warn" title="Sem comando de teste: o pedido termina sem verificação">sem testes</span>}
          {info && !info.isRepo && <span class="pill bad">não é um repositório git</span>}
          <span class="grow" />
          <button type="button" class={`send${willQueue ? ' queue' : ''}`}
            title={willQueue ? 'Enfileirar mensagem para enviar ao terminar' : 'Enviar'}
            aria-label={willQueue ? 'Enfileirar mensagem' : 'Enviar'}
            disabled={sending || !value.trim()} onClick={onSubmit}>
            <Icon name={willQueue ? 'clock' : 'send'} size={16} />
          </button>
        </div>
      </div>
      <Metrics thread={thread} />
    </div>
  );
}

/** A pill-shaped selector; highlighted when the choice is not "auto". */
function Choice<T extends string>({ label, title, value, options, onChange, disabled }: {
  label: string; title: string; value: T; options: [T, string][]; onChange: (v: T) => void; disabled?: boolean;
}) {
  return (
    <select class={`pill select${value !== 'auto' ? ' on' : ''}`} aria-label={label} title={title} value={value} disabled={disabled}
      onChange={(e) => onChange(e.currentTarget.value as T)}>
      {options.map(([v, text]) => <option key={v} value={v}>{text}</option>)}
    </select>
  );
}

function Metrics({ thread }: { thread: Thread | null }) {
  if (!thread) return <div class="metrics mono">Enter envia · Shift+Enter quebra a linha · / comandos · Ctrl+K busca · Alt+N nova</div>;
  const j: JobState | null = jobData.value[liveSummary(thread.last).id]?.j ?? null;
  if (!j) return null;
  const all = thread.jobs.map((s) => jobData.value[s.id]?.j).filter((x): x is JobState => !!x);
  const cost = all.reduce((a, x) => a + x.estimatedCostUsd, 0);
  const tokens = all.reduce((a, x) => a + (x.tokens?.totalTokens || 0), 0);
  const parts = [plural(thread.jobs.length, 'pedido', 'pedidos'), usd4(cost)];
  if (tokens > 0) parts.push(tokensLabel(tokens));
  parts.push(dur(all.reduce((a, x) => a + x.durationMs, 0)));
  return <div class="metrics mono">{parts.join(' · ')}</div>;
}
