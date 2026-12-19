// Appearance and browser notifications. Both live in this browser only and apply immediately.
import { useEffect, useState } from 'preact/hooks';
import { LANGS, langChoice, setLang, t, type LangChoice } from '../i18n';
import { BrandIcon } from '../BrandIcon';
import { announce, appearance, notifyEnabled, setAppearance, toggleNotify } from '../store';
import { PRESETS, deriveTheme, parseThemeJson } from '../theme';
import type { Appearance, ThemeColors, ThemeId } from '../theme';
import './base.css';
import './AppearanceCard.css';

const permissionDenied = () => typeof Notification !== 'undefined' && Notification.permission === 'denied';

const COLORS: readonly { key: keyof ThemeColors; label: string }[] = [
  { key: 'fundo', label: t('settings.appearance.background') },
  { key: 'texto', label: t('settings.appearance.text') },
  { key: 'vez', label: t('settings.appearance.yourTurn') },
  { key: 'rodando', label: t('settings.appearance.running') },
  { key: 'passou', label: t('settings.appearance.passed') },
  { key: 'falhou', label: t('settings.appearance.failed') },
];

function currentTheme(a: Appearance): ThemeColors & { nome: string } {
  if (a.theme === 'meu' && a.custom) return a.custom;
  const p = PRESETS.find((x) => x.id === a.theme) ?? PRESETS[0];
  return { nome: p.label, ...p.colors };
}

function themeJson(t: ThemeColors & { nome: string }): string {
  const { nome, fundo, texto, vez, rodando, passou, falhou } = t;
  return JSON.stringify({ nome, fundo, texto, vez, rodando, passou, falhou }, null, 2);
}

function Miniature({ colors }: { colors: ThemeColors }) {
  const v = deriveTheme(colors).vars;
  const bar = (color: string, width: string) => <i style={{ background: color, width }} />;
  return (
    <span class="ap-mini" aria-hidden="true">
      <span class="ap-mini-side" style={{ background: v['--g0'] }}>
        {bar(v['--i2'], '75%')}{bar(v['--i3'], '50%')}
      </span>
      <span class="ap-mini-main" style={{ background: v['--g1'] }}>
        {bar(v['--ink'], '100%')}
        <span class="ap-mini-states">{bar(v['--run'], '30%')}{bar(v['--ok'], '30%')}{bar(v['--bad'], '30%')}</span>
        <b style={{ background: v['--vez'] }} />
      </span>
    </span>
  );
}

function ThemeSection() {
  const a = appearance.value;
  const cur = currentTheme(a);
  const json = themeJson(cur);
  const [text, setText] = useState(json);
  const [error, setError] = useState('');
  const [status, setStatus] = useState('');
  // The text follows the theme in use; what is typed stays until the theme changes.
  useEffect(() => { setText(json); setError(''); }, [json]);

  const options: { id: ThemeId; label: string; colors: ThemeColors }[] = [
    ...PRESETS,
    ...(a.custom ? [{ id: 'meu' as const, label: a.custom.nome, colors: a.custom }] : []),
  ];

  const setColor = (key: keyof ThemeColors, value: string) => {
    const nome = a.theme === 'meu' && a.custom ? a.custom.nome : t('settings.appearance.myTheme');
    setAppearance({ theme: 'meu', custom: { ...cur, nome, [key]: value.toLowerCase() } });
  };

  const apply = () => {
    setStatus('');
    const parsed = parseThemeJson(text);
    if (!parsed) {
      setError(t('settings.appearance.badTheme'));
      return;
    }
    setError('');
    setAppearance({ theme: 'meu', custom: parsed });
    setStatus(t('settings.appearance.themeApplied', { name: parsed.nome }));
    announce(t('settings.appearance.themeAnnounce'));
  };

  const copy = async () => {
    setError('');
    try {
      await navigator.clipboard.writeText(json);
      setStatus(t('settings.appearance.themeCopied'));
    } catch {
      setStatus('');
      setError(t('settings.appearance.copyBlocked'));
    }
  };

  const paste = async () => {
    setStatus('');
    try {
      setText(await navigator.clipboard.readText());
      setError('');
    } catch {
      setError(t('settings.appearance.pasteBlocked'));
    }
  };

  return (
    <section class="ap-section" aria-labelledby="ap-theme-title">
      <h3 class="ap-title" id="ap-theme-title">{t('settings.appearance.theme')}</h3>
      <p class="ap-desc">{t('settings.appearance.themeHint')}</p>
      <div class="ap-themes" role="group" aria-label={t('settings.appearance.theme')}>
        {options.map((o) => (
          <button key={o.id} type="button" class={`ap-theme${a.theme === o.id ? ' on' : ''}`}
            aria-pressed={a.theme === o.id} onClick={() => setAppearance({ theme: o.id })}>
            <Miniature colors={o.colors} />
            <span class="ap-theme-name">
              <span>{o.label}</span>
              {a.theme === o.id && <small>{t('settings.appearance.inUse')}</small>}
            </span>
          </button>
        ))}
      </div>
      <div class="ap-row ap-icon-row">
        <div class="ap-row-text">
          <label for="ap-icon-follows">{t('settings.appearance.iconFollows')}</label>
          <span class="ap-note">{t('settings.appearance.iconFollowsHint')}</span>
        </div>
        <div class="ap-icon-control">
          <BrandIcon size={32} />
          <button type="button" id="ap-icon-follows" class={`btn btn-sm${a.iconFollowsTheme ? ' btn-primary' : ''}`}
            role="switch" aria-checked={a.iconFollowsTheme} onClick={() => setAppearance({ iconFollowsTheme: !a.iconFollowsTheme })}>
            {a.iconFollowsTheme ? t('settings.appearance.iconOn') : t('settings.appearance.iconOff')}
          </button>
        </div>
      </div>
      <div class="ap-cols">
        <div>
          <h4 class="ap-subtitle">{t('settings.appearance.sixColors')}</h4>
          <div class="ap-colors">
            {COLORS.map((c) => (
              <label key={c.key} class="ap-color">
                <input type="color" value={cur[c.key]} onInput={(e) => setColor(c.key, e.currentTarget.value)} />
                <span>{c.label}</span>
                <code>{cur[c.key]}</code>
              </label>
            ))}
          </div>
        </div>
        <div>
          <h4 class="ap-subtitle"><label for="ap-json">{t('settings.appearance.themeFile')}</label></h4>
          <textarea id="ap-json" class="ap-json" spellcheck={false} value={text}
            aria-invalid={!!error} aria-describedby="ap-json-hint"
            onInput={(e) => { setText(e.currentTarget.value); setError(''); setStatus(''); }} />
          <p class="ap-hint" id="ap-json-hint">{t('settings.appearance.pasteHint')}</p>
          <div class="ap-actions">
            <button type="button" class="btn btn-sm" onClick={copy}>{t('settings.common.copy')}</button>
            <button type="button" class="btn btn-sm" onClick={paste}>{t('settings.appearance.paste')}</button>
            <button type="button" class="btn btn-sm btn-primary" disabled={text === json} onClick={apply}>{t('settings.appearance.apply')}</button>
          </div>
          {error && <p class="ap-error" role="alert">{error}</p>}
          {status && !error && <p class="ap-status" role="status">{status}</p>}
        </div>
      </div>
    </section>
  );
}

function FontRow<T extends string>(props: {
  id: string; label: string; sample: string; font: string; value: T; options: readonly { id: T; label: string }[]; onChange: (v: T) => void;
}) {
  return (
    <div class="ap-row">
      <div class="ap-row-text">
        <label for={props.id}>{props.label}</label>
        <span class="ap-sample" style={{ fontFamily: props.font }}>{props.sample}</span>
      </div>
      <select id={props.id} class="ap-select" value={props.value} onChange={(e) => props.onChange(e.currentTarget.value as T)}>
        {props.options.map((o) => <option key={o.id} value={o.id}>{o.label}</option>)}
      </select>
    </div>
  );
}

function FontSection() {
  const a = appearance.value;
  return (
    <section class="ap-section" aria-labelledby="ap-fonts-title">
      <h3 class="ap-title" id="ap-fonts-title">{t('settings.appearance.fonts')}</h3>
      <div>
        <FontRow<Appearance['title']> id="ap-font-title" label={t('settings.appearance.titles')} sample={t('settings.appearance.titlesSample')} font="var(--ft)"
          value={a.title} onChange={(title) => setAppearance({ title })}
          options={[{ id: 'barlow', label: 'Barlow Condensed' }, { id: 'interface', label: t('settings.appearance.sameAsInterface') }]} />
        <FontRow<Appearance['ui']> id="ap-font-ui" label={t('settings.appearance.interface')} sample={t('settings.appearance.interfaceSample')} font="var(--fi)"
          value={a.ui} onChange={(ui) => setAppearance({ ui })}
          options={[{ id: 'plex', label: 'IBM Plex Sans' }, { id: 'inter', label: 'Inter' }, { id: 'system', label: t('settings.appearance.systemFont') }]} />
        <FontRow<Appearance['mono']> id="ap-font-mono" label={t('settings.appearance.code')} sample={t('settings.appearance.codeSample')} font="var(--fm)"
          value={a.mono} onChange={(mono) => setAppearance({ mono })}
          options={[{ id: 'plex-mono', label: 'IBM Plex Mono' }, { id: 'jetbrains', label: 'JetBrains Mono' }, { id: 'consolas', label: 'Consolas' }]} />
        <div class="ap-row">
          <div class="ap-row-text">
            <label for="ap-size">{t('settings.appearance.textSize')}</label>
            <span class="ap-note">{t('settings.appearance.defaultSize')}</span>
          </div>
          <div class="ap-range">
            <input id="ap-size" type="range" min={12} max={18} step={1} value={a.size}
              aria-valuetext={`${a.size} px`}
              onInput={(e) => setAppearance({ size: Number(e.currentTarget.value) })} />
            <output for="ap-size">{a.size} px</output>
          </div>
        </div>
        <div class="ap-row">
          <div class="ap-row-text">
            <span>{t('settings.appearance.spacing')}</span>
            <span class="ap-note">{t('settings.appearance.spacingHint')}</span>
          </div>
          <div class="ap-actions" role="group" aria-label={t('settings.appearance.spacing')}>
            <button type="button" class={`btn btn-sm${!a.compact ? ' btn-primary' : ''}`} aria-pressed={!a.compact}
              onClick={() => setAppearance({ compact: false })}>{t('settings.appearance.comfortable')}</button>
            <button type="button" class={`btn btn-sm${a.compact ? ' btn-primary' : ''}`} aria-pressed={a.compact}
              onClick={() => setAppearance({ compact: true })}>{t('settings.appearance.compact')}</button>
          </div>
        </div>
      </div>
    </section>
  );
}

/** Choosing a language reloads the page. */
export function LanguageSelect() {
  return (
    <select class="field" aria-label={t('settings.appearance.language')} value={langChoice()}
      onChange={(e) => setLang(e.currentTarget.value as LangChoice)}>
      <option value="auto">{t('settings.appearance.languageAuto')}</option>
      {LANGS.map((l) => <option key={l.id} value={l.id}>{l.label}</option>)}
    </select>
  );
}

export function AppearanceCard() {
  const [denied, setDenied] = useState(permissionDenied);
  const supported = typeof Notification !== 'undefined';
  const onToggle = async () => {
    await toggleNotify();
    setDenied(permissionDenied());
  };

  return (
    <>
      <section class="set-card" aria-label={t('settings.appearance.language')}>
        <h3 class="set-card-title">{t('settings.appearance.language')}</h3>
        <div class="set-row">
          <div class="set-row-text">
            <span>{t('settings.appearance.language')}</span>
            <p>{t('settings.appearance.languageHint')}</p>
          </div>
          <div class="set-row-control">
            <LanguageSelect />
          </div>
        </div>
      </section>
      <ThemeSection />
      <FontSection />
      <section class="set-card" aria-label={t('settings.appearance.notifications')}>
        <h3 class="set-card-title">{t('settings.appearance.notifications')}</h3>
        <div class="set-row">
          <div class="set-row-text">
            <span>{t('settings.appearance.browserNotifications')}</span>
            <p>{t('settings.appearance.notificationsHint')}</p>
            {!supported && <p role="status">{t('settings.appearance.unsupported')}</p>}
            {supported && denied && (
              <p role="status">{t('settings.appearance.denied')}</p>
            )}
          </div>
          <div class="set-row-control">
            <button type="button" class={`btn btn-sm${notifyEnabled.value ? ' btn-primary' : ''}`}
              role="switch" aria-checked={notifyEnabled.value}
              disabled={!supported || (denied && !notifyEnabled.value)} onClick={onToggle}>
              {notifyEnabled.value ? t('settings.appearance.notificationsOn') : t('settings.appearance.notificationsOff')}
            </button>
          </div>
        </div>
      </section>
    </>
  );
}
