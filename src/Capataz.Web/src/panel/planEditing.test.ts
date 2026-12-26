import { expect, it } from 'vitest';
import type { Plan } from '../types';
import { planEditPayload, removePlanTask } from './planEditing';

it('builds a full edited plan without dropping its contract fields or retaining removed dependencies', () => {
  const plan: Plan = {
    summary: 'Keep the complete contract', atomic: false,
    subtasks: [
      { id: 'old', title: 'Removed', worker: 'codex' },
      { id: 'edit', title: 'Implement', description: 'Change files', acceptance: 'Checks pass', worker: 'codex',
        files: ['src/a.ts'], dependsOn: ['old'], model: ' model ', effort: ' high ', rolePrompt: ' Review carefully ',
        verifyAlone: false, decisions: ['Preserve API'], contextFiles: ['src/b.ts'],
        assignee: 'developer', kind: 'implementation', objective: 'Ship', inScope: ['src/a.ts'], verify: 'npm test' },
      { id: 'new', title: 'Added', worker: 'codex', dependsOn: ['edit'] },
    ],
  };
  const payload = planEditPayload(removePlanTask(plan, 'old'), { edit: 'dsh' });
  expect(payload.summary).toBe(plan.summary);
  expect(payload.subtasks).toHaveLength(2);
  expect(payload.subtasks[0]).toEqual({
    ...plan.subtasks[1], worker: 'dsh', dependsOn: [], model: 'model', effort: 'high', rolePrompt: 'Review carefully',
  });
  expect(payload.subtasks[1]).toMatchObject({ id: 'new', files: [], dependsOn: ['edit'], model: null, effort: null, rolePrompt: null });
  expect(plan.subtasks[1].dependsOn).toEqual(['old']);
});
