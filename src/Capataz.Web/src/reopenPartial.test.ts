import {it,expect} from 'vitest';
import {summaryOf,statusOf,attentionOf} from './derive';
import {sessionReason} from './sessionList';
import {FINALS} from './test/fixtures';

it.each([true,false])('simulate reopen noChanges %s', (noChanges) => {
  const stored = JSON.parse(JSON.stringify({...FINALS.approved.job,status:'completed',unverified:true,partial:'commit pendente',noChanges}));
  const summary = summaryOf(stored);
  expect(summary.partial).toBe('commit pendente');
  expect(statusOf(summary).tone).toBe('warn');
  expect(sessionReason(summary,attentionOf(summary,()=>false,()=>false))).toBe('parcial');
});
