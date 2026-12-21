import { useEffect, useRef, useState } from 'preact/hooks';
import { createWorkspaceModalOpen, loadMcpServers, createWorkspace, openWorkspaceHub } from './workspaces';
import { newSession, openPicker, picker } from './store';
import { Icon } from './ui';
import { t } from './i18n';
import type { McpServerCatalogItem, WorkspaceMode, MemoryMode } from './types';

export function WorkspaceCreateModal() {
  return createWorkspaceModalOpen.value ? <WorkspaceCreateModalBody /> : null;
}

function WorkspaceCreateModalBody() {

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
      if (e.key === 'Escape' && !picker.value) { e.preventDefault(); e.stopPropagation(); close(); }
    };
    document.addEventListener('keydown', onKey, true);
    loadMcpServers().then(setMcpCatalog).catch(() => setMcpCatalog([]));
    return () => { document.removeEventListener('keydown', onKey, true); prev?.focus?.(); };
  }, []);

  const handleRepoPick = () => {
    setError('');
    openPicker((path) => {
      setRepoPath(path);
      setError('');
    });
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
    if (!name.trim()) { setError(t('boards.create.nameRequired')); return false; }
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

      if (!detail) { setError(t('boards.create.failed')); return; }

      close();

      if (startChat) {
        newSession(detail.workspace.repoPath ?? null, { workspaceId: detail.workspace.id, defaultMode: detail.workspace.repoPath ? defaultMode : 'chat' });
      } else {
        openWorkspaceHub(detail.workspace.id);
      }
    } catch (e) {
      setError(e instanceof Error ? e.message : t('boards.create.error'));
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <div class="modal-back" onMouseDown={(e) => { if (e.target === e.currentTarget) close(); }}>
      <div class="modal" role="dialog" aria-modal="true" aria-label={t('boards.create.dialogAria')}>
        <h3 style={{ margin: '0 0 16px' }}>{t('boards.create.title')}</h3>

        <div style={{ display: 'flex', flexDirection: 'column', gap: '14px' }}>
          <div class="wc-field">
            <label class="wc-field-label" htmlFor="wc-name">{t('boards.create.name')}</label>
            <input
              ref={nameInputRef}
              id="wc-name"
              class="field"
              value={name}
              onInput={(e) => { setName(e.currentTarget.value); setError(''); }}
              placeholder={t('boards.create.namePlaceholder')}
              autoComplete="off"
              aria-required="true"
            />
          </div>

          <div class="wc-field">
            <label class="wc-field-label" htmlFor="wc-desc">{t('boards.create.description')}</label>
            <textarea
              id="wc-desc"
              class="field"
              value={description}
              onInput={(e) => setDescription(e.currentTarget.value)}
              placeholder={t('boards.create.descriptionPlaceholder')}
              rows={2}
              style={{ resize: 'vertical', minHeight: '56px' }}
            />
          </div>

          <div class="wc-field">
            <label class="wc-check">
              <input type="checkbox" checked={defaultMode === 'chat'}
                onChange={(e) => setDefaultMode(e.currentTarget.checked ? 'chat' : 'code')} />
              {t('boards.create.startInTalk')}
            </label>
            <p class="wc-hint">
              {defaultMode === 'chat'
                ? t('boards.create.talkHint')
                : t('boards.create.autoHint')}
            </p>
          </div>

          <div class="wc-field">
            <label class="wc-field-label" htmlFor="wc-repo">{t('boards.create.folder')}</label>
            <div class="wc-repo-row">
              <input
                id="wc-repo"
                class="field mono wc-repo-input"
                value={repoPath ?? ''}
                readOnly
                placeholder={repoPath ? '' : t('boards.create.noRepo')}
                aria-label={t('boards.create.repoPathAria')}
              />
              <button type="button" class="btn btn-sm" onClick={handleRepoPick} disabled={submitting}>
                <Icon name="folder" size={14} /> {repoPath ? t('boards.create.change') : t('boards.create.choose')}
              </button>
              {repoPath && (
                <button type="button" class="btn btn-sm btn-danger" onClick={handleClearRepo} disabled={submitting}
                  aria-label={t('boards.create.removeRepo')} title={t('boards.create.removeRepo')}>
                  <Icon name="close" size={14} />
                </button>
              )}
            </div>
            {error && (
              <p class="wc-error" role="alert">{error}</p>
            )}
          </div>

          <div class="wc-field">
            <label class="wc-field-label">{t('boards.create.memoryMode')}</label>
            <div class="wc-seg" role="radiogroup" aria-label={t('boards.create.memoryMode')}>
              <button type="button" role="radio" aria-checked={memoryMode === 'inherit'}
                class={`wc-seg-btn${memoryMode === 'inherit' ? ' sel' : ''}`}
                onClick={() => setMemoryMode('inherit')}>
                {t('boards.create.memoryInherit')}
              </button>
              <button type="button" role="radio" aria-checked={memoryMode === 'project_only'}
                class={`wc-seg-btn${memoryMode === 'project_only' ? ' sel' : ''}`}
                onClick={() => setMemoryMode('project_only')}>
                {t('boards.create.memoryProjectOnly')}
              </button>
            </div>
            <p class="wc-hint">
              {memoryMode === 'inherit'
                ? t('boards.create.inheritHint')
                : t('boards.create.projectOnlyHint')}
            </p>
          </div>

          <div class="wc-field">
            <label class="wc-field-label">{t('boards.create.mcpServers')}</label>
            {mcpCatalog.length === 0 ? (
              <p class="muted">{t('boards.create.noMcpServers')}</p>
            ) : (
              <div class="wc-mcp-list">
                {mcpCatalog.map(s => (
                  <label key={s.name} class="wc-mcp-item">
                    <input
                      type="checkbox"
                      checked={mcpServers.includes(s.name)}
                      onChange={() => toggleMcpServer(s.name)}
                      style={{ width: '14px', height: '14px', accentColor: 'var(--run)' }}
                    />
                    {s.name} <span class="muted">({s.type}{s.url ? `: ${s.url}` : s.command ? `: ${s.command}` : ''})</span>
                  </label>
                ))}
              </div>
            )}
            <p class="wc-hint">
              {t('boards.create.mcpHelp')}
            </p>
          </div>
        </div>

        <div class="modal-btns" style={{ marginTop: '20px', display: 'flex', gap: '8px', justifyContent: 'flex-end' }}>
          <button type="button" class="btn" onClick={close} disabled={submitting}>{t('boards.create.cancel')}</button>
          <button type="button" class="btn btn-primary" onClick={() => handleSubmit(false)} disabled={submitting || !name.trim()}>
            {submitting ? t('boards.create.creating') : t('boards.create.createAndOpen')}
          </button>
          <button type="button" class="btn btn-primary" onClick={() => handleSubmit(true)} disabled={submitting || !name.trim()}>
            {submitting ? t('boards.create.creating') : t('boards.create.createAndStart')}
          </button>
        </div>
      </div>
    </div>
  );
}