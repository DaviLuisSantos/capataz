// The month's report as Markdown, for the export button of the statistics screen.
import { dur, usd, workerFull } from './fmt';
import { locale, t } from './i18n';
import { ROLE_LABEL } from './labels';
import type { StatsReport, Totals } from './types';

const nf0 = new Intl.NumberFormat(locale(), { maximumFractionDigits: 0 });

function table(first: string, rows: { name: string; totals: Totals }[]): string[] {
  if (rows.length === 0) return [t('boards.summary.noData')];
  return [
    t('boards.summary.header', { first }),
    '| --- | ---: | ---: | ---: | ---: | ---: |',
    ...rows.map(({ name, totals }) => '| ' + [
      name,
      nf0.format(totals.calls),
      nf0.format(totals.inputTokens + totals.outputTokens),
      usd(totals.cost.moneyUsd),
      usd(totals.cost.subscriptionEquivalentUsd),
      dur(totals.durationMs),
    ].join(' | ') + ' |'),
  ];
}

const OUTCOME_KEYS = {
  used: 'boards.stats.outcomeUsed',
  answered: 'boards.stats.outcomeAnswered',
  pending: 'boards.stats.outcomePending',
  discarded: 'boards.stats.outcomeDiscarded',
  failed: 'boards.stats.outcomeFailed',
  experiment: 'boards.stats.outcomeExperiment',
  none: 'boards.stats.outcomeNone',
} as const;

/** The destinations with something in them, named for reading; an older server sends none. */
export function outcomeRows(r: StatsReport): { key: string; name: string; jobs: number; totals: Totals }[] {
  return (r.byOutcome ?? [])
    .filter((o) => o.jobs > 0 || o.totals.calls > 0)
    .map((o) => {
      const key = OUTCOME_KEYS[o.outcome as keyof typeof OUTCOME_KEYS];
      return { key: o.outcome, name: key ? t(key) : o.outcome, jobs: o.jobs, totals: o.totals };
    });
}

export function monthSummary(r: StatsReport, title: string): string {
  const outcomes = outcomeRows(r);
  const total = r.total;
  const rate = r.jobs ? ` (${nf0.format(r.approvalRate * 100)}%)` : '';
  const perApproved = r.approved
    ? t('boards.summary.perApprovedValue', {
      money: usd(total.cost.moneyUsd / r.approved), subscription: usd(total.cost.subscriptionEquivalentUsd / r.approved),
    })
    : '—';
  return [
    `# Capataz: ${title}`,
    '',
    t('boards.summary.requests', { n: nf0.format(r.jobs) }),
    t('boards.summary.approved', { n: nf0.format(r.approved), rate }),
    t('boards.summary.money', { value: usd(total.cost.moneyUsd) }),
    t('boards.summary.subscription', { value: usd(total.cost.subscriptionEquivalentUsd) }),
    t('boards.summary.perApproved', { value: perApproved }),
    t('boards.summary.calls', { n: nf0.format(total.calls) }),
    t('boards.summary.duration', { value: dur(total.durationMs) }),
    '',
    t('boards.summary.byRole'),
    '',
    ...table(t('boards.summary.role'), [
      { name: ROLE_LABEL.lead, totals: r.byRole.lead },
      { name: ROLE_LABEL.workers, totals: r.byRole.workers },
      { name: ROLE_LABEL.escalation, totals: r.byRole.escalation },
    ]),
    '',
    t('boards.summary.byWorker'),
    '',
    ...table(t('boards.summary.worker'), r.byWorker.map((w) => ({
      name: `${workerFull(w.worker)} · ${w.paid ? t('boards.summary.paid') : t('boards.summary.plan')}`, totals: w.totals,
    }))),
    '',
    ...(outcomes.length === 0 ? [] : [
      t('boards.summary.byOutcome'),
      '',
      ...table(t('boards.summary.outcome'), outcomes.map((o) => ({
        name: o.jobs ? t('boards.summary.outcomeJobs', { outcome: o.name, n: nf0.format(o.jobs) }) : o.name, totals: o.totals,
      }))),
      '',
      t('boards.stats.pendingHelp'),
      '',
    ]),
  ].join('\n');
}
