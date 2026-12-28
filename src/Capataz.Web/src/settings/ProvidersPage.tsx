// Providers: a list of the ones in use, each expanding in place into its settings, and a menu to add the others.
import type { JSX } from 'preact';
import { useEffect, useId, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { t } from '../i18n';
import { AntigravityProfilesEditor, SwitchControl } from '../SettingsControls';
import { refreshHeader, usage } from '../store';
import { Icon } from '../ui';
import { KeyConnect } from './KeyConnect';
import { ModelPicker } from './ModelPicker';
import { SettingGroup, type RowExtra } from './SettingRow';
import { SETTINGS_CATEGORIES } from './meta';
import { currentOf, groupFields, isLocked, isSecretField } from './logic';
import { catalogProviderOf } from './modelCatalog';
import {
  PROVIDERS, keyInfo, listedProviders, liveFields, modelLabel, pendingAwareGet, providerEnabled, providerOfPath,
  providerStatus, quotaUsed, usageEntriesFor, type KeyInfo, type ProviderInfo, type ProviderStatus,
} from './providers';
import {
  caps, editorContext, fieldAt, fieldErrors, items, pending, readOnly, readPath, setPath, view,
} from './state';
import type { ProviderId } from './types';
import './base.css';
import './ProvidersPage.css';

export function setEnabled(path: string, next: boolean): void {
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

export function ProviderSwitch({ provider, on }: { provider: ProviderInfo; on: boolean }) {
  const path = provider.enabledPath;
  if (!path) return null;
  const f = fieldAt(path);
  return (
    <SwitchControl id={`set-prov-switch-${provider.id}`} label={t('settings.common.enableItem', { name: provider.name })}
      value={on} disabled={readOnly.value || (f !== undefined && isLocked(f))}
      onChange={(v) => setEnabled(path, v)} />
  );
}

export function State({ status }: { status: ProviderStatus }) {
  return (
    <span class={`set-prov-state ${status.tone}`}>
      <span class={`set-dot ${status.tone}`} aria-hidden="true" />
      {status.text}
    </span>
  );
}

function Quota({ usageId }: { usageId: string | null }) {
  const used = quotaUsed(usageEntriesFor(usageId, usage.value ?? []));
  if (used === null) return null;
  return (
    <span class={`set-prov-quota${used >= 85 ? ' high' : ''}`}>
      <span class="set-prov-meter" aria-hidden="true"><span style={{ width: `${used}%` }} /></span>
      {t('settings.providersPage.quotaUsed', { percent: used })}
    </span>
  );
}

function keyText(key: KeyInfo): string {
  if (key.state === 'defined') return t('settings.providersPage.keyDefined');
  if (key.state === 'missing') return t('settings.providersPage.keyMissing');
  if (!key.variable) return t('settings.providersPage.noVariable');
  return t('settings.providersPage.notChecked');
}

function KeyCard({ info, provider }: { info: KeyInfo; provider: ProviderInfo }) {
  return (
    <section class="set-card" aria-label={t('settings.providersPage.apiKey')}>
      <h3 class="set-card-title">{t('settings.providersPage.apiKey')}</h3>
      <div class="set-row set-prov-key">
        <div class="set-row-text">
          {info.variable
            ? <span>{t('settings.providersPage.readFrom')} <code>{info.variable}</code></span>
            : <span>{t('settings.providersPage.readFromSome')}</span>}
          <p>{keyText(info)}</p>
        </div>
        {info.state !== 'unknown' && (
          <div class="set-row-control">
            <State status={info.state === 'defined'
              ? { tone: 'ok', text: t('settings.providersPage.defined') }
              : { tone: 'warn', text: t('settings.providersPage.missing') }} />
          </div>
        )}
      </div>
      {info.state !== 'defined' && (
        <div class="set-row"><div class="set-row-text"><KeyConnect provider={provider} variable={info.variable} /></div></div>
      )}
    </section>
  );
}

/** The catalog under every setting that holds model IDs of a provider that has one. */
const modelPicker: RowExtra = ({ item, value, onChange }) => {
  const catalog = catalogProviderOf(item.f.path);
  if (!catalog) return null;
  return (
    <ModelPicker provider={catalog} label={item.meta.label} value={value}
      list={item.meta.control === 'ordered-list'} onChange={onChange} />
  );
};

function ProviderBody({ provider }: { provider: ProviderInfo }) {
  const get = pendingAwareGet(readPath, pending.value);
  const fields = liveFields(view.value?.fields ?? [], pending.value);
  const key = keyInfo(provider.id, get, fields);
  // groupFields leaves provider-owned items out of the category pages; here they are the content.
  // The key itself is never asked for: only the name of the variable that holds it is editable.
  const own = items.value
    .filter((it) => it.meta.provider === provider.id && !(isSecretField(it.f) && /ApiKey$/i.test(it.f.path)))
    .map((it) => ({ f: it.f, meta: { ...it.meta, provider: undefined } }));
  const groups = groupFields(own, { get: readPath, pending: pending.value, errors: fieldErrors.value });

  return (
    <>
      {key && <KeyCard info={key} provider={provider} />}
      {provider.id === 'antigravity' && (
        <section class="set-card set-prov-profiles" aria-label={t('settings.providersPage.antigravityProfiles')}>
          <h3 class="set-card-title">{t('settings.providersPage.profiles')}</h3>
          <AntigravityProfilesEditor ctx={editorContext()} />
        </section>
      )}
      {groups.map((g) => <SettingGroup key={g.name} group={g} extra={modelPicker} />)}
    </>
  );
}

function ProviderItem({ provider, open, onToggle }: { provider: ProviderInfo; open: boolean; onToggle: () => void }) {
  const bodyId = useId();
  const get = pendingAwareGet(readPath, pending.value);
  const fields = liveFields(view.value?.fields ?? [], pending.value);
  const on = providerEnabled(provider.id, get);
  const status = providerStatus(provider.id, get, caps.value, fields);
  const model = provider.modelPath ? modelLabel(get(provider.modelPath)) : '';

  return (
    <div class={`set-prov-item${open ? ' is-open' : ''}`}>
      <div class={`set-row set-prov-row${status.tone === 'off' ? ' is-off' : ''}`}>
        <h2 class="set-prov-heading">
          <button type="button" class="set-prov-open" data-provider={provider.id}
            aria-expanded={open} aria-controls={open ? bodyId : undefined} onClick={onToggle}>
            <span class="set-prov-title">
              <span class="set-prov-name">{provider.name}</span>
              <span class="set-prov-kind">{provider.kind}</span>
            </span>
            <span class="set-prov-meta">
              <State status={on ? status : { tone: 'off', text: t('settings.providersPage.offOnSave') }} />
              {model && <span class="set-prov-model" title={model}>{model}</span>}
              <Quota usageId={provider.usageId} />
            </span>
          </button>
        </h2>
        <div class="set-prov-switch">
          <ProviderSwitch provider={provider} on={on} />
        </div>
        <span class="set-prov-arrow" aria-hidden="true">
          <Icon name={open ? 'chevronDown' : 'chevron'} size={14} />
        </span>
      </div>
      {open && (
        <div id={bodyId} class="set-prov-body" role="region" aria-label={t('settings.providersPage.optionsOf', { name: provider.name })}>
          <ProviderBody provider={provider} />
        </div>
      )}
    </div>
  );
}

/** What would be missing if the provider were on, so the menu warns before it is added. */
function addHint(p: ProviderInfo): string | null {
  const f = p.enabledPath ? fieldAt(p.enabledPath) : undefined;
  if (f && isLocked(f)) return t('settings.providersPage.locked');
  const get = pendingAwareGet(readPath, pending.value);
  const fields = liveFields(view.value?.fields ?? [], pending.value);
  const status = providerStatus(p.id, (path) => (path === p.enabledPath ? true : get(path)), caps.value, fields);
  return status.tone === 'warn' ? status.text : null;
}

function AddProvider({ available, onAdd }: { available: ProviderInfo[]; onAdd: (p: ProviderInfo) => void }) {
  const [open, setOpen] = useState(false);
  const root = useRef<HTMLDivElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const id = useId();
  const disabled = readOnly.value || available.length === 0;

  useEffect(() => {
    if (!open) return;
    root.current?.querySelector<HTMLElement>('.set-prov-add-item:not(:disabled)')?.focus();
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return;
      e.preventDefault();
      e.stopPropagation();
      setOpen(false);
      trigger.current?.focus();
    };
    const onPointerDown = (e: PointerEvent) => {
      if (!root.current?.contains(e.target as Node)) setOpen(false);
    };
    document.addEventListener('keydown', onKeyDown, true);
    document.addEventListener('pointerdown', onPointerDown, true);
    return () => {
      document.removeEventListener('keydown', onKeyDown, true);
      document.removeEventListener('pointerdown', onPointerDown, true);
    };
  }, [open]);

  return (
    <div ref={root} class="set-prov-add"
      onFocusOut={(e) => {
        const next = e.relatedTarget as Node | null;
        if (next && !root.current?.contains(next)) setOpen(false);
      }}>
      <button ref={trigger} type="button" class="btn set-prov-add-btn" disabled={disabled}
        title={available.length === 0 ? t('settings.providersPage.allListed') : undefined}
        aria-expanded={open} aria-controls={open ? id : undefined} onClick={() => setOpen(!open)}>
        <Icon name="plus" size={13} /> {t('settings.providersPage.add')}
      </button>
      {open && !disabled && (
        <ul id={id} class="set-prov-add-panel" aria-label={t('settings.providersPage.available')}>
          {available.map((p) => {
            const f = p.enabledPath ? fieldAt(p.enabledPath) : undefined;
            const hint = addHint(p);
            return (
              <li key={p.id}>
                <button type="button" class="set-prov-add-item" disabled={f !== undefined && isLocked(f)}
                  onClick={() => { setOpen(false); onAdd(p); }}>
                  <span class="set-prov-title">
                    <span class="set-prov-name">{p.name}</span>
                    <span class="set-prov-kind">{p.kind}</span>
                  </span>
                  {hint && <span class="set-prov-add-hint">{hint}</span>}
                </button>
              </li>
            );
          })}
        </ul>
      )}
    </div>
  );
}

export function ProvidersPage(): JSX.Element {
  const [openIds, setOpenIds] = useState<ReadonlySet<ProviderId>>(new Set());
  // Antigravity has no switch to stage: once added it stays in the list while its profiles are being set up.
  const [antigravityAdded, setAntigravityAdded] = useState(false);
  const page = useRef<HTMLDivElement>(null);
  const focusNext = useRef<ProviderId | null>(null);

  useEffect(() => { refreshHeader(); }, []);

  const expand = (id: ProviderId) => setOpenIds((ids) => new Set(ids).add(id));
  const toggle = (id: ProviderId) => setOpenIds((ids) => {
    const next = new Set(ids);
    if (!next.delete(id)) next.add(id);
    return next;
  });

  // A rejected save lands on this category: open the provider that owns the first refused field.
  const errors = fieldErrors.value;
  useEffect(() => {
    const owner = Object.keys(errors).map(providerOfPath).find((id) => id !== undefined);
    if (owner) expand(owner);
  }, [errors]);

  const fields = view.value?.fields ?? [];
  const restartPending = view.value?.pendingRestart === true;
  const listed = listedProviders(
    { get: pendingAwareGet(readPath, pending.value), fields: liveFields(fields, pending.value) },
    {
      get: (path) => {
        const f = fieldAt(path);
        return f && currentOf(f, restartPending);
      },
      fields,
    },
    pending.value,
  );
  if (antigravityAdded) listed.add('antigravity');
  const shown = PROVIDERS.filter((p) => listed.has(p.id));
  const available = PROVIDERS.filter((p) => !listed.has(p.id));

  const add = (p: ProviderInfo) => {
    if (p.enabledPath) setEnabled(p.enabledPath, true);
    else setAntigravityAdded(true);
    expand(p.id);
    focusNext.current = p.id;
  };

  const count = useRef(shown.length);
  useLayoutEffect(() => {
    const before = count.current;
    count.current = shown.length;
    if (focusNext.current) {
      const target = page.current?.querySelector<HTMLElement>(`[data-provider="${focusNext.current}"]`);
      if (!target) return;
      focusNext.current = null;
      target.focus({ preventScroll: true });
      target.scrollIntoView({ block: 'nearest' });
    } else if (shown.length < before && document.activeElement === document.body) {
      // Switching off a provider that was never saved takes its row, and the focus, away.
      page.current?.querySelector<HTMLElement>('.set-prov-add-btn')?.focus({ preventScroll: true });
    }
  });

  const category = SETTINGS_CATEGORIES.find((c) => c.id === 'provedores')!;

  return (
    <div ref={page} class="set-prov-page">
      <header class="set-head set-prov-head">
        <div class="set-prov-head-text">
          <h1>{category.title}</h1>
          <p>{category.subtitle}</p>
        </div>
        <AddProvider available={available} onAdd={add} />
      </header>
      {shown.length === 0
        ? <div class="set-empty"><p>{t('settings.providersPage.empty')}</p></div>
        : (
          <section class="set-card set-prov-list" aria-label={t('settings.common.providers')}>
            {shown.map((p) => (
              <ProviderItem key={p.id} provider={p} open={openIds.has(p.id)} onToggle={() => toggle(p.id)} />
            ))}
          </section>
        )}
    </div>
  );
}
