// The single mode selector of the composer, mapped onto the stored mode + plan pair.
import { t } from './i18n';
import type { ModeChoice, PlanChoice } from './types';

export type TurnMode = 'auto' | 'talk' | 'change' | 'plan-only' | 'plan' | 'direct';

export const TURN_MODES: readonly { id: TurnMode; label: string; hint: string }[] = [
  { id: 'auto', label: t('session.modes.autoLabel'), hint: t('session.modes.autoHint') },
  { id: 'talk', label: t('session.modes.talkLabel'), hint: t('session.modes.talkHint') },
  { id: 'change', label: t('session.modes.changeLabel'), hint: t('session.modes.changeHint') },
  { id: 'plan-only', label: t('session.modes.planOnlyLabel'), hint: t('session.modes.planOnlyHint') },
  { id: 'plan', label: t('session.modes.planLabel'), hint: t('session.modes.planHint') },
  { id: 'direct', label: t('session.modes.directLabel'), hint: t('session.modes.directHint') },
];

export function toTurnMode(mode: ModeChoice, plan: PlanChoice): TurnMode {
  if (mode === 'read') return 'talk';
  if (plan !== 'auto') return plan;
  return mode === 'change' ? 'change' : 'auto';
}

export function fromTurnMode(turn: TurnMode): { mode: ModeChoice; plan: PlanChoice } {
  switch (turn) {
    case 'talk': return { mode: 'read', plan: 'auto' };
    case 'change': return { mode: 'change', plan: 'auto' };
    case 'auto': return { mode: 'auto', plan: 'auto' };
    default: return { mode: 'auto', plan: turn };
  }
}

export function turnBody(mode: ModeChoice, plan: PlanChoice, race: number):
  { question?: boolean; planOnly?: boolean; skipPlan?: boolean; escalateOnFailure?: boolean } {
  if (mode === 'read') return { question: true };
  const body: { question?: boolean; planOnly?: boolean; skipPlan?: boolean; escalateOnFailure?: boolean } = {};
  if (mode === 'change' || plan === 'direct') body.question = false;
  // A race does not plan: with a plan chosen there is no race.
  const racing = race >= 2 && plan !== 'plan-only' && plan !== 'plan';
  if (plan === 'plan-only') {
    body.planOnly = true;
    body.skipPlan = false;
  } else if (plan !== 'auto' && !(racing && plan !== 'direct')) {
    body.skipPlan = plan === 'direct';
  }
  if (plan === 'direct') body.escalateOnFailure = true;
  return body;
}

/** 'read' is a lock and stays; anything else goes back to 'auto'. */
export function modeAfterSend(mode: ModeChoice): ModeChoice {
  return mode === 'read' ? 'read' : 'auto';
}
