// Development-only page (dev.html): one JobBlock per fixture, to look at every ending without a server.
import { render } from 'preact';
import { useState } from 'preact/hooks';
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
import { JobBlock } from '../Job';
import * as store from '../store';
import { FINALS } from '../test/fixtures';
import { PRESETS } from '../theme';

// Nothing here may reach the server: buttons that would call it fail in place.
window.fetch = () => Promise.reject(new Error('Página de desenvolvimento: sem servidor.'));

const fixtures = Object.entries(FINALS);
store.jobs.value = fixtures.map(([, f]) => summaryOf(f.job));
store.jobsLoaded.value = true;
store.jobData.value = Object.fromEntries(fixtures.map(([, f]) => [f.job.id, {
  j: f.job, events: f.events, draft: '', calls: {}, live: {}, raw: [], marks: [], history: 'ready' as const,
}]));

const themes = PRESETS.map((p) => p.id);
const applyTheme = (id: (typeof themes)[number]) => store.setAppearance({ theme: id });

function Page() {
  const [error, setError] = useState('');
  return (
    <div style={{ height: '100vh', overflowY: 'auto', boxSizing: 'border-box', padding: '0 16px 64px' }}>
      <header style={{ position: 'sticky', top: 0, zIndex: 10, display: 'flex', gap: '8px', flexWrap: 'wrap', alignItems: 'center', padding: '10px 0', background: 'var(--g1)' }}>
        <strong>Tema</strong>
        {themes.map((id) => (
          <button key={id} type="button" class="btn btn-sm" onClick={() => applyTheme(id)}>{id}</button>
        ))}
        {error && <span class="msg-res t-bad" role="alert">{error}</span>}
      </header>
      <nav aria-label="Finais" style={{ display: 'flex', gap: '6px', flexWrap: 'wrap' }}>
        {fixtures.map(([key]) => (
          <button key={key} type="button" class="btn btn-sm"
            onClick={() => document.getElementById('final-' + key)?.scrollIntoView()}>{key}</button>
        ))}
      </nav>
      <main style={{ maxWidth: '860px', margin: '0 auto' }}>
        {fixtures.map(([key, f]) => (
          <article key={key} id={'final-' + key} style={{ paddingTop: '48px' }}>
            <h2 class="mono" style={{ fontSize: '13px', margin: '0 0 8px', color: 'var(--i3)' }}>{key}</h2>
            <JobBlock k={key} sum={summaryOf(f.job)}
              onDiff={() => setError('O diff precisa do servidor.')} onError={setError}
              onRetryWithPlan={() => setError('Reenviar precisa do servidor.')}
              onAdjustPlan={() => setError('Ajustar o plano precisa do app.')}
              onEditPrompt={() => setError('Editar precisa do app.')} />
          </article>
        ))}
      </main>
    </div>
  );
}

render(<Page />, document.getElementById('app')!);
