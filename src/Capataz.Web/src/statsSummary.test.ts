import { describe, expect, it } from 'vitest';
import { monthSummary } from './statsSummary';
import type { StatsReport, Totals } from './types';

const totals = (moneyUsd: number, calls: number): Totals => ({
  inputTokens: 1000, outputTokens: 500, cost: { moneyUsd, subscriptionEquivalentUsd: 4 }, durationMs: 65000, calls,
});

const report: StatsReport = {
  from: '2026-11-01T00:00:00Z',
  to: '2026-12-01T00:00:00Z',
  jobs: 4,
  approved: 2,
  approvalRate: 0.5,
  total: totals(3, 7),
  byRole: { lead: totals(1, 2), workers: totals(1.85, 5), escalation: totals(0, 0) },
  byWorker: [{ worker: 'codex', paid: false, totals: totals(0, 5) }],
  byDay: [],
};

describe('monthSummary', () => {
  it('writes the totals and the tables by role and executor', () => {
    const md = monthSummary(report, 'Novembro de 2026');
    expect(md).toContain('# Capataz: Novembro de 2026');
    expect(md).toContain('- Aprovados: 2 (50%)');
    expect(md).toContain('- Custo por pedido aprovado: US$ 1,50 cobrado · US$ 2,00 de assinatura');
    expect(md).toContain('| Planejamento | 2 | 1.500 | US$ 1,00 | US$ 4,00 | 1m05s |');
    expect(md).toContain('| Codex (codex) · assinatura | 5 |');
  });

  it('does not divide by zero in a month without requests', () => {
    const md = monthSummary({ ...report, jobs: 0, approved: 0, approvalRate: 0, byWorker: [] }, 'Outubro de 2026');
    expect(md).toContain('- Aprovados: 0\n');
    expect(md).toContain('- Custo por pedido aprovado: —');
    expect(md).not.toMatch(/NaN|Infinity|∞/);
  });
});
