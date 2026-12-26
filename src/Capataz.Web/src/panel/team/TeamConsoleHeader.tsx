import { t } from '../../i18n';

export function TeamConsoleHeader(): any {
  return (
    <header class="team-console-header">
      <h2>{t('job.teamConsoleHeader.title')}</h2>
      <div class="team-console-actions">
        <button type="button" class="btn btn-sm" onClick={() => {/* switch team view */}}>{t('job.teamConsoleHeader.activeTeams')}</button>
        <button type="button" class="btn btn-sm" onClick={() => {/* show archived teams */}}>{t('job.teamConsoleHeader.archivedTeams')}</button>
      </div>
    </header>
  );
}