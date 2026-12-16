// Appearance and browser notifications. Both live in this browser only and apply immediately.
import { useEffect, useState } from 'preact/hooks';
import { announce, appearance, notifyEnabled, setAppearance, toggleNotify } from '../store';
import { PRESETS, deriveTheme, parseThemeJson } from '../theme';
import type { Appearance, ThemeColors, ThemeId } from '../theme';
import './base.css';
import './AppearanceCard.css';

const permissionDenied = () => typeof Notification !== 'undefined' && Notification.permission === 'denied';

const COLORS: readonly { key: keyof ThemeColors; label: string }[] = [
  { key: 'fundo', label: 'Fundo' },
  { key: 'texto', label: 'Texto' },
  { key: 'vez', label: 'Sua vez' },
  { key: 'rodando', label: 'Rodando' },
  { key: 'passou', label: 'Passou' },
  { key: 'falhou', label: 'Falhou' },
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
    const nome = a.theme === 'meu' && a.custom ? a.custom.nome : 'Meu tema';
    setAppearance({ theme: 'meu', custom: { ...cur, nome, [key]: value.toLowerCase() } });
  };

  const apply = () => {
    setStatus('');
    const parsed = parseThemeJson(text);
    if (!parsed) {
      setError('Não é um tema válido. O JSON precisa de "nome" e das seis cores no formato #rrggbb: fundo, texto, vez, rodando, passou e falhou, sem outros campos.');
      return;
    }
    setError('');
    setAppearance({ theme: 'meu', custom: parsed });
    setStatus(`Tema "${parsed.nome}" aplicado.`);
    announce('Tema aplicado');
  };

  const copy = async () => {
    setError('');
    try {
      await navigator.clipboard.writeText(json);
      setStatus('Tema copiado.');
    } catch {
      setStatus('');
      setError('O navegador não deixou copiar. Selecione o texto e use Ctrl+C.');
    }
  };

  const paste = async () => {
    setStatus('');
    try {
      setText(await navigator.clipboard.readText());
      setError('');
    } catch {
      setError('O navegador não deixou ler a área de transferência. Clique no texto e use Ctrl+V.');
    }
  };

  return (
    <section class="ap-section" aria-labelledby="ap-theme-title">
      <h3 class="ap-title" id="ap-theme-title">Tema</h3>
      <p class="ap-desc">Um tema são seis cores. Fundos, linhas, textos de apoio e contraste são calculados a partir delas. Vale na hora, só neste navegador.</p>
      <div class="ap-themes" role="group" aria-label="Tema">
        {options.map((t) => (
          <button key={t.id} type="button" class={`ap-theme${a.theme === t.id ? ' on' : ''}`}
            aria-pressed={a.theme === t.id} onClick={() => setAppearance({ theme: t.id })}>
            <Miniature colors={t.colors} />
            <span class="ap-theme-name">
              <span>{t.label}</span>
              {a.theme === t.id && <small>em uso</small>}
            </span>
          </button>
        ))}
      </div>
      <div class="ap-cols">
        <div>
          <h4 class="ap-subtitle">As seis cores</h4>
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
          <h4 class="ap-subtitle"><label for="ap-json">O mesmo tema em arquivo</label></h4>
          <textarea id="ap-json" class="ap-json" spellcheck={false} value={text}
            aria-invalid={!!error} aria-describedby="ap-json-hint"
            onInput={(e) => { setText(e.currentTarget.value); setError(''); setStatus(''); }} />
          <p class="ap-hint" id="ap-json-hint">Cole aqui um tema de outra pessoa, ou copie o seu.</p>
          <div class="ap-actions">
            <button type="button" class="btn btn-sm" onClick={copy}>Copiar</button>
            <button type="button" class="btn btn-sm" onClick={paste}>Colar</button>
            <button type="button" class="btn btn-sm btn-primary" disabled={text === json} onClick={apply}>Aplicar</button>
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
      <h3 class="ap-title" id="ap-fonts-title">Fontes</h3>
      <div>
        <FontRow<Appearance['title']> id="ap-font-title" label="Títulos" sample="Quatro agentes em obra" font="var(--ft)"
          value={a.title} onChange={(title) => setAppearance({ title })}
          options={[{ id: 'barlow', label: 'Barlow Condensed' }, { id: 'interface', label: 'A mesma da interface' }]} />
        <FontRow<Appearance['ui']> id="ap-font-ui" label="Interface" sample="Testes e revisão aprovaram. Sua main não mudou." font="var(--fi)"
          value={a.ui} onChange={(ui) => setAppearance({ ui })}
          options={[{ id: 'plex', label: 'IBM Plex Sans' }, { id: 'inter', label: 'Inter' }, { id: 'system', label: 'Do sistema' }]} />
        <FontRow<Appearance['mono']> id="ap-font-mono" label="Código" sample="git merge --no-ff capataz/pedido" font="var(--fm)"
          value={a.mono} onChange={(mono) => setAppearance({ mono })}
          options={[{ id: 'plex-mono', label: 'IBM Plex Mono' }, { id: 'jetbrains', label: 'JetBrains Mono' }, { id: 'consolas', label: 'Consolas' }]} />
        <div class="ap-row">
          <div class="ap-row-text">
            <label for="ap-size">Tamanho do texto</label>
            <span class="ap-note">Padrão: 14 px</span>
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
            <span>Espaçamento</span>
            <span class="ap-note">Altura das linhas das listas</span>
          </div>
          <div class="ap-actions" role="group" aria-label="Espaçamento">
            <button type="button" class={`btn btn-sm${!a.compact ? ' btn-primary' : ''}`} aria-pressed={!a.compact}
              onClick={() => setAppearance({ compact: false })}>Confortável</button>
            <button type="button" class={`btn btn-sm${a.compact ? ' btn-primary' : ''}`} aria-pressed={a.compact}
              onClick={() => setAppearance({ compact: true })}>Compacto</button>
          </div>
        </div>
      </div>
    </section>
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
      <ThemeSection />
      <FontSection />
      <section class="set-card" aria-label="Notificações">
        <h3 class="set-card-title">Notificações</h3>
        <div class="set-row">
          <div class="set-row-text">
            <span>Notificações do navegador</span>
            <p>Avisa quando um pedido termina com a aba em segundo plano. Vale na hora, só neste navegador</p>
            {!supported && <p role="status">Este navegador não oferece notificações.</p>}
            {supported && denied && (
              <p role="status">O navegador negou a permissão de notificação. Libere nas permissões do site para receber os avisos.</p>
            )}
          </div>
          <div class="set-row-control">
            <button type="button" class={`btn btn-sm${notifyEnabled.value ? ' btn-primary' : ''}`}
              role="switch" aria-checked={notifyEnabled.value}
              disabled={!supported || (denied && !notifyEnabled.value)} onClick={onToggle}>
              {notifyEnabled.value ? 'Ligadas' : 'Desligadas'}
            </button>
          </div>
        </div>
      </section>
    </>
  );
}
