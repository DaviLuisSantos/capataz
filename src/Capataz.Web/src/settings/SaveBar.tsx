// Bar at the bottom of the settings screen: pending edits and the progress of applying them.
import type { JSX } from 'preact';
import { useEffect, useId, useState } from 'preact/hooks';
import { t, tn } from '../i18n';
import { formatValue } from '../SettingsControls';
import { dialog } from '../store';
import type { ConfigField } from '../types';
import { currentOf, fallbackOf, isSecretField } from './logic';
import { metaFor } from './meta';
import {
  apply, applyNow, discard, fieldAt, forbidden, message, pending, pendingCount, readOnly,
  saveAndApply, saveOnly, view,
} from './state';
import type { PendingChange } from './types';
import './SaveBar.css';

const FAILED_TEXT = t('settings.saveBar.failed');

/** True while the bar is the one showing `message`, so Notices does not repeat it. */
export function saveBarShowsMessage(): boolean {
  if (message.value?.tone !== 'error') return false;
  return apply.value.phase === 'failed' || pendingCount.value > 0;
}

function addressOf(url: string): string {
  try { return new URL(url).host; } catch { return url; }
}

function jobsText(n: number): string {
  return n > 0 ? tn('settings.saveBar.whenJobs', n) : t('settings.saveBar.whenRunningJobs');
}

function confirmApplyNow(n: number): void {
  const stops = n > 0 ? tn('settings.saveBar.stops', n) : t('settings.saveBar.stopsRunning');
  dialog.value = {
    text: t('settings.saveBar.confirm', { stops }),
    okLabel: t('settings.saveBar.applyNow'),
    danger: true,
    onOk: () => { void applyNow(true); },
  };
}

function isSecretPath(path: string, f: ConfigField | undefined): boolean {
  if (f) return isSecretField(f);
  // A new key inside a secret map has no field of its own.
  const low = path.toLowerCase();
  return /ApiKey$/i.test(path)
    || (view.value?.fields ?? []).some((x) => x.secret === true && low.startsWith(x.path.toLowerCase() + '.'));
}

function reviewRow(path: string, p: PendingChange) {
  const f = fieldAt(path);
  const meta = metaFor(f ?? { path, type: 'string', origin: 'machine' });
  const show = (v: unknown) => (typeof v === 'string' && meta.choiceLabels?.[v]) || formatValue(v);
  const secret = isSecretPath(path, f);
  const from = f ? currentOf(f, view.value?.pendingRestart === true) : null;
  let to: string;
  if (p.kind === 'remove') {
    to = !f ? t('settings.saveBar.removed') : secret ? t('settings.saveBar.backToBase')
      : t('settings.saveBar.backToBaseValue', { value: show(fallbackOf(f)) });
  } else {
    to = secret ? t('settings.saveBar.hidden') : show(p.value);
  }
  return (
    <tr key={path}>
      <th scope="row">
        {meta.label}
        {!f && <small>{path}</small>}
      </th>
      <td>{secret ? t('settings.saveBar.hidden') : show(from)}</td>
      <td>{to}</td>
    </tr>
  );
}

export function SaveBar(): JSX.Element | null {
  const [reviewing, setReviewing] = useState(false);
  const reviewId = useId();
  const count = pendingCount.value;
  useEffect(() => {
    if (count === 0) setReviewing(false);
  }, [count]);

  const { phase, runningJobs, newUrl } = apply.value;
  if (count === 0 && phase === 'idle') return null;

  const locked = readOnly.value;
  const link = newUrl ? <a href={newUrl}>{t('settings.saveBar.openIn', { address: addressOf(newUrl) })}</a> : null;
  const error = saveBarShowsMessage() ? message.value?.text : undefined;

  let status: JSX.Element | null = null;
  if (phase === 'saving') {
    status = (
      <div class="set-savebar-status">
        <span role="status">{t('settings.saveBar.savingChanges')}</span>
        <button type="button" class="btn btn-primary" disabled>{t('settings.saveBar.saving')}</button>
      </div>
    );
  } else if (phase === 'restarting') {
    status = (
      <div class="set-savebar-status">
        <span class="set-savebar-busy" aria-hidden="true" />
        <span role="status">
          {newUrl ? t('settings.saveBar.restartingNewPort') : t('settings.saveBar.restarting')}
        </span>
        {link ?? <button type="button" class="btn btn-primary" disabled>{t('settings.saveBar.applying')}</button>}
      </div>
    );
  } else if (phase === 'waiting') {
    status = (
      <div class="set-savebar-status">
        <span role="status">
          {jobsText(runningJobs)}
          {newUrl ? t('settings.saveBar.newPortAfterRestart') : ''}
        </span>
        {link}
        <button type="button" class="btn" disabled={forbidden.value || locked}
          onClick={() => confirmApplyNow(runningJobs)}>{t('settings.saveBar.applyNow')}</button>
      </div>
    );
  } else if (phase === 'failed') {
    status = (
      <div class="set-savebar-status failed">
        <span role="alert">{error ?? FAILED_TEXT}</span>
        <button type="button" class="btn" onClick={() => {
          apply.value = { phase: 'idle', runningJobs: 0 };
          if (message.value?.tone === 'error') message.value = null;
        }}>{t('settings.common.close')}</button>
        <button type="button" class="btn btn-primary" disabled={locked}
          onClick={() => { void (pendingCount.value > 0 ? saveAndApply() : applyNow(false)); }}>{t('settings.common.retry')}</button>
      </div>
    );
  } else if (error) {
    status = (
      <div class="set-savebar-status failed">
        <span role="alert">{error}</span>
      </div>
    );
  }

  return (
    <div class="set-savebar" role="region" aria-label={t('settings.saveBar.region')}
      onKeyDown={(e) => {
        if (e.key !== 'Escape' || !reviewing) return;
        e.preventDefault();
        e.stopPropagation();
        setReviewing(false);
      }}>
      {reviewing && count > 0 && (
        <div class="set-savebar-review" id={reviewId} tabIndex={0}>
          <table aria-label={t('settings.saveBar.summary')}>
            <thead>
              <tr><th scope="col">{t('settings.saveBar.option')}</th><th scope="col">{t('settings.saveBar.from')}</th><th scope="col">{t('settings.saveBar.to')}</th></tr>
            </thead>
            <tbody>
              {Object.entries(pending.value).map(([path, p]) => reviewRow(path, p))}
            </tbody>
          </table>
        </div>
      )}
      {status}
      {count > 0 && phase !== 'failed' && (
        <div class="set-savebar-row">
          <span class="set-savebar-count">
            {tn('settings.common.pendingChanges', count)}
          </span>
          <button type="button" class="btn" disabled={phase === 'saving'}
            onClick={() => { discard(); setReviewing(false); }}>{t('settings.saveBar.discard')}</button>
          <button type="button" class="btn" aria-expanded={reviewing}
            aria-controls={reviewing ? reviewId : undefined}
            onClick={() => setReviewing(!reviewing)}>{reviewing ? t('settings.saveBar.hideChanges') : t('settings.saveBar.showChanges')}</button>
          {phase !== 'saving' && phase !== 'restarting' && (
            <>
              <button type="button" class="btn" disabled={locked}
                onClick={() => { void saveOnly(); }}>{t('settings.saveBar.saveOnly')}</button>
              <button type="button" class="btn btn-primary" disabled={locked}
                onClick={() => { void saveAndApply(); }}>{t('settings.saveBar.saveAndApply')}</button>
            </>
          )}
        </div>
      )}
      {count > 0 && phase === 'failed' && (
        <div class="set-savebar-row">
          <span class="set-savebar-count">
            {tn('settings.common.pendingChanges', count)}
          </span>
          <button type="button" class="btn" onClick={() => { discard(); setReviewing(false); }}>{t('settings.saveBar.discard')}</button>
          <button type="button" class="btn" aria-expanded={reviewing}
            aria-controls={reviewing ? reviewId : undefined}
            onClick={() => setReviewing(!reviewing)}>{reviewing ? t('settings.saveBar.hideChanges') : t('settings.saveBar.showChanges')}</button>
          <button type="button" class="btn" disabled={locked}
            onClick={() => { void saveOnly(); }}>{t('settings.saveBar.saveOnly')}</button>
        </div>
      )}
    </div>
  );
}
