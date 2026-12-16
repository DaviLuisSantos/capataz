import { useEffect, useRef, useState } from 'preact/hooks';
import { clip, dur, plural, tokensLabel, upstreamLabel, usd4, workerShort } from './fmt';
import {
  CMDS, activeProject, checkPending, checkRemote, drafts, ensureProject, isDraft, jobData, liveSummary, openPicker, projectInfo, projectList,
  openProjectCommands, workers, type QueuedPrompt,
} from './store';
import { filterChatCommands, parseInput } from './commands';
import { TURN_MODES, toTurnMode, type TurnMode } from './modes';
import { workspaces, threadMetaMap, openWorkspaceHub } from './workspaces';
import type { JobState, ModeChoice, PlanChoice, RemoteBehind, RequestOptions, Thread, WorkerChoice } from './types';
import { Icon, MenuPill, startPointerResize } from './ui';

const REMOTE_DEBOUNCE_MS = 30_000;

/** Common model names per worker, offered as shortcuts in the chat composer; any other name can be typed. */
const MODEL_SUGGESTIONS: Record<string, string[]> = {
  claude: ['haiku', 'sonnet', 'opus'],
  codex: ['gpt-6-luna', 'gpt-5.6-terra'],
  deepseek: ['deepseek-flash', 'deepseek-v4-pro'],
  gemini: ['gemini-4-hydrogen', 'gemini-4-carbon'],
};

interface Props {
  k: string;
  thread: Thread | null;
  value: string;
  onValue: (v: string) => void;
  onSubmit: (text?: string) => void;
  sending: boolean;
  live: boolean;
  /** Mode and plan the next Enter would send; the menu shows them as one choice. */
  mode: ModeChoice;
  plan: PlanChoice;
  onTurn: (t: TurnMode) => void;
  /** "Só conversar" is on for the session, not just for the command being typed. */
  locked: boolean;
  worker: WorkerChoice;
  onWorker: (w: WorkerChoice) => void;
  options?: RequestOptions;
  onOptions?: (patch: RequestOptions) => void;
  queued?: QueuedPrompt[];
  onEditQueued?: (index: number) => void;
  onClearQueued?: (index: number) => void;
  onPickProject: (path: string) => void;
  autoFocus?: boolean;
}

/** The slash-command menu opens while the text is "/word" and Enter runs the highlighted command. */
export function Composer({
  k, thread, value, onValue, onSubmit, sending, live, mode, plan, onTurn, locked, worker, onWorker,
  options = {}, onOptions,
  queued = [], onEditQueued, onClearQueued, onPickProject,
}: Props) {
  const ta = useRef<HTMLTextAreaElement>(null);
  const boxRef = useRef<HTMLDivElement>(null);
  const [idx, setIdx] = useState(0);
  const [slashOff, setSlashOff] = useState(false);
  const [moreOpen, setMoreOpen] = useState(false);
  const [manualH, setManualH] = useState<number | null>(null);
  const [customModel, setCustomModel] = useState(false);

  const draft = isDraft(k) ? drafts.value[k] : null;
  // Chat is decided by the thread, the workspace draft mode or an explicit option, consistently with Pane.
  const isChat = options.chat === true || thread?.last.chat === true || draft?.defaultMode === 'chat';
  const cmds = isChat ? filterChatCommands(CMDS) : [...CMDS];

  const m = /^\/([^\s]*)$/.exec(value);
  const items = m && !slashOff ? cmds.filter((c) => c.name.startsWith(m[1].toLowerCase())) : [];
  const open = items.length > 0;
  const cur = Math.min(idx, Math.max(0, items.length - 1));

  useEffect(() => {
    const n = ta.current;
    if (!n) return;
    if (manualH != null) { n.style.height = manualH + 'px'; return; }
    n.style.height = 'auto';
    n.style.height = Math.min(n.scrollHeight, Math.min(window.innerHeight * 0.38, 340)) + 'px';
  }, [value, manualH]);

  const onComposerResize = (e: PointerEvent) => {
    const cur = manualH ?? ta.current?.getBoundingClientRect().height ?? 60;
    startPointerResize(e, {
      axis: 'y', initial: cur, min: 48, max: Math.min(window.innerHeight * 0.38, 340),
      invert: true, dragTarget: boxRef.current,
      onMove: (h) => setManualH(h), onReset: () => setManualH(null),
    });
  };

  useEffect(() => { if (!thread) ta.current?.focus(); }, [k]);

  const pick = (i: number, run: boolean) => {
    const c = items[i];
    if (!c) return;
    setSlashOff(false);
    if ('arg' in c && c.arg || !run) { onValue('/' + c.name + ('arg' in c && c.arg ? ' ' : '')); ta.current?.focus(); return; }
    onValue('/' + c.name);
    onSubmit('/' + c.name);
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

  // A draft started from a project (workspace) shows that project's folder only, never the active one.
  const projectPath = thread ? thread.last.repoPath : draft?.workspaceId ? draft.projectPath ?? undefined : draft?.projectPath ?? activeProject.value;
  const info = projectInfo(projectPath);
  const wsId = thread ? threadMetaMap.value[thread.rootId]?.workspaceId ?? null : draft?.workspaceId ?? null;
  const workspace = wsId ? workspaces.value.find((w) => w.workspace.id === wsId)?.workspace ?? null : null;

  // Checked when the folder is chosen and when the text gets focus; sending never waits for it.
  const [remote, setRemote] = useState<{ path: string; behind: RemoteBehind | null } | null>(null);
  const [pending, setPending] = useState<{ path: string; count: number } | null>(null);
  const askedAt = useRef<{ path: string; at: number } | null>(null);
  const askRemote = (onlyIfStale = false) => {
    const path = projectPath;
    if (!path) return;
    // Focusing the text again within 30 s of the last check does not ask the server again.
    const last = askedAt.current;
    if (onlyIfStale && last && last.path === path && Date.now() - last.at < REMOTE_DEBOUNCE_MS) return;
    askedAt.current = { path, at: Date.now() };
    checkRemote(path).then((behind) => setRemote({ path, behind }));
    checkPending(path).then((count) => setPending({ path, count }));
  };
  useEffect(() => askRemote(), [projectPath]);
  // An answer for a folder that is no longer selected is ignored.
  const behind = remote && remote.path === projectPath ? remote.behind : null;
  const pendingCount = pending && pending.path === projectPath && mode !== 'read' && !isChat ? pending.count : 0;

  let placeholder = 'Diga o que você quer que seja feito. Enter envia, / mostra os comandos';
  if (isChat) {
    placeholder = live
      ? 'Pedido rodando: escreva a próxima mensagem para enfileirar ao terminar, ou /cancelar'
      : thread
        ? 'Continue a conversa: escreva a próxima mensagem. Enter envia, / mostra os comandos'
        : 'Pergunte ou converse com o projeto. Enter envia, / mostra os comandos';
  }
  else if (live) placeholder = 'Pedido rodando: escreva a próxima mensagem para enfileirar ao terminar, ou /cancelar';
  else if (thread && liveSummary(thread.last).status === 'planned') placeholder = 'Plano pronto: clique em "Executar plano", use /executar ou escreva aqui para ajustar o plano';
  else if (thread) placeholder = 'Continue esta sessão: peça o próximo ajuste. Enter envia, / mostra os comandos';

  const workerList = workers.value;
  const workerOpts: [WorkerChoice, string, string?][] = [
    ['auto', 'executor: auto', 'O Capataz escolhe o executor'],
    ...workerList.map((w): [WorkerChoice, string, string?] => [
      w.name,
      `${workerShort(w.name)}${w.billing === 'money' ? ' ($)' : ''}${w.healthy === false ? ' (indisponível)' : ''}`,
      `${w.description} (${w.billing === 'money' ? 'pago por uso' : 'assinatura'})`,
    ]),
  ];
  if (worker !== 'auto' && !workerList.some((w) => w.name === worker)) {
    workerOpts.push([worker, workerShort(worker)]);
  }
  const activeWorkerInfo = worker === 'auto' ? null : workerList.find((w) => w.name === worker);
  const workerTitle = activeWorkerInfo ? `${activeWorkerInfo.description} (${activeWorkerInfo.billing === 'money' ? 'pago por uso' : 'assinatura'})`
    : 'O Capataz escolhe o executor';
  const raceBlocked = mode === 'read' || plan === 'plan-only' || plan === 'plan';
  const optionsOn = !!options.race || !!options.reproTest || !!options.model?.trim() || !!options.effort;
  const willQueue = live && !!value.trim() && parseInput(value, cmds.map((c) => c.name)).kind === 'prompt';

  const modelSuggestionList = Array.from(new Set([
    ...(workspace?.defaultModel ? [workspace.defaultModel] : []),
    ...(worker !== 'auto'
      ? MODEL_SUGGESTIONS[worker] ?? []
      : workerList.flatMap((w) => MODEL_SUGGESTIONS[w.name] ?? [])),
    ...(options.model?.trim() ? [options.model.trim()] : []),
  ]));
  const modelOptions = [
    { value: '', label: 'modelo: auto' },
    ...modelSuggestionList.map((name) => ({ value: name, label: name })),
    { value: '__custom', label: 'outro modelo…' },
  ];
  const mcpServers = workspace?.mcpServers ?? [];
  const showModeToggle = !thread && !!draft?.workspaceId && !!workspace?.repoPath;
  const draftMode: 'chat' | 'code' = draft?.defaultMode === 'chat' ? 'chat' : 'code';
  const setDraftMode = (next: 'chat' | 'code') => {
    const cur = drafts.value[k];
    if (cur) drafts.value = { ...drafts.value, [k]: { ...cur, defaultMode: next } };
    // Chat has no plan or read/change choice: do not let a stale pick leak into the next message.
    if (next === 'chat') onTurn('auto');
  };
  const turn = toTurnMode(mode, plan);
  const noTests = !isChat && mode !== 'read' && !!info && !info.testCommand && info.isRepo;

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
        <div class="warn-band composer-warn" role="status">
          <Icon name="alert" size={13} />
          <span class="composer-warn-text">O repositório está atrás de {upstreamLabel(behind)}. Atualize com git pull antes de enviar, se o pedido depender disso.</span>
          <button type="button" class="link-btn" onClick={() => askRemote()}>Conferir de novo</button>
        </div>
      )}
      {pendingCount > 0 && (
        <div class="warn-band composer-warn" role="status">
          <Icon name="alert" size={13} />
          <span class="composer-warn-text">{plural(pendingCount, 'alteração', 'alterações')} sem commit não {pendingCount === 1 ? 'será vista' : 'serão vistas'} pelos workers.</span>
          <button type="button" class="link-btn" onClick={() => askRemote()}>Conferir de novo</button>
        </div>
      )}
      {noTests && projectPath && (
        <div class="warn-band composer-warn" role="status">
          <Icon name="alert" size={13} />
          <span class="composer-warn-text">Sem comando de teste: o pedido termina sem verificação.</span>
          <button type="button" class="link-btn" onClick={() => openProjectCommands(projectPath)}>Configurar comando de teste</button>
        </div>
      )}
      {queued.map((q, i) => (
        <div class="queue-band" role="status" key={i}>
          <Icon name="clock" size={13} />
          <span class="queue-text">Na fila ({i + 1}/{queued.length}) para enviar ao terminar: <b>{clip(q.text, 80)}</b></span>
          {onEditQueued && <button type="button" class="link-btn" onClick={() => onEditQueued(i)}>Editar</button>}
          {onClearQueued && <button type="button" class="link-btn t-bad" onClick={() => onClearQueued(i)}>Cancelar</button>}
        </div>
      ))}
      {!isChat && locked && (
        <div class="lock-band" role="status">
          <LockIcon />
          <span class="composer-warn-text"><b>Só conversar.</b> Nenhum arquivo será alterado até você soltar.</span>
          <button type="button" class="link-btn" title="Voltar ao modo auto" onClick={() => { onTurn('auto'); ta.current?.focus(); }}>Soltar</button>
        </div>
      )}
      <div class="composer" ref={boxRef}>
        <div class="composer-resizer" role="separator" aria-orientation="horizontal" aria-label="Redimensionar caixa de texto"
          title="Arraste para redimensionar a caixa de texto · duplo-clique restaura o tamanho automático"
          onPointerDown={onComposerResize} />
        <label class="sr-only" for={`ta-${k}`}>Pedido</label>
        <textarea id={`ta-${k}`} ref={ta} rows={1} value={value} placeholder={placeholder} spellcheck={false}
          aria-expanded={open} onKeyDown={onKey} onFocus={() => askRemote(true)}
          onInput={(e) => { setSlashOff(false); setIdx(0); onValue(e.currentTarget.value); }} />
        <div class="composer-row">
          <div class="composer-controls">
          {thread ? (() => {
            if (projectPath) {
              return (
                <span class="pill" title={projectPath}><Icon name="folder" size={13} /> {info?.name ?? projectPath.split(/[\\/]/).pop()}</span>
              );
            }
            // thread exists but no projectPath: resolve workspace via threadMetaMap
            const meta = threadMetaMap.value[thread.rootId];
            const wsId = meta?.workspaceId ?? null;
            if (wsId) {
              const ws = workspaces.value.find(w => w.workspace.id === wsId);
              if (ws) {
                return (
                  <span class="pill" title={ws.workspace.name} onClick={() => openWorkspaceHub(wsId)} style={{ cursor: 'pointer' }}>
                    <Icon name="folder" size={13} /> {ws.workspace.name}
                  </span>
                );
              }
            }
            return <span class="pill" title=""><Icon name="folder" size={13} /></span>;
          })() : (() => {
            const selectedVal = draft?.workspaceId ? `workspace:${draft.workspaceId}` : (projectPath ?? '');
            return (
            <MenuPill label="Projeto desta sessão" value={selectedVal} placeholder="Escolher projeto…"
              options={[
                ...projectList.value.map((p) => ({ value: p.path, label: p.name })),
                ...workspaces.value.map((ws) => ({ value: `workspace:${ws.workspace.id}`, label: `${ws.workspace.name} (Projeto)` })),
                { value: '__add', label: '+ Adicionar pasta…' },
              ]}
              onChange={(v) => {
                if (v === '__add') openPicker((p) => {
                  const cur = drafts.value[k];
                  if (cur) drafts.value = { ...drafts.value, [k]: { ...cur, workspaceId: null, projectPath: p } };
                  onPickProject(p);
                });
                else if (v?.startsWith('workspace:')) {
                  const wsId = v.slice('workspace:'.length);
                  const ws = workspaces.value.find(w => w.workspace.id === wsId);
                  if (ws) {
                    const cur = drafts.value[k];
                    if (cur) {
                      drafts.value = {
                        ...drafts.value,
                        [k]: {
                          ...cur,
                          workspaceId: wsId,
                          projectPath: ws.workspace.repoPath ?? null,
                          defaultMode: ws.workspace.defaultMode ?? null,
                          baseRef: ws.workspace.defaultBaseRef ?? cur.baseRef ?? null,
                        },
                      };
                    }
                    if (ws.workspace.repoPath) {
                      activeProject.value = ws.workspace.repoPath;
                      ensureProject(ws.workspace.repoPath);
                    }
                  }
                } else {
                  const cur = drafts.value[k];
                  if (cur) drafts.value = { ...drafts.value, [k]: { ...cur, workspaceId: null, projectPath: v } };
                  onPickProject(v);
                }
              }} />
            );
          })()}
          {showModeToggle && (
            <div class="wc-seg" role="radiogroup" aria-label="Modo do projeto">
              <button type="button" role="radio" aria-checked={draftMode === 'chat'}
                class={`wc-seg-btn${draftMode === 'chat' ? ' sel' : ''}`}
                title="Conversa com o projeto, sem alterar o repositório" onClick={() => setDraftMode('chat')}>Chat</button>
              <button type="button" role="radio" aria-checked={draftMode === 'code'}
                class={`wc-seg-btn${draftMode === 'code' ? ' sel' : ''}`}
                title="Trabalho de código em branches separadas" onClick={() => setDraftMode('code')}>Code</button>
            </div>
          )}
          {!isChat && (
            <Choice<TurnMode> label="Modo do pedido" value={turn} onChange={onTurn}
              className={turn === 'talk' ? 'turn-talk' : undefined}
              title={TURN_MODES.find((t) => t.id === turn)?.hint ?? ''}
              options={TURN_MODES.map((t) => [t.id, t.id === 'auto' ? 'Modo auto' : t.label, t.hint] as const)} />
          )}
          <Choice<WorkerChoice> label="Executor" value={worker} onChange={onWorker}
            title={workerTitle}
            options={workerOpts} />
          {isChat && onOptions && (
            <MenuPill label="Modelo" value={options.model?.trim() ?? ''}
              className={options.model?.trim() ? 'on' : undefined}
              title="Modelo do worker (vazio: o Capataz escolhe)"
              options={modelOptions}
              onChange={(v) => {
                if (v === '__custom') { setCustomModel(true); return; }
                setCustomModel(false);
                onOptions({ model: v || undefined });
              }} />
          )}
          {isChat && onOptions && customModel && (
            <input class={`pill select${options.model?.trim() ? ' on' : ''}`} aria-label="Modelo personalizado"
              placeholder="modelo…" spellcheck={false} size={14} value={options.model ?? ''}
              title="Escreva o nome do modelo" onInput={(e) => onOptions({ model: e.currentTarget.value })} />
          )}
          {isChat && onOptions && (
            <Choice<string> label="Esforço" value={options.effort || 'auto'} onChange={(v) => onOptions({ effort: v === 'auto' ? undefined : v })}
              title="Esforço de raciocínio do modelo"
              options={[['auto', 'esforço: auto'], ['low', 'baixo'], ['medium', 'médio'], ['high', 'alto'], ['xhigh', 'muito alto']]} />
          )}
          {isChat && mcpServers.map((name) => (
            <button type="button" key={name} class="pill select"
              title={`Servidores MCP do projeto: ${mcpServers.join(', ')}`}
              onClick={() => wsId && openWorkspaceHub(wsId)}>
              <Icon name="wrench" size={12} /> {name}
            </button>
          ))}
          {!isChat && info && !info.isRepo && <span class="pill bad">não é um repositório git</span>}
          {!isChat && onOptions && (
            <button type="button" class={`pill select${optionsOn ? ' on' : ''}`} aria-expanded={moreOpen}
              title="Corrida entre famílias de modelo, teste de reprodução, modelo e esforço"
              onClick={() => setMoreOpen(!moreOpen)}>
              Opções{optionsOn ? ' •' : ''}
            </button>
          )}
          </div>
          <button type="button" class={`send${willQueue ? ' queue' : ''}`}
            title={willQueue ? 'Enfileirar mensagem para enviar ao terminar' : 'Enviar'}
            aria-label={willQueue ? 'Enfileirar mensagem' : 'Enviar'}
            disabled={sending || !value.trim()} onClick={() => onSubmit()}>
            {willQueue && <Icon name="clock" size={14} />}
            {willQueue ? 'Enfileirar' : 'Enviar'}
          </button>
        </div>
        {!isChat && onOptions && moreOpen && (
          <div class="composer-row" role="group" aria-label="Opções do pedido">
            <MenuPill label="Corrida entre modelos" disabled={raceBlocked || !!options.model?.trim()}
              className={options.race ? 'on' : undefined}
              title={raceBlocked ? 'A corrida não planeja: use plano automático ou sem plano, e um pedido que altera arquivos'
                : options.model?.trim() ? 'A corrida escolhe os modelos: tire o modelo fixo' : 'Roda o pedido em 2 ou 3 famílias de modelo ao mesmo tempo e fica com a melhor'}
              value={String(options.race ?? 0)}
              options={[
                { value: '0', label: 'corrida: não' },
                { value: '2', label: 'corrida de 2', hint: 'Duas famílias de modelo em paralelo; fica a melhor' },
                { value: '3', label: 'corrida de 3', hint: 'Três famílias de modelo em paralelo; fica a melhor' },
              ]}
              onChange={(v) => onOptions({ race: Number(v) })} />
            <button type="button" class={`pill select${options.reproTest ? ' on' : ''}`} aria-pressed={!!options.reproTest} disabled={mode === 'read'}
              title="Primeiro escreve um teste que reproduz o problema e confere que ele falha antes da correção"
              onClick={() => onOptions({ reproTest: !options.reproTest })}>
              teste de reprodução{options.reproTest ? ' ✓' : ''}
            </button>
            <input class={`pill select${options.model?.trim() ? ' on' : ''}`} aria-label="Modelo" placeholder="modelo: auto" spellcheck={false}
              size={14} value={options.model ?? ''} title="Força um modelo (vazio: o Capataz escolhe)"
              onInput={(e) => onOptions({ model: e.currentTarget.value })} />
            <Choice<string> label="Esforço" value={options.effort || 'auto'} onChange={(v) => onOptions({ effort: v === 'auto' ? undefined : v })}
              title="Esforço de raciocínio do modelo"
              options={[['auto', 'esforço: auto'], ['low', 'baixo'], ['medium', 'médio'], ['high', 'alto'], ['xhigh', 'muito alto']]} />
          </div>
        )}
      </div>
      <Metrics thread={thread} />
    </div>
  );
}

/** A pill-shaped selector; highlighted when the choice is not "auto". */
function Choice<T extends string>({ label, title, value, options, onChange, className }: {
  label: string; title: string; value: T; options: readonly (readonly [T, string, string?])[]; onChange: (v: T) => void; className?: string;
}) {
  return (
    <MenuPill<T> label={label} title={title} value={value}
      className={[value !== 'auto' ? 'on' : '', className ?? ''].filter(Boolean).join(' ') || undefined}
      options={options.map(([v, text, hint]) => ({ value: v, label: text, hint }))}
      onChange={onChange} />
  );
}

function LockIcon() {
  return (
    <svg aria-hidden="true" width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor"
      stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round">
      <path d="M6 11h12v10H6zM8.5 11V7.5a3.5 3.5 0 0 1 7 0V11" />
    </svg>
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
