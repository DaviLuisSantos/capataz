import { untracked, useSignalEffect } from '@preact/signals';
import { useEffect } from 'preact/hooks';
import { DialogHost } from './Dialog';
import { Pane } from './Pane';
import { ProjectPicker } from './ProjectPicker';
import { Sidebar, sideOpen } from './Sidebar';
import { Stats } from './Stats';
import { TabBar } from './TabBar';
import { STATS_HASH, focused, newSession, panes, start, statsOpen, syncStreams, threadOfKey } from './store';

export function App() {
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
      } else if (e.key === 'Escape' && sideOpen.value && !document.querySelector('.modal-back')) sideOpen.value = false;
    };
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
  }, []);

  return (
    <div class="app">
      <Sidebar />
      {sideOpen.value && <div class="scrim" onClick={() => (sideOpen.value = false)} />}
      <div class="main">
        <TabBar />
        {/* Hidden, not removed: what was typed in a pane survives a visit to the statistics. */}
        <main class={`panes n${panes.value.length}`} aria-label="Sessões" hidden={statsOpen.value}>
          {panes.value.map((k) => <Pane key={k} k={k} />)}
        </main>
        {statsOpen.value && <Stats />}
      </div>
      <ProjectPicker />
      <DialogHost />
    </div>
  );
}
