import { untracked, useSignalEffect } from '@preact/signals';
import { useEffect, useLayoutEffect, useRef } from 'preact/hooks';
import { installDesktop } from './desktop';
import { Board } from './Board';
import { CommandPalette } from './CommandPalette';
import { DialogHost } from './Dialog';
import { DiffView } from './DiffView';
import { Pane } from './Pane';
import { ProjectPicker } from './ProjectPicker';
import { Sidebar, sideOpen } from './Sidebar';
import { Stats } from './Stats';
import { TabBar } from './TabBar';
import {
  BOARD_HASH, STATS_HASH, activeDiff, boardOpen, focused, layoutMode, markRead, maximizedPane, newSession, paletteOpen,
  panes, setSplitRatio, sidebarCollapsed, splitRatios, start, statsOpen, syncStreams, threadOfKey, toggleSidebar,
} from './store';

export function App() {
  const panesRef = useRef<HTMLElement>(null);

  // A layout effect, so `window.capataz` already exists when the desktop app sees the page loaded.
  useLayoutEffect(() => installDesktop(start()), []);

  // Streams stay open only for the jobs of the visible panes.
  useSignalEffect(() => {
    const ids = panes.value.flatMap((k) => threadOfKey(k)?.jobs.map((j) => j.id) ?? []);
    untracked(() => syncStreams(ids));
  });

  // The address bar follows the focused session, so a reload (or a shared link) reopens it.
  useSignalEffect(() => {
    const k = focused.value;
    const t = k ? threadOfKey(k) : null;
    if (statsOpen.value) history.replaceState(null, '', STATS_HASH);
    else if (boardOpen.value) history.replaceState(null, '', BOARD_HASH);
    else if (t) history.replaceState(null, '', '#/fio/' + encodeURIComponent(t.rootId));
    else if (location.hash === STATS_HASH || location.hash === BOARD_HASH) {
      history.replaceState(null, '', location.pathname + location.search);
    }
  });

  useEffect(() => {
    const onHash = () => {
      statsOpen.value = location.hash === STATS_HASH;
      boardOpen.value = location.hash === BOARD_HASH;
    };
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
      } else if (e.altKey && !e.ctrlKey && !e.metaKey && !e.shiftKey && /^[1-6]$/.test(e.key)) {
        const target = panes.value[Number(e.key) - 1];
        if (target) {
          e.preventDefault();
          statsOpen.value = false;
          boardOpen.value = false;
          focused.value = target;
          markRead(target);
        }
      } else if (e.key === 'Escape') {
        if (sideOpen.value && !document.querySelector('.modal-back')) sideOpen.value = false;
        else if (maximizedPane.value && !activeDiff.value && !document.querySelector('.modal-back')) maximizedPane.value = null;
      }
    };
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
  }, []);

  const hasMax = !!maximizedPane.value && panes.value.includes(maximizedPane.value);
  const mode = panes.value.length <= 1 ? 'single' : layoutMode.value;
  const hasSplit = !hasMax && panes.value.length > 1 && (mode === 'split' || mode === 'spotlight');
  const ratio = mode === 'spotlight' ? splitRatios.value.spotlight : splitRatios.value.split;

  const startResize = (e: PointerEvent) => {
    if (!hasSplit || !panesRef.current) return;
    e.preventDefault();
    const target = e.currentTarget as HTMLElement;
    target.setPointerCapture?.(e.pointerId);
    const resizeMode = mode as 'split' | 'spotlight';
    const onMove = (ev: PointerEvent) => {
      const rect = panesRef.current?.getBoundingClientRect();
      if (!rect || rect.width <= 0) return;
      setSplitRatio(resizeMode, (ev.clientX - rect.left) / rect.width);
    };
    const onUp = () => {
      document.removeEventListener('pointermove', onMove);
      document.removeEventListener('pointerup', onUp);
      document.removeEventListener('pointercancel', onUp);
    };
    document.addEventListener('pointermove', onMove);
    document.addEventListener('pointerup', onUp);
    document.addEventListener('pointercancel', onUp);
  };

  return (
    <div class={`app${sidebarCollapsed.value ? ' side-collapsed' : ''}`}>
      <Sidebar />
      {sideOpen.value && <div class="scrim" onClick={() => (sideOpen.value = false)} />}
      <div class="main">
        <TabBar />
        {/* Hidden, not removed: what was typed in a pane survives a visit to the statistics or board. */}
        <main ref={panesRef}
          class={`panes n${panes.value.length} mode-${mode}${hasMax ? ' has-max' : ''}`}
          style={hasSplit ? ({ '--split': `${(ratio * 100).toFixed(2)}%` } as any) : undefined}
          aria-label="Sessões" hidden={statsOpen.value || boardOpen.value}>
          {panes.value.map((k) => <Pane key={k} k={k} />)}
          {hasSplit && (
            <div class="resizer" role="separator" aria-orientation="vertical" aria-label="Redimensionar painéis"
              onPointerDown={startResize} />
          )}
        </main>
        {boardOpen.value && <Board />}
        {statsOpen.value && <Stats />}
      </div>
      <ProjectPicker />
      <CommandPalette />
      <DiffView />
      <DialogHost />
    </div>
  );
}
