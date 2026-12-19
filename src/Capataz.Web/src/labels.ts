// Visible names shared by every screen, so the same state never has two.
import { plural } from './fmt';
import type { AttentionKind } from './types';

export const ATTENTION_LABEL: Record<AttentionKind, string> = {
  needs_attention: 'Sua vez',
  ready_merge: 'Pronto para merge',
  running: 'Rodando',
  idle: 'Concluída',
};

/** Keyed by the reasons of sessionReason (sessionList.ts). */
export const REASON_LABEL: Record<string, string> = {
  aprovar: 'Aprovar ação',
  espera: 'Aguardando cota',
  plano: 'Plano pronto para aprovar',
  parou: 'Interrompida',
  falhou: 'Falhou',
  parcial: 'Entregue parcialmente',
  aviso: 'Entregue com aviso',
  merge: 'Pronto para merge',
};

export const SUB_STATE_LABEL: Record<string, string> = {
  pending: 'aguardando',
  queued: 'na fila',
  running: 'rodando',
  verifying: 'verificando',
  succeeded: 'passou',
  failed: 'falhou',
  skipped: 'ignorada',
  cancelled: 'cancelada',
};

export const ROLE_LABEL: { lead: string; workers: string; escalation: string } = {
  lead: 'Planejamento',
  workers: 'Execução',
  escalation: 'Escalonamento',
};

export function yourTurnText(n: number): string {
  return plural(n, 'sessão na sua vez', 'sessões na sua vez');
}
