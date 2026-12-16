import { useEffect, useRef, useState } from 'preact/hooks';
import {
  acceptWorkspaceInstructions,
  addWorkspaceContext,
  discardWorkspaceInstructions,
  getWorkspaceContextBudget,
  getWorkspaceFilePreview,
  loadMcpServers,
  loadWorkspaceDetail,
  openWorkspaceHub,
  patchWorkspaceContextItem,
  removeWorkspaceContext,
  updateWorkspace,
  uploadWorkspaceFile,
} from './workspaces';
import { enhanceMarkdown, markdownHtml } from './markdown';
import { announce, getPaneOptions, setPaneOptions } from './store';
import { SwitchControl } from './SettingsControls';
import { Chip, Icon } from './ui';
import type {
  ContextKind,
  McpServerCatalogItem,
  WorkspaceContextBudget,
  WorkspaceContextItemBudget,
  WorkspaceDetail,
} from './types';

interface CtxRow {
  itemId: string;
  label: string;
  kind: ContextKind;
  pinned: boolean;
  sortOrder: number;
  includedChars: number;
  originalChars: number;
  truncated: boolean;
  overflow: boolean;
  missing: boolean;
}

interface PreviewState {
  itemId: string;
  content: string;
  editing: boolean;
  draft: string;
}

const KIND_ICON: Record<ContextKind, 'folder' | 'box' | 'pencil'> = {
  repo_path: 'folder',
  file: 'box',
  note: 'pencil',
};

const KIND_LABEL: Record<ContextKind, string> = {
  repo_path: 'Repo',
  note: 'Nota',
  file: 'Arquivo',
};

function MarkdownView({ text }: { text: string }) {
  const ref = useRef<HTMLDivElement>(null);
  const html = markdownHtml(text);
  useEffect(() => {
    if (ref.current) enhanceMarkdown(ref.current, () => announce('Código copiado'));
  }, [html]);
  return <div class="md ctx-markdown" ref={ref} dangerouslySetInnerHTML={{ __html: html }} />;
}

export function ProjectContextDrawer({ workspaceId, paneKey }: {
  workspaceId: string;
  paneKey: string;
}) {
  const [budget, setBudget] = useState<WorkspaceContextBudget | null>(null);
  const [detail, setDetail] = useState<WorkspaceDetail | null>(null);
  const [mcpCatalog, setMcpCatalog] = useState<McpServerCatalogItem[]>([]);
  const [loading, setLoading] = useState(true);
  const [notice, setNotice] = useState<{ kind: 'ok' | 'bad'; text: string } | null>(null);
  const noticeTimer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const [editingInstructions, setEditingInstructions] = useState(false);
  const [instructionsDraft, setInstructionsDraft] = useState('');
  const [savingInstructions, setSavingInstructions] = useState(false);
  const [instructionsBusy, setInstructionsBusy] = useState(false);
  const [preview, setPreview] = useState<PreviewState | null>(null);
  const [busyItem, setBusyItem] = useState<string | null>(null);
  const [newKind, setNewKind] = useState<ContextKind>('note');
  const [newLabel, setNewLabel] = useState('');
  const [newValue, setNewValue] = useState('');
  const [adding, setAdding] = useState(false);
  const [uploading, setUploading] = useState(false);
  const [dragOver, setDragOver] = useState(false);
  const [showForm, setShowForm] = useState(false);
  const fileInput = useRef<HTMLInputElement>(null);

  const flash = (kind: 'ok' | 'bad', text: string) => {
    setNotice({ kind, text });
    if (noticeTimer.current) clearTimeout(noticeTimer.current);
    noticeTimer.current = setTimeout(() => setNotice(null), 3500);
  };

  const refresh = async () => {
    const [b, d] = await Promise.all([
      getWorkspaceContextBudget(workspaceId),
      loadWorkspaceDetail(workspaceId),
    ]);
    if (b) setBudget(b);
    if (d) setDetail(d);
    return { b, d };
  };

  useEffect(() => {
    let alive = true;
    setLoading(true);
    Promise.all([
      getWorkspaceContextBudget(workspaceId),
      loadWorkspaceDetail(workspaceId),
      loadMcpServers(),
    ]).then(([b, d, catalog]) => {
      if (!alive) return;
      setBudget(b);
      setDetail(d);
      setMcpCatalog(catalog);
      setLoading(false);
      if (!b && !d) flash('bad', 'Falha ao carregar o contexto do projeto.');
    });
    return () => { alive = false; };
  }, [workspaceId]);

  const ws = detail?.workspace ?? null;
  const detailById = new Map((detail?.contextItems ?? []).map((i) => [i.id, i]));
  const rows: CtxRow[] = budget
    ? budget.items.map((i: WorkspaceContextItemBudget) => ({
        ...i,
        sortOrder: detailById.get(i.itemId)?.sortOrder ?? 0,
      }))
    : (detail?.contextItems ?? []).map((i) => ({
        itemId: i.id,
        label: i.label,
        kind: i.kind,
        pinned: i.pinned,
        sortOrder: i.sortOrder,
        includedChars: i.value.length,
        originalChars: i.value.length,
        truncated: false,
        overflow: false,
        missing: false,
      }));
  const sortedRows = [...rows].sort((a, b) =>
    (b.pinned ? 1 : 0) - (a.pinned ? 1 : 0) || a.sortOrder - b.sortOrder || a.label.localeCompare(b.label));

  const instructionsChars = budget?.instructionsChars ?? (ws?.instructions?.length ?? 0);
  const totalChars = budget?.totalChars ?? instructionsChars + rows.reduce((a, r) => a + r.includedChars, 0);
  const budgetChars = budget?.budgetChars ?? 0;
  const pct = budgetChars > 0 ? Math.round((totalChars / budgetChars) * 100) : 0;
  const fillClass = pct > 100 ? ' full' : pct > 80 ? ' warn' : '';
  const anyTruncated = rows.some((r) => r.truncated);
  const anyOverflow = rows.some((r) => r.overflow);
  const anyMissing = rows.some((r) => r.missing);
  const instructionsTruncated = budget?.instructionsTruncated ?? false;
  const pending = ws?.pendingInstructions ?? null;

  const handleInstructionsAction = async (action: 'accept' | 'discard') => {
    setInstructionsBusy(true);
    const updated = action === 'accept'
      ? await acceptWorkspaceInstructions(workspaceId)
      : await discardWorkspaceInstructions(workspaceId);
    setInstructionsBusy(false);
    if (updated) {
      setDetail(updated);
      flash('ok', action === 'accept' ? 'Proposta aplicada.' : 'Proposta descartada.');
      void refresh();
    } else {
      flash('bad', 'Falha ao executar a ação de instruções.');
    }
  };

  const saveInstructions = async () => {
    if (!detail) return;
    setSavingInstructions(true);
    const updated = await updateWorkspace(workspaceId, {
      ...detail.workspace,
      instructions: instructionsDraft.trim() || null,
    });
    setSavingInstructions(false);
    if (updated) {
      setDetail(updated);
      setEditingInstructions(false);
      flash('ok', 'Instruções salvas.');
      void refresh();
    } else {
      flash('bad', 'Falha ao salvar instruções.');
    }
  };

  const togglePin = async (row: CtxRow) => {
    setBusyItem(row.itemId);
    const updated = await patchWorkspaceContextItem(workspaceId, row.itemId, { pinned: !row.pinned });
    setBusyItem(null);
    if (updated) {
      flash('ok', updated.pinned ? 'Item fixado.' : 'Item desafixado.');
      void refresh();
    } else {
      flash('bad', 'Falha ao atualizar a fixação do item.');
    }
  };

  const removeItem = async (row: CtxRow) => {
    setBusyItem(row.itemId);
    const ok = await removeWorkspaceContext(workspaceId, row.itemId);
    setBusyItem(null);
    if (ok) {
      if (preview?.itemId === row.itemId) setPreview(null);
      flash('ok', 'Item removido.');
      void refresh();
    } else {
      flash('bad', 'Falha ao remover item.');
    }
  };

  const openPreview = async (row: CtxRow) => {
    if (preview?.itemId === row.itemId) {
      setPreview(null);
      return;
    }
    setBusyItem(row.itemId);
    const fetched = await getWorkspaceFilePreview(workspaceId, row.itemId);
    setBusyItem(null);
    const content = fetched?.content ?? detailById.get(row.itemId)?.value ?? '';
    if (!fetched && !content) {
      flash('bad', 'Falha ao carregar o conteúdo do item.');
      return;
    }
    setPreview({ itemId: row.itemId, content, editing: false, draft: content });
  };

  const savePreviewEdit = async () => {
    if (!preview) return;
    setBusyItem(preview.itemId);
    const updated = await patchWorkspaceContextItem(workspaceId, preview.itemId, { value: preview.draft });
    setBusyItem(null);
    if (updated) {
      setPreview({ itemId: preview.itemId, content: updated.value, draft: updated.value, editing: false });
      flash('ok', 'Item salvo.');
      void refresh();
    } else {
      flash('bad', 'Falha ao salvar item.');
    }
  };

  const addItem = async () => {
    const label = newLabel.trim();
    const value = newValue.trim();
    if (!label || !value) return;
    setAdding(true);
    const created = await addWorkspaceContext(workspaceId, { kind: newKind, label, value });
    setAdding(false);
    if (created) {
      setNewLabel('');
      setNewValue('');
      flash('ok', 'Item adicionado.');
      void refresh();
    } else {
      flash('bad', 'Falha ao adicionar item.');
    }
  };

  const uploadFiles = async (files: FileList) => {
    setUploading(true);
    let ok = 0;
    let failed = 0;
    for (const file of Array.from(files)) {
      try {
        const content = await file.text();
        const created = await uploadWorkspaceFile(workspaceId, file.name, content);
        if (created) ok++;
        else failed++;
      } catch {
        failed++;
      }
    }
    setUploading(false);
    if (ok > 0) {
      flash('ok', `${ok} arquivo(s) enviado(s) ao projeto.`);
      void refresh();
    }
    if (failed > 0) flash('bad', `Falha ao enviar ${failed} arquivo(s).`);
  };

  const paneOpts = getPaneOptions(paneKey);
  const override = paneOpts.mcpServers;
  const projectMcps = ws?.mcpServers ?? [];
  const catalogType = new Map(mcpCatalog.map((c) => [c.name, c.type]));
  const allMcps = [...new Set([...mcpCatalog.map((c) => c.name), ...projectMcps, ...(override ?? [])])];
  const isMcpChecked = (name: string) =>
    override !== undefined ? override.includes(name) : projectMcps.includes(name);
  const toggleMcp = (name: string) => {
    const selected = allMcps.filter(isMcpChecked);
    const next = isMcpChecked(name) ? selected.filter((n) => n !== name) : [...selected, name];
    setPaneOptions(paneKey, { mcpServers: next });
  };

  return (
    <aside class="ctx-drawer" aria-label="Contexto do projeto">
      {notice && <div class={`ctx-notice ${notice.kind}`} role={notice.kind === 'bad' ? 'alert' : 'status'}>{notice.text}</div>}

      <section class="ctx-section" aria-label="Capacidade do contexto">
        <div class="ctx-head">
          <span title={ws?.name}>Contexto de {ws?.name ?? 'projeto'}</span>
          <span class="grow" />
          <span class="muted" title={`${pct}% da capacidade`}>
            {totalChars.toLocaleString('pt-BR')} de {budgetChars.toLocaleString('pt-BR')} caracteres
          </span>
        </div>
        <div class="bar ctx-budget-bar">
          <div class={`bar-fill${fillClass}`} style={{ width: `${Math.min(100, pct)}%` }} />
        </div>
        {(instructionsTruncated || anyTruncated || anyOverflow || anyMissing || pending != null) && (
          <div class="ctx-budget-meta">
            {instructionsTruncated && <Chip tone="warn">Instruções truncadas</Chip>}
            {anyTruncated && <Chip tone="warn">Arquivo cortado</Chip>}
            {anyOverflow && <Chip tone="bad">Item em overflow</Chip>}
            {anyMissing && <Chip tone="bad">Item ausente</Chip>}
            {pending != null && <Chip tone="warn">Proposta pendente</Chip>}
          </div>
        )}
        {loading && <p class="muted">Carregando contexto…</p>}
      </section>

      <section class="ctx-section" aria-label="Instruções do projeto">
        <h4>Instruções{instructionsChars > 0 ? ` (${instructionsChars.toLocaleString('pt-BR')} caracteres)` : ''}</h4>
        {pending != null && (
          <div class="ctx-pending">
            <strong>Proposta pendente</strong>
            {ws?.pendingInstructionsReason && <p class="muted">{ws.pendingInstructionsReason}</p>}
            <MarkdownView text={pending} />
            <div class="ctx-actions">
              <button type="button" class="btn btn-sm" disabled={instructionsBusy}
                onClick={() => void handleInstructionsAction('discard')}>
                {instructionsBusy ? '…' : 'Descartar'}
              </button>
              <button type="button" class="btn btn-sm btn-primary" disabled={instructionsBusy}
                onClick={() => void handleInstructionsAction('accept')}>
                {instructionsBusy ? '…' : 'Aplicar proposta'}
              </button>
            </div>
          </div>
        )}
        {editingInstructions ? (
          <div class="ctx-section">
            <textarea class="field ctx-textarea" value={instructionsDraft} rows={10}
              placeholder="Instruções persistentes do projeto (Markdown)"
              onInput={(e) => setInstructionsDraft(e.currentTarget.value)} />
            <div class="ctx-actions">
              <button type="button" class="btn btn-sm" disabled={savingInstructions}
                onClick={() => { setInstructionsDraft(ws?.instructions ?? ''); setEditingInstructions(false); }}>
                Cancelar
              </button>
              <button type="button" class="btn btn-sm btn-primary" disabled={savingInstructions} onClick={() => void saveInstructions()}>
                {savingInstructions ? 'Salvando…' : 'Salvar'}
              </button>
            </div>
          </div>
        ) : (
          <div class="ctx-section">
            {ws?.instructions ? (
              <MarkdownView text={ws.instructions} />
            ) : (
              <p class="muted">Nenhuma instrução definida. Clique em Editar para adicionar.</p>
            )}
            <div>
              <button type="button" class="btn btn-sm"
                onClick={() => { setInstructionsDraft(ws?.instructions ?? ''); setEditingInstructions(true); }}>
                Editar
              </button>
            </div>
          </div>
        )}
      </section>

      <section class={`ctx-section${dragOver ? ' ctx-drop over' : ''}`} aria-label="Conhecimento do projeto"
        style={dragOver ? { alignItems: 'stretch' } : undefined}
        onDragOver={(e: DragEvent) => { e.preventDefault(); setDragOver(true); }}
        onDragLeave={(e: DragEvent) => {
          if (!(e.currentTarget as HTMLElement).contains(e.relatedTarget as Node | null)) setDragOver(false);
        }}
        onDrop={(e: DragEvent) => {
          e.preventDefault();
          setDragOver(false);
          const files = e.dataTransfer?.files;
          if (files?.length) void uploadFiles(files);
        }}>
        <h4>Conhecimento ({rows.length} {rows.length === 1 ? 'item' : 'itens'})</h4>

        {sortedRows.length === 0 ? (
          <p class="muted">Nenhum item de conhecimento.</p>
        ) : (
          sortedRows.map((row) => {
            const detailItem = detailById.get(row.itemId);
            const isPreviewOpen = preview?.itemId === row.itemId;
            const rowBusy = busyItem === row.itemId;
            return (
              <div key={row.itemId} class="ctx-item">
                <div class="ctx-item-top">
                  <Icon name={KIND_ICON[row.kind]} size={13} />
                  <div class="ctx-item-main">
                    <span class="ctx-item-label" title={row.label}>
                      <strong>{row.label}</strong>
                      <span class="muted"> · {KIND_LABEL[row.kind]}</span>
                      {row.pinned && <Icon name="star" size={11} />}
                    </span>
                    {row.kind === 'note' && detailItem?.value && (
                      <span class="muted ctx-item-preview" title={detailItem.value}>
                        {detailItem.value.replace(/\s+/g, ' ').slice(0, 90)}
                      </span>
                    )}
                    <span class="mono ctx-item-meta">
                      {row.includedChars.toLocaleString()} / {row.originalChars.toLocaleString()} chars
                      {row.truncated && <Chip tone="warn">Truncado</Chip>}
                      {row.overflow && <Chip tone="bad">Excedido</Chip>}
                      {row.missing && <Chip tone="bad">Ausente</Chip>}
                    </span>
                  </div>
                </div>
                <div class="ctx-item-actions">
                  <button type="button" class="btn btn-sm" disabled={rowBusy} onClick={() => void togglePin(row)}>
                    {row.pinned ? 'Desafixar' : 'Fixar'}
                  </button>
                  <button type="button" class="btn btn-sm" disabled={rowBusy} aria-expanded={isPreviewOpen}
                    onClick={() => void openPreview(row)}>
                    {isPreviewOpen ? 'Fechar' : 'Visualizar'}
                  </button>
                  <button type="button" class="btn btn-sm btn-danger" disabled={rowBusy} onClick={() => void removeItem(row)}>
                    Remover
                  </button>
                </div>
                {isPreviewOpen && preview && (
                  <div class="ctx-preview">
                    {preview.editing ? (
                      <>
                        <textarea class="field ctx-textarea" rows={12} value={preview.draft}
                          onInput={(e) => setPreview({ ...preview, draft: e.currentTarget.value })} />
                        <div class="ctx-actions">
                          <button type="button" class="btn btn-sm" disabled={rowBusy}
                            onClick={() => setPreview({ ...preview, editing: false, draft: preview.content })}>
                            Cancelar
                          </button>
                          <button type="button" class="btn btn-sm btn-primary" disabled={rowBusy} onClick={() => void savePreviewEdit()}>
                            {rowBusy ? 'Salvando…' : 'Salvar'}
                          </button>
                        </div>
                      </>
                    ) : (
                      <>
                        <MarkdownView text={preview.content} />
                        <div class="ctx-actions">
                          {row.kind === 'note' && (
                            <button type="button" class="btn btn-sm"
                              onClick={() => setPreview({ ...preview, editing: true, draft: preview.content })}>
                              Editar
                            </button>
                          )}
                          <button type="button" class="btn btn-sm" onClick={() => setPreview(null)}>Fechar</button>
                        </div>
                      </>
                    )}
                  </div>
                )}
              </div>
            );
          })
        )}
        <div class="ctx-actions ctx-mcp-actions">
          <button type="button" class="btn btn-sm" aria-expanded={showForm} onClick={() => setShowForm(!showForm)}>
            Nova nota
          </button>
          <button type="button" class="btn btn-sm" disabled={uploading} onClick={() => fileInput.current?.click()}
            title="Também é possível arrastar arquivos de texto para esta seção">
            {uploading ? 'Enviando…' : 'Incluir arquivo'}
          </button>
          <input ref={fileInput} type="file" multiple hidden
            accept=".md,.txt,.json,.yaml,.yml,.csv,.xml,.sql,.cs,.ts,.tsx,.js,.jsx,.py,.java,.go,.rs,.mdx"
            onChange={(e) => {
              const files = e.currentTarget.files;
              if (files?.length) void uploadFiles(files);
              e.currentTarget.value = '';
            }} />
        </div>

        {showForm && (
          <div class="ctx-section">
            <select class="field" aria-label="Tipo do item" value={newKind}
              onChange={(e) => setNewKind(e.currentTarget.value as ContextKind)}>
              <option value="note">Nota livre (note)</option>
              <option value="repo_path">Caminho do repositório (repo_path)</option>
            </select>
            <input class="field" placeholder="Rótulo (ex: Spec da API, src/routes.ts)" value={newLabel}
              onInput={(e) => setNewLabel(e.currentTarget.value)} />
            <textarea class="field ctx-textarea" rows={3}
              placeholder={newKind === 'repo_path' ? 'Caminho relativo no repo (ex: src/routes.ts)' : 'Conteúdo da nota (Markdown)'}
              value={newValue} onInput={(e) => setNewValue(e.currentTarget.value)} />
            <div>
              <button type="button" class="btn btn-sm btn-primary" disabled={adding || !newLabel.trim() || !newValue.trim()}
                onClick={() => void addItem()}>
                {adding ? 'Adicionando…' : 'Adicionar'}
              </button>
            </div>
          </div>
        )}
      </section>

      <section class="ctx-section" aria-label="Servidores MCP desta sessão">
        <h4>MCPs desta sessão</h4>
        <p class="muted">
          {override === undefined
            ? 'Usando os MCPs do projeto. Marcar ou desmarcar cria um override só para esta sessão.'
            : 'Override ativo apenas nesta sessão: não afeta o modo Code nem outras sessões.'}
        </p>
        {allMcps.length === 0 ? (
          <p class="muted">Nenhum servidor MCP configurado no projeto.</p>
        ) : (
          allMcps.map((name) => (
            <div key={name} class="ctx-mcp-item">
              <span class="mono">{name}</span>
              <span class="grow" />
              <span class="muted">{projectMcps.includes(name) ? catalogType.get(name) ?? 'do projeto' : 'desligado no projeto'}</span>
              <SwitchControl id={`ctx-mcp-${paneKey}-${name}`} label={`MCP ${name}`} value={isMcpChecked(name)}
                disabled={false} onChange={() => toggleMcp(name)} />
            </div>
          ))
        )}
        <div class="ctx-actions ctx-mcp-actions">
          {override !== undefined && (
            <button type="button" class="btn btn-sm" onClick={() => setPaneOptions(paneKey, { mcpServers: projectMcps })}>
              Restaurar seleção do projeto
            </button>
          )}
          <button type="button" class="btn btn-sm" onClick={() => openWorkspaceHub(workspaceId)}>
            Abrir o projeto
          </button>
        </div>
      </section>
    </aside>
  );
}
