import { describe, expect, it } from 'vitest';
import { fromTurnMode, modeAfterSend, toTurnMode, turnBody, TURN_MODES, type TurnMode } from './modes';
import type { ModeChoice, PlanChoice } from './types';

type Body = Record<string, unknown>;

const read = { question: true };
const only = { planOnly: true, skipPlan: false };
const withPlan = { skipPlan: false };
const direct = { skipPlan: true, escalateOnFailure: true };

// Same table as store.send.test.ts (without `race`, which the store adds itself).
// Only difference: auto + direct also sends question: false.
const choices: [ModeChoice, PlanChoice, Body, TurnMode][] = [
  ['auto', 'auto', {}, 'auto'],
  ['auto', 'plan-only', only, 'plan-only'],
  ['auto', 'plan', withPlan, 'plan'],
  ['auto', 'direct', { question: false, ...direct }, 'direct'],
  ['read', 'auto', read, 'talk'],
  ['read', 'plan-only', read, 'talk'],
  ['read', 'plan', read, 'talk'],
  ['read', 'direct', read, 'talk'],
  ['change', 'auto', { question: false }, 'change'],
  ['change', 'plan-only', { question: false, ...only }, 'plan-only'],
  ['change', 'plan', { question: false, ...withPlan }, 'plan'],
  ['change', 'direct', { question: false, ...direct }, 'direct'],
];

describe('turnBody', () => {
  const rows = choices.flatMap(([mode, plan, expected]) =>
    [0, 2].map((race) => ({ mode, plan, race, expected })));

  it.each(rows)('$mode + $plan, race $race', ({ mode, plan, race, expected }) => {
    expect(turnBody(mode, plan, race)).toEqual(expected);
  });
});

describe('turn modes', () => {
  it.each(choices)('%s + %s', (mode, plan, _body, turn) => {
    expect(toTurnMode(mode, plan)).toBe(turn);
  });

  it('round-trips every option', () => {
    for (const { id } of TURN_MODES) {
      const { mode, plan } = fromTurnMode(id);
      expect(toTurnMode(mode, plan)).toBe(id);
    }
    expect(fromTurnMode('direct')).toEqual({ mode: 'auto', plan: 'direct' });
  });

  it('lists the labels in order', () => {
    expect(TURN_MODES.map((m) => m.label)).toEqual(
      ['Auto', 'Só conversar', 'Alterar', 'Só planejar', 'Planejar e executar', 'Sem plano']);
  });

  it('keeps only read after a send', () => {
    expect(modeAfterSend('read')).toBe('read');
    expect(modeAfterSend('change')).toBe('auto');
    expect(modeAfterSend('auto')).toBe('auto');
  });
});
