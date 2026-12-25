import { describe, expect, it } from 'vitest';
import type { AgentRow } from '../agents';
import { headline, progress, summary, tooMany } from './state';

const row = (id: string, over: Partial<AgentRow> = {}): AgentRow => ({
  id, role: 'worker', title: id, provider: 'codex', model: null, state: 'waiting', active: false, needsYou: false, action: '',
  startedAt: null, durationMs: null, dependsOn: [], swap: null, ...over,
});

const done = { state: 'done' } as const;
const running = { state: 'running', active: true } as const;

describe('visualizer state', () => {
  it('sums up the agents and their providers, the tests aside', () => {
    const rows = [
      row('lead', { role: 'lead', provider: 'claude' }), row('T1'), row('T2', { provider: 'dsh' }),
      row('tests', { role: 'tests', provider: null }),
    ];
    expect(summary(rows, 211_000)).toBe('3 agentes, 3 provedores, 3m31s');
  });

  it('says who is working and how many are done', () => {
    const scouts = [row('explorer', { role: 'scout', ...done })];
    expect([headline(scouts), progress(scouts)]).toEqual(['abrindo o pedido', '']);
    const rows = [...scouts, row('lead', { role: 'lead', ...done }), row('T1', running), row('T2')];
    expect([headline(rows), progress(rows)]).toEqual(['1 agente trabalhando', '1 de 3 prontos']);
  });

  it('with nobody working, says who the request waits for', () => {
    const lead = row('lead', { role: 'lead', startedAt: '2026-12-25T10:00:00Z', ...done });
    const quota = row('T1', { action: 'espera a cota de Codex' });
    expect(headline([{ ...lead, needsYou: true, action: 'espera a sua aprovação' }, quota])).toBe('espera a sua aprovação');
    expect(headline([lead, quota])).toBe('espera a cota de Codex');
    expect(headline([lead, row('T1')])).toBe('preparando a próxima etapa');
  });

  it('counts only the parts against the limit', () => {
    const parts = Array.from({ length: 8 }, (_, i) => row(`T${i + 1}`));
    const rows = [row('lead', { role: 'lead' }), ...parts];
    expect([tooMany(rows), tooMany([...rows, row('T9')])]).toEqual([false, true]);
  });
});
