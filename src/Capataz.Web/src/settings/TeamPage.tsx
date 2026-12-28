// "Equipe": who plans, runs, reviews and repairs, with which model, plus the quota and the few rules that matter.
import { batch } from '@preact/signals';
import { t, tn } from '../i18n';
import { usage } from '../store';
import { Icon } from '../ui';
import { SettingRow } from './SettingRow';
import { QuotaMeters } from './QuotaMeters';
import { PROVIDERS, liveFields, pendingAwareGet, quotaWindows } from './providers';
import { openAdvanced } from './route';
import {
  TEAM_RULES, chooseEffort, chooseModel, teamChanges, teamRows,
  type TeamContext, type TeamEdit, type TeamRow,
} from './team';
import { caps, editorContext, fieldAt, fieldErrors, items, pending, readOnly, readPath, revert, setPath, view } from './state';
import './base.css';
import './TeamPage.css';

function context(): TeamContext {
  const fields = view.value?.fields ?? [];
  return { fields: liveFields(fields, pending.value), get: pendingAwareGet(readPath, pending.value), caps: caps.value };
}

function applyEdits(edits: TeamEdit[]): void {
  batch(() => {
    for (const e of edits) {
      if (!('revert' in e)) { setPath(e.path, e.value); continue; }
      const f = fieldAt(e.path);
      if (f) revert(f);
      else editorContext().onRemovePending(e.path);
    }
  });
}

function Pick(p: { label: string; value: string; choices: { value: string; label: string }[]; disabled: boolean; onPick: (v: string) => void }) {
  return (
    <select class="team-select" aria-label={p.label} value={p.value} disabled={p.disabled}
      onChange={(e) => p.onPick((e.currentTarget as HTMLSelectElement).value)}>
      {p.choices.map((c) => <option key={c.value} value={c.value}>{c.label}</option>)}
    </select>
  );
}

function Row({ row, index, ctx }: { row: TeamRow; index: number; ctx: TeamContext }) {
  const off = readOnly.value || row.locked;
  const errors = row.paths.map((path) => fieldErrors.value[fieldAt(path)?.path ?? path]).filter((text): text is string => !!text);
  return (
    <div class="team-row" data-role={row.role}>
      <span class="team-num" aria-hidden="true">{index + 1}</span>
      <div class="team-text">
        <b>{row.title}</b>
        <p>{row.description}</p>
        {row.locked && <p class="team-note">{t('settings.team.locked')}</p>}
        {errors.map((text) => <p key={text} class="team-error" role="alert">{text}</p>)}
      </div>
      <div class="team-model">
        <Pick label={t('settings.team.modelOf', { role: row.title })} value={row.choice} choices={row.choices} disabled={off}
          onPick={(v) => applyEdits(chooseModel(ctx, row.role, v))} />
      </div>
      <div class="team-effort">
        {row.effort === null
          ? <span class="team-muted" aria-label={t('settings.team.effortNotApplicable', { role: row.title })}>—</span>
          : <Pick label={t('settings.team.effortOf', { role: row.title })} value={row.effort} choices={row.efforts} disabled={off}
            onPick={(v) => applyEdits(chooseEffort(ctx, row.role, v))} />}
      </div>
      <div class="team-reserve">
        <span class="team-reserve-label">{t('settings.team.reserveLabel')}</span>
        {row.reserve ?? <span class="team-muted">—</span>}
      </div>
      <button type="button" class="icon-btn team-open" onClick={() => openAdvanced(row.advanced)}
        aria-label={t('settings.team.openAdvancedOf', { role: row.title })} title={t('settings.team.openAdvanced')}>
        <Icon name="chevron" size={14} />
      </button>
    </div>
  );
}

function QuotaCard() {
  const shown = PROVIDERS.filter((p) => p.id === 'claude' || p.id === 'codex')
    .filter((p) => quotaWindows(p.usageId, usage.value ?? []).length > 0);
  return (
    <section class="set-card" aria-labelledby="team-quota">
      <h2 id="team-quota" class="set-card-title">{t('settings.team.quotaNow')}</h2>
      {shown.length === 0 && <p class="team-empty">{t('settings.team.noQuota')}</p>}
      {shown.map((p) => (
        <div key={p.id} class="set-row team-quota-row">
          <b>{p.name}</b>
          <QuotaMeters provider={p} />
        </div>
      ))}
    </section>
  );
}

const RULE_LABELS: Record<string, string> = {
  'budget.monthlymoneyusd': t('settings.team.monthlyCap'),
  'maxconcurrency': t('settings.team.concurrency'),
  'critic.autorepairblocking': t('settings.team.autoRepair'),
};

function RulesCard() {
  const rules = TEAM_RULES
    .map((path) => items.value.find((it) => it.f.path.toLowerCase() === path.toLowerCase()))
    .filter((it) => it !== undefined);
  return (
    <section class="set-card" aria-labelledby="team-rules">
      <h2 id="team-rules" class="set-card-title">{t('settings.team.rules')}</h2>
      {rules.map((it) => (
        <SettingRow
          key={it.f.path}
          item={{
            ...it,
            meta: {
              ...it.meta,
              label: RULE_LABELS[it.f.path.toLowerCase()] ?? it.meta.label,
              description: undefined,
            },
          }}
        />
      ))}
    </section>
  );
}

export function TeamPage() {
  const ctx = context();
  const rows = teamRows(ctx);
  const changes = teamChanges(ctx);
  return (
    <>
      <header class="set-head">
        <h1>{t('settings.common.team')}</h1>
        <p>{t('settings.team.subtitle')}</p>
      </header>
      <section class="set-card" aria-labelledby="team-who">
        <h2 id="team-who" class="set-card-title">{t('settings.team.whoDoes')}</h2>
        <div class="team-row team-cols-head" aria-hidden="true">
          <span /><span>{t('settings.team.step')}</span><span>{t('settings.common.model')}</span><span>{t('settings.common.effort')}</span><span>{t('settings.team.reserve')}</span><span />
        </div>
        {rows.map((row, i) => <Row key={row.role} row={row} index={i} ctx={ctx} />)}
      </section>
      <div class="team-cols">
        <QuotaCard />
        <RulesCard />
      </div>
      {changes.count > 0 && (
        <div class="team-diff">
          <span>{tn('settings.team.differs', changes.count)}</span>
          <button type="button" class="btn" disabled={readOnly.value} onClick={() => applyEdits(changes.edits)}>
            {t('settings.team.restore')}
          </button>
        </div>
      )}
    </>
  );
}
