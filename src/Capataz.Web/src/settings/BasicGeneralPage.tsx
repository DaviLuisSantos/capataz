// Basic general page: the few machine-wide settings most people touch, plus theme and remote access.
import type { JSX } from 'preact';
import { t } from '../i18n';
import { SwitchControl } from '../SettingsControls';
import { appearance, setAppearance } from '../store';
import { PRESETS, type ThemeId } from '../theme';
import { LanguageSelect } from './AppearanceCard';
import { isLocked } from './logic';
import { SettingRow } from './SettingRow';
import { items, readOnly, readPath, setPath } from './state';
import type { FieldItem } from './types';
import './base.css';
import './BasicGeneralPage.css';

const WORK = ['AutoResumeInterrupted', 'Memory.Enabled', 'Workspaces.AutoTitleEnabled'];

const BASIC_META: Record<string, { label: string; description?: string }> = {
  autoresumeinterrupted: {
    label: t('settings.general.resume'),
    description: t('settings.general.resumeHint'),
  },
  'memory.enabled': {
    label: t('settings.general.memory'),
    description: t('settings.general.memoryHint'),
  },
  'workspaces.autotitleenabled': {
    label: t('settings.general.autoTitle'),
  },
  'update.check': {
    label: t('settings.general.updateCheck'),
    description: t('settings.general.updateCheckHint'),
  },
  'update.channel': {
    label: t('settings.general.channel'),
  },
};

function withBasicMeta(it: FieldItem): FieldItem {
  const over = BASIC_META[it.f.path.toLowerCase()];
  if (!over) return it;
  return { f: it.f, meta: { ...it.meta, label: over.label, description: over.description } };
}

function itemOf(path: string): FieldItem | undefined {
  const low = path.toLowerCase();
  return items.value.find((it) => it.f.path.toLowerCase() === low);
}

function Rows({ paths }: { paths: string[] }) {
  return <>{paths.map((p) => { const it = itemOf(p); return it && <SettingRow key={p} item={withBasicMeta(it)} />; })}</>;
}

function ChannelRow() {
  const it = itemOf('Update.Channel');
  if (!it) return null;
  const f = it.f.choices && it.f.choices.length > 0 ? it.f : { ...it.f, choices: ['stable', 'beta'] };
  const base = withBasicMeta(it);
  return (
    <SettingRow item={{
      f,
      meta: { ...base.meta, control: 'segmented', choiceLabels: { stable: t('settings.general.stable'), beta: t('settings.general.beta') } },
    }} />
  );
}

function ThemeRow() {
  const a = appearance.value;
  const custom = a.custom;
  return (
    <div class="set-row">
      <div class="set-row-text"><span>{t('settings.appearance.theme')}</span></div>
      <div class="set-row-control">
        <select class="field" aria-label={t('settings.appearance.theme')} value={a.theme}
          onChange={(e) => setAppearance({ theme: e.currentTarget.value as ThemeId })}>
          {PRESETS.map((p) => <option key={p.id} value={p.id}>{p.label}</option>)}
          {custom && <option value="meu">{custom.nome}</option>}
        </select>
      </div>
    </div>
  );
}

function LanguageRow() {
  return (
    <div class="set-row">
      <div class="set-row-text"><span>{t('settings.appearance.language')}</span></div>
      <div class="set-row-control">
        <LanguageSelect />
      </div>
    </div>
  );
}

function RemoteRows() {
  const it = itemOf('Remote.Listen');
  if (!it) return null;
  const value = readPath('Remote.Listen');
  const on = typeof value === 'string' && value.trim() !== '';
  const port = readPath('Port');
  const portText = typeof port === 'number' || (typeof port === 'string' && port !== '') ? String(port) : '5317';
  return (
    <>
      <div class="set-row">
        <div class="set-row-text">
          <span>{t('settings.general.remote')}</span>
          <p>{t('settings.general.remoteHint')}</p>
        </div>
        <div class="set-row-control">
          <SwitchControl id="set-basic-remote" label={t('settings.general.remote')} value={on}
            disabled={readOnly.value || isLocked(it.f)}
            onChange={(v) => setPath('Remote.Listen', v ? `0.0.0.0:${portText}` : null)} />
        </div>
      </div>
      {on && (
        <>
          <SettingRow item={it} />
          <p class="set-bgen-warn">{t('settings.general.remoteWarning')}</p>
        </>
      )}
    </>
  );
}

export function BasicGeneralPage(): JSX.Element {
  return (
    <div class="set-bgen-page">
      <header class="set-head">
        <h1>{t('settings.common.general')}</h1>
        <p>{t('settings.general.subtitle')}</p>
      </header>
      <section class="set-card" aria-label={t('settings.general.work')}>
        <h3 class="set-card-title">{t('settings.general.work')}</h3>
        <Rows paths={WORK} />
      </section>
      <section class="set-card" aria-label={t('settings.general.appearance')}>
        <h3 class="set-card-title">{t('settings.general.appearance')}</h3>
        <ThemeRow />
        <LanguageRow />
      </section>
      <section class="set-card" aria-label={t('settings.general.access')}>
        <h3 class="set-card-title">{t('settings.general.access')}</h3>
        <RemoteRows />
        <Rows paths={['Update.Check']} />
        <ChannelRow />
      </section>
    </div>
  );
}
