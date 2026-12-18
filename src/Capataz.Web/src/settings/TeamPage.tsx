// "Equipe": who plans, runs, reviews and repairs, with which model, plus the quota and the few rules that matter.
import { batch } from '@preact/signals';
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
  const errors = row.paths.map((path) => fieldErrors.value[fieldAt(path)?.path ?? path]).filter((t): t is string => !!t);
  return (
    <div class="team-row" data-role={row.role}>
      <span class="team-num" aria-hidden="true">{index + 1}</span>
      <div class="team-text">
        <b>{row.title}</b>
        <p>{row.description}</p>
        {row.locked && <p class="team-note">Definido por variável de ambiente ou linha de comando</p>}
        {errors.map((t) => <p key={t} class="team-error" role="alert">{t}</p>)}
      </div>
      <div class="team-model">
        <Pick label={`Modelo de ${row.title}`} value={row.choice} choices={row.choices} disabled={off}
          onPick={(v) => applyEdits(chooseModel(ctx, row.role, v))} />
      </div>
      <div class="team-effort">
        {row.effort === null
          ? <span class="team-muted" aria-label={`Esforço de ${row.title}: não se aplica`}>—</span>
          : <Pick label={`Esforço de ${row.title}`} value={row.effort} choices={row.efforts} disabled={off}
            onPick={(v) => applyEdits(chooseEffort(ctx, row.role, v))} />}
      </div>
      <div class="team-reserve">
        <span class="team-reserve-label">Reserva:</span>
        {row.reserve ?? <span class="team-muted">—</span>}
      </div>
      <button type="button" class="icon-btn team-open" onClick={() => openAdvanced(row.advanced)}
        aria-label={`Abrir ajustes de ${row.title} no Avançado`} title="Abrir no Avançado">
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
      <h2 id="team-quota" class="set-card-title">Cota agora</h2>
      {shown.length === 0 && <p class="team-empty">Sem leitura de cota ainda.</p>}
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
  'budget.monthlymoneyusd': 'Teto mensal pago',
  'maxconcurrency': 'Tarefas ao mesmo tempo',
  'critic.autorepairblocking': 'Corrigir achados graves sozinho',
};

function RulesCard() {
  const rules = TEAM_RULES
    .map((path) => items.value.find((it) => it.f.path.toLowerCase() === path.toLowerCase()))
    .filter((it) => it !== undefined);
  return (
    <section class="set-card" aria-labelledby="team-rules">
      <h2 id="team-rules" class="set-card-title">Regras</h2>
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
        <h1>Equipe</h1>
        <p>Quem faz cada etapa e com qual modelo.</p>
      </header>
      <section class="set-card" aria-labelledby="team-who">
        <h2 id="team-who" class="set-card-title">Quem faz o quê</h2>
        <div class="team-row team-head" aria-hidden="true">
          <span /><span>Etapa</span><span>Modelo</span><span>Esforço</span><span>Reserva</span><span />
        </div>
        {rows.map((row, i) => <Row key={row.role} row={row} index={i} ctx={ctx} />)}
      </section>
      <div class="team-cols">
        <QuotaCard />
        <RulesCard />
      </div>
      {changes.count > 0 && (
        <div class="team-diff">
          <span>
            {changes.count === 1 ? '1 ajuste seu difere' : `${changes.count} ajustes seus diferem`} do recomendado.
          </span>
          <button type="button" class="btn" disabled={readOnly.value} onClick={() => applyEdits(changes.edits)}>
            Restaurar o recomendado
          </button>
        </div>
      )}
    </>
  );
}
