import { batch, untracked, useSignalEffect } from '@preact/signals';
import { useEffect, useLayoutEffect, useRef } from 'preact/hooks';
import { installDesktop } from './desktop';
import { Board } from './Board';
import { CommandPalette } from './CommandPalette';
import { DialogHost } from './Dialog';
import { DiffView } from './DiffView';
import { NoticeHost } from './NoticeHost';
import { notify } from './notice';
import { Pane } from './Pane';
import { ProjectPicker } from './ProjectPicker';
import { ProjectsPage } from './ProjectsPage';
import { Rail } from './Rail';
import { toggleZen, zen } from './shell';
import { t } from './i18n';
import { Sidebar, sideOpen } from './Sidebar';
import { SettingsScreen } from './settings/SettingsScreen';
import { applySettingsHash, currentSettingsHash, isSettingsHash } from './settings/route';
import './settings/mode.css';
import { Stats } from './Stats';
import { TabBar } from './TabBar';
import { WorkspaceCreateModal } from './WorkspaceCreateModal';
import { WorkspaceHub } from './WorkspaceHub';
import {
  BOARD_HASH, PROJECTS_HASH, STATS_HASH, projectsOpen, settingsOpen, activeDiff, boardOpen, focused, layoutMode, maximizedPane, newSession, openJobSession, openSession, paletteOpen,
  SESSION_HASH, panes, resetSplitRatios, setGridCols, setGridRows, setSidebarWidth, setSplitRatio, setSpotlightRows,
  health, sidebarCollapsed, sidebarWidth, splitRatios, start, statsOpen, syncStreams, threadOfKey, toggleSidebar,
  workspaceHubId, WORKSPACE_HASH_PREFIX,
} from './store';
import { Icon, startPointerResize } from './ui';

const weightsOf = (w: number[] | undefined, len: number) =>
  Array.from({ length: len }, (_, i) => {
    const v = w?.[i];
    return typeof v === 'number' && Number.isFinite(v) && v > 0 ? v : 1;
  });
const tracksOf = (weights: number[]) => weights.map((w) => `minmax(0,${w}fr)`).join(' 8px ');
const clampShare = (v: number) => Math.min(0.85, Math.max(0.15, v));

const clearAddress = () => history.replaceState(null, '', location.pathname + location.search);

/** Writes in the address what is on screen, so a reload (or a shared link) reopens it. */
function writeAddress() {
  const thread = focused.value ? threadOfKey(focused.value) : null;
  const hub = workspaceHubId.value;
  if (statsOpen.value) history.replaceState(null, '', STATS_HASH);
  else if (boardOpen.value) history.replaceState(null, '', BOARD_HASH);
  else if (hub !== null) history.replaceState(null, '', WORKSPACE_HASH_PREFIX + encodeURIComponent(hub));
  else if (projectsOpen.value) history.replaceState(null, '', PROJECTS_HASH);
  else if (settingsOpen.value) {
    // Entering the screen or changing section adds a history entry; a bare or unknown address is normalized.
    const h = currentSettingsHash();
    if (location.hash === h) return;
    if (isSettingsHash(location.hash)) history.replaceState(null, '', h);
    else history.pushState(null, '', h);
  }
  else if (thread) history.replaceState(null, '', '#/fio/' + encodeURIComponent(thread.rootId));
  else if (location.hash === STATS_HASH || location.hash === BOARD_HASH || location.hash === PROJECTS_HASH
    || location.hash.startsWith(WORKSPACE_HASH_PREFIX) || isSettingsHash(location.hash)) {
    // A session address stays: at startup it is still to be opened.
    clearAddress();
  }
}

/** A session address typed or pasted with the app open; one that no longer exists leaves the screen as it was. */
async function openSessionAddress(id: string) {
  if (await openJobSession(id, [], true)) return;
  notify(t('shell.shared.requestNotFound'));
  clearAddress();
  writeAddress();
}

export function App() {
  const panesRef = useRef<HTMLDivElement>(null);

  // A layout effect, so `window.capataz` already exists when the desktop app sees the page loaded.
  useLayoutEffect(() => installDesktop(start()), []);

  // Streams stay open only for the jobs of the visible panes.
  useSignalEffect(() => {
    const ids = panes.value.flatMap((k) => threadOfKey(k)?.jobs.map((j) => j.id) ?? []);
    untracked(() => syncStreams(ids));
  });

  // A project opened from anywhere (list, palette) takes the place of the projects page.
  useSignalEffect(() => {
    if (workspaceHubId.value !== null) untracked(() => { projectsOpen.value = false; });
  });

  // The address bar follows the screen and the focused session.
  useSignalEffect(writeAddress);

  useEffect(() => {
    // Batched: the address effect must not see a half-applied route and rewrite the hash.
    const onHash = () => batch(() => {
      const hash = location.hash;
      const session = SESSION_HASH.exec(hash);
      if (session) { void openSessionAddress(decodeURIComponent(session[1])); return; }
      if (isSettingsHash(hash)) applySettingsHash(hash);
      statsOpen.value = hash === STATS_HASH;
      boardOpen.value = hash === BOARD_HASH;
      projectsOpen.value = hash === PROJECTS_HASH;
      settingsOpen.value = isSettingsHash(hash);
      workspaceHubId.value = hash.startsWith(WORKSPACE_HASH_PREFIX)
        ? decodeURIComponent(hash.slice(WORKSPACE_HASH_PREFIX.length))
        : null;
    });
    window.addEventListener('hashchange', onHash);
    return () => window.removeEventListener('hashchange', onHash);
  }, []);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey && e.key.toLowerCase() === 'k') {
        e.preventDefault();
        sideOpen.value = false;
        paletteOpen.value = !paletteOpen.value;
      } else if (e.altKey && !e.ctrlKey && !e.metaKey && !e.shiftKey && e.key.toLowerCase() === 'n') {
        e.preventDefault();
        sideOpen.value = false;
        newSession();
      } else if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey && e.key.toLowerCase() === 'b') {
        e.preventDefault();
        toggleSidebar();
      } else if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey && e.key === '.') {
        e.preventDefault();
        sideOpen.value = false;
        toggleZen();
      } else if (e.altKey && !e.ctrlKey && !e.metaKey && !e.shiftKey && /^[1-6]$/.test(e.key)) {
        const target = panes.value[Number(e.key) - 1];
        if (target) {
          e.preventDefault();
          openSession(target);
        }
      } else if (e.key === 'Escape') {
        if (sideOpen.value && !document.querySelector('.modal-back')) sideOpen.value = false;
        else if (maximizedPane.value && panes.value.includes(maximizedPane.value)) {
          if (!activeDiff.value && !document.querySelector('.modal-back')) maximizedPane.value = null;
        }
        // Leaving "só a conversa" comes last: anything that can take the Esc for itself goes first.
        else if (zen.value && !e.defaultPrevented && !e.isComposing && !activeDiff.value
          && !document.querySelector('.modal-back, .menu-pop, .topbar-pop, .quota-pop, .thread-menu')) zen.value = false;
      }
    };
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
  }, []);

  const hasMax = !!maximizedPane.value && panes.value.includes(maximizedPane.value);
  const mode = panes.value.length <= 1 ? 'single' : layoutMode.value;
  const hasSplit = !hasMax && panes.value.length > 1 && (mode === 'split' || mode === 'spotlight');
  const isSpotlight = !hasMax && panes.value.length > 1 && mode === 'spotlight';
  const isGrid = !hasMax && panes.value.length > 1 && mode === 'grid';
  const ratio = mode === 'spotlight' ? splitRatios.value.spotlight : splitRatios.value.split;
  const paneCount = panes.value.length;
  const spotlightRowWeights = weightsOf(splitRatios.value.spotlightRows, Math.max(1, paneCount - 1));
  const gridColsCount = paneCount >= 5 ? 3 : 2;
  const gridRowsCount = paneCount >= 3 ? 2 : 1;
  const gridColWeights = weightsOf(splitRatios.value.gridCols, gridColsCount);
  const gridRowWeights = weightsOf(splitRatios.value.gridRows, gridRowsCount);

  const dragTargetOf = (e: PointerEvent) =>
    (e.currentTarget as HTMLElement | null)?.closest('.app') ?? null;

  const startSidebarResize = (e: PointerEvent) => {
    if (sidebarCollapsed.value) return;
    startPointerResize(e, {
      axis: 'x',
      initial: sidebarWidth.value,
      min: 200,
      max: 420,
      collapseBelow: 130,
      dragTarget: (e.currentTarget as HTMLElement | null)?.parentElement ?? null,
      onMove: (v) => setSidebarWidth(v),
      onCollapse: () => { if (!sidebarCollapsed.value) toggleSidebar(); },
      onReset: () => {
        setSidebarWidth(276);
        if (sidebarCollapsed.value) toggleSidebar();
      },
    });
  };

  const startPrimaryResize = (e: PointerEvent) => {
    if (!hasSplit || !panesRef.current) return;
    const rect = panesRef.current.getBoundingClientRect();
    if (!rect || rect.width <= 0) return;
    const resizeMode = mode as 'split' | 'spotlight';
    startPointerResize(e, {
      axis: 'x',
      initial: ratio * rect.width,
      min: 0.3 * rect.width,
      max: 0.78 * rect.width,
      dragTarget: dragTargetOf(e),
      onMove: (px) => setSplitRatio(resizeMode, px / rect.width),
      onReset: () => resetSplitRatios(resizeMode),
    });
  };

  // Resizes the pair of weights either side of one splitter, preserving their sum.
  const startPairResize = (
    e: PointerEvent,
    axis: 'x' | 'y',
    aIdx: number,
    bIdx: number,
    weights: number[],
    pairIndex: number,
    apply: (next: number[]) => void,
    onReset: () => void,
  ) => {
    if (!panesRef.current) return;
    const els = panesRef.current.querySelectorAll(':scope > .pane');
    const a = els[aIdx]?.getBoundingClientRect();
    const b = els[bIdx]?.getBoundingClientRect();
    if (!a || !b) return;
    const start = axis === 'x' ? a.left : a.top;
    const end = axis === 'x' ? b.right : b.bottom;
    const total = end - start;
    if (total <= 72) return;
    const initial = ((axis === 'x' ? a.right + b.left : a.bottom + b.top) / 2) - start;
    const pairSum = weights[pairIndex] + weights[pairIndex + 1];
    if (!(pairSum > 0)) return;
    startPointerResize(e, {
      axis,
      initial,
      min: 36,
      max: total - 36,
      dragTarget: dragTargetOf(e),
      onMove: (px) => {
        const share = clampShare(px / total);
        const next = [...weights];
        next[pairIndex] = pairSum * share;
        next[pairIndex + 1] = pairSum * (1 - share);
        apply(next);
      },
      onReset,
    });
  };

  const panesStyle: Record<string, string> | undefined = (() => {
    if (hasMax) return undefined;
    if (isGrid) {
      return {
        gridTemplateColumns: tracksOf(gridColWeights),
        gridTemplateRows: tracksOf(gridRowWeights),
        gap: '0px',
      };
    }
    if (hasSplit) {
      const style: Record<string, string> = { '--split': `${(ratio * 100).toFixed(2)}%` };
      if (isSpotlight && paneCount > 2) style.gridTemplateRows = tracksOf(spotlightRowWeights);
      return style;
    }
    return undefined;
  })();

  return (
    <div class={`app${sidebarCollapsed.value ? ' side-collapsed' : ''}${settingsOpen.value ? ' settings-mode' : ''}${zen.value ? ' zen' : ''}`}
      style={{ '--side-w': `${sidebarWidth.value}px`, '--sidebar-width': `${sidebarWidth.value}px` } as any}>
      <Sidebar />
      {sidebarCollapsed.value && !zen.value && <Rail />}
      {!sidebarCollapsed.value && !zen.value && (
        <div class="side-resizer" role="separator" aria-orientation="vertical" aria-label={t('shell.app.resizeSidebar')}
          style={{ gridColumn: 2, gridRow: 1, cursor: 'col-resize', touchAction: 'none' } as any}
          onPointerDown={startSidebarResize}
          onDblClick={() => {
            setSidebarWidth(276);
            if (sidebarCollapsed.value) toggleSidebar();
          }} />
      )}
      {sideOpen.value && <div class="scrim" onClick={() => (sideOpen.value = false)} />}
      <div class="main">
        <TabBar />
        {zen.value && (
          <div class="zen-bar">
            <button type="button" class="zen-btn" title={t('shell.app.exitZen')} onClick={toggleZen}>
              <Icon name="panelLeft" size={16} /> {t('shell.shared.showAll')}
            </button>
            <button type="button" class="zen-btn" title={t('shell.shared.searchCommands')} aria-label={t('shell.shared.searchCommands')}
              onClick={() => { paletteOpen.value = true; }}>
              <Icon name="search" size={16} /> Ctrl K
            </button>
          </div>
        )}
        {/* The app's only main landmark. It repeats the column of .main, so each screen is laid out as a direct child. */}
        <main style={{ display: 'flex', flexDirection: 'column', flex: 1, minWidth: 0, minHeight: 0 }}>
        {health.value === 'down' && (
          <div class="warn-band" role="status"><Icon name="alert" size={14} /> {t('shell.app.disconnected')}</div>
        )}
        {/* Hidden, not removed: what was typed in a pane survives a visit to the statistics or board. */}
        <div ref={panesRef}
          class={`panes n${panes.value.length} mode-${mode}${hasMax ? ' has-max' : ''}`}
          style={panesStyle as any}
          role="region" aria-label={t('shell.app.sessions')} hidden={statsOpen.value || boardOpen.value || settingsOpen.value || projectsOpen.value || workspaceHubId.value !== null}>
          {panes.value.map((k) => <Pane key={k} k={k} />)}
          {hasSplit && (
            <div class="resizer" role="separator" aria-orientation="vertical" aria-label={t('shell.app.resizePanes')}
              onPointerDown={startPrimaryResize}
              onDblClick={() => resetSplitRatios(mode as 'split' | 'spotlight')} />
          )}
          {/* Explicit grid placement on the row splitters keeps the panes' :first-of-type placement intact. */}
          {isSpotlight && spotlightRowWeights.slice(0, -1).map((_, i) => (
            <div key={`spotlight-row-${i}`} class="resizer splitter-row resizer-row" role="separator" aria-orientation="horizontal"
              aria-label={t('shell.app.resizePanes')}
              style={{ gridColumn: 3, gridRow: 2 * i + 2, cursor: 'row-resize', touchAction: 'none' } as any}
              onPointerDown={(e) => startPairResize(e, 'y', 1 + i, 2 + i, spotlightRowWeights, i, setSpotlightRows, () => resetSplitRatios('spotlightRows'))}
              onDblClick={() => resetSplitRatios('spotlightRows')} />
          ))}
          {isGrid && gridColWeights.slice(0, -1).map((_, j) => (
            <div key={`grid-col-${j}`} class="resizer splitter-col resizer-col" role="separator" aria-orientation="vertical"
              aria-label={t('shell.app.resizePanes')}
              style={{ gridColumn: 2 * j + 2, gridRow: '1 / -1', cursor: 'col-resize', touchAction: 'none' } as any}
              onPointerDown={(e) => startPairResize(e, 'x', j, j + 1, gridColWeights, j, setGridCols, () => resetSplitRatios('gridCols'))}
              onDblClick={() => resetSplitRatios('gridCols')} />
          ))}
          {isGrid && gridRowWeights.slice(0, -1).map((_, i) => (
            <div key={`grid-row-${i}`} class="resizer splitter-row resizer-row" role="separator" aria-orientation="horizontal"
              aria-label={t('shell.app.resizePanes')}
              style={{ gridColumn: '1 / -1', gridRow: 2 * i + 2, cursor: 'row-resize', touchAction: 'none' } as any}
              onPointerDown={(e) => startPairResize(e, 'y', i * gridColsCount, (i + 1) * gridColsCount, gridRowWeights, i, setGridRows, () => resetSplitRatios('gridRows'))}
              onDblClick={() => resetSplitRatios('gridRows')} />
          ))}
        </div>
        {workspaceHubId.value && <WorkspaceHub key={workspaceHubId.value} id={workspaceHubId.value} />}
        {projectsOpen.value && workspaceHubId.value === null && <ProjectsPage />}
        {boardOpen.value && <Board />}
        {statsOpen.value && <Stats />}
        {settingsOpen.value && <SettingsScreen />}
        </main>
      </div>
      <WorkspaceCreateModal />
      <ProjectPicker />
      <CommandPalette />
      <DiffView />
      <DialogHost />
      <NoticeHost />
    </div>
  );
}
