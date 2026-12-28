// Machine diagnostics, configuration paths and maintenance actions.
import type { ComponentChildren } from 'preact';
import { useEffect, useState } from 'preact/hooks';
import { t } from '../i18n';
import { amountText } from '../Quotas';
import { refreshHeader, usage } from '../store';
import type { ConfigField, UsageEntry } from '../types';
import './base.css';
import { PROVIDERS, providerOfPath } from './providers';
import { caps, load, prune, readOnly, view } from './state';

const KEY_OWNERS: Record<string, string> = { gemini: 'Gemini', dsh: 'DSH' };

function usageOf(e: UsageEntry): string {
  const parts = e.windows.map((w) => `${w.label}: ${t('settings.system.used', { percent: Math.round(w.usedPercent) })}`);
  if (e.balance) parts.push(`${e.balance.label}: ${amountText(e.balance)}`);
  if (parts.length > 0) return parts.join(' · ');
  if (e.error) return t('settings.system.unavailable');
  if (e.checking) return t('settings.system.checking');
  return e.note || (e.active ? t('settings.system.noWindows') : t('settings.system.off'));
}

// The machine probe writes its notes in Portuguese (MachineCapabilities); unknown ones are shown as they came.
function noteText(note: string | undefined): string | undefined {
  if (!note) return note;
  const silent = /^sem resposta em (.+) em ([\d.]+)s$/.exec(note);
  if (silent) return t('settings.system.noteNoAnswer', { url: silent[1], seconds: silent[2] });
  const exe = /^executável '(.*)' não encontrado$/.exec(note);
  if (exe) return t('settings.system.noteNoExecutable', { name: exe[1] });
  const variable = /^variável (.+) vazia$/.exec(note);
  return variable ? t('settings.system.noteEmptyVariable', { name: variable[1] }) : note;
}

function Row({ label, detail, children }: { label: string; detail?: ComponentChildren; children?: ComponentChildren }) {
  return (
    <div class="set-row">
      <div class="set-row-text">
        <span>{label}</span>
        {detail && <p style={{ overflowWrap: 'anywhere' }}>{detail}</p>}
      </div>
      {children && <div class="set-row-control">{children}</div>}
    </div>
  );
}

function Status({ ok, yes = t('settings.system.found'), no = t('settings.system.notFound') }: { ok: boolean; yes?: string; no?: string }) {
  return <><span class={`set-dot ${ok ? 'ok' : 'warn'}`} aria-hidden="true" /><span>{ok ? yes : no}</span></>;
}

function CopyButton({ text, what }: { text: string; what: string }) {
  const [result, setResult] = useState<string | null>(null);
  useEffect(() => {
    if (!result) return;
    const t = setTimeout(() => setResult(null), 2000);
    return () => clearTimeout(t);
  }, [result]);
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text);
      setResult(t('settings.common.copied'));
    } catch {
      setResult(t('settings.system.copyFailed'));
    }
  };
  return (
    <button type="button" class="btn btn-sm" aria-label={t('settings.system.copyWhat', { what })} onClick={copy}>
      <span aria-live="polite">{result ?? t('settings.common.copy')}</span>
    </button>
  );
}

function PathRow({ label, path, empty = t('settings.system.notInformed') }: { label: string; path?: string | null; empty?: string }) {
  return (
    <Row label={label} detail={path || empty}>
      {path && <CopyButton text={path} what={label.toLowerCase()} />}
    </Row>
  );
}

const keyPresent = (f: ConfigField) => !/ausente/i.test(f.description ?? '') && !!f.effective;

export function SystemPage() {
  useEffect(() => { refreshHeader(); }, []);
  const c = caps.value;
  const v = view.value;
  // OpenRouter's key is already reported by the capabilities probe.
  const keys = (v?.fields ?? []).filter((f) => /ApiKeyVariable$/i.test(f.path) && !/^(OpenRouter|Usage)\./i.test(f.path));
  const ownerOf = (f: ConfigField) => {
    const head = f.path.split('.')[0];
    // The compatible presets share the section, so each one goes by its own name.
    if (/^OpenAiCompatible$/i.test(head))
      return PROVIDERS.find((p) => p.id === providerOfPath(f.path))?.name ?? f.path.split('.')[1];
    return KEY_OWNERS[head.toLowerCase()] ?? head;
  };

  return (
    <>
      <section class="set-card" aria-label={t('settings.system.capabilities')}>
        <h3 class="set-card-title">{t('settings.system.capabilities')}</h3>
        <div>
          {c ? (
            <>
              <Row label="Ollama" detail={noteText(c.notes?.Ollama)}>
                <Status ok={c.ollamaUp} yes={t('settings.system.responding')} no={t('settings.system.noAnswer')} />
              </Row>
              <Row label="OpenCode" detail={noteText(c.notes?.OpenCode)}>
                <Status ok={c.openCodeFound} />
              </Row>
              <Row label="Antigravity (agy)" detail={c.agyPath || noteText(c.notes?.Antigravity)}>
                <Status ok={!!c.agyPath} />
                {c.agyPath && <CopyButton text={c.agyPath} what={t('settings.system.agyPath')} />}
              </Row>
              <Row label="DSH" detail={c.dshPath || noteText(c.notes?.Dsh)}>
                <Status ok={!!c.dshPath} />
                {c.dshPath && <CopyButton text={c.dshPath} what={t('settings.system.dshPath')} />}
              </Row>
              <Row label={t('settings.system.openRouterKey')} detail={noteText(c.notes?.OpenRouter)}>
                <Status ok={c.openRouterKey} yes={t('settings.system.configured')} no={t('settings.system.missing')} />
              </Row>
              {Object.entries(c.notes ?? {})
                .filter(([k]) => !['Ollama', 'OpenCode', 'Antigravity', 'Dsh', 'OpenRouter', 'Gemini'].includes(k))
                .map(([k, note]) => <Row key={k} label={k} detail={noteText(note)} />)}
            </>
          ) : <Row label={t('settings.system.noDetection')} />}
          {keys.map((f) => (
            <Row key={f.path} label={t('settings.system.keyOf', { owner: ownerOf(f) })} detail={String(f.effective ?? '')}>
              <Status ok={keyPresent(f)} yes={t('settings.system.configured')} no={t('settings.system.missing')} />
            </Row>
          ))}
        </div>
      </section>

      <section class="set-card" aria-label={t('settings.system.quota')}>
        <h3 class="set-card-title">{t('settings.system.quota')}</h3>
        <div>
          {usage.value
            ? usage.value.filter((e) => !e.statsOnly).map((e) => <Row key={e.id} label={e.name} detail={usageOf(e)} />)
            : <Row label={t('settings.system.noReading')} />}
        </div>
      </section>

      <section class="set-card" aria-label={t('settings.system.files')}>
        <h3 class="set-card-title">{t('settings.system.files')}</h3>
        <div>
          <PathRow label={t('settings.system.dataFolder')} path={v?.dataDirectory} />
          <PathRow label={t('settings.system.machineConfig')} path={v?.machinePath} />
          <PathRow label={t('settings.system.baseConfig')} path={v?.basePath}
            empty={v?.baseOrigin === 'embedded' ? t('settings.system.embedded') : t('settings.system.notInformed')} />
          <Row label={t('settings.system.notEditable')} detail={t('settings.system.notEditableDetail')} />
        </div>
      </section>

      <section class="set-card" aria-label={t('settings.system.maintenance')}>
        <h3 class="set-card-title">{t('settings.system.maintenance')}</h3>
        <div>
          <Row label={t('settings.system.redundant')} detail={t('settings.system.redundantDetail')}>
            <button type="button" class="btn btn-sm" disabled={readOnly.value || !v} onClick={() => prune()}>
              {t('settings.system.prune')}
            </button>
          </Row>
          <Row label={t('settings.system.diagnostics')} detail={t('settings.system.diagnosticsDetail')}>
            <button type="button" class="btn btn-sm" onClick={() => { load(); refreshHeader(); }}>
              {t('settings.system.reload')}
            </button>
          </Row>
        </div>
      </section>
    </>
  );
}
