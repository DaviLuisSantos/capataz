// Who can come in from other machines, and the record of sensitive actions. Only the server machine may see it.
import type { JSX } from 'preact';
import { useEffect, useState } from 'preact/hooks';
import { ApiError, api, getJson } from '../api';
import { locale, t, type Key } from '../i18n';
import type { RemoteAccessView, RemoteAction, RemoteGrant } from '../types';
import './base.css';

const SHOWN = 8;

const day = (iso: string) => new Date(iso).toLocaleDateString(locale());
const moment = (iso: string) => new Date(iso).toLocaleString(locale(), { dateStyle: 'short', timeStyle: 'short' });

/** The label of a code the server writes; the code itself when this version does not know it. */
function labelOf(prefix: string, code: string): string {
  const key = `${prefix}.${code}` as Key;
  const text = t(key);
  return text === key ? code : text;
}

const grantTitle = (g: RemoteGrant) =>
  (g.kind === 'session' ? t('settings.remote.session', { address: g.address ?? '?' }) : t('settings.remote.token', { name: g.name ?? '' }));

function GrantRow({ grant: g, main, busy, onRevoke }: { grant: RemoteGrant; main: string | null; busy: boolean; onRevoke: () => void }) {
  const dates = t('settings.remote.dates', { since: day(g.createdAt), until: day(g.expiresAt) });
  const from = g.parent && (g.parent === main ? t('settings.remote.fromMain') : t('settings.remote.fromToken', { id: g.parent }));
  return (
    <div class="set-row">
      <div class="set-row-text">
        <span>{grantTitle(g)}</span>
        <p>{[g.id, from, dates].filter(Boolean).join(' · ')}</p>
      </div>
      <div class="set-row-control">
        <button type="button" class="btn btn-sm" disabled={busy} onClick={onRevoke}
          aria-label={t('settings.remote.revokeWhat', { what: `${grantTitle(g)} ${g.id}` })}>
          {t('settings.remote.revoke')}
        </button>
      </div>
    </div>
  );
}

function ActionRow({ action: a }: { action: RemoteAction }) {
  const origin = a.origin === 'local' || a.origin === 'cli' ? t(`settings.remote.origin.${a.origin}`) : a.origin;
  return (
    <div class="set-row">
      <div class="set-row-text">
        <span>{labelOf('settings.remote.action', a.action)}</span>
        <p style={{ overflowWrap: 'anywhere' }}>{[moment(a.at), origin, a.token, a.target].filter(Boolean).join(' · ')}</p>
      </div>
      <div class="set-row-control">
        <span class={`set-dot ${a.result === 'done' ? 'ok' : 'warn'}`} aria-hidden="true" />
        <span>{labelOf('settings.remote.result', a.result)}</span>
      </div>
    </div>
  );
}

export function RemoteAccessCard(): JSX.Element {
  const [view, setView] = useState<RemoteAccessView | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [all, setAll] = useState(false);

  const load = async () => {
    try {
      setView(await getJson<RemoteAccessView>('/remote/access'));
      setProblem(null);
    } catch (e) {
      setProblem(t(e instanceof ApiError && e.status === 403 ? 'settings.remote.onlyServer' : 'settings.remote.unavailable'));
    }
  };
  useEffect(() => { load(); }, []);

  const revoke = async (g: RemoteGrant) => {
    const question = g.kind === 'token' ? 'settings.remote.confirmToken' : 'settings.remote.confirmSession';
    if (!window.confirm(t(question, { what: grantTitle(g) }))) return;
    setBusy(true);
    try {
      await api(`/remote/access/${encodeURIComponent(g.id)}`, { method: 'DELETE' });
    } catch (e) {
      // 404: it expired or was revoked elsewhere meanwhile; the new list shows it.
      if (!(e instanceof ApiError && e.status === 404)) window.alert(t('settings.remote.revokeFailed'));
    }
    await load();
    setBusy(false);
  };

  const actions = view?.actions ?? [];
  return (
    <>
      <section class="set-card" aria-label={t('settings.remote.accesses')}>
        <h3 class="set-card-title">{t('settings.remote.accesses')}</h3>
        {problem && <div class="set-row" role="status"><div class="set-row-text"><p>{problem}</p></div></div>}
        {view && !problem && (
          <div>
            <div class="set-row">
              <div class="set-row-text">
                <span>{t('settings.remote.main')}</span>
                <p>{[view.mainToken, t('settings.remote.mainHint')].filter(Boolean).join(' · ')}</p>
              </div>
            </div>
            {view.grants.map((g) => (
              <GrantRow key={g.id} grant={g} main={view.mainToken ?? null} busy={busy} onRevoke={() => revoke(g)} />
            ))}
            <div class="set-row"><div class="set-row-text"><p>{t('settings.remote.addHint')}</p></div></div>
          </div>
        )}
      </section>
      {view && !problem && (
        <section class="set-card" aria-label={t('settings.remote.actions')}>
          <h3 class="set-card-title">{t('settings.remote.actions')}</h3>
          <div>
            {actions.length === 0 && <div class="set-row"><div class="set-row-text"><p>{t('settings.remote.noActions')}</p></div></div>}
            {(all ? actions : actions.slice(0, SHOWN)).map((a, i) => <ActionRow key={`${a.at}:${i}`} action={a} />)}
            {actions.length > SHOWN && (
              <button type="button" class="set-more" aria-expanded={all} onClick={() => setAll(!all)}>
                {all ? t('settings.remote.fewer') : t('settings.remote.more', { n: actions.length })}
              </button>
            )}
          </div>
        </section>
      )}
    </>
  );
}
