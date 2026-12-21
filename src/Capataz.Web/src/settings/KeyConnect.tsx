// Connecting a provider that takes an API key: OpenRouter's one-click OAuth, the page that creates the key and a field to paste it.
// The key goes to the server, which writes it to the user's environment variable; the page then restarts the server.
import { useId, useState } from 'preact/hooks';
import { ApiError, postJson } from '../api';
import { t } from '../i18n';
import { Icon } from '../ui';
import {
  OPENROUTER_CONNECT_URL, PROVIDER_LINKS, connectsWithOpenRouter, pendingAwareGet, providerEnabled, type ProviderInfo,
} from './providers';
import { setEnabled } from './ProvidersPage';
import { applyNow, message, pending, readOnly, readPath, saveOnly } from './state';
import './KeyConnect.css';

interface SaveResult { variables: string[]; persisted: boolean }

/** A link that leaves Capataz (the desktop app opens it in the default browser). */
export function ExternalLink({ href, children }: { href: string; children: preact.ComponentChildren }) {
  return (
    <a class="set-keyc-link" href={href} target="_blank" rel="noopener noreferrer">
      {children} <Icon name="external" size={11} />
    </a>
  );
}

/** Restarts the server so it reads the new key, switching the provider on in the same restart when it is off. */
export async function enableAndRestart(provider: ProviderInfo): Promise<void> {
  const get = pendingAwareGet(readPath, pending.value);
  if (provider.enabledPath && !providerEnabled(provider.id, get)) {
    setEnabled(provider.enabledPath, true);
    if (!(await saveOnly())) return;
  }
  await applyNow(false);
}

export function KeyConnect({ provider, variable }: { provider: ProviderInfo; variable: string }) {
  const links = PROVIDER_LINKS[provider.id];
  const inputId = useId();
  const [key, setKey] = useState('');
  const [saving, setSaving] = useState(false);
  const [notPersisted, setNotPersisted] = useState<string | null>(null);
  const oauth = connectsWithOpenRouter(provider.id);
  const disabled = readOnly.value || saving;

  const save = async (e: Event) => {
    e.preventDefault();
    if (!links.keyTarget || key.trim() === '') return;
    setSaving(true);
    try {
      const r = await postJson<SaveResult>(`/config/keys/${links.keyTarget}`, { key: key.trim() });
      setKey('');
      if (!r.persisted) setNotPersisted(r.variables[0] ?? variable);
      await enableAndRestart(provider);
    } catch (err) {
      message.value = { tone: 'error', text: err instanceof ApiError || err instanceof Error ? err.message : String(err) };
    } finally {
      setSaving(false);
    }
  };

  return (
    <div class="set-keyc">
      {oauth && (
        <div class="set-keyc-oauth">
          <a class={`btn btn-primary${disabled ? ' is-disabled' : ''}`} href={`${OPENROUTER_CONNECT_URL}?for=${provider.id}`} target="_blank"
            rel="noopener" aria-disabled={disabled}>
            {t('settings.basicProviders.connectOpenRouter')}
          </a>
          <p>{t('settings.basicProviders.connectOpenRouterHint')}</p>
        </div>
      )}
      {links.key && (
        <p class="set-keyc-get">
          {oauth ? t('settings.basicProviders.orPasteKey') : t('settings.basicProviders.pasteKeyHint')}{' '}
          <ExternalLink href={links.key}>
            {t('settings.basicProviders.getKey', { account: links.keyAccount ?? provider.name })}
          </ExternalLink>
        </p>
      )}
      {links.keyTarget && (
        <form class="set-keyc-form" onSubmit={save}>
          <input id={inputId} class="field mono" type="password" autoComplete="off" spellcheck={false}
            aria-label={t('settings.basicProviders.keyField', { name: links.keyAccount ?? provider.name })}
            placeholder={t('settings.basicProviders.keyPlaceholder')} value={key} disabled={disabled}
            onInput={(e) => setKey((e.target as HTMLInputElement).value)} />
          <button type="submit" class="btn" disabled={disabled || key.trim() === ''}>
            {saving ? t('settings.basicProviders.savingKey') : t('settings.basicProviders.saveKey')}
          </button>
        </form>
      )}
      {(notPersisted || variable) && <p class="set-keyc-note">
        {notPersisted
          ? t('settings.basicProviders.keyNotPersisted', { variable: notPersisted })
          : t('settings.basicProviders.keyStored', { variable })}
      </p>}
    </div>
  );
}
