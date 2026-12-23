import { describe, expect, it } from 'vitest';
import { usd4 } from '../fmt';
import { costText } from './DecisionsTab';

const role = { lead: 0, workers: 0, escalation: 0, repair: 0 };

describe('custo da conversa', () => {
  it('soma as revisões dos turnos e mostra a parte delas', () => {
    expect(costText([{ ...role, lead: 1, workers: 2, review: 0.5 }, undefined, { ...role, repair: 3, review: 0.25 }]))
      .toBe(`lead ${usd4(1)} · workers ${usd4(2)} · reparo ${usd4(3)} · revisão ${usd4(0.75)}`);
  });

  it('mostra o custo de um job em que só a revisão custou, e nada quando nada custou', () => {
    expect(costText([{ ...role, review: 0.5 }])).toBe(`lead ${usd4(0)} · workers ${usd4(0)} · revisão ${usd4(0.5)}`);
    expect(costText([role])).toBe('');
  });
});
