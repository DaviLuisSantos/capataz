// English layer over ../orcamento.ts, keyed by the same option paths.
const SPEND = 'Spending limits';
const BILLING = 'Billing types and weights';
const PACE = 'Quota pacing';
const QUEUE = 'Waiting queue';

export const EN: Record<string, { label?: string; description?: string; group?: string }> = {
  'Budget.MonthlyMoneyUsd': { group: SPEND, label: 'Monthly paid cap (US$)', description: 'Limits how much pay-per-use workers can spend per month; leave empty for no limit.' },
  'Budget.ClaudeCallsPerDay': { group: SPEND, label: 'Claude calls per day', description: 'Maximum number of calls to Claude in one day; leave empty for no limit.' },
  'Budget.ClaudeCallsPerWeek': { group: SPEND, label: 'Claude calls per week', description: 'Maximum number of calls to Claude in one week; leave empty for no limit.' },
  'Budget.WarnFraction': { group: SPEND, label: 'Warn on reaching this budget fraction', description: 'Fraction of the budget from which Capataz warns that the limit is close.' },
  'Budget.SubscriptionWindowThreshold': { group: SPEND, label: 'Subscription window exhausted at', description: 'Used fraction of a subscription window from which the worker is treated as exhausted.' },
  'Budget.MoneyWorkers': { group: BILLING, label: 'Pay-per-use workers', description: 'Workers whose spend is charged in money on each use.' },
  'Budget.SubscriptionWorkers': { group: BILLING, label: 'Subscription workers', description: "Workers whose use is limited by a subscription's quota windows." },
  'Budget.QuotaWeights': { group: BILLING, label: 'Quota reserve for runs in progress', description: 'In fitted mode, a Claude run in progress already reserves the share of quota its tokens are expected to consume.' },
  'Budget.QuotaWeightsMinSamples': { group: BILLING, label: 'Minimum samples to compute the weights', description: 'Below this number of measured calls, the token weights of the quota reserve are not computed.' },
  'Router.WarnAtPercent': { group: PACE, label: 'Avoid the worker from', description: 'With this percentage of quota used, the router starts to prefer another worker.' },
  'Router.AvoidAtPercent': { group: PACE, label: 'Exclude the worker from', description: 'With this percentage of quota used, the worker is no longer a candidate.' },
  'Router.QuotaPacing': { group: PACE, label: 'Adjust limits to the window pace', description: 'The warning and exclusion limits rise as the quota window advances; when off, they stay fixed.' },
  'Router.PaceCeilingPercent': { group: PACE, label: 'Ceiling near quota reset', description: 'Usage percentage at which the worker is excluded just before the quota window resets.' },
  'Router.MinRemainingPercent': { group: PACE, label: 'Minimum remaining quota', description: 'With less real quota left than this, the worker is excluded whatever the pace; 0 turns it off.' },
  'Router.PreferIdleSubscription': { group: PACE, label: 'Use idle subscriptions first', description: 'Puts a subscription with spare quota ahead of pay-per-use workers.' },
  'Admission.PollSeconds': { group: QUEUE, label: 'Queue check interval', description: 'How often the queue looks at quotas and running jobs.' },
  'Admission.MaxWaitHours': { group: QUEUE, label: 'Maximum wait in the queue', description: 'After this time, the deferred job runs as soon as no other is running; 0 waits for idle quota with no deadline.' },
};
