// Providers: a list with state and on/off switch, and the settings of one provider in place of the list.
import type { JSX } from 'preact';
import { useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { AntigravityProfilesEditor, SwitchControl } from '../SettingsControls';
import { antigravityUsage, claudeUsage, codexUsage, refreshHeader } from '../store';
import { Icon } from '../ui';
import { SettingGroup } from './SettingRow';
import { SETTINGS_CATEGORIES } from './meta';
import { currentOf, groupFields, isLocked, isSecretField } from './logic';
import {
  PROVIDERS, keyInfo, liveFields, modelLabel, pendingAwareGet, providerEnabled, providerStatus, quotaUsed,
  type KeyInfo, type ProviderInfo, type ProviderStatus, type QuotaSource,
} from './providers';
import {
  caps, editorContext, fieldAt, fieldErrors, items, pending, readOnly, readPath, setPath, view,
} from './state';
import type { ProviderId } from './types';
import './base.css';
import './ProvidersPage.css';

const USAGE = { claude: claudeUsage, codex: codexUsage, antigravity: antigravityUsage };

function setEnabled(path: string, next: boolean): void {
  // The workers catalog may have staged this worker as a whole entry: the switch edits that entry.
  const parent = path.slice(0, path.lastIndexOf('.'));
  const whole = pending.value[parent];
  if (whole?.kind === 'set' && whole.value !== null && typeof whole.value === 'object') {
    setPath(parent, { ...whole.value, Enabled: next });
    return;
  }
  // A worker without an override is already on, so switching it back on is just dropping the edit.
  if (next && /^Workers\./.test(path)) {
    const f = fieldAt(path);
    const current = f ? currentOf(f, view.value?.pendingRestart === true) : undefined;
    if (current === null || current === undefined) {
      editorContext().onRemovePending(f?.path ?? path);
      return;
    }
  }
  setPath(path, next);
}

function ProviderSwitch({ provider, on }: { provider: ProviderInfo; on: boolean }) {
  const path = provider.enabledPath;
  if (!path) return null;
  const f = fieldAt(path);
  return (
    <SwitchControl id={`set-prov-switch-${provider.id}`} label={`Ativar ${provider.name}`}
      value={on} disabled={readOnly.value || (f !== undefined && isLocked(f))}
      onChange={(v) => setEnabled(path, v)} />
  );
}

function State({ status }: { status: ProviderStatus }) {
  return (
    <span class={`set-prov-state ${status.tone}`}>
      <span class={`set-dot ${status.tone}`} aria-hidden="true" />
      {status.text}
    </span>
  );
}

function Quota({ source }: { source: QuotaSource | null }) {
  const used = source ? quotaUsed(USAGE[source].value) : null;
  if (used === null) return null;
  return (
    <span class={`set-prov-quota${used >= 85 ? ' high' : ''}`}>
      <span class="set-prov-meter" aria-hidden="true"><span style={{ width: `${used}%` }} /></span>
      {used}% da cota usada
    </span>
  );
}

function keyText(key: KeyInfo): string {
  if (key.state === 'defined') return 'Definida nesta máquina.';
  if (key.state === 'missing') return 'Não está definida. Defina a variável no sistema e reinicie o Capataz.';
  if (!key.variable) return 'Nenhuma variável configurada.';
  return 'Ainda não verificada. O estado aparece depois de aplicar.';
}

function KeyCard({ info }: { info: KeyInfo }) {
  return (
    <section class="set-card" aria-label="Chave da API">
      <h3 class="set-card-title">Chave da API</h3>
      <div class="set-row set-prov-key">
        <div class="set-row-text">
          {info.variable
            ? <span>Lida da variável de ambiente <code>{info.variable}</code></span>
            : <span>Lida de uma variável de ambiente</span>}
          <p>{keyText(info)}</p>
        </div>
        {info.state !== 'unknown' && (
          <div class="set-row-control">
            <State status={info.state === 'defined'
              ? { tone: 'ok', text: 'Definida' }
              : { tone: 'warn', text: 'Ausente' }} />
          </div>
        )}
      </div>
    </section>
  );
}

function ProviderDetail({ provider, onClose }: { provider: ProviderInfo; onClose: () => void }) {
  const title = useRef<HTMLHeadingElement>(null);
  useLayoutEffect(() => {
    title.current?.focus();
  }, [provider.id]);

  const get = pendingAwareGet(readPath, pending.value);
  const fields = liveFields(view.value?.fields ?? [], pending.value);
  const status = providerStatus(provider.id, get, caps.value, fields);
  const key = keyInfo(provider.id, get, fields);
  // groupFields leaves provider-owned items out of the category pages; here they are the page.
  // The key itself is never asked for: only the name of the variable that holds it is editable.
  const own = items.value
    .filter((it) => it.meta.provider === provider.id && !(isSecretField(it.f) && /ApiKey$/i.test(it.f.path)))
    .map((it) => ({ f: it.f, meta: { ...it.meta, provider: undefined } }));
  const groups = groupFields(own, { get: readPath, pending: pending.value, errors: fieldErrors.value });

  return (
    <div class="set-prov-detail">
      <button type="button" class="set-prov-back" onClick={onClose}>← Provedores</button>
      <header class="set-prov-head">
        <div class="set-prov-head-text">
          <h2 ref={title} tabIndex={-1}>{provider.name}</h2>
          <div class="set-prov-meta">
            <State status={status} />
            <span>{provider.kind}</span>
            <Quota source={provider.quotaSource} />
          </div>
        </div>
        <ProviderSwitch provider={provider} on={providerEnabled(provider.id, get)} />
      </header>

      {key && <KeyCard info={key} />}

      {provider.id === 'antigravity' && (
        <section class="set-card set-prov-profiles" aria-label="Perfis do Antigravity">
          <h3 class="set-card-title">Perfis</h3>
          <AntigravityProfilesEditor ctx={editorContext()} />
        </section>
      )}

      {groups.map((g) => <SettingGroup key={`${provider.id}:${g.name}`} group={g} />)}
    </div>
  );
}

function providerOfPath(path: string): ProviderId | undefined {
  if (/^Antigravity\./i.test(path)) return 'antigravity';
  return items.value.find((it) => it.f.path === path)?.meta.provider;
}

export function ProvidersPage(): JSX.Element {
  const [openId, setOpenId] = useState<ProviderId | null>(null);
  const list = useRef<HTMLElement>(null);
  const returnTo = useRef<ProviderId | null>(null);

  useEffect(() => { refreshHeader(); }, []);

  // A rejected save lands on this category: open the provider that owns the first refused field.
  const errors = fieldErrors.value;
  useEffect(() => {
    for (const path of Object.keys(errors)) {
      const owner = providerOfPath(path);
      if (owner) {
        setOpenId(owner);
        return;
      }
    }
  }, [errors]);

  useLayoutEffect(() => {
    if (openId !== null || returnTo.current === null) return;
    list.current?.querySelector<HTMLElement>(`[data-provider="${returnTo.current}"]`)?.focus();
    returnTo.current = null;
  }, [openId]);

  const open = PROVIDERS.find((p) => p.id === openId);
  if (open) {
    return (
      <ProviderDetail provider={open} onClose={() => {
        returnTo.current = open.id;
        setOpenId(null);
      }} />
    );
  }

  const get = pendingAwareGet(readPath, pending.value);
  const fields = liveFields(view.value?.fields ?? [], pending.value);
  const category = SETTINGS_CATEGORIES.find((c) => c.id === 'provedores')!;

  return (
    <>
    <header class="set-head">
      <h1>{category.title}</h1>
      <p>{category.subtitle}</p>
    </header>
    <section ref={list} class="set-card set-prov-list" aria-label="Provedores">
      {PROVIDERS.map((p) => {
        const status = providerStatus(p.id, get, caps.value, fields);
        const model = p.modelPath ? modelLabel(get(p.modelPath)) : '';
        return (
          <div key={p.id} class={`set-row set-prov-row${status.tone === 'off' ? ' is-off' : ''}`}>
            <button type="button" class="set-prov-open" data-provider={p.id}
              onClick={() => setOpenId(p.id)}>
              <span class="set-prov-title">
                <span class="set-prov-name">{p.name}</span>
                <span class="set-prov-kind">{p.kind}</span>
              </span>
              <span class="set-prov-meta">
                <State status={status} />
                {model && <span class="set-prov-model" title={model}>{model}</span>}
                <Quota source={p.quotaSource} />
              </span>
            </button>
            <div class="set-prov-switch">
              <ProviderSwitch provider={p} on={providerEnabled(p.id, get)} />
            </div>
            <span class="set-prov-arrow" aria-hidden="true"><Icon name="chevron" size={14} /></span>
          </div>
        );
      })}
    </section>
    </>
  );
}
