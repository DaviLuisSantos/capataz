// Bar at the bottom of the settings screen: pending edits and the progress of applying them.
import type { JSX } from 'preact';
import { useEffect, useId, useState } from 'preact/hooks';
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

const FAILED_TEXT = 'Não foi possível aplicar. As alterações salvas continuam guardadas.';

/** True while the bar is the one showing `message`, so Notices does not repeat it. */
export function saveBarShowsMessage(): boolean {
  if (message.value?.tone !== 'error') return false;
  return apply.value.phase === 'failed' || pendingCount.value > 0;
}

function addressOf(url: string): string {
  try { return new URL(url).host; } catch { return url; }
}

function jobsText(n: number): string {
  if (n === 1) return 'Será aplicado quando 1 job terminar';
  if (n > 1) return `Será aplicado quando ${n} jobs terminarem`;
  return 'Será aplicado quando os jobs em execução terminarem';
}

function confirmApplyNow(n: number): void {
  const stops = n === 1 ? '1 job em execução vai parar' : n > 1 ? `${n} jobs em execução vão parar` : 'Os jobs em execução vão parar';
  dialog.value = {
    text: `Aplicar agora reinicia o servidor. ${stops}. Continuar?`,
    okLabel: 'Aplicar agora',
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
    to = !f ? 'removido' : secret ? 'volta pra base' : `${show(fallbackOf(f))} (volta pra base)`;
  } else {
    to = secret ? 'oculto' : show(p.value);
  }
  return (
    <tr key={path}>
      <th scope="row">
        {meta.label}
        {!f && <small>{path}</small>}
      </th>
      <td>{secret ? 'oculto' : show(from)}</td>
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
  const link = newUrl ? <a href={newUrl}>Abrir em {addressOf(newUrl)}</a> : null;
  const error = saveBarShowsMessage() ? message.value?.text : undefined;

  let status: JSX.Element | null = null;
  if (phase === 'saving') {
    status = (
      <div class="set-savebar-status">
        <span role="status">Salvando as alterações…</span>
        <button type="button" class="btn btn-primary" disabled>Salvando…</button>
      </div>
    );
  } else if (phase === 'restarting') {
    status = (
      <div class="set-savebar-status">
        <span class="set-savebar-busy" aria-hidden="true" />
        <span role="status">
          {newUrl ? 'Reiniciando o servidor… Ele vai voltar em outra porta.' : 'Reiniciando o servidor…'}
        </span>
        {link ?? <button type="button" class="btn btn-primary" disabled>Aplicando…</button>}
      </div>
    );
  } else if (phase === 'waiting') {
    status = (
      <div class="set-savebar-status">
        <span role="status">
          {jobsText(runningJobs)}
          {newUrl ? '. Depois do reinício, o servidor atende em outra porta.' : ''}
        </span>
        {link}
        <button type="button" class="btn" disabled={forbidden.value || locked}
          onClick={() => confirmApplyNow(runningJobs)}>Aplicar agora</button>
      </div>
    );
  } else if (phase === 'failed') {
    status = (
      <div class="set-savebar-status failed">
        <span role="alert">{error ?? FAILED_TEXT}</span>
        <button type="button" class="btn" onClick={() => {
          apply.value = { phase: 'idle', runningJobs: 0 };
          if (message.value?.tone === 'error') message.value = null;
        }}>Fechar</button>
        <button type="button" class="btn btn-primary" disabled={locked}
          onClick={() => { void (pendingCount.value > 0 ? saveAndApply() : applyNow(false)); }}>Tentar de novo</button>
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
    <div class="set-savebar" role="region" aria-label="Alterações das configurações"
      onKeyDown={(e) => {
        if (e.key !== 'Escape' || !reviewing) return;
        e.preventDefault();
        e.stopPropagation();
        setReviewing(false);
      }}>
      {reviewing && count > 0 && (
        <div class="set-savebar-review" id={reviewId} tabIndex={0}>
          <table aria-label="Resumo das alterações">
            <thead>
              <tr><th scope="col">Opção</th><th scope="col">De</th><th scope="col">Para</th></tr>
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
            {count === 1 ? '1 alteração pendente' : `${count} alterações pendentes`}
          </span>
          <button type="button" class="btn" disabled={phase === 'saving'}
            onClick={() => { discard(); setReviewing(false); }}>Descartar</button>
          <button type="button" class="btn" aria-expanded={reviewing}
            aria-controls={reviewing ? reviewId : undefined}
            onClick={() => setReviewing(!reviewing)}>{reviewing ? 'Ocultar alterações' : 'Ver alterações'}</button>
          {phase !== 'saving' && phase !== 'restarting' && (
            <>
              <button type="button" class="btn" disabled={locked}
                onClick={() => { void saveOnly(); }}>Só salvar</button>
              <button type="button" class="btn btn-primary" disabled={locked}
                onClick={() => { void saveAndApply(); }}>Salvar e aplicar</button>
            </>
          )}
        </div>
      )}
      {count > 0 && phase === 'failed' && (
        <div class="set-savebar-row">
          <span class="set-savebar-count">
            {count === 1 ? '1 alteração pendente' : `${count} alterações pendentes`}
          </span>
          <button type="button" class="btn" onClick={() => { discard(); setReviewing(false); }}>Descartar</button>
          <button type="button" class="btn" aria-expanded={reviewing}
            aria-controls={reviewing ? reviewId : undefined}
            onClick={() => setReviewing(!reviewing)}>{reviewing ? 'Ocultar alterações' : 'Ver alterações'}</button>
          <button type="button" class="btn" disabled={locked}
            onClick={() => { void saveOnly(); }}>Só salvar</button>
        </div>
      )}
    </div>
  );
}
