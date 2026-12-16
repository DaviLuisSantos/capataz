import { useEffect } from 'preact/hooks';
import type { PanelState } from '../panel';
import { ProjectContextDrawer } from '../ProjectContextDrawer';
import { drafts, ensureProject, jobData, openProjectCommands, projectInfo, sessionFolder } from '../store';
import type { Thread } from '../types';

export function ContextTab({ k, thread, workspaceId }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  if (!workspaceId) return <FolderContext k={k} thread={thread} />;
  return <ProjectContextDrawer key={workspaceId} workspaceId={workspaceId} paneKey={k} />;
}

/** A session without a project has only its folder, base and commands. */
function FolderContext({ k, thread }: { k: string; thread: Thread | null }) {
  const path = sessionFolder(k);
  useEffect(() => { if (path) void ensureProject(path); }, [path]);

  if (!path) return <p class="muted">Esta sessão não usa nenhuma pasta.</p>;

  const info = projectInfo(path);
  const lastId = thread?.jobs.at(-1)?.id;
  const job = lastId ? jobData.value[lastId]?.j : null;
  const base = drafts.value[k]?.baseRef ?? job?.lastSync?.baseRef ?? null;
  const commands = [
    { label: 'Teste', value: info?.testCommand ?? job?.testCommand },
    { label: 'Build', value: info?.buildCommand ?? job?.buildCommand },
  ];

  return (
    <div class="ctx-section">
      <section class="ctx-section" aria-label="Pasta">
        <h4>Pasta</h4>
        <span class="mono ctx-markdown">{path}</span>
      </section>
      <section class="ctx-section" aria-label="Base">
        <h4>Base</h4>
        <span class={base ? 'mono ctx-markdown' : 'muted'}>{base ?? 'Branch atual da pasta'}</span>
      </section>
      <section class="ctx-section" aria-label="Comandos">
        <h4>Comandos</h4>
        {commands.map((c) => (
          <div key={c.label} class="ctx-mcp-item">
            <span>{c.label}</span>
            <span class={c.value ? 'mono' : 'muted'}>{c.value || 'não configurado'}</span>
          </div>
        ))}
        {info?.isRepo !== false && (
          <div>
            <button type="button" class="btn btn-sm" onClick={() => openProjectCommands(path)}>Configurar comandos</button>
          </div>
        )}
      </section>
    </div>
  );
}
