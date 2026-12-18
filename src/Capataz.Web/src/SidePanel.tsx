import type { JSX } from 'preact';
import { useEffect, useRef } from 'preact/hooks';
import { closeDoc, docs, isDirty } from './docState';
import { closePanel, openPanel, panels, panelTabs, type PanelState, type PanelTab } from './panel';
import { ActivityTab } from './panel/ActivityTab';
import { ContextTab } from './panel/ContextTab';
import { DecisionsTab } from './panel/DecisionsTab';
import { DiffTab, lastDelivered } from './panel/DiffTab';
import { DocTab } from './panel/DocTab';
import { TeamTab } from './panel/TeamTab';
import { activeDiff, dialog, focused, inspectorWidth, jobData, sessionFolder, setInspectorWidth } from './store';
import type { Thread } from './types';
import { Icon, startPointerResize } from './ui';

const TABS: Record<PanelTab, { label: string; body: (p: Props & { state: PanelState }) => JSX.Element | null }> = {
  diff: { label: 'Diff', body: DiffTab },
  activity: { label: 'Atividade', body: ActivityTab },
  decisions: { label: 'Decisões', body: DecisionsTab },
  context: { label: 'Contexto', body: ContextTab },
  team: { label: 'Equipe', body: TeamTab },
  doc: { label: 'Documento', body: DocTab },
};

interface Props { k: string; thread: Thread | null; workspaceId: string | null }

/** Closes the panel and its document; edits not saved ask first. */
export function closePanelAsking(k: string): void {
  const go = () => { closeDoc(k); closePanel(k); };
  if (!isDirty(docs.value[k])) { go(); return; }
  dialog.value = { text: 'Fechar o documento sem salvar? As edições que não foram salvas se perdem.', okLabel: 'Fechar sem salvar', danger: true, onOk: go };
}

export function SidePanel({ k, thread, workspaceId }: Props) {
  const state = panels.value[k];
  if (!state) return null;
  const jobId = state.jobId ?? thread?.jobs.at(-1)?.id;
  const job = jobId ? jobData.value[jobId]?.j : undefined;
  const tabs = panelTabs({
    hasDiff: !!lastDelivered(thread),
    hasJob: !!thread?.jobs.length,
    hasWorkspace: !!workspaceId || !!sessionFolder(k),
    subtasks: job ? Math.max(job.subtasks.length, job.plan?.subtasks.length ?? 0) : 0,
    hasDoc: !!docs.value[k],
  });
  if (!tabs.length) return null;
  const tab = tabs.includes(state.tab) ? state.tab : tabs[0];
  return <OpenPanel k={k} thread={thread} workspaceId={workspaceId} state={{ ...state, tab }} tabs={tabs} />;
}

function OpenPanel({ k, thread, workspaceId, state, tabs }: Props & { state: PanelState; tabs: PanelTab[] }) {
  const ref = useRef<HTMLElement>(null);
  const Body = TABS[state.tab].body;

  useEffect(() => {
    // On the body: element handlers (slash menu, inline editors) come first, the app shortcuts after.
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape' || e.defaultPrevented || e.isComposing) return;
      const panel = ref.current;
      if (!panel || !panel.getClientRects().length) return;
      // Anything on top of the panel takes the Esc for itself.
      if (activeDiff.value || document.querySelector('.side.open, .modal-back, .menu-pop, .topbar-pop, .quota-pop, .thread-menu')) return;
      const target = e.target as Element;
      const pane = target.closest('.pane');
      if (pane ? pane !== panel.closest('.pane') : focused.value !== k) return;
      // Escape in a field of the panel must not throw away what is being typed.
      if (panel.contains(target) && target.matches('textarea, select, input:not([type="checkbox"])')) return;
      e.preventDefault();
      e.stopPropagation();
      closePanelAsking(k);
    };
    document.body.addEventListener('keydown', onKey);
    return () => document.body.removeEventListener('keydown', onKey);
  }, [k]);

  const startResize = (e: PointerEvent) => {
    startPointerResize(e, {
      axis: 'x', invert: true, initial: inspectorWidth.value, min: 280, max: 520,
      onMove: (v) => setInspectorWidth(v),
      onReset: () => setInspectorWidth(340),
      dragTarget: (e.currentTarget as HTMLElement | null)?.closest('.pane'),
    });
  };

  return (
    <>
      <div class="insp-resizer" role="separator" aria-orientation="vertical" aria-label="Redimensionar painel"
        onPointerDown={startResize} />
      <aside class="side-panel" ref={ref} aria-label={`Painel lateral: ${TABS[state.tab].label}`}
        style={{ '--panel-w': `${inspectorWidth.value}px` }}>
        <div class="side-panel-head">
          <nav class="side-panel-tabs" aria-label="Abas do painel">
            {tabs.map((t) => (
              <button key={t} type="button" class="side-panel-tab" aria-pressed={t === state.tab}
                onClick={() => openPanel(k, { ...state, tab: t })}>
                {TABS[t].label}
              </button>
            ))}
          </nav>
          <button type="button" class="icon-btn" title="Fechar o painel lateral (Esc)" aria-label="Fechar o painel lateral"
            onClick={() => closePanelAsking(k)}>
            <Icon name="close" />
          </button>
        </div>
        <div class="side-panel-body">
          <Body k={k} thread={thread} workspaceId={workspaceId} state={state} />
        </div>
      </aside>
    </>
  );
}
