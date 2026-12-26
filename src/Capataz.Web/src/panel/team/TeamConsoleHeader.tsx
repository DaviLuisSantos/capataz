import { useEffect, useState } from 'preact/hooks';
import { getJson } from '../../api';
import { t } from '../../i18n';
import type { JobSummary } from '../../types';

export function TeamConsoleHeader({ id, onSelect }: { id: string; onSelect: (id: string) => void }) {
  const [list, setList] = useState<JobSummary[]>([]);
  const [archive, setArchive] = useState(false);
  const [workspace, setWorkspace] = useState('');
  useEffect(() => { let live = true; void getJson<JobSummary[]>('/jobs?limit=500').then(items => { if (live) setList(items); }).catch(() => {}); return () => { live = false; }; }, [id]);
  const spaces = [...new Set(list.map(job => job.workspaceId ?? job.repoPath))];
  const shown = list.filter(job => (job.teamProfile || job.id === id) && (archive || !job.isTerminal || job.id === id) && (!workspace || (job.workspaceId ?? job.repoPath) === workspace));
  return <header class="team-head">
    <select aria-label={t('job.console.workspace')} value={workspace} onChange={event => setWorkspace(event.currentTarget.value)}>
      <option value="">{t('job.console.allWorkspaces')}</option>
      {spaces.map(space => <option key={space} value={space}>{space}</option>)}
    </select>
    <label><input type="checkbox" checked={archive} onChange={event => setArchive(event.currentTarget.checked)} />{t('job.console.archived')}</label>
    <select aria-label={t('job.console.team')} value={id} onChange={event => onSelect(event.currentTarget.value)}>
      {shown.map(job => <option key={job.id} value={job.id}>{job.prompt.slice(0, 80)} · {job.status}</option>)}
    </select>
  </header>;
}
