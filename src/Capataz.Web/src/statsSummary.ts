// The month's report as Markdown, for the export button of the statistics screen.
import { dur, usd, workerFull } from './fmt';
import { ROLE_LABEL } from './labels';
import type { StatsReport, Totals } from './types';

const nf0 = new Intl.NumberFormat('pt-BR', { maximumFractionDigits: 0 });

function table(first: string, rows: { name: string; totals: Totals }[]): string[] {
  if (rows.length === 0) return ['Sem dados no período.'];
  return [
    `| ${first} | Chamadas | Tokens | Dinheiro | Assinatura | Duração |`,
    '| --- | ---: | ---: | ---: | ---: | ---: |',
    ...rows.map(({ name, totals: t }) => '| ' + [
      name,
      nf0.format(t.calls),
      nf0.format(t.inputTokens + t.outputTokens),
      usd(t.cost.moneyUsd),
      usd(t.cost.subscriptionEquivalentUsd),
      dur(t.durationMs),
    ].join(' | ') + ' |'),
  ];
}

export function monthSummary(r: StatsReport, title: string): string {
  const t = r.total;
  const rate = r.jobs ? ` (${nf0.format(r.approvalRate * 100)}%)` : '';
  const perApproved = r.approved
    ? `${usd(t.cost.moneyUsd / r.approved)} cobrado · ${usd(t.cost.subscriptionEquivalentUsd / r.approved)} de assinatura`
    : '—';
  return [
    `# Capataz: ${title}`,
    '',
    `- Pedidos: ${nf0.format(r.jobs)}`,
    `- Aprovados: ${nf0.format(r.approved)}${rate}`,
    `- Dinheiro cobrado: ${usd(t.cost.moneyUsd)}`,
    `- Equivalente de assinatura (estimativa, não é cobrado): ${usd(t.cost.subscriptionEquivalentUsd)}`,
    `- Custo por pedido aprovado: ${perApproved}`,
    `- Chamadas: ${nf0.format(t.calls)}`,
    `- Duração das chamadas: ${dur(t.durationMs)}`,
    '',
    '## Por papel',
    '',
    ...table('Papel', [
      { name: ROLE_LABEL.lead, totals: r.byRole.lead },
      { name: ROLE_LABEL.workers, totals: r.byRole.workers },
      { name: ROLE_LABEL.escalation, totals: r.byRole.escalation },
    ]),
    '',
    '## Por executor',
    '',
    ...table('Executor', r.byWorker.map((w) => ({
      name: `${workerFull(w.worker)} · ${w.paid ? 'pago' : 'assinatura'}`, totals: w.totals,
    }))),
    '',
  ].join('\n');
}
