import { useEffect } from 'preact/hooks';
import { t } from '../i18n';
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

  if (!path) return <p class="muted">{t('job.contextTab.noFolder')}</p>;

  const info = projectInfo(path);
  const lastId = thread?.jobs.at(-1)?.id;
  const job = lastId ? jobData.value[lastId]?.j : null;
  const base = drafts.value[k]?.baseRef ?? job?.lastSync?.baseRef ?? null;
  const commands = [
    { label: t('job.contextTab.test'), value: info?.testCommand ?? job?.testCommand },
    { label: t('job.contextTab.build'), value: info?.buildCommand ?? job?.buildCommand },
  ];

  return (
    <div class="ctx-section">
      <section class="ctx-section" aria-label={t('job.contextTab.folder')}>
        <h4>{t('job.contextTab.folder')}</h4>
        <span class="mono ctx-markdown">{path}</span>
      </section>
      <section class="ctx-section" aria-label={t('job.contextTab.base')}>
        <h4>{t('job.contextTab.base')}</h4>
        <span class={base ? 'mono ctx-markdown' : 'muted'}>{base ?? t('job.contextTab.currentBranch')}</span>
      </section>
      <section class="ctx-section" aria-label={t('job.contextTab.commands')}>
        <h4>{t('job.contextTab.commands')}</h4>
        {commands.map((c) => (
          <div key={c.label} class="ctx-mcp-item">
            <span>{c.label}</span>
            <span class={c.value ? 'mono' : 'muted'}>{c.value || t('job.contextTab.notConfigured')}</span>
          </div>
        ))}
        {info?.isRepo !== false && (
          <div>
            <button type="button" class="btn btn-sm" onClick={() => openProjectCommands(path)}>{t('job.contextTab.configure')}</button>
          </div>
        )}
      </section>
    </div>
  );
}
