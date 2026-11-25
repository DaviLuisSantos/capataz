import { untracked, useSignalEffect } from '@preact/signals';
import { useEffect } from 'preact/hooks';
import { DialogHost } from './Dialog';
import { Pane } from './Pane';
import { Sidebar, sideOpen } from './Sidebar';
import { TabBar } from './TabBar';
import { focused, newSession, panes, start, syncStreams, threadOfKey } from './store';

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
    if (t) history.replaceState(null, '', '#/fio/' + encodeURIComponent(t.rootId));
  });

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
        <main class={`panes n${panes.value.length}`} aria-label="Sessões">
          {panes.value.map((k) => <Pane key={k} k={k} />)}
        </main>
      </div>
      <DialogHost />
    </div>
  );
}
