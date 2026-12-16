import { useEffect, useRef, useState } from 'preact/hooks';
import { createWorkspaceModalOpen, loadMcpServers, createWorkspace } from './workspaces';
import { openPicker } from './store';
import { newSession } from './store';
import { openWorkspaceHub } from './workspaces';
import { Icon } from './ui';
import type { McpServerCatalogItem, WorkspaceMode, MemoryMode } from './types';

export function WorkspaceCreateModal() {
  if (!createWorkspaceModalOpen.value) return null;

  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [defaultMode, setDefaultMode] = useState<WorkspaceMode>('code');
  const [repoPath, setRepoPath] = useState<string | null>(null);
  const [memoryMode, setMemoryMode] = useState<MemoryMode>('inherit');
  const [mcpServers, setMcpServers] = useState<string[]>([]);
  const [mcpCatalog, setMcpCatalog] = useState<McpServerCatalogItem[]>([]);
  const [error, setError] = useState('');
  const [submitting, setSubmitting] = useState(false);

  const nameInputRef = useRef<HTMLInputElement>(null);
  const close = () => { createWorkspaceModalOpen.value = false; };

  useEffect(() => {
    const prev = document.activeElement as HTMLElement | null;
    nameInputRef.current?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(); }
    };
    document.addEventListener('keydown', onKey, true);
    loadMcpServers().then(setMcpCatalog).catch(() => setMcpCatalog([]));
    return () => { document.removeEventListener('keydown', onKey, true); prev?.focus?.(); };
  }, []);

  const handleRepoPick = async () => {
    setError('');
    try {
      const info = await openPicker((path) => setRepoPath(path));
      if (!info) return;
      if (!info.isRepo) { setError('Esta pasta não é um repositório git.'); return; }
      setRepoPath(info.path);
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Erro ao selecionar pasta');
    }
  };

  const handleClearRepo = () => {
    setRepoPath(null);
    setError('');
  };

  const toggleMcpServer = (serverName: string) => {
    setMcpServers(prev => prev.includes(serverName)
      ? prev.filter(s => s !== serverName)
      : [...prev, serverName]);
  };

  const validate = () => {
    if (!name.trim()) { setError('Nome é obrigatório'); return false; }
    if (defaultMode === 'code' && !repoPath) {
      setError('Modo Code requer um repositório git');
      return false;
    }
    return true;
  };

  const handleSubmit = async (startChat = false) => {
    if (!validate()) return;
    setSubmitting(true);
    setError('');

    try {
      const detail = await createWorkspace({
        name: name.trim(),
        description: description.trim() || null,
        repoPath,
        defaultMode,
        memoryMode,
        mcpServers: mcpServers.length > 0 ? mcpServers : null,
      });

      if (!detail) { setError('Falha ao criar projeto'); return; }

      close();

      if (startChat) {
        newSession(null, { workspaceId: detail.workspace.id, defaultMode });
      } else {
        openWorkspaceHub(detail.workspace.id);
      }
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Erro ao criar projeto');
    } finally {
      setSubmitting(false);
    }
  };

  const showRepoWarning = defaultMode === 'code' && !repoPath;

  return (
    <div class="modal-back" onMouseDown={(e) => { if (e.target === e.currentTarget) close(); }}>
      <div class="modal" role="dialog" aria-modal="true" aria-label="Criar projeto">
        <h3 style={{ margin: '0 0 16px' }}>Novo projeto</h3>

        <div style={{ display: 'flex', flexDirection: 'column', gap: '14px' }}>
          <div class="wc-field">
            <label class="wc-field-label" htmlFor="wc-name">Nome *</label>
            <input
              ref={nameInputRef}
              id="wc-name"
              class="field"
              value={name}
              onInput={(e) => { setName(e.currentTarget.value); setError(''); }}
              placeholder="Meu projeto"
              autoComplete="off"
              aria-required="true"
            />
          </div>

          <div class="wc-field">
            <label class="wc-field-label" htmlFor="wc-desc">Descrição</label>
            <textarea
              id="wc-desc"
              class="field"
              value={description}
              onInput={(e) => setDescription(e.currentTarget.value)}
              placeholder="Descrição opcional do projeto"
              rows={2}
              style={{ resize: 'vertical', minHeight: '56px' }}
            />
          </div>

          <div class="wc-field">
            <label class="wc-field-label">Modo padrão</label>
            <div class="wc-seg" role="radiogroup" aria-label="Modo padrão">
              <button type="button" role="radio" aria-checked={defaultMode === 'chat'}
                class={`wc-seg-btn${defaultMode === 'chat' ? ' sel' : ''}`}
                onClick={() => { setDefaultMode('chat'); setError(''); }}>
                Chat
              </button>
              <button type="button" role="radio" aria-checked={defaultMode === 'code'}
                class={`wc-seg-btn${defaultMode === 'code' ? ' sel' : ''}`}
                onClick={() => { setDefaultMode('code'); setError(''); }}>
                Code
              </button>
            </div>
            <p class="wc-hint">
              {defaultMode === 'chat'
                ? 'Conversa direta com contexto do projeto e MCP'
                : 'Planeja e executa alterações (requer repositório git)'}
            </p>
          </div>

          <div class="wc-field">
            <label class="wc-field-label" htmlFor="wc-repo">Pasta / Repositório</label>
            <div class="wc-repo-row">
              <input
                id="wc-repo"
                class="field mono wc-repo-input"
                value={repoPath ?? ''}
                readOnly
                placeholder={repoPath ? '' : 'Nenhum repositório selecionado'}
                aria-label="Caminho do repositório"
              />
              <button type="button" class="btn btn-sm" onClick={handleRepoPick} disabled={submitting}>
                <Icon name="folder" size={14} /> {repoPath ? 'Alterar' : 'Escolher'}
              </button>
              {repoPath && (
                <button type="button" class="btn btn-sm btn-danger" onClick={handleClearRepo} disabled={submitting}
                  aria-label="Remover repositório">
                  <Icon name="close" size={14} />
                </button>
              )}
            </div>
            {showRepoWarning && (
              <p class="wc-warning" role="alert">
                <Icon name="alert" size={12} /> Modo Code requer um repositório git
              </p>
            )}
            {error && !showRepoWarning && (
              <p class="wc-error" role="alert">{error}</p>
            )}
          </div>

          <div class="wc-field">
            <label class="wc-field-label">Modo de memória</label>
            <div class="wc-seg" role="radiogroup" aria-label="Modo de memória">
              <button type="button" role="radio" aria-checked={memoryMode === 'inherit'}
                class={`wc-seg-btn${memoryMode === 'inherit' ? ' sel' : ''}`}
                onClick={() => setMemoryMode('inherit')}>
                Herdar (inherit)
              </button>
              <button type="button" role="radio" aria-checked={memoryMode === 'project_only'}
                class={`wc-seg-btn${memoryMode === 'project_only' ? ' sel' : ''}`}
                onClick={() => setMemoryMode('project_only')}>
                Apenas projeto (project_only)
              </button>
            </div>
            <p class="wc-hint">
              {memoryMode === 'inherit'
                ? 'As sessões herdam o contexto global + contexto do projeto'
                : 'As sessões usam apenas o contexto deste projeto'}
            </p>
          </div>

          <div class="wc-field">
            <label class="wc-field-label">Servidores MCP</label>
            {mcpCatalog.length === 0 ? (
              <p class="muted">Nenhum servidor MCP configurado no servidor.</p>
            ) : (
              <div class="wc-mcp-list">
                {mcpCatalog.map(s => (
                  <label key={s.name} class="wc-mcp-item">
                    <input
                      type="checkbox"
                      checked={mcpServers.includes(s.name)}
                      onChange={() => toggleMcpServer(s.name)}
                      style={{ width: '14px', height: '14px', accentColor: 'var(--purple)' }}
                    />
                    {s.name} <span class="muted">({s.type}{s.url ? `: ${s.url}` : s.command ? `: ${s.command}` : ''})</span>
                  </label>
                ))}
              </div>
            )}
            <p class="wc-hint">
              Os MCPs ativados são injetados nas sessões de chat deste projeto.
            </p>
          </div>
        </div>

        <div class="modal-btns" style={{ marginTop: '20px', display: 'flex', gap: '8px', justifyContent: 'flex-end' }}>
          <button type="button" class="btn" onClick={close} disabled={submitting}>Cancelar</button>
          <button type="button" class="btn btn-primary" onClick={() => handleSubmit(false)} disabled={submitting || !name.trim()}>
            {submitting ? 'Criando…' : 'Criar e abrir Hub'}
          </button>
          <button type="button" class="btn btn-primary" onClick={() => handleSubmit(true)} disabled={submitting || !name.trim()}>
            {submitting ? 'Criando…' : 'Criar e iniciar chat'}
          </button>
        </div>
      </div>
    </div>
  );
}