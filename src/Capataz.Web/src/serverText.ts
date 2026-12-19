// The server writes some reasons and messages in English: show them in Portuguese, with what to do next.
export interface ServerText { text: string; next?: string }

const FIXED = new Map<string, ServerText>([
  ['needs_human', { text: 'precisa de uma decisão sua', next: 'Abra a sessão e responda ou refaça o pedido.' }],
  ['job failed', { text: 'o pedido falhou' }],
  ['unknown error', { text: 'erro desconhecido' }],
]);

const stopped = (s: string) => (/[.!?…]$/.test(s) ? s : s + '.');

/** Known server texts translated; anything else comes back as it was, without `next`. */
export function serverText(raw: string | null | undefined): ServerText {
  const s = raw || '';

  const done = /^(.*); completed: \[([^\]]*)\]$/s.exec(s);
  if (done) {
    const inner = serverText(done[1]);
    return done[2] ? { ...inner, text: `${stopped(inner.text)} Concluídas: ${done[2]}.` } : inner;
  }

  const fixed = FIXED.get(s);
  if (fixed) return { ...fixed };

  const dirty = /^The working tree of '(.*)' has uncommitted changes; commit or stash them first\.?$/.exec(s);
  if (dirty) {
    return {
      text: `A branch ${dirty[1]} tem alterações não commitadas.`,
      next: 'Faça commit ou stash e clique em Merge de novo.',
    };
  }

  const held = /^Not merged: (.*?)\.?$/s.exec(s);
  if (held) {
    const inner = serverText(held[1]);
    return { ...inner, text: `Merge não feito: ${stopped(inner.text)}` };
  }

  const sub = /^subtask (\S+) failed: (.*)$/s.exec(s);
  if (sub) {
    const inner = serverText(sub[2]);
    return { ...inner, text: `A subtarefa ${sub[1]} falhou: ${inner.text}` };
  }

  return { text: s };
}
