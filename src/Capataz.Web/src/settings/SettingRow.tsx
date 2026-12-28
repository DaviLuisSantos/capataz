// One setting as a row (text on the left, control on the right) and the card that groups rows of the same subject.
import type { JSX } from 'preact';
import { useEffect, useId, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { t } from '../i18n';
import { SemanticControl, formatValue } from '../SettingsControls';
import { Icon } from '../ui';
import { ORIGIN_LABEL, currentOf, isLocked, isModified, isSameValue, isSecretField, valueOf } from './logic';
import { SETTINGS_CATEGORIES } from './meta';
import {
  fieldErrors, items, pending, promote, readOnly, revert, setPath, view,
} from './state';
import type { ControlKind, FieldItem, GroupView } from './types';
import './base.css';
import './SettingRow.css';

type ControlSize = 'auto' | 'md' | 'lg' | 'wide';

const SIZE_OF: Record<ControlKind, ControlSize> = {
  switch: 'auto',
  segmented: 'auto',
  select: 'md',
  number: 'md',
  duration: 'md',
  currency: 'md',
  bytes: 'md',
  megabytes: 'md',
  percent: 'lg',
  ratio: 'lg',
  text: 'lg',
  url: 'lg',
  'env-var': 'lg',
  'ordered-list': 'wide',
  json: 'wide',
  'secret-kv': 'wide',
};

function sizeOf(item: FieldItem, secret: boolean): ControlSize {
  if (secret) return item.f.type === 'map' ? 'wide' : 'lg';
  return SIZE_OF[item.meta.control];
}

function RowMenu({ item, secret }: { item: FieldItem; secret: boolean }) {
  const { f, meta } = item;
  const [open, setOpen] = useState(false);
  const [up, setUp] = useState(false);
  const [copied, setCopied] = useState<'ok' | 'failed' | null>(null);
  const root = useRef<HTMLDivElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const panel = useRef<HTMLDivElement>(null);
  const id = useId();

  const close = () => {
    setOpen(false);
    trigger.current?.focus({ preventScroll: true });
  };

  useLayoutEffect(() => {
    if (!open) return;
    const p = panel.current;
    const t = trigger.current;
    if (!p || !t) return;
    const anchor = t.getBoundingClientRect();
    setUp(anchor.bottom + p.offsetHeight + 8 > window.innerHeight && anchor.top > p.offsetHeight + 8);
    p.querySelector<HTMLElement>('button')?.focus({ preventScroll: true });
  }, [open]);

  useEffect(() => {
    if (!open) return;
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return;
      e.preventDefault();
      e.stopPropagation();
      close();
    };
    const onPointerDown = (e: PointerEvent) => {
      if (root.current?.contains(e.target as Node)) return;
      setOpen(false);
      // After the click has moved focus: give it back unless it landed on another control.
      setTimeout(() => {
        const active = document.activeElement;
        if (!active || active === document.body || active.hasAttribute('data-path') || root.current?.contains(active)) {
          trigger.current?.focus({ preventScroll: true });
        }
      });
    };
    document.addEventListener('keydown', onKeyDown, true);
    document.addEventListener('pointerdown', onPointerDown, true);
    return () => {
      document.removeEventListener('keydown', onKeyDown, true);
      document.removeEventListener('pointerdown', onPointerDown, true);
    };
  }, [open]);

  useEffect(() => {
    if (!copied) return;
    const timer = setTimeout(() => setCopied(null), 1600);
    return () => clearTimeout(timer);
  }, [copied]);

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(f.path);
      setCopied('ok');
    } catch {
      setCopied('failed');
    }
  };

  const p = pending.value[f.path];
  const hasMachine = f.machine !== null && f.machine !== undefined;
  const writable = !readOnly.value && !isLocked(f);
  const canRevert = writable && p?.kind !== 'remove' && (hasMachine || p?.kind === 'set');
  // A secret is never promoted: its value is write-only and the base file is committed to git.
  const canPromote = writable && !secret && !p && hasMachine && view.value?.baseOrigin === 'repo';

  return (
    <div class="set-menu" ref={root}
      onFocusOut={(e) => {
        const next = e.relatedTarget as Node | null;
        if (open && next && !root.current?.contains(next)) setOpen(false);
      }}>
      <button ref={trigger} type="button" class="icon-btn set-menu-btn"
        aria-label={t('settings.row.moreOf', { label: meta.label })} title={t('settings.row.more')}
        aria-haspopup="dialog" aria-expanded={open} aria-controls={open ? id : undefined}
        onClick={() => setOpen(!open)}>
        <span aria-hidden="true">⋯</span>
      </button>
      {open && (
        <div ref={panel} id={id} class={`set-menu-panel${up ? ' up' : ''}`}
          role="dialog" aria-label={t('settings.row.detailsOf', { label: meta.label })}>
          <div class="set-menu-key">
            <code>{f.path}</code>
            <button type="button" class="btn btn-sm" onClick={copy}>
              <Icon name={copied === 'ok' ? 'check' : 'copy'} size={13} />
              <span aria-live="polite">
                {copied === 'ok' ? t('settings.common.copied') : copied === 'failed' ? t('settings.row.copyFailed') : t('settings.common.copy')}
              </span>
            </button>
          </div>
          <dl class="set-menu-info">
            <dt>{t('settings.row.origin')}</dt>
            <dd>{ORIGIN_LABEL[f.origin]}</dd>
            {!secret && (
              <>
                <dt>{t('settings.row.baseValue')}</dt>
                <dd>{formatValue(f.base)}</dd>
              </>
            )}
          </dl>
          {(canRevert || canPromote) && (
            <div class="set-menu-actions">
              {canRevert && (
                <button type="button" class="btn btn-sm" title={t('settings.row.revertTitle')}
                  onClick={() => { close(); revert(f); }}>{t('settings.row.revert')}</button>
              )}
              {canPromote && (
                <button type="button" class="btn btn-sm" title={t('settings.row.promoteTitle')}
                  onClick={() => { close(); void promote(f); }}>{t('settings.row.promote')}</button>
              )}
            </div>
          )}
        </div>
      )}
    </div>
  );
}

/** Changes when a pending edit goes away, so controls that keep a local draft of a secret start clean. */
function useDraftEpoch(hasPending: boolean): number {
  const state = useRef({ had: hasPending, epoch: 0 });
  if (state.current.had && !hasPending) state.current.epoch++;
  state.current.had = hasPending;
  return state.current.epoch;
}

/** Content below a row's control that works on the same value. Not asked for on secret, locked or read-only rows. */
export type RowExtra = (row: { item: FieldItem; value: unknown; onChange: (v: unknown) => void }) => JSX.Element | null;

export function SettingRow(p: { item: FieldItem; breadcrumb?: boolean; extra?: RowExtra }): JSX.Element {
  const { f, meta } = p.item;
  const change = pending.value[f.path];
  const epoch = useDraftEpoch(change !== undefined);
  const error = fieldErrors.value[f.path];
  const restartPending = view.value?.pendingRestart === true;
  const secret = isSecretField(f);
  const locked = isLocked(f);
  const size = sizeOf(p.item, secret);
  // A secret only ever shows what is being typed now.
  const value = secret
    ? (change?.kind === 'set' ? change.value : null)
    : valueOf(f, change, restartPending);
  const afterRestart = restartPending && !change && !isSameValue(currentOf(f, true), f.effective);
  const marked = change !== undefined || isModified(f);
  const onChange = (v: unknown) => setPath(f.path, v);
  const extra = secret || locked || readOnly.value ? null : p.extra?.({ item: p.item, value, onChange });
  const category = p.breadcrumb ? SETTINGS_CATEGORIES.find((c) => c.id === meta.category)?.title : undefined;

  return (
    <div class={`set-row set-field set-field-${size}`} data-path={f.path} tabIndex={-1}>
      <div class="set-row-text">
        {p.breadcrumb && <small class="set-field-crumb">{category} › {meta.group}</small>}
        <div class="set-field-label">
          <span>{meta.label}</span>
          {marked && (
            <span class={`set-dot set-field-dot${change ? ' warn' : ''}`}
              title={change ? t('settings.row.pending') : t('settings.row.modified')}>
              <span class="sr-only">{change ? t('settings.row.pending') : t('settings.row.modified')}</span>
            </span>
          )}
        </div>
        {meta.description && <p>{meta.description}</p>}
        {locked && (
          <p class="set-field-note">
            {f.origin === 'env' ? t('settings.row.fromEnv') : t('settings.row.fromCli')}
          </p>
        )}
        {afterRestart && <p class="set-field-note">{t('settings.row.afterRestart')}</p>}
        {error && <p class="set-field-error" role="alert">{error}</p>}
      </div>
      <div class="set-row-control">
        <SemanticControl key={secret ? epoch : 0}
          f={secret && !f.secret ? { ...f, secret: true } : f} meta={meta}
          value={value} disabled={readOnly.value || locked}
          onChange={onChange} />
      </div>
      <RowMenu item={p.item} secret={secret} />
      {extra && <div class="set-field-extra">{extra}</div>}
    </div>
  );
}

type Placement = 'essential' | 'more';

export function SettingGroup(p: { group: GroupView; extra?: RowExtra }): JSX.Element {
  const [open, setOpen] = useState(false);
  const root = useRef<HTMLElement>(null);
  const placed = useRef(new Map<string, Placement>());
  const id = useId();

  // An edit moves a row between `essential` and `more`; re-parenting it under the user's cursor would drop focus,
  // so a row stays put while its section is open or while it holds the focus.
  const active = typeof document === 'undefined' ? null : document.activeElement;
  const focused = active && root.current?.contains(active)
    ? active.closest('[data-path]')?.getAttribute('data-path')
    : undefined;
  const next = new Map<string, Placement>();
  for (const { f } of p.group.essential) {
    next.set(f.path, open && placed.current.get(f.path) === 'more' ? 'more' : 'essential');
  }
  for (const { f } of p.group.more) {
    next.set(f.path, f.path === focused && placed.current.get(f.path) === 'essential' ? 'essential' : 'more');
  }
  placed.current = next;

  const order = new Map(items.value.map((it, i): [string, number] => [it.f.path, i]));
  const all = [...p.group.essential, ...p.group.more]
    .sort((a, b) => (order.get(a.f.path) ?? 0) - (order.get(b.f.path) ?? 0));
  const essential = all.filter((it) => next.get(it.f.path) === 'essential');
  const more = all.filter((it) => next.get(it.f.path) === 'more');

  return (
    <section ref={root} class="set-card set-group" aria-labelledby={`${id}-title`}>
      <h3 id={`${id}-title`} class="set-card-title">{p.group.name}</h3>
      {essential.map((it) => <SettingRow key={it.f.path} item={it} extra={p.extra} />)}
      {more.length > 0 && (
        <>
          <button type="button" class="set-more" aria-expanded={open} aria-controls={`${id}-more`}
            onClick={() => setOpen(!open)}>
            <Icon name={open ? 'chevronDown' : 'chevron'} size={13} />
            {open ? t('settings.row.showLess') : t('settings.row.showMore', { n: more.length })}
          </button>
          <div id={`${id}-more`} class="set-group-more" hidden={!open}>
            {open && more.map((it) => <SettingRow key={it.f.path} item={it} extra={p.extra} />)}
          </div>
        </>
      )}
    </section>
  );
}
