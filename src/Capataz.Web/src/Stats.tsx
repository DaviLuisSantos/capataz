import { useEffect, useState } from 'preact/hooks';
import type { ComponentChildren } from 'preact';
import { getJson } from './api';
import { downloadText } from './download';
import { dec2, dur, providerLabel, usd2, usd4, whenLong, workerFull } from './fmt';
import { ROLE_LABEL } from './labels';
import { monthTitle } from './quotaHistory';
import { hasNormal, QuotaCards } from './Quotas';
import { monthSummary } from './statsSummary';
import { budget, openSession,refreshHeader, loadExtra, threadOfJob } from './store';
import type { AdvisorReport, StatsReport, Totals } from './types';
import { Chip } from './ui';

const nf0 = new Intl.NumberFormat('pt-BR', { maximumFractionDigits: 0 });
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

const NO_DATA = 'Sem dados no período. Escolha outro mês ou faça um pedido.';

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

interface Row { key: string; name: string; totals: Totals; jobs?: number }

/** One line per role, worker or day; the bar compares tokens against the largest line. */
function TotalsTable({ first, rows, withJobs = false }: { first: string; rows: Row[]; withJobs?: boolean }) {
  if (rows.length === 0) return <p class="muted">{NO_DATA}</p>;
  const max = Math.max(...rows.map((r) => tokensOf(r.totals)));
  const head = [first, ...(withJobs ? ['Pedidos'] : []), 'Chamadas', 'Tokens', 'Cache', 'Sem uso', 'Dinheiro', 'Assinatura', 'Duração'];
  return (
    <Table head={head}>
      {rows.map(({ key, name, totals: t, jobs }) => (
        <tr key={key}>
          <th scope="row">{name}</th>
          {withJobs && <td>{num(jobs)}</td>}
          <td>{num(t.calls)}</td>
          <td class="bar-cell" title={`entrada ${num(t.inputTokens)} · saída ${num(t.outputTokens)}`}>
            {num(tokensOf(t))}
            <Meter value={tokensOf(t)} max={max} />
          </td>
          <td title="tokens lidos do cache · tokens escritos no cache">
            {num(t.cachedInputTokens)}
            <div class="cell-sub">escrito {num(t.cacheWriteInputTokens)}</div>
          </td>
          <td class={t.callsWithoutUsage ? 't-warn' : undefined}>{num(t.callsWithoutUsage)}</td>
          <td>{usd4(t.cost.moneyUsd)}</td>
          <td>{usd4(t.cost.subscriptionEquivalentUsd)}</td>
          <td>{dur(t.durationMs)}</td>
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
    <Table head={[first, 'Chamadas']}>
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
  const t = r.total;
  const paidProviders = (r.byProvider ?? []).filter((p) => p.paid);
  const providerRows: Row[] = paidProviders.map((p) => ({
    key: p.provider,
    name: providerLabel(p.provider),
    totals: p.totals,
  }));
  if (paidProviders.length > 0) {
    providerRows.push({
      key: '__total_api__',
      name: 'Total API',
      totals: sumTotals(paidProviders.map((p) => p.totals)),
    });
  }
  return (
    <>
      <div class="tiles">
        <Tile label="Pedidos" value={num(r.jobs)}>{`${num(r.approved)} aprovados`}</Tile>
        <Tile label="Aprovação" value={r.jobs ? pct(r.approvalRate) : '—'}>pedidos entregues sem precisar de correção sua</Tile>
        <Tile label="Dinheiro" value={usd2(t.cost.moneyUsd)}>Cobrado por uso</Tile>
        <Tile label="Equivalente de assinatura" value={usd2(t.cost.subscriptionEquivalentUsd)}>Estimativa, não é cobrado</Tile>
        <Tile label="Chamadas" value={num(t.calls)}>
          {t.callsWithoutUsage == null ? null
            : <span class={t.callsWithoutUsage ? 't-warn' : undefined}>{`${num(t.callsWithoutUsage)} sem dados de uso`}</span>}
        </Tile>
        <Tile label="Tokens" value={num(tokensOf(t))}>{`entrada ${num(t.inputTokens)} · saída ${num(t.outputTokens)}`}</Tile>
        <Tile label="Cache lido" value={num(t.cachedInputTokens)}>{`escrito ${num(t.cacheWriteInputTokens)}`}</Tile>
        <Tile label="Duração das chamadas" value={dur(t.durationMs)} />
      </div>

      <section>
        <h2>Por papel</h2>
        <TotalsTable first="Papel" rows={[
          { key: 'lead', name: ROLE_LABEL.lead, totals: r.byRole.lead },
          { key: 'workers', name: ROLE_LABEL.workers, totals: r.byRole.workers },
          { key: 'escalation', name: ROLE_LABEL.escalation, totals: r.byRole.escalation },
        ]} />
      </section>

      <section>
        <h2>Por executor</h2>
        <TotalsTable first="Executor" rows={r.byWorker.map((w) => ({
          key: `${w.worker}:${w.paid}`, name: `${workerFull(w.worker)} · ${w.paid ? 'pago' : 'assinatura'}`, totals: w.totals,
        }))} />
      </section>

      {providerRows.length > 0 && (
        <section>
          <h2>Por provider (API)</h2>
          <TotalsTable first="Provider" rows={providerRows} />
        </section>
      )}

      <section>
        <h2>Por dia (UTC)</h2>
        <TotalsTable first="Dia" withJobs rows={r.byDay.map((d) => ({
          key: d.date, name: d.date.split('-').reverse().join('/'), totals: d.totals, jobs: d.jobs,
        }))} />
      </section>

      <div class="stats-cols">
        <section>
          <h2>{ROLE_LABEL.lead}</h2>
          {r.lead ? (
            <>
              <p>{`Planos: ${num(r.lead.plans)} · turnos: ${num(r.lead.turns)} · planos do Codex: ${num(r.lead.codexPlans)}`}</p>
              <p class="muted">{`Cache lido ${num(r.lead.cacheReadTokens)} · escrito ${num(r.lead.cacheWriteTokens)}`}</p>
              <Counts first="Modelo (planos)" counts={r.lead.plansByModel} />
            </>
          ) : <p class="muted">{NO_DATA}</p>}
        </section>
        <section>
          <h2>Rotas</h2>
          {r.routes ? (
            <>
              <p>{`Chamadas com rota: ${num(r.routes.calls)} · fora do planejado: ${num(r.routes.diverged)}`}</p>
              <Counts first="Motivo" counts={r.routes.byReason} />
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
        <Chip tone={a.readyToEnable ? 'ok' : 'muted'}>{a.readyToEnable ? 'pronto para ligar' : 'ainda não está pronto para ligar'}</Chip>
      </div>
      <p>{`Decisões: ${num(a.decisions)} · concordância: ${num(a.agreed)} (${a.decisions ? pct(a.rate) : '—'}) · Claude no lugar de um mais barato: ${num(a.claudeOverCheap)}`}</p>
      {a.byRule.length > 0 && (
        <Table head={['Regra', 'Decisões', 'Concordaram']}>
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
          <p class="muted">{`Divergências mais recentes (${recent.length} de ${a.divergences.length})`}</p>
          <Table head={['Quando', 'Sugerido', 'Escolhido', 'Regra']}>
            {recent.map((d) => (
              <tr key={d.jobId}>
                <th scope="row"><button type="button" class="link-btn" title="Abrir o pedido" onClick={() => openJob(d.jobId)}>{whenLong(d.at)}</button></th>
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
      <div class="card-meta">{has ? `limite ${format(limit)}` : 'sem limite'}</div>
      {has && <Meter value={used ?? 0} max={limit} tone={frac >= 1 ? 'full' : frac >= 0.8 ? 'warn' : ''} />}
    </div>
  );
}

/** Always the present state, whatever month is selected. */
function Budget() {
  const b = budget.value;
  return (
    <section>
      <h2>Orçamento e cotas (agora)</h2>
      {b ? (
        <>
          {(b.moneyBlocked || b.claudeBlocked) && (
            <div class="row-btns">
              {b.moneyBlocked && <Chip tone="bad">dinheiro bloqueado</Chip>}
              {b.claudeBlocked && <Chip tone="bad">Claude bloqueado</Chip>}
            </div>
          )}
          <div class="tiles">
            <Limit label={`Dinheiro no mês${b.month ? ` (${b.month})` : ''}`} used={b.moneySpentUsd} limit={b.moneyLimitUsd} format={(n) => 'US$ ' + dec2(n)} />
            <Limit label="Chamadas do Claude hoje" used={b.claudeCallsToday} limit={b.claudeCallsPerDay} format={num} />
            <Limit label="Chamadas do Claude na semana" used={b.claudeCallsThisWeek} limit={b.claudeCallsPerWeek} format={num} />
            <Tile label="Equivalente de assinatura no mês" value={usd2(b.subscriptionEquivalentUsd)} />
          </div>
          {b.moneyByProvider && b.moneyByProvider.length > 0 && (
            <div class="tiles">
              {b.moneyByProvider.map((p) => (
                <Tile key={p.provider} label={`${providerLabel(p.provider)} no mês`} value={usd2(p.spentUsd)}>
                  {`${num(p.calls)} ${p.calls === 1 ? 'chamada' : 'chamadas'}`}
                </Tile>
              ))}
            </div>
          )}
        </>
      ) : <p class="muted">Orçamento indisponível.</p>}
      {hasNormal() && <p class="muted">O traço é o seu normal: a média no mesmo ponto da janela, nas últimas 4 janelas completas.</p>}
      <QuotaCards />
    </section>
  );
}

type StatsTab = 'now' | 'month';

export function Stats() {
  const [tab, setTab] = useState<StatsTab>('now');
  const [month, setMonth] = useState(currentMonth);
  const [version, setVersion] = useState(0);
  const query = periodQuery(month);
  const stats = useReport<StatsReport>('/stats' + query, version);
  const advisor = useReport<AdvisorReport>('/stats/advisor' + query, version);

  // `/budget` and the quotas are the same signals the sidebar shows, polled by the store.
  useEffect(() => { refreshHeader(); }, [version]);

  const tabs: { id: StatsTab; label: string }[] = [
    { id: 'now', label: 'Cotas agora' },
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
    if (stats.data) downloadText(`capataz-${month}.md`, monthSummary(stats.data, monthTitle(month, '')));
  };

  return (
    <section class="stats" aria-label="Estatísticas">
      <div class="stats-inner">
        <div class="stats-head">
          <h1>Estatísticas</h1>
          <button type="button" class="btn" disabled={!stats.data} onClick={exportMonth}>Exportar resumo (.md)</button>
          <button type="button" class="btn" onClick={() => setVersion(version + 1)}>Atualizar</button>
        </div>

        <div class="stats-tabs" role="tablist" aria-label="Estatísticas" onKeyDown={onTabKey}>
          {tabs.map((t) => (
            <button key={t.id} type="button" role="tab" id={`stats-tab-${t.id}`} aria-controls={`stats-panel-${t.id}`}
              aria-selected={tab === t.id} tabIndex={tab === t.id ? 0 : -1} onClick={() => setTab(t.id)}>
              {t.label}
            </button>
          ))}
        </div>

        <div class="stats-panel" role="tabpanel" id="stats-panel-now" aria-labelledby="stats-tab-now" hidden={tab !== 'now'}>
          <Budget />
        </div>

        <div class="stats-panel" role="tabpanel" id="stats-panel-month" aria-labelledby="stats-tab-month" hidden={tab !== 'month'}>
          <div class="stats-head">
            <button type="button" class="btn" aria-label="Mês anterior" title="Mês anterior"
              onClick={() => setMonth(shiftMonth(month, -1))}>‹</button>
            <span aria-live="polite" title="Mês em UTC">{monthTitle(month, '')}</span>
            <button type="button" class="btn" aria-label="Próximo mês" title="Próximo mês" disabled={month >= currentMonth()}
              onClick={() => setMonth(shiftMonth(month, 1))}>›</button>
          </div>

          {stats.error ? <p class="warn-band" role="alert">Não consegui ler as estatísticas: {stats.error}</p>
            : stats.data ? <Report r={stats.data} /> : <p class="muted" role="status">Carregando…</p>}

          <section>
            <h2>Assessor</h2>
            {advisor.error ? <p class="warn-band" role="alert">Não consegui ler o assessor: {advisor.error}</p>
              : advisor.data ? <Advisor a={advisor.data} /> : <p class="muted" role="status">Carregando…</p>}
          </section>
        </div>
      </div>
    </section>
  );
}
