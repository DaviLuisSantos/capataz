import { useEffect, useState } from 'preact/hooks';
import { getJson, sendJson } from '../../api';
import { t } from '../../i18n';
import { jobData, loadHistory, resumeJob } from '../../store';

interface Message { id: string; from: string; to: string; body: string; sentAt: string; readAt?: string | null }
interface Status {
  teamStatus: string | null; reviewRound: number; maxReviewRounds: number;
  members: { id: string; role: string; worker?: string }[];
  unreadMessages: Record<string, number>;
  verdicts: Record<string, { verdict: string; summary: string; findings: { message: string; file: string }[] }>;
  coverageMatrix: { id: string; objective?: string; acceptance: string; verify?: string; kind?: string; verdict?: string }[];
}
export function TeamRuntimePanel({ id, selected, member, onTask, onMember }: { id: string; selected: string | null; member: string | null; onTask: (id: string) => void; onMember: (id: string) => void }) {
  const [status, setStatus] = useState<Status | null>(null);
  const [messages, setMessages] = useState<Message[]>([]);
  const [error, setError] = useState('');
  const data = jobData.value[id];
  const tasks = new Set(data?.j?.plan?.subtasks.filter(task => task.assignee === member).map(task => task.id) ?? []);
  const conversation = data?.raw.filter(line => !!line.subtaskId && tasks.has(line.subtaskId)) ?? [];
  useEffect(() => { if (member && data?.history === 'none') void loadHistory(id); }, [id, member, data?.history]);
  useEffect(() => { let live = true; void getJson<Status>(`/jobs/${encodeURIComponent(id)}/team-status`).then(value => { if (live) setStatus(value); }).catch(reason => { if (live) setError(String(reason)); }); return () => { live = false; }; }, [id, selected, data?.events.length]);
  useEffect(() => { if (!member) return; let live = true; void getJson<Message[]>(`/jobs/${encodeURIComponent(id)}/messages?to=${encodeURIComponent(member)}`).then(value => { if (live) setMessages(value); }).catch(reason => { if (live) setError(String(reason)); }); return () => { live = false; }; }, [id, member, data?.events.length]);
  if (!status) return error ? <p role="alert">{error}</p> : null;
  return <section class="team-sec">
    {status.teamStatus === 'halted' && <div role="status">{t('job.console.halted')} <button onClick={() => void resumeJob(id).catch(reason => setError(String(reason)))}>{t('job.console.resume')}</button></div>}
    {status.teamStatus === 'escalated' && <div role="alert">{t('job.console.escalated')}{Object.entries(status.verdicts).map(([task, report]) => <p key={task}>{report.summary} {report.findings.map(finding => `${finding.file}: ${finding.message}`).join('; ')}</p>)}</div>}
    <p>{t('job.console.rounds', { round: status.reviewRound, max: status.maxReviewRounds })}</p>
    <div class="team-chips">{status.members.map(item => <button key={item.id} class={member === item.id ? 'selected' : ''} onClick={() => onMember(item.id)}>{item.id} · {item.role} <span>{status.unreadMessages[item.id] ?? 0}</span></button>)}</div>
    <table><caption>{t('job.console.coverage')}</caption><thead><tr><th>{t('job.console.task')}</th><th>{t('job.console.objective')}</th><th>{t('job.console.verify')}</th><th>{t('job.console.verdict')}</th></tr></thead><tbody>
      {status.coverageMatrix.map(task => <tr key={task.id} class={selected === task.id ? 'selected' : ''}><td><button onClick={() => onTask(task.id)}>{task.id}</button> <span class="badge">{task.kind}</span></td><td>{task.objective || task.acceptance}</td><td>{task.verify}</td><td><span class="badge">{status.verdicts[task.id]?.verdict ?? task.verdict}</span></td></tr>)}
    </tbody></table>
    {member && <div><h3>{t('job.console.messages', { member })}</h3>{messages.map(message => <article key={message.id}><strong>{message.from}</strong><p>{message.body}</p>{!message.readAt && <button onClick={() => void sendJson('POST', `/jobs/${encodeURIComponent(id)}/messages/${encodeURIComponent(message.id)}/read`).then(() => setMessages(current => current.map(item => item.id === message.id ? { ...item, readAt: new Date().toISOString() } : item))).catch(reason => setError(String(reason)))}>{t('job.console.markRead')}</button>}</article>)}</div>}
    {member && <div><h3>{t('job.console.conversation', { member })}</h3>{conversation.map(line => <pre key={line.key}>{line.text}</pre>)}</div>}
    {error && <p role="alert">{error}</p>}
  </section>;
}
