import { signal } from '@preact/signals';
import { useEffect } from 'preact/hooks';
import { t } from '../i18n';
import type { PanelState } from '../panel';
import { workspaces } from '../store';

export function TeamConsoleHeader({ k, thread, state }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  const wsList = workspaces.value;

  return (
    <header class="team-console-header">
      <h2>{t('job.teamConsoleHeader.title')}</h2>
      <div class="team-console-tabs">
        {wsList.map((ws) => (
          <button
            key={ws.workspace.id}
            type="button"
            class={`team-console-tab ${state.workspaceId === ws.workspace.id ? 'selected' : ''}`}
            onClick={() => {/* switch workspace team view */}}
          >
            {ws.workspace.name}
          </button>
        ))}
      </div>
      <div class="team-console-actions">
        <button type="button" class="btn btn-sm" onClick={() => openPanel(k, { ...state, tab: 'team', jobId: undefined })}>{t('job.teamConsoleHeader.activeTeams')}</button>
        <button type="button" class="btn btn-sm" onClick={() => openPanel(k, { ...state, tab: 'team', jobId: undefined, archived: true })}>{t('job.teamConsoleHeader.archivedTeams')}</button>
      </div>
    </header>
  );
}