// The settings screen: side menu, the page of the current section (or the results of a search or filter) and the save bar.
import { batch, useSignalEffect } from '@preact/signals';
import type { JSX } from 'preact';
import { useEffect, useLayoutEffect, useRef } from 'preact/hooks';
import {
  AcpWorkersEditor, AntigravityProfilesEditor, DependencySyncRulesEditor, LeadComplexityEditor,
  McpServersEditor, NotifiersEditor, RouterOrderEditor, WorkersCatalogEditor, type EditorContext,
} from '../SettingsControls';
import { closeSettings, refreshHeader } from '../store';
import { AppearanceCard } from './AppearanceCard';
import { BasicGeneralPage } from './BasicGeneralPage';
import { BasicProvidersPage } from './BasicProvidersPage';
import { TeamPage } from './TeamPage';
import { Notices } from './Notices';
import { ProvidersPage } from './ProvidersPage';
import { SaveBar } from './SaveBar';
import { SettingGroup, SettingRow } from './SettingRow';
import { SettingsNav } from './SettingsNav';
import { SystemPage } from './SystemPage';
import { UsageIconsCard } from './UsageIconsCard';
import { UsageMetersEditor } from './UsageMetersEditor';
import { groupFields, isModified, searchFields } from './logic';
import { SETTINGS_CATEGORIES, metaFor } from './meta';
import { basicPage, settingsCategory, settingsMode } from './route';
import {
  editorContext, fieldAt, fieldErrors, filterMode, items, load, message, pending, query, readPath, view,
} from './state';
import type { BasicPageId, FieldItem, SettingsCategoryId, StructuredEditorId } from './types';
import './base.css';

interface StructuredCard {
  id: StructuredEditorId; category: SettingsCategoryId; title: string; description: string; keywords: string;
}

const STRUCTURED_CARDS: StructuredCard[] = [
  { id: 'antigravity-profiles', category: 'provedores', title: 'Perfis do Antigravity', description: 'Modelos e escopos de cota que o Antigravity oferece via ACP.', keywords: 'antigravity profiles perfis agy acp model quotascope' },
  { id: 'lead-complexity', category: 'orquestracao', title: 'Modelo por complexidade', description: 'Qual modelo e quanto esforço o Lead usa em cada nível de complexidade do pedido.', keywords: 'lead bycomplexity trivial simple moderate complex model effort' },
  { id: 'router-order', category: 'roteamento', title: 'Ordem de preferência dos agentes', description: 'Quem é tentado primeiro nas tarefas simples e nas tarefas comuns.', keywords: 'router order simple default workers preferencia' },
  { id: 'workers-catalog', category: 'roteamento', title: 'Ajustes por agente', description: 'Liga, desliga e ajusta modelos, custo e contexto de cada agente do catálogo.', keywords: 'workers catalog override direct cheaprepair simpleonly models' },
  { id: 'acp-workers', category: 'roteamento', title: 'Agentes ACP próprios', description: 'Programas compatíveis com o Agent Client Protocol que entram no roteamento.', keywords: 'acp workers custom executable pooled' },
  { id: 'dependency-sync-rules', category: 'reparo', title: 'Sincronização de lockfiles', description: 'Comandos executados depois que um manifesto de dependências muda.', keywords: 'dependency sync rules manifest lockfile npm pnpm' },
  { id: 'mcp-servers', category: 'integracoes', title: 'Servidores MCP', description: 'Servidores HTTP, SSE ou Stdio compartilhados entre os projetos.', keywords: 'mcp servers http sse stdio tools context7' },
  { id: 'notifiers', category: 'integracoes', title: 'Webhooks de notificação', description: 'Avisa no Discord, no Slack ou em uma URL quando um pedido termina ou falha.', keywords: 'notifiers webhooks discord slack json' },
  { id: 'usage-meters', category: 'orcamento', title: 'Medidores próprios', description: 'Mostram o uso de outros provedores. Não executam tarefas nem mudam a escolha de modelos.', keywords: 'usage meters medidores uso cota saldo api comando provedor' },
];

// Not a structured editor: it has no config fields, so search finds it only by these words.
const USAGE_ICONS_CARD = {
  category: 'orcamento', title: 'Ícones de uso', description: 'Quais ícones de uso aparecem na barra lateral, e em que ordem.',
  keywords: 'icones uso cota barra lateral ordem visivel oculto',
} as const;

function renderEditor(id: StructuredEditorId, ctx: EditorContext): JSX.Element {
  switch (id) {
    case 'router-order': return <RouterOrderEditor ctx={ctx} />;
    case 'lead-complexity': return <LeadComplexityEditor ctx={ctx} />;
    case 'antigravity-profiles': return <AntigravityProfilesEditor ctx={ctx} />;
    case 'workers-catalog': return <WorkersCatalogEditor ctx={ctx} />;
    case 'mcp-servers': return <McpServersEditor ctx={ctx} />;
    case 'acp-workers': return <AcpWorkersEditor ctx={ctx} />;
    case 'dependency-sync-rules': return <DependencySyncRulesEditor ctx={ctx} />;
    case 'notifiers': return <NotifiersEditor ctx={ctx} />;
    case 'usage-meters': return <UsageMetersEditor ctx={ctx} />;
  }
}

const categoryTitle = (id: SettingsCategoryId) => SETTINGS_CATEGORIES.find((c) => c.id === id)?.title ?? '';

const fold = (s: string) => s.normalize('NFD').replace(/[̀-ͯ]/g, '').toLowerCase();

function cardMatches(card: Omit<StructuredCard, 'id'>, text: string, extra = ''): boolean {
  const hay = fold([card.title, card.description, card.keywords, categoryTitle(card.category), extra].join(' '));
  return fold(text).split(/\s+/).filter(Boolean).every((w) => hay.includes(w));
}

function EditorCard({ card, breadcrumb }: { card: StructuredCard; breadcrumb?: boolean }) {
  return (
    <section class="set-card set-editor" data-editor={card.id} tabIndex={-1} aria-label={card.title}>
      <h3 class="set-card-title">
        {breadcrumb && <small>{categoryTitle(card.category)}</small>}
        {card.title}
      </h3>
      <p>{card.description}</p>
      {renderEditor(card.id, editorContext())}
    </section>
  );
}

function CategoryPage({ id }: { id: SettingsCategoryId }) {
  if (id === 'provedores') return <ProvidersPage />;
  const category = SETTINGS_CATEGORIES.find((c) => c.id === id)!;
  const groups = groupFields(
    items.value.filter((it) => it.meta.category === id),
    { get: readPath, pending: pending.value, errors: fieldErrors.value },
  );
  return (
    <>
      <header class="set-head">
        <h1>{category.title}</h1>
        <p>{category.subtitle}</p>
      </header>
      {id === 'geral' && <AppearanceCard />}
      {id === 'sistema' && <SystemPage />}
      {id === 'orcamento' && <UsageIconsCard />}
      {groups.map((g) => <SettingGroup key={`${id}:${g.name}`} group={g} />)}
      {STRUCTURED_CARDS
        .filter((card) => card.category === id)
        .map((card) => <EditorCard key={card.id} card={card} />)}
    </>
  );
}

function BasicPage({ id }: { id: BasicPageId }) {
  switch (id) {
    case 'equipe': return <TeamPage />;
    case 'provedores': return <BasicProvidersPage />;
    case 'geral': return <BasicGeneralPage />;
  }
}

function results(): { rows: FieldItem[]; editors: StructuredCard[] } {
  const text = query.value.trim();
  const mode = filterMode.value;
  const changes = pending.value;
  if (mode === 'all') {
    const matched = searchFields(items.value, text);
    const owners = new Set(matched.map((it) => it.meta.structuredEditor));
    return {
      rows: matched.filter((it) => !it.meta.structuredEditor),
      editors: STRUCTURED_CARDS.filter((card) => owners.has(card.id) || cardMatches(card, text)),
    };
  }
  // Under a filter, structured fields are listed one by one, so each changed value is in sight.
  const rows = searchFields(
    items.value.filter((it) => it.f.path in changes || (mode === 'modified' && isModified(it.f))),
    text,
  );
  // A new entry of a map or catalog has no field yet: only its editor can show it.
  const created = Object.keys(changes).filter((path) => !fieldAt(path));
  const editors = STRUCTURED_CARDS.filter((card) => created.some((path) =>
    metaFor({ path, type: 'string', origin: 'machine' }).structuredEditor === card.id
    && cardMatches(card, text, path)));
  return { rows, editors };
}

function Results() {
  const text = query.value.trim();
  const mode = filterMode.value;
  const { rows, editors } = results();
  const icons = mode === 'all' && text !== '' && cardMatches(USAGE_ICONS_CARD, text);
  const total = rows.length + editors.length + (icons ? 1 : 0);
  const title = text ? `Resultados para “${text}”` : mode === 'pending' ? 'Alterações pendentes' : 'Opções alteradas';
  const clear = () => batch(() => {
    query.value = '';
    filterMode.value = 'all';
  });

  return (
    <>
      <header class="set-head">
        <h1>{title}</h1>
        {total > 0 && <p role="status">{total === 1 ? '1 item' : `${total} itens`}</p>}
      </header>
      {total === 0 && (
        <div class="set-empty" role="status">
          <p>
            {text ? `Nada encontrado para “${text}”.` : mode === 'pending' ? 'Nenhuma alteração pendente.' : 'Nenhuma opção alterada.'}
          </p>
          <button type="button" class="btn btn-sm" onClick={clear}>{text ? 'Limpar busca' : 'Limpar filtro'}</button>
        </div>
      )}
      {icons && <UsageIconsCard />}
      {rows.length > 0 && (
        <section class="set-card" aria-label={title}>
          {rows.map((it) => <SettingRow key={it.f.path} item={it} breadcrumb />)}
        </section>
      )}
      {editors.map((card) => <EditorCard key={card.id} card={card} breadcrumb />)}
    </>
  );
}

function findErrorTarget(root: HTMLElement, path: string): HTMLElement | null {
  const row = Array.from(root.querySelectorAll<HTMLElement>('[data-path]')).find((el) => el.dataset.path === path);
  if (row) return row;
  const editor = metaFor(fieldAt(path) ?? { path, type: 'string', origin: 'machine' }).structuredEditor;
  if (!editor) return null;
  // Inside the providers page the profiles editor has no card of this screen around it.
  const selector = editor === 'antigravity-profiles' ? '.set-prov-profiles' : `[data-editor="${editor}"]`;
  return root.querySelector<HTMLElement>(selector);
}

/** Scrolls to the refused field and focuses it, waiting for its section (or provider) to render. */
function revealError(root: () => HTMLElement | null, path: string): () => void {
  let frame = 0;
  let tries = 0;
  const tick = () => {
    const el = root();
    const target = el && findErrorTarget(el, path);
    if (!target) {
      if (++tries < 60) frame = requestAnimationFrame(tick);
      return;
    }
    const still = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    target.scrollIntoView({ behavior: still ? 'auto' : 'smooth', block: 'center' });
    if (!target.hasAttribute('tabindex')) target.tabIndex = -1;
    target.focus({ preventScroll: true });
  };
  frame = requestAnimationFrame(tick);
  return () => cancelAnimationFrame(frame);
}

export function SettingsScreen(): JSX.Element {
  const scroller = useRef<HTMLDivElement>(null);
  const seenErrors = useRef(fieldErrors.peek());
  const cancelReveal = useRef<(() => void) | null>(null);
  const category = settingsCategory.value;
  const mode = settingsMode.value;
  const page = basicPage.value;
  const browsing = query.value.trim() === '' && filterMode.value === 'all';

  useEffect(() => {
    void load();
    refreshHeader();
    return () => cancelReveal.current?.();
  }, []);

  useLayoutEffect(() => {
    if (scroller.current) scroller.current.scrollTop = 0;
  }, [category, mode, page, browsing]);

  // Only a new refusal moves the page: editing a refused field just removes its error.
  useSignalEffect(() => {
    const errors = fieldErrors.value;
    const before = seenErrors.current;
    seenErrors.current = errors;
    const paths = Object.keys(errors);
    if (!paths.some((path) => !(path in before))) return;
    batch(() => {
      query.value = '';
      filterMode.value = 'all';
    });
    cancelReveal.current?.();
    cancelReveal.current = revealError(() => scroller.current, paths[0]);
  });

  let content: JSX.Element | null = null;
  if (!view.value) {
    content = (
      <>
        {browsing && mode === 'advanced' && category === 'geral' && <AppearanceCard />}
        {message.value?.tone !== 'error' && <p class="muted" role="status">Carregando…</p>}
      </>
    );
  } else if (!browsing) {
    content = <Results />;
  } else if (mode === 'basic') {
    content = <BasicPage id={page} />;
  } else {
    content = <CategoryPage key={category} id={category} />;
  }

  return (
    <div role="region" class="set-shell" aria-label="Configurações">
      <SettingsNav onBack={closeSettings} />
      <div ref={scroller} class="set-main">
        <div class={`set-page${mode === 'basic' && browsing && page === 'equipe' ? ' wide' : ''}`}>
          <Notices />
          {content}
        </div>
        <SaveBar />
      </div>
    </div>
  );
}
