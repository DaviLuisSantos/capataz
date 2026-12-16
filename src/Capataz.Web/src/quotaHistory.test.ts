import { describe, expect, it } from 'vitest';
import { deltaShort, deltaText, monthTitle, normalDelta, normalMark } from './quotaHistory';

describe('normalDelta and normalMark', () => {
  it('are null when the server does not send the field or has no history', () => {
    expect(normalDelta({ usedPercent: 40 })).toBeNull();
    expect(normalDelta({ usedPercent: 40, normalPercent: null })).toBeNull();
    expect(normalMark({})).toBeNull();
    expect(normalMark({ normalPercent: null })).toBeNull();
  });

  it('compare the usage with the normal', () => {
    expect(normalDelta({ usedPercent: 64, normalPercent: 52.2 })).toBe(12);
    expect(normalDelta({ usedPercent: 18, normalPercent: 41 })).toBe(-23);
    expect(normalDelta({ usedPercent: 120, normalPercent: 90 })).toBe(10);
  });

  it('put the mark on the free share', () => {
    expect(normalMark({ normalPercent: 30 })).toBe(70);
    expect(normalMark({ normalPercent: 0 })).toBe(100);
    expect(normalMark({ normalPercent: 130 })).toBe(0);
  });
});

describe('texts', () => {
  it('say how far from the normal', () => {
    expect(deltaText(12)).toBe('12 pontos acima do normal');
    expect(deltaText(-1)).toBe('1 ponto abaixo do normal');
    expect(deltaText(0)).toBe('igual ao normal');
  });

  it('point down when more than normal was used', () => {
    expect(deltaShort(12)).toBe('▼ 12');
    expect(deltaShort(-23)).toBe('▲ 23');
    expect(deltaShort(0)).toBe('= 0');
  });

  it('name the month, with the year only when it is another one', () => {
    expect(monthTitle('2026-12', '2026-12')).toBe('Dezembro');
    expect(monthTitle('2025-03', '2026-12')).toBe('Março de 2025');
  });
});
