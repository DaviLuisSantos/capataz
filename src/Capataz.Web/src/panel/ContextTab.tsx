import { closePanel, type PanelState } from '../panel';
import { ProjectContextDrawer } from '../ProjectContextDrawer';
import type { Thread } from '../types';

export function ContextTab({ k, workspaceId }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  if (!workspaceId) return null;
  return <ProjectContextDrawer key={workspaceId} workspaceId={workspaceId} paneKey={k} onClose={() => closePanel(k)} />;
}
