// Visible names shared by every screen, so the same state never has two.
import { t, tn } from './i18n';
import type { AttentionKind } from './types';

export const ATTENTION_LABEL: Record<AttentionKind, string> = {
  needs_attention: t('common.labels.attention.needsAttention'),
  ready_merge: t('common.labels.attention.readyMerge'),
  running: t('common.labels.attention.running'),
  idle: t('common.labels.attention.idle'),
};

/** Keyed by the reasons of sessionReason (sessionList.ts). */
export const REASON_LABEL: Record<string, string> = {
  aprovar: t('common.labels.reason.approve'),
  espera: t('common.labels.reason.waiting'),
  plano: t('common.labels.reason.plan'),
  parou: t('common.labels.reason.stopped'),
  falhou: t('common.labels.reason.failed'),
  parcial: t('common.labels.reason.partial'),
  aviso: t('common.labels.reason.warning'),
  merge: t('common.labels.reason.merge'),
  responder: t('common.labels.reason.answer'),
};

export const SUB_STATE_LABEL: Record<string, string> = {
  pending: t('common.labels.sub.pending'),
  queued: t('common.labels.sub.queued'),
  running: t('common.labels.sub.running'),
  verifying: t('common.labels.sub.verifying'),
  succeeded: t('common.labels.sub.succeeded'),
  failed: t('common.labels.sub.failed'),
  skipped: t('common.labels.sub.skipped'),
  cancelled: t('common.labels.sub.cancelled'),
};

export const ROLE_LABEL: { lead: string; workers: string; escalation: string } = {
  lead: t('common.labels.role.lead'),
  workers: t('common.labels.role.workers'),
  escalation: t('common.labels.role.escalation'),
};

export function yourTurnText(n: number): string {
  return tn('common.labels.yourTurn', n);
}
