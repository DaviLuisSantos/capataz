// Basic providers page: who is ready and where each one works in the team, plus how to connect the missing ones.
import type { JSX } from 'preact';
import { useEffect, useId, useState } from 'preact/hooks';
import { t } from '../i18n';
import { refreshHeader, usage } from '../store';
import { Icon } from '../ui';
import { isLocked } from './logic';
import {
  PROVIDERS, keyInfo, liveFields, pendingAwareGet, providerInUse, providerStatus, quotaWindows,
  type ProviderInfo, type ProviderStatus,
} from './providers';
import { QuotaMeters } from './QuotaMeters';
import { State, setEnabled } from './ProvidersPage';
import { openAdvanced } from './route';
import { caps, fieldAt, load, pending, readOnly, readPath, view } from './state';
import { rolesOf } from './team';
import type { MachineCapabilities } from '../types';
import type { ProviderId } from './types';
import './base.css';
import './BasicProvidersPage.css';

const CONNECTABLE: readonly ProviderId[] = ['gemini', 'openrouter', 'opencode', 'ollama'];

const GAIN: Partial<Record<ProviderId, string>> = {
  gemini: t('settings.basicProviders.gainGemini'),
  openrouter: t('settings.basicProviders.gainOpenRouter'),
  opencode: t('settings.basicProviders.gainOpenCode'),
  ollama: t('settings.basicProviders.gainOllama'),
};

const DEFAULT_VARIABLE: Partial<Record<ProviderId, string>> = {
  gemini: 'GEMINI_API_KEY',
  openrouter: 'OPENROUTER_API_KEY',
  opencode: 'OPENROUTER_API_KEY',
};

const ACCOUNT: Partial<Record<ProviderId, string>> = {
  gemini: 'Gemini',
  openrouter: 'OpenRouter',
  opencode: 'OpenRouter',
};

function modelList(value: unknown): string[] {
  if (typeof value === 'string') return value.trim() ? [value.trim()] : [];
  if (!Array.isArray(value)) return [];
  return value.filter((m): m is string => typeof m === 'string' && m.trim() !== '');
}

/** What the provider would report if it were switched on, so the page can say what is missing before it is. */
function statusIfOn(p: ProviderInfo): ProviderStatus {
  const get = pendingAwareGet(readPath, pending.value);
  const fields = liveFields(view.value?.fields ?? [], pending.value);
  return providerStatus(p.id, (path) => (path === p.enabledPath ? true : get(path)), caps.value, fields);
}

function ProviderCard({ provider }: { provider: ProviderInfo }) {
  const get = pendingAwareGet(readPath, pending.value);
  const fields = liveFields(view.value?.fields ?? [], pending.value);
  const status = providerStatus(provider.id, get, caps.value, fields);
  const models = provider.modelPath ? modelList(get(provider.modelPath)) : [];
  const hasQuota = quotaWindows(provider.usageId, usage.value ?? []).length > 0;
  const roles = rolesOf({ fields: view.value?.fields ?? [], get, caps: caps.value }, provider.id);

  return (
    <section class="set-card" aria-label={provider.name}>
      <div class="set-bprov-card-head">
        <h3 class="set-card-title">
          <span class="set-bprov-name">
            {provider.name}
            <span class="set-bprov-kind">{provider.kind}</span>
            <State status={status} />
          </span>
        </h3>
        <button type="button" class="icon-btn set-bprov-open" aria-label={t('settings.basicProviders.openAdvanced', { name: provider.name })}
          title={t('settings.basicProviders.openAdvancedTitle')} onClick={() => openAdvanced('provedores')}>
          <Icon name="chevron" size={14} />
        </button>
      </div>
      {models.length > 0 && (
        <div class="set-row">
          <div class="set-row-text"><span>{t('settings.common.models')}</span></div>
          <div class="set-row-control">
            <span class="set-bprov-models">{models.map((m) => <span key={m}>{m}</span>)}</span>
          </div>
        </div>
      )}
      {hasQuota && (
        <div class="set-row">
          <div class="set-row-text"><span>{t('settings.basicProviders.quota')}</span></div>
          <div class="set-row-control"><QuotaMeters provider={provider} /></div>
        </div>
      )}
      <div class="set-row">
        <div class="set-row-text"><span>{t('settings.basicProviders.inTeam')}</span></div>
        <div class="set-row-control">
          <span>{roles.length > 0 ? roles.join(', ') : t('settings.basicProviders.outOfTeam')}</span>
        </div>
      </div>
    </section>
  );
}

function steps(p: ProviderInfo): string[] {
  if (p.id === 'ollama') {
    return [t('settings.basicProviders.installOllama'), t('settings.basicProviders.pullModel'), t('settings.basicProviders.clickCheck')];
  }
  const get = pendingAwareGet(readPath, pending.value);
  const key = keyInfo(p.id, get, liveFields(view.value?.fields ?? [], pending.value));
  const variable = key?.variable || DEFAULT_VARIABLE[p.id] || t('settings.basicProviders.keyVariable');
  const out = [
    t('settings.basicProviders.createKey', { account: ACCOUNT[p.id] ?? p.name }),
    t('settings.basicProviders.setVariable', { variable }),
    t('settings.basicProviders.restart'),
  ];
  if (p.id === 'opencode' && caps.value?.openCodeFound === false) out.unshift(t('settings.basicProviders.installOpenCode'));
  return out;
}

function isInstalled(p: ProviderInfo, c: MachineCapabilities | null): boolean {
  if (!c) return true;
  switch (p.id) {
    case 'claude': return c.claudeFound !== false;
    case 'codex': return c.codexFound !== false;
    case 'antigravity': return !!c.agyPath;
    case 'dsh': return !!c.dshPath;
    case 'copilot': return false;
    default: return true;
  }
}

function joinNames(names: string[]): string {
  if (names.length <= 1) return names[0] ?? '';
  return t('settings.basicProviders.and', { list: names.slice(0, -1).join(', '), last: names[names.length - 1] });
}

function ConnectRow({ provider, open, onToggle }: { provider: ProviderInfo; open: boolean; onToggle: () => void }) {
  const bodyId = useId();
  const get = pendingAwareGet(readPath, pending.value);
  const on = provider.enabledPath ? get(provider.enabledPath) === true : false;
  const hypothetical = statusIfOn(provider);
  const pendingIssue = hypothetical.tone === 'warn';
  const f = provider.enabledPath ? fieldAt(provider.enabledPath) : undefined;
  const locked = readOnly.value || (f !== undefined && isLocked(f));
  const shown: ProviderStatus = pendingIssue ? hypothetical : { tone: 'off', text: on ? t('settings.common.on') : t('settings.common.off') };
  const isOllama = provider.id === 'ollama';

  return (
    <div class="set-row set-bprov-connect">
      <div class="set-row-text">
        <span>{provider.name}</span>
        {GAIN[provider.id] && <p>{GAIN[provider.id]}</p>}
        {open && (
          <ol id={bodyId} class="set-bprov-steps" aria-label={t('settings.basicProviders.howToSteps', { name: provider.name })}>
            {steps(provider).map((s) => <li key={s}>{s}</li>)}
          </ol>
        )}
      </div>
      <div class="set-row-control set-bprov-actions">
        <State status={shown} />
        {pendingIssue
          ? (
            <>
              {!isOllama && (
                <button type="button" class="btn" aria-expanded={open} aria-controls={open ? bodyId : undefined}
                  aria-label={t('settings.basicProviders.howToOf', { name: provider.name })} onClick={onToggle}>{t('settings.basicProviders.howTo')}</button>
              )}
              <button type="button" class="btn" onClick={() => { void load(); }}>
                {isOllama ? t('settings.basicProviders.testAgain') : t('settings.basicProviders.checkAgain')}
              </button>
            </>
          )
          : provider.enabledPath && (
            <button type="button" class="btn" disabled={locked} aria-label={t('settings.basicProviders.turnOnOf', { name: provider.name })}
              onClick={() => setEnabled(provider.enabledPath!, true)}>{t('settings.basicProviders.turnOn')}</button>
          )}
      </div>
    </div>
  );
}

export function BasicProvidersPage(): JSX.Element {
  const [openIds, setOpenIds] = useState<ReadonlySet<ProviderId>>(new Set());
  useEffect(() => { refreshHeader(); }, []);

  const get = pendingAwareGet(readPath, pending.value);
  const fields = liveFields(view.value?.fields ?? [], pending.value);
  const ready = PROVIDERS.filter((p) =>
    providerInUse(p.id, get, fields) && providerStatus(p.id, get, caps.value, fields).tone === 'ok');
  const readyIds = new Set(ready.map((p) => p.id));
  const connect = PROVIDERS.filter((p) => CONNECTABLE.includes(p.id) && !readyIds.has(p.id));
  const others = PROVIDERS.filter((p) => !readyIds.has(p.id) && !CONNECTABLE.includes(p.id));

  const toggle = (id: ProviderId) => setOpenIds((ids) => {
    const next = new Set(ids);
    if (!next.delete(id)) next.add(id);
    return next;
  });

  return (
    <div class="set-bprov-page">
      <header class="set-head">
        <h1>{t('settings.common.providers')}</h1>
        <p>{t('settings.basicProviders.subtitle')}</p>
      </header>
      {ready.map((p) => <ProviderCard key={p.id} provider={p} />)}
      {connect.length > 0 && (
        <section class="set-card" aria-label={t('settings.basicProviders.connectMore')}>
          <h3 class="set-card-title">{t('settings.basicProviders.connectMore')}</h3>
          {connect.map((p) => (
            <ConnectRow key={p.id} provider={p} open={openIds.has(p.id)} onToggle={() => toggle(p.id)} />
          ))}
        </section>
      )}
      {others.length > 0 && (
        others.some((p) => isInstalled(p, caps.value))
          ? (
            <p class="set-bprov-others">
              {t('settings.basicProviders.others', { names: others.map((p) => p.name).join(', ') })}{' '}
              <button type="button" class="set-bprov-link" onClick={() => openAdvanced('provedores')}>
                {t('settings.basicProviders.seeAdvanced')}
              </button>
            </p>
          )
          : (
            <p class="set-bprov-others">
              {t('settings.basicProviders.notInstalled', { names: joinNames(others.map((p) => p.name)) })}
            </p>
          )
      )}
    </div>
  );
}
