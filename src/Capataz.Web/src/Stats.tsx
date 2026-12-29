import { useEffect, useState } from 'preact/hooks';
import type { ComponentChildren } from 'preact';
import { getJson } from './api';
import { downloadText } from './download';
import { ALL_INSTALLATIONS, installationOptions } from './fleet';
import { dec2, dur, providerLabel, usd2, usd4, whenLong, workerFull } from './fmt';
import { locale, t, tn } from './i18n';
import { ROLE_LABEL } from './labels';
import { monthTitle } from './quotaHistory';
import { hasNormal, QuotaCards } from './Quotas';
import { monthSummary, outcomeRows } from './statsSummary';
import { budget, openSession,refreshHeader, loadExtra, threadOfJob } from './store';
import type { ActivityStats, AdvisorReport, FleetStatus, StatsReport, Totals } from './types';
import { Chip } from './ui';

const nf0 = new Intl.NumberFormat(locale(), { maximumFractionDigits: 0 });
/** A field an older server does not send shows as a dash, not as zero. */
const num = (n: number | null | undefined) => (n == null ? '—' : nf0.format(n));
const pct = (rate: number) => nf0.format(rate * 100) + '%';
const tokensOf = (t: Totals) => t.inputTokens + t.outputTokens;

/** The period is a UTC month, as on the server. */
const currentMonth = () => new Date().toISOString().slice(0, 7);

function shiftMonth(month: string, by: number): string {
  const [y, m] = month.split('-').map(Number);
  return new Date(Date.UTC(y, m - 1 + by, 1)).toISOString().slice(0, 7);
}

const NO_DATA = t('boards.stats.noData');

function periodQuery(month: string): string {
  const [y, m] = month.split('-').map(Number);
  const from = new Date(Date.UTC(y, m - 1, 1)).toISOString();
  const to = new Date(Date.UTC(y, m, 1)).toISOString();
  return `?from=${encodeURIComponent(from)}&to=${encodeURIComponent(to)}`;
}

interface Loaded<T> { data: T | null; error: string }

function useReport<T>(url: string, version: number): Loaded<T> {
  const [state, setState] = useState<Loaded<T> & { url: string }>({ url, data: null, error: '' });
  useEffect(() => {
    let alive = true;
    getJson<T>(url).then(
      (data) => { if (alive) setState({ url, data, error: '' }); },
      (e: Error) => { if (alive) setState({ url, data: null, error: e.message }); },
    );
    return () => { alive = false; };
  }, [url, version]);
  // Never show one month's numbers under another's name.
  return state.url === url ? state : { data: null, error: '' };
}

function Tile({ label, value, children }: { label: string; value: string; children?: ComponentChildren }) {
  return (
    <div class="card">
      <div class="card-meta">{label}</div>
      <div class="tile-value">{value}</div>
      {children && <div class="card-meta">{children}</div>}
    </div>
  );
}

function Table({ head, children }: { head: string[]; children: ComponentChildren }) {
  return (
    <div class="table-wrap">
      <table>
        <thead><tr>{head.map((h) => <th key={h} scope="col">{h}</th>)}</tr></thead>
        <tbody>{children}</tbody>
      </table>
    </div>
  );
}

function Meter({ value, max, tone = '' }: { value: number; max: number; tone?: '' | 'warn' | 'full' }) {
  const width = max > 0 && value > 0 ? Math.min(100, Math.max(1, (value / max) * 100)) : 0;
  return <div class="bar" aria-hidden="true"><div class={`bar-fill${tone ? ' ' + tone : ''}`} style={{ width: `${width}%` }} /></div>;
}

const ACTIVITY_KEYS = {
  conversation: 'boards.stats.activityConversation',
  question: 'boards.stats.activityQuestion',
  planning: 'boards.stats.activityPlanning',
  code: 'boards.stats.activityCode',
  unclassified: 'boards.stats.activityUnclassified',
} as const;

interface Row { key: string; name: string; totals: Totals; jobs?: number; activity?: ActivityStats }

/** The bar compares tokens against the largest row. */
function TotalsTable({ first, rows, withJobs = false }: { first: string; rows: Row[]; withJobs?: boolean }) {
  if (rows.length === 0) return <p class="muted">{NO_DATA}</p>;
  const max = Math.max(...rows.map((r) => tokensOf(r.totals)));
  const withActivity = rows.some((r) => r.activity);
  const head = [
    first, ...(withJobs ? [t('boards.stats.requests')] : []), t('boards.stats.calls'), t('boards.stats.tokens'), t('boards.stats.cache'),
    t('boards.stats.noUsage'), t('boards.stats.money'), t('boards.stats.subscription'), t('boards.stats.duration'),
    ...(withActivity ? [t('boards.stats.averageLatency'), t('boards.stats.models')] : []),
  ];
  return (
    <Table head={head}>
      {rows.map(({ key, name, totals, jobs, activity }) => (
        <tr key={key}>
          <th scope="row">{name}</th>
          {withJobs && <td>{num(jobs)}</td>}
          <td>{num(totals.calls)}</td>
          <td class="bar-cell" title={t('boards.stats.inOut', { input: num(totals.inputTokens), output: num(totals.outputTokens) })}>
            {num(tokensOf(totals))}
            <Meter value={tokensOf(totals)} max={max} />
            {activity && <div class="cell-sub">{t('boards.stats.inOut', { input: num(totals.inputTokens), output: num(totals.outputTokens) })}</div>}
          </td>
          <td title={t('boards.stats.cacheHelp')}>
            {num(totals.cachedInputTokens)}
            <div class="cell-sub">{t('boards.stats.written', { n: num(totals.cacheWriteInputTokens) })}</div>
          </td>
          <td class={totals.callsWithoutUsage ? 't-warn' : undefined}>{num(totals.callsWithoutUsage)}</td>
          <td>{usd4(totals.cost.moneyUsd)}</td>
          <td>{usd4(totals.cost.subscriptionEquivalentUsd)}</td>
          <td>{dur(totals.durationMs)}</td>
          {activity && (
            <>
              <td>{dec2(activity.averageLatencyMs)}</td>
              <td>{activity.byModel.map((m) => <div key={m.model}>{m.model} ({num(m.totals.calls)})</div>)}</td>
            </>
          )}
        </tr>
      ))}
    </Table>
  );
}

/** Name and count pairs, largest first. */
function Counts({ first, counts }: { first: string; counts: Record<string, number> }) {
  const rows = Object.entries(counts).sort((a, b) => b[1] - a[1]);
  if (rows.length === 0) return null;
  const max = rows[0][1];
  return (
    <Table head={[first, t('boards.stats.calls')]}>
      {rows.map(([name, n]) => (
        <tr key={name}>
          <th scope="row">{name}</th>
          <td class="bar-cell">{num(n)}<Meter value={n} max={max} /></td>
        </tr>
      ))}
    </Table>
  );
}

function sumTotals(list: Totals[]): Totals {
  return list.reduce<Totals>((acc, t) => ({
    inputTokens: acc.inputTokens + t.inputTokens,
    outputTokens: acc.outputTokens + t.outputTokens,
    cost: {
      moneyUsd: acc.cost.moneyUsd + t.cost.moneyUsd,
      subscriptionEquivalentUsd: acc.cost.subscriptionEquivalentUsd + t.cost.subscriptionEquivalentUsd,
    },
    durationMs: acc.durationMs + t.durationMs,
    calls: acc.calls + t.calls,
    cachedInputTokens: (acc.cachedInputTokens ?? 0) + (t.cachedInputTokens ?? 0),
    cacheWriteInputTokens: (acc.cacheWriteInputTokens ?? 0) + (t.cacheWriteInputTokens ?? 0),
    callsWithoutUsage: (acc.callsWithoutUsage ?? 0) + (t.callsWithoutUsage ?? 0),
  }), {
    inputTokens: 0, outputTokens: 0, cost: { moneyUsd: 0, subscriptionEquivalentUsd: 0 },
    durationMs: 0, calls: 0, cachedInputTokens: 0, cacheWriteInputTokens: 0, callsWithoutUsage: 0,
  });
}

function Report({ r }: { r: StatsReport }) {
  const total = r.total;
  const outcomes = outcomeRows(r);
  const activities = (r.byActivity ?? []).filter((a) => a.jobs > 0 || a.totals.calls > 0).map((a) => {
    const key = ACTIVITY_KEYS[a.activity as keyof typeof ACTIVITY_KEYS];
    return { key: a.activity, name: key ? t(key) : a.activity, jobs: a.jobs, totals: a.totals, activity: a };
  });
  const paidProviders = (r.byProvider ?? []).filter((p) => p.paid);
  const providerRows: Row[] = paidProviders.map((p) => ({
    key: p.provider,
    name: providerLabel(p.provider),
    totals: p.totals,
  }));
  if (paidProviders.length > 0) {
    providerRows.push({
      key: '__total_api__',
      name: t('boards.stats.totalApi'),
      totals: sumTotals(paidProviders.map((p) => p.totals)),
    });
  }
  return (
    <>
      <div class="tiles">
        <Tile label={t('boards.stats.requests')} value={num(r.jobs)}>{t('boards.stats.approvedCount', { n: num(r.approved) })}</Tile>
        <Tile label={t('boards.stats.approval')} value={r.jobs ? pct(r.approvalRate) : '—'}>
          {t('boards.stats.approvalHelp')}
        </Tile>
        <Tile label={t('boards.stats.money')} value={usd2(total.cost.moneyUsd)}>{t('boards.stats.billed')}</Tile>
        <Tile label={t('boards.stats.subscriptionEquivalent')} value={usd2(total.cost.subscriptionEquivalentUsd)}>
          {t('boards.stats.estimate')}
        </Tile>
        <Tile label={t('boards.stats.calls')} value={num(total.calls)}>
          {total.callsWithoutUsage == null ? null
            : <span class={total.callsWithoutUsage ? 't-warn' : undefined}>{t('boards.stats.callsWithoutUsage', { n: num(total.callsWithoutUsage) })}</span>}
        </Tile>
        <Tile label={t('boards.stats.tokens')} value={num(tokensOf(total))}>
          {t('boards.stats.inOut', { input: num(total.inputTokens), output: num(total.outputTokens) })}
        </Tile>
        <Tile label={t('boards.stats.cacheRead')} value={num(total.cachedInputTokens)}>
          {t('boards.stats.written', { n: num(total.cacheWriteInputTokens) })}
        </Tile>
        <Tile label={t('boards.stats.callsDuration')} value={dur(total.durationMs)} />
      </div>

      <section>
        <h2>{t('boards.stats.byRole')}</h2>
        <TotalsTable first={t('boards.stats.role')} rows={[
          { key: 'lead', name: ROLE_LABEL.lead, totals: r.byRole.lead },
          { key: 'workers', name: ROLE_LABEL.workers, totals: r.byRole.workers },
          { key: 'escalation', name: ROLE_LABEL.escalation, totals: r.byRole.escalation },
        ]} />
      </section>

      <section>
        <h2>{t('boards.stats.byWorker')}</h2>
        <TotalsTable first={t('boards.stats.worker')} rows={r.byWorker.map((w) => ({
          key: `${w.worker}:${w.paid}`, name: `${workerFull(w.worker)} · ${w.paid ? t('boards.stats.paid') : t('boards.stats.plan')}`, totals: w.totals,
        }))} />
      </section>

      {outcomes.length > 0 && (
        <section>
          <h2>{t('boards.stats.byOutcome')}</h2>
          <TotalsTable first={t('boards.stats.outcome')} withJobs rows={outcomes} />
          <p class="muted">{t('boards.stats.pendingHelp')}</p>
        </section>
      )}

      {activities.length > 0 && (
        <section>
          <h2>{t('boards.stats.byActivity')}</h2>
          <TotalsTable first={t('boards.stats.activity')} withJobs rows={activities} />
        </section>
      )}

      {providerRows.length > 0 && (
        <section>
          <h2>{t('boards.stats.byProvider')}</h2>
          <TotalsTable first={t('boards.stats.provider')} rows={providerRows} />
        </section>
      )}

      <section>
        <h2>{t('boards.stats.byDay')}</h2>
        <TotalsTable first={t('boards.stats.day')} withJobs rows={r.byDay.map((d) => ({
          key: d.date, name: d.date.split('-').reverse().join('/'), totals: d.totals, jobs: d.jobs,
        }))} />
      </section>

      <div class="stats-cols">
        <section>
          <h2>{ROLE_LABEL.lead}</h2>
          {r.lead ? (
            <>
              <p>{t('boards.stats.leadTotals', { plans: num(r.lead.plans), turns: num(r.lead.turns), codex: num(r.lead.codexPlans) })}</p>
              <p class="muted">{t('boards.stats.leadCache', { read: num(r.lead.cacheReadTokens), written: num(r.lead.cacheWriteTokens) })}</p>
              <Counts first={t('boards.stats.modelPlans')} counts={r.lead.plansByModel} />
            </>
          ) : <p class="muted">{NO_DATA}</p>}
        </section>
        <section>
          <h2>{t('boards.stats.routes')}</h2>
          {r.routes ? (
            <>
              <p>{t('boards.stats.routeTotals', { calls: num(r.routes.calls), diverged: num(r.routes.diverged) })}</p>
              <Counts first={t('boards.stats.reason')} counts={r.routes.byReason} />
            </>
          ) : <p class="muted">{NO_DATA}</p>}
        </section>
      </div>
    </>
  );
}

async function openJob(id: string) {
  if (!threadOfJob.value.has(id)) await loadExtra(id);
  const t = threadOfJob.value.get(id);
  if (t) openSession(t.rootId);
}

const MAX_DIVERGENCES = 10;

function Advisor({ a }: { a: AdvisorReport }) {
  const recent = [...a.divergences].sort((x, y) => Date.parse(y.at) - Date.parse(x.at)).slice(0, MAX_DIVERGENCES);
  return (
    <>
      <div class="row-btns">
        <Chip tone={a.readyToEnable ? 'ok' : 'muted'}>{a.readyToEnable ? t('boards.stats.ready') : t('boards.stats.notReady')}</Chip>
      </div>
      <p>
        {t('boards.stats.decisionTotals', {
          decisions: num(a.decisions), agreed: num(a.agreed), rate: a.decisions ? pct(a.rate) : '—', over: num(a.claudeOverCheap),
        })}
      </p>
      {a.byRule.length > 0 && (
        <Table head={[t('boards.stats.rule'), t('boards.stats.decisions'), t('boards.stats.agreed')]}>
          {a.byRule.map((r) => (
            <tr key={r.rule}>
              <th scope="row">{r.rule}</th>
              <td>{num(r.decisions)}</td>
              <td class="bar-cell">{num(r.agreed)}<Meter value={r.agreed} max={r.decisions} /></td>
            </tr>
          ))}
        </Table>
      )}
      {recent.length > 0 && (
        <>
          <p class="muted">{t('boards.stats.divergences', { shown: recent.length, total: a.divergences.length })}</p>
          <Table head={[t('boards.stats.when'), t('boards.stats.suggested'), t('boards.stats.chosen'), t('boards.stats.rule')]}>
            {recent.map((d) => (
              <tr key={d.jobId}>
                <th scope="row"><button type="button" class="link-btn" title={t('boards.stats.openRequest')} onClick={() => openJob(d.jobId)}>{whenLong(d.at)}</button></th>
                <td>{d.suggested}</td>
                <td>{d.chosen}</td>
                <td>{d.rule}</td>
              </tr>
            ))}
          </Table>
        </>
      )}
    </>
  );
}

function Limit({ label, used, limit, format }: { label: string; used: number | undefined; limit: number | null | undefined; format: (n: number) => string }) {
  const has = limit != null && limit > 0;
  const frac = has ? (used ?? 0) / limit : 0;
  return (
    <div class="card">
      <div class="card-meta">{label}</div>
      <div class="tile-value">{used == null ? '—' : format(used)}</div>
      <div class="card-meta">{has ? t('boards.stats.limit', { limit: format(limit) }) : t('boards.stats.noLimit')}</div>
      {has && <Meter value={used ?? 0} max={limit} tone={frac >= 1 ? 'full' : frac >= 0.8 ? 'warn' : ''} />}
    </div>
  );
}

/** Always the present state, whatever month is selected. */
function Budget() {
  const b = budget.value;
  return (
    <section>
      <h2>{t('boards.stats.budgetTitle')}</h2>
      {b ? (
        <>
          {(b.moneyBlocked || b.claudeBlocked) && (
            <div class="row-btns">
              {b.moneyBlocked && <Chip tone="bad">{t('boards.stats.moneyBlocked')}</Chip>}
              {b.claudeBlocked && <Chip tone="bad">{t('boards.stats.claudeBlocked')}</Chip>}
            </div>
          )}
          <div class="tiles">
            <Limit label={t('boards.stats.moneyInMonth')}
              used={b.moneySpentUsd} limit={b.moneyLimitUsd} format={(n) => t('common.fmt.usd', { value: dec2(n) })} />
            <Limit label={t('boards.stats.claudeToday')} used={b.claudeCallsToday} limit={b.claudeCallsPerDay} format={num} />
            <Limit label={t('boards.stats.claudeWeek')} used={b.claudeCallsThisWeek} limit={b.claudeCallsPerWeek} format={num} />
            <Tile label={t('boards.stats.subscriptionMonth')} value={usd2(b.subscriptionEquivalentUsd)} />
            {b.moneyByProvider?.map((p) => (
              <Tile key={p.provider} label={t('boards.stats.providerMonth', { provider: providerLabel(p.provider) })} value={usd2(p.spentUsd)}>
                {tn('boards.stats.callCount', p.calls, { n: num(p.calls) })}
              </Tile>
            ))}
          </div>
        </>
      ) : <p class="muted">{t('boards.stats.budgetUnavailable')}</p>}
      {hasNormal() && <p class="muted">{t('boards.stats.normalMark')}</p>}
      <QuotaCards />
    </section>
  );
}

function Installations({ fleet }: { fleet: FleetStatus }) {
  const names = new Map(installationOptions(fleet).map((o) => [o.id, o.name]));
  return (
    <section>
      <h2>{t('boards.stats.installations')}</h2>
      <Table head={[t('boards.stats.installation'), t('boards.stats.version'), t('boards.stats.lastContact'), t('boards.stats.events')]}>
        {fleet.installations.map((i) => (
          <tr key={i.id}>
            <th scope="row">{names.get(i.id)}</th>
            <td>{i.version}</td>
            <td>{whenLong(i.lastSeenAt)}</td>
            <td>{num(i.events)}</td>
          </tr>
        ))}
      </Table>
    </section>
  );
}

function Sending({ sending }: { sending: NonNullable<FleetStatus['sending']> }) {
  const last = sending.lastSuccessAt ? whenLong(sending.lastSuccessAt) : t('boards.stats.neverSent');
  return sending.error
    ? <p class="warn-band" role="status">{t('boards.stats.sendFailed', { hub: sending.hub, error: sending.error, last })}</p>
    : <p class="muted">{t('boards.stats.sending', { hub: sending.hub, last })}</p>;
}

type StatsTab = 'now' | 'month';

export function Stats() {
  const [tab, setTab] = useState<StatsTab>('now');
  const [month, setMonth] = useState(currentMonth);
  const [version, setVersion] = useState(0);
  const query = periodQuery(month);
  const fleet = useReport<FleetStatus>('/fleet', version);
  const installations = installationOptions(fleet.data);
  const [picked, setPicked] = useState<string | null>(null);
  // Whoever gathers the data of several machines wants the sum; with one there is nothing to pick.
  const which = installations.length === 0 ? '' : picked ?? ALL_INSTALLATIONS;
  const stats = useReport<StatsReport>('/stats' + query + (which ? `&installation=${encodeURIComponent(which)}` : ''), version);
  const advisor = useReport<AdvisorReport>('/stats/advisor' + query, version);

  // `/budget` and the quotas are the same signals the sidebar shows, polled by the store.
  useEffect(() => { refreshHeader(); }, [version]);

  const tabs: { id: StatsTab; label: string }[] = [
    { id: 'now', label: t('boards.stats.tabNow') },
    { id: 'month', label: monthTitle(month, currentMonth()) },
  ];
  // Two tabs: either arrow goes to the other one.
  const onTabKey = (e: KeyboardEvent) => {
    if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
    e.preventDefault();
    const next = tab === 'now' ? 'month' : 'now';
    setTab(next);
    document.getElementById(`stats-tab-${next}`)?.focus();
  };

  const exportMonth = () => {
    // With the year always: the file is read outside this screen.
    const name = which === ALL_INSTALLATIONS ? t('boards.stats.allInstallations') : installations.find((i) => i.id === which)?.name;
    if (stats.data) downloadText(`capataz-${month}.md`, monthSummary(stats.data, monthTitle(month, '') + (name ? ` · ${name}` : '')));
  };

  return (
    <section class="stats" aria-label={t('boards.stats.title')}>
      <div class="stats-inner">
        <div class="stats-head">
          <h1>{t('boards.stats.title')}</h1>
          <button type="button" class="btn" disabled={!stats.data} onClick={exportMonth}>{t('boards.stats.export')}</button>
          <button type="button" class="btn" onClick={() => setVersion(version + 1)}>{t('boards.stats.reload')}</button>
        </div>

        <div class="stats-tabs" role="tablist" aria-label={t('boards.stats.title')} onKeyDown={onTabKey}>
          {tabs.map((item) => (
            <button key={item.id} type="button" role="tab" id={`stats-tab-${item.id}`} aria-controls={`stats-panel-${item.id}`}
              aria-selected={tab === item.id} tabIndex={tab === item.id ? 0 : -1} onClick={() => setTab(item.id)}>
              {item.label}
            </button>
          ))}
        </div>

        <div class="stats-panel" role="tabpanel" id="stats-panel-now" aria-labelledby="stats-tab-now" hidden={tab !== 'now'}>
          <Budget />
        </div>

        <div class="stats-panel" role="tabpanel" id="stats-panel-month" aria-labelledby="stats-tab-month" hidden={tab !== 'month'}>
          <div class="stats-head">
            <button type="button" class="btn" aria-label={t('boards.stats.previousMonth')} title={t('boards.stats.previousMonth')}
              onClick={() => setMonth(shiftMonth(month, -1))}>‹</button>
            <span aria-live="polite" title={t('boards.stats.utcMonth')}>{monthTitle(month, '')}</span>
            <button type="button" class="btn" aria-label={t('boards.stats.nextMonth')} title={t('boards.stats.nextMonth')} disabled={month >= currentMonth()}
              onClick={() => setMonth(shiftMonth(month, 1))}>›</button>
            {installations.length > 0 && (
              <select class="field" aria-label={t('boards.stats.installation')} value={which}
                onChange={(e) => setPicked(e.currentTarget.value)}>
                <option value={ALL_INSTALLATIONS}>{t('boards.stats.allInstallations')}</option>
                {installations.map((i, n) => (
                  <option key={i.id} value={i.id}>{n === 0 ? t('boards.stats.thisInstallation', { name: i.name }) : i.name}</option>
                ))}
              </select>
            )}
          </div>
          {fleet.data?.sending && <Sending sending={fleet.data.sending} />}

          {stats.error ? <p class="warn-band" role="alert">{t('boards.stats.readFailed', { error: stats.error })}</p>
            : stats.data ? <Report r={stats.data} /> : <p class="muted" role="status">{t('boards.stats.loading')}</p>}

          {installations.length > 0 && fleet.data && <Installations fleet={fleet.data} />}

          <section>
            <h2>{t('boards.stats.advisor')}</h2>
            {installations.length > 0 && <p class="muted">{t('boards.stats.advisorLocal')}</p>}
            {advisor.error ? <p class="warn-band" role="alert">{t('boards.stats.advisorFailed', { error: advisor.error })}</p>
              : advisor.data ? <Advisor a={advisor.data} /> : <p class="muted" role="status">{t('boards.stats.loading')}</p>}
          </section>
        </div>
      </div>
    </section>
  );
}
