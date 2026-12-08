import { untracked, useSignalEffect } from '@preact/signals';
import { useEffect, useRef } from 'preact/hooks';
import { DialogHost } from './Dialog';
import { Pane } from './Pane';
import { ProjectPicker } from './ProjectPicker';
import { Sidebar, sideOpen } from './Sidebar';
import { Stats } from './Stats';
import { TabBar } from './TabBar';
import {
  STATS_HASH, focused, layoutMode, maximizedPane, newSession, panes, setSplitRatio,
  sidebarCollapsed, splitRatios, start, statsOpen, syncStreams, threadOfKey, toggleSidebar,
} from './store';

export function App() {
  const panesRef = useRef<HTMLElement>(null);

  useEffect(() => { start(); }, []);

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
    else if (t) history.replaceState(null, '', '#/fio/' + encodeURIComponent(t.rootId));
    else if (location.hash === STATS_HASH) history.replaceState(null, '', location.pathname + location.search);
  });

  useEffect(() => {
    const onHash = () => { statsOpen.value = location.hash === STATS_HASH; };
    window.addEventListener('hashchange', onHash);
    return () => window.removeEventListener('hashchange', onHash);
  }, []);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey && e.key.toLowerCase() === 'k') {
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
          focused.value = target;
        }
      } else if (e.key === 'Escape') {
        if (sideOpen.value && !document.querySelector('.modal-back')) sideOpen.value = false;
        else if (maximizedPane.value && !document.querySelector('.modal-back, .diffpanel')) maximizedPane.value = null;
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
        {/* Hidden, not removed: what was typed in a pane survives a visit to the statistics. */}
        <main ref={panesRef}
          class={`panes n${panes.value.length} mode-${mode}${hasMax ? ' has-max' : ''}`}
          style={hasSplit ? ({ '--split': `${(ratio * 100).toFixed(2)}%` } as any) : undefined}
          aria-label="Sessões" hidden={statsOpen.value}>
          {panes.value.map((k) => <Pane key={k} k={k} />)}
          {hasSplit && (
            <div class="resizer" role="separator" aria-orientation="vertical" aria-label="Redimensionar painéis"
              onPointerDown={startResize} />
          )}
        </main>
        {statsOpen.value && <Stats />}
      </div>
      <ProjectPicker />
      <DialogHost />
    </div>
  );
}
