import { statusOf } from './derive';
import { baseName, clip, plural, usd2 } from './fmt';
import {
  MAX_PANES, budget, closeTab, drafts, escalatedFrom, focused, isDraft, liveSummary, newSession, openSession, panes, statsOpen, tabs, threadOfKey,
} from './store';
import { sideOpen } from './Sidebar';
import { Chip, Dot, Icon } from './ui';

function Tab({ k }: { k: string }) {
  const draft = isDraft(k) ? drafts.value[k] : null;
  const thread = threadOfKey(k);
  const stats = statsOpen.value;
  const visible = !stats && panes.value.includes(k);
  const on = !stats && focused.value === k;

  let label = 'Nova sessão';
  let tone = 'muted' as ReturnType<typeof statusOf>['tone'];
  if (thread) {
    const last = liveSummary(thread.last);
    label = clip(thread.jobs[0].prompt, 28);
    tone = statusOf(last, !!escalatedFrom.value[last.id]).tone;
  } else if (draft?.projectPath) label = `Nova · ${baseName(draft.projectPath)}`;
  else if (!draft) label = 'Carregando…';

  return (
    <div class={`tab${on ? ' on' : ''}${visible ? ' vis' : ''}`} role="presentation">
      <button type="button" class="tab-main" title={thread?.jobs[0].prompt ?? label} aria-current={on ? 'true' : undefined}
        onClick={(e) => openSession(k, e.shiftKey || e.ctrlKey || e.metaKey)}>
        <Dot tone={tone} />
        <span class="tab-label">{label}</span>
      </button>
      {!visible && panes.value.length < MAX_PANES && (
        <button type="button" class="tab-act" title="Abrir ao lado" aria-label={`Abrir ${label} ao lado`}
          onClick={() => openSession(k, true)}><Icon name="split" size={13} /></button>
      )}
      <button type="button" class="tab-act" title="Fechar a aba" aria-label={`Fechar ${label}`}
        onClick={() => closeTab(k)}><Icon name="close" size={13} /></button>
    </div>
  );
}

export function TabBar() {
  const b = budget.value;
  return (
    <div class="tabbar">
      <button type="button" class="menu-btn" aria-label="Abrir os projetos" onClick={() => (sideOpen.value = !sideOpen.value)}>
        <Icon name="menu" size={18} />
      </button>
      <div class="tabs" role="tablist" aria-label="Sessões abertas">
        {tabs.value.map((k) => <Tab key={k} k={k} />)}
        <button type="button" class="tab-new" title="Nova sessão (Ctrl+K)" aria-label="Nova sessão" onClick={() => newSession()}>
          <Icon name="plus" size={14} />
        </button>
      </div>
      <div class="meters">
        {b && (
          <>
            <Chip tone={b.moneyBlocked ? 'bad' : undefined} title="Planos do Claude hoje">{`claude hoje · ${plural(b.claudeCallsToday, 'plano', 'planos')}`}</Chip>
            <Chip title="Equivalente em cota de assinatura">{`${usd2(b.subscriptionEquivalentUsd)} em cota`}</Chip>
          </>
        )}
      </div>
    </div>
  );
}
