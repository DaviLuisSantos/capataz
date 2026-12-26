import { useEffect } from 'preact/hooks';
import { t } from '../i18n';
import { openPanel, type PanelState } from '../panel';
import { ensureJob, jobData, loadHistory } from '../store';
import type { Thread } from '../types';
import { setActivityFilter } from './ActivityTab';
import { PlanActions, PlanReview } from './team/PlanReview';
import { TeamGraph } from './team/TeamGraph';
import { TeamMembers, TeamProgress } from './team/TeamMembers';
import { TeamSummary } from './team/TeamSummary';
import { teamItems } from './teamGraph';

import { TeamConsoleHeader } from './team/TeamConsoleHeader';

export function TeamTab({ k, thread, state }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  const id = state.jobId ?? thread?.jobs.at(-1)?.id;
  const d = id ? jobData.value[id] : undefined;
  const job = d?.j;
  const missing = !!id && !job;
  useEffect(() => { if (missing) void ensureJob(id!); }, [id, missing]);

  // The last action of a finished request is only in its history.
  const needsHistory = !!job?.isTerminal && d?.history === 'none';
  useEffect(() => { if (needsHistory) void loadHistory(id!); }, [id, needsHistory]);

  if (!id || !job) {
    const summary = id ? thread?.jobs.find((j) => j.id === id) : undefined;
    if (summary?.status === 'planning') return <p class="muted">{t('job.teamTab.planning')}</p>;
    return <p class="muted">{t('job.teamTab.empty')}</p>;
  }

  const items = teamItems(job);
  if (items.length === 0) {
    if (job.status === 'planning') return <p class="muted">{t('job.teamTab.planning')}</p>;
    return <p class="muted">{t('job.teamTab.empty')}</p>;
  }

  const [highlightedMemberId, setHighlightedMemberId] = useState<string | null>(null);
  const [selectedTaskId, setSelectedTaskId] = useState<string | null>(null);

  const onOpen = (sub: string) => {
    setActivityFilter(k, id, sub);
    openPanel(k, { ...state, jobId: id, tab: 'activity' });
  };

  const onSelectMember = (memberId: string) => {
    setHighlightedMemberId(memberId);
    setSelectedTaskId(memberId);
    onOpen(memberId);
  };

  const onSelectTask = (taskId: string) => {
    setSelectedTaskId(taskId);
    const memberId = items.find((it) => it.id === taskId)?.worker ?? null;
    if (memberId) setHighlightedMemberId(memberId);
    onOpen(taskId);
  };

  return (
    <div class="team-panel">
      <TeamConsoleHeader k={k} thread={thread} state={state} />
      <PlanReview job={job} />
      <TeamSummary items={items} />
      <TeamGraph key={job.id} k={k} job={job} items={items} onOpen={onOpen} selectedTaskId={selectedTaskId} highlightedMemberId={highlightedMemberId} onSelectMember={onSelectMember} onSelectTask={onSelectTask} />
      <TeamMembers job={job} items={items} onOpen={onOpen} selectedTaskId={selectedTaskId} highlightedMemberId={highlightedMemberId} onSelectMember={onSelectMember} onSelectTask={onSelectTask} />
      <TeamProgress items={items} onOpen={onOpen} selectedTaskId={selectedTaskId} highlightedMemberId={highlightedMemberId} onSelectMember={onSelectMember} onSelectTask={onSelectTask} />
      <PlanActions job={job} k={k} />
    </div>
  );
}
