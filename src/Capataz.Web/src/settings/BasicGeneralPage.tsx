// Basic general page: the few machine-wide settings most people touch, plus theme and remote access.
import type { JSX } from 'preact';
import { SwitchControl } from '../SettingsControls';
import { appearance, setAppearance } from '../store';
import { PRESETS, type ThemeId } from '../theme';
import { isLocked } from './logic';
import { SettingRow } from './SettingRow';
import { items, readOnly, readPath, setPath } from './state';
import type { FieldItem } from './types';
import './base.css';
import './BasicGeneralPage.css';

const WORK = ['AutoResumeInterrupted', 'Memory.Enabled', 'Workspaces.AutoTitleEnabled'];

const BASIC_META: Record<string, { label: string; description?: string }> = {
  autoresumeinterrupted: {
    label: 'Retomar jobs interrompidos',
    description: 'Continua de onde parou quando o Capataz reabre.',
  },
  'memory.enabled': {
    label: 'Lembrar lições de cada repositório',
    description: 'Usa o que aprendeu nos próximos jobs.',
  },
  'workspaces.autotitleenabled': {
    label: 'Dar título aos jobs automaticamente',
  },
  'update.check': {
    label: 'Avisar de versão nova',
    description: 'Nunca atualiza sozinho.',
  },
  'update.channel': {
    label: 'Canal de versões',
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
      meta: { ...base.meta, control: 'segmented', choiceLabels: { stable: 'Estável', beta: 'Beta' } },
    }} />
  );
}

function ThemeRow() {
  const a = appearance.value;
  const custom = a.custom;
  return (
    <div class="set-row">
      <div class="set-row-text"><span>Tema</span></div>
      <div class="set-row-control">
        <select class="field" aria-label="Tema" value={a.theme}
          onChange={(e) => setAppearance({ theme: e.currentTarget.value as ThemeId })}>
          {PRESETS.map((p) => <option key={p.id} value={p.id}>{p.label}</option>)}
          {custom && <option value="meu">{custom.nome}</option>}
        </select>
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
          <span>Acesso remoto</span>
          <p>Abrir o Capataz de outro aparelho, com token.</p>
        </div>
        <div class="set-row-control">
          <SwitchControl id="set-basic-remote" label="Acesso remoto" value={on}
            disabled={readOnly.value || isLocked(it.f)}
            onChange={(v) => setPath('Remote.Listen', v ? `0.0.0.0:${portText}` : null)} />
        </div>
      </div>
      {on && (
        <>
          <SettingRow item={it} />
          <p class="set-bgen-warn">Aberto para toda a rede; quem acessa de fora precisa do token.</p>
        </>
      )}
    </>
  );
}

export function BasicGeneralPage(): JSX.Element {
  return (
    <div class="set-bgen-page">
      <header class="set-head">
        <h1>Geral</h1>
        <p>Como o Capataz se comporta nesta máquina.</p>
      </header>
      <section class="set-card" aria-label="Trabalho">
        <h3 class="set-card-title">Trabalho</h3>
        <Rows paths={WORK} />
      </section>
      <section class="set-card" aria-label="Aparência">
        <h3 class="set-card-title">Aparência</h3>
        <ThemeRow />
      </section>
      <section class="set-card" aria-label="Acesso e versão">
        <h3 class="set-card-title">Acesso e versão</h3>
        <RemoteRows />
        <Rows paths={['Update.Check']} />
        <ChannelRow />
      </section>
    </div>
  );
}
