import type { PanelState } from '../panel';
import type { Thread } from '../types';

export function DocTab({ state }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  return <p class="muted">{state.file ?? 'Nenhum documento aberto.'}</p>;
}
