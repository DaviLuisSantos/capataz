// The single mode selector of the composer, mapped onto the stored mode + plan pair.
import type { ModeChoice, PlanChoice } from './types';

export type TurnMode = 'auto' | 'talk' | 'change' | 'plan-only' | 'plan' | 'direct';

export const TURN_MODES: readonly { id: TurnMode; label: string; hint: string }[] = [
  { id: 'auto', label: 'Auto', hint: 'O Capataz decide se responde ou altera, e se planeja antes' },
  { id: 'talk', label: 'Só conversar', hint: 'Responde sem alterar arquivos' },
  { id: 'change', label: 'Alterar', hint: 'Trata o pedido como alteração no código' },
  { id: 'plan-only', label: 'Só planejar', hint: 'Escreve o plano e para antes de executar' },
  { id: 'plan', label: 'Planejar e executar', hint: 'Escreve o plano e executa em seguida' },
  { id: 'direct', label: 'Sem plano', hint: 'Executa direto; planeja só se falhar' },
];

export function toTurnMode(mode: ModeChoice, plan: PlanChoice): TurnMode {
  if (mode === 'read') return 'talk';
  if (plan !== 'auto') return plan;
  return mode === 'change' ? 'change' : 'auto';
}

export function fromTurnMode(t: TurnMode): { mode: ModeChoice; plan: PlanChoice } {
  switch (t) {
    case 'talk': return { mode: 'read', plan: 'auto' };
    case 'change': return { mode: 'change', plan: 'auto' };
    case 'auto': return { mode: 'auto', plan: 'auto' };
    default: return { mode: 'auto', plan: t };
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
