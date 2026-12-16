import type { PanelState } from '../panel';
import type { Thread } from '../types';

export function ActivityTab(_: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  return <p class="muted">A atividade de cada pedido aparece na conversa.</p>;
}
