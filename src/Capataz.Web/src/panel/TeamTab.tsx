import { useEffect, useState } from 'preact/hooks';
import { TeamConsoleHeader } from './team/TeamConsoleHeader';
import { TeamRuntimePanel } from './team/TeamRuntimePanel';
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

export function TeamTab({ k, thread, state }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  const [selectedTaskId, setSelectedTaskId] = useState<string | null>(null);
  const [highlightedMemberId, setHighlightedMemberId] = useState<string | null>(null);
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

  const onOpen = (sub: string) => {
    setActivityFilter(k, id, sub);
    openPanel(k, { ...state, jobId: id, tab: 'activity' });
  };

  return (
    <div class="team-panel">
      <TeamConsoleHeader id={id} onSelect={next => openPanel(k, { ...state, jobId: next })} />
      <TeamRuntimePanel id={id} selected={selectedTaskId} member={highlightedMemberId} onTask={sub => { setSelectedTaskId(sub); onOpen(sub); }} onMember={member => { setHighlightedMemberId(member); const task = job.plan?.subtasks.find(task => task.assignee === member); if (task) setSelectedTaskId(task.id); }} />
      <PlanReview job={job} />
      <TeamSummary items={items} />
      <TeamGraph key={job.id} k={k} job={job} items={items} onOpen={onOpen} onSelectTask={task => { setSelectedTaskId(task); setHighlightedMemberId(job.plan?.subtasks.find(item => item.id === task)?.assignee ?? null); }} />
      <TeamMembers job={job} items={items} onOpen={onOpen} highlightedMemberId={highlightedMemberId} />
      <TeamProgress items={items} onOpen={onOpen} />
      <PlanActions job={job} k={k} />
    </div>
  );
}
