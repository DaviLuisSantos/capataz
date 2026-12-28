// Basic providers page: who is ready and where each one works in the team, plus how to connect the missing ones.
import type { JSX } from 'preact';
import { useEffect, useId, useRef, useState } from 'preact/hooks';
import { t } from '../i18n';
import { refreshHeader, usage } from '../store';
import { Icon } from '../ui';
import { isLocked } from './logic';
import {
  PROVIDERS, PROVIDER_LINKS, keyInfo, liveFields, pendingAwareGet, providerInUse, providerStatus, quotaWindows,
  providerEnabled, type ProviderInfo, type ProviderStatus,
} from './providers';
import { ExternalLink, KeyConnect, enableAndRestart } from './KeyConnect';
import { QuotaMeters } from './QuotaMeters';
import { ProviderSwitch, State, setEnabled } from './ProvidersPage';
import { SettingRow } from './SettingRow';
import { openAdvanced } from './route';
import { caps, fieldAt, items, load, pending, readOnly, readPath, view } from './state';
import { rolesOf } from './team';
import type { MachineCapabilities } from '../types';
import type { ProviderId } from './types';
import './base.css';
import './BasicProvidersPage.css';

const CONNECTABLE: readonly ProviderId[] = ['gemini', 'openrouter', 'opencode', 'groq', 'cerebras', 'nvidia', 'ollama'];

const GAIN: Partial<Record<ProviderId, string>> = {
  gemini: t('settings.basicProviders.gainGemini'),
  openrouter: t('settings.basicProviders.gainOpenRouter'),
  opencode: t('settings.basicProviders.gainOpenCode'),
  ollama: t('settings.basicProviders.gainOllama'),
  groq: t('settings.basicProviders.gainFastText'),
  cerebras: t('settings.basicProviders.gainFastText'),
  nvidia: t('settings.basicProviders.gainFastText'),
};

const DEFAULT_VARIABLE: Partial<Record<ProviderId, string>> = {
  anthropic: 'CAPATAZ_ANTHROPIC_API_KEY',
  gemini: 'GEMINI_API_KEY',
  openrouter: 'OPENROUTER_API_KEY',
  opencode: 'OPENROUTER_API_KEY',
  groq: 'GROQ_API_KEY',
  cerebras: 'CEREBRAS_API_KEY',
  nvidia: 'NVIDIA_API_KEY',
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

/** The paid API of Anthropic: always in sight, with its switch, its key and its limits. */
function AnthropicCard({ provider }: { provider: ProviderInfo }) {
  const [editing, setEditing] = useState(false);
  const get = pendingAwareGet(readPath, pending.value);
  const fields = liveFields(view.value?.fields ?? [], pending.value);
  const status = providerStatus(provider.id, get, caps.value, fields);
  const key = keyInfo(provider.id, get, fields);
  const spend = (usage.value ?? []).find((e) => e.id === provider.usageId);
  const spent = spend?.windows[0]?.detail ?? (spend?.balance ? `US$ ${spend.balance.amount.toFixed(2)}` : null);
  const roles = rolesOf({ fields: view.value?.fields ?? [], get, caps: caps.value }, provider.id);
  const own = ['Anthropic.MonthlyLimitUsd', 'Anthropic.MaxRunUsd', 'Anthropic.AutoSelectModel', 'Anthropic.FastModel',
    'Anthropic.BalancedModel', 'Anthropic.Model']
    .map((path) => items.value.find((it) => it.f.path === path)).filter((it) => it !== undefined);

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
        <span class="set-bprov-open"><ProviderSwitch provider={provider} on={providerEnabled(provider.id, get)} /></span>
      </div>
      <div class="set-row set-bprov-connect">
        <div class="set-row-text">
          <span>{t('settings.basicProviders.apiKey')}</span>
          <p>{t('settings.basicProviders.anthropicHint')}</p>
        </div>
        <div class="set-row-control set-bprov-actions">
          {key && key.state !== 'unknown' && (
            <State status={key.state === 'defined'
              ? { tone: 'ok', text: t('settings.providersPage.defined') }
              : { tone: 'off', text: t('settings.providersPage.missing') }} />
          )}
          <button type="button" class="btn" aria-expanded={editing} onClick={() => setEditing(!editing)}>
            {key?.state === 'defined' ? t('settings.basicProviders.changeKey') : t('settings.basicProviders.enterKey')}
          </button>
        </div>
        {editing && <div class="set-bprov-howto"><KeyConnect provider={provider} variable={keyVariable(provider)} /></div>}
      </div>
      {own.map((it) => <SettingRow key={it.f.path} item={it} />)}
      {spent && (
        <div class="set-row">
          <div class="set-row-text"><span>{t('settings.basicProviders.monthSpend')}</span></div>
          <div class="set-row-control"><span>{spent}</span></div>
        </div>
      )}
      <div class="set-row">
        <div class="set-row-text"><span>{t('settings.basicProviders.inTeam')}</span></div>
        <div class="set-row-control"><span>{roles.length > 0 ? roles.join(', ') : t('settings.basicProviders.outOfTeam')}</span></div>
      </div>
    </section>
  );
}

function keyVariable(p: ProviderInfo): string {
  const get = pendingAwareGet(readPath, pending.value);
  // OpenCode has no variable of its own: it reads OpenRouter's.
  const key = keyInfo(p.id === 'opencode' ? 'openrouter' : p.id, get, liveFields(view.value?.fields ?? [], pending.value));
  return key?.variable || DEFAULT_VARIABLE[p.id] || t('settings.basicProviders.keyVariable');
}

/** How to connect: Ollama is installed and given a model; the others take an API key, given right here. */
function HowTo({ provider, id }: { provider: ProviderInfo; id: string }) {
  const links = PROVIDER_LINKS[provider.id];
  if (provider.id === 'ollama') {
    return (
      <ol id={id} class="set-bprov-steps" aria-label={t('settings.basicProviders.howToSteps', { name: provider.name })}>
        <li>
          {t('settings.basicProviders.installOllama')}{' '}
          {links.install && <ExternalLink href={links.install}>{t('settings.basicProviders.download', { name: provider.name })}</ExternalLink>}
        </li>
        <li>{t('settings.basicProviders.pullModel')}</li>
        <li>{t('settings.basicProviders.clickCheck')}</li>
      </ol>
    );
  }
  const needsInstall = provider.id === 'opencode' && caps.value?.openCodeFound === false;
  return (
    <div id={id} aria-label={t('settings.basicProviders.howToSteps', { name: provider.name })} role="group">
      {needsInstall && links.install && (
        <p class="set-bprov-install">
          {t('settings.basicProviders.installOpenCode')}{' '}
          <ExternalLink href={links.install}>{t('settings.basicProviders.installGuide', { name: provider.name })}</ExternalLink>
        </p>
      )}
      <KeyConnect provider={provider} variable={keyVariable(provider)} />
    </div>
  );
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
      </div>
      <div class="set-row-control set-bprov-actions">
        <State status={shown} />
        {pendingIssue
          ? (
            <>
              <button type="button" class="btn" aria-expanded={open} aria-controls={open ? bodyId : undefined}
                aria-label={t('settings.basicProviders.howToOf', { name: provider.name })} onClick={onToggle}>{t('settings.basicProviders.howTo')}</button>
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
      {open && <div class="set-bprov-howto"><HowTo provider={provider} id={bodyId} /></div>}
    </div>
  );
}

/** The install pages of the providers that are not on this machine. */
function InstallLinks({ providers }: { providers: ProviderInfo[] }) {
  const withPage = providers.filter((p) => PROVIDER_LINKS[p.id].install);
  if (withPage.length === 0) return null;
  return (
    <span class="set-bprov-install-links">
      {t('settings.basicProviders.installLinks')}{' '}
      {withPage.map((p, i) => (
        <span key={p.id}>{i > 0 && ' · '}<ExternalLink href={PROVIDER_LINKS[p.id].install!}>{p.name}</ExternalLink></span>
      ))}
    </span>
  );
}

/** Back from OpenRouter's authorization (`?connected=<id>`): the key is saved, so the item is switched on and the server restarted. */
function useConnectedReturn(): void {
  const done = useRef(false);
  const loaded = view.value !== null;
  useEffect(() => {
    if (done.current || !loaded) return;
    const params = new URLSearchParams(location.search);
    const id = params.get('connected');
    if (!id) return;
    done.current = true;
    params.delete('connected');
    const query = params.toString();
    history.replaceState(null, '', `${location.pathname}${query ? `?${query}` : ''}${location.hash}`);
    const provider = PROVIDERS.find((p) => p.id === id);
    if (provider) void enableAndRestart(provider);
  }, [loaded]);
}

export function BasicProvidersPage(): JSX.Element {
  const [openIds, setOpenIds] = useState<ReadonlySet<ProviderId>>(new Set());
  useEffect(() => { refreshHeader(); }, []);
  useConnectedReturn();

  const get = pendingAwareGet(readPath, pending.value);
  const fields = liveFields(view.value?.fields ?? [], pending.value);
  const anthropic = PROVIDERS.find((p) => p.id === 'anthropic')!;
  const listed = PROVIDERS.filter((p) => p !== anthropic);
  const ready = listed.filter((p) =>
    providerInUse(p.id, get, fields) && providerStatus(p.id, get, caps.value, fields).tone === 'ok');
  const readyIds = new Set(ready.map((p) => p.id));
  const connect = listed.filter((p) => CONNECTABLE.includes(p.id) && !readyIds.has(p.id));
  const others = listed.filter((p) => !readyIds.has(p.id) && !CONNECTABLE.includes(p.id));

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
      <AnthropicCard provider={anthropic} />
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
              </button>{' '}
              <InstallLinks providers={others.filter((p) => !isInstalled(p, caps.value))} />
            </p>
          )
          : (
            <p class="set-bprov-others">
              {t('settings.basicProviders.notInstalled', { names: joinNames(others.map((p) => p.name)) })}{' '}
              <InstallLinks providers={others} />
            </p>
          )
      )}
    </div>
  );
}
