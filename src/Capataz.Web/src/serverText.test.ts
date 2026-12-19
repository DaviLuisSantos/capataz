import { describe, expect, it } from 'vitest';
import { serverText } from './serverText';

const dirty = "The working tree of 'main' has uncommitted changes; commit or stash them first.";
const commit = 'Faça commit ou stash e clique em Merge de novo.';
const decide = 'Abra a sessão e responda ou refaça o pedido.';

describe('serverText', () => {
  it('translates a dirty working tree and a held merge', () => {
    expect(serverText(dirty)).toEqual({ text: 'A branch main tem alterações não commitadas.', next: commit });
    expect(serverText('Not merged: nothing was tested.')).toEqual({ text: 'Merge não feito: nothing was tested.' });
    expect(serverText(`Not merged: ${dirty}`))
      .toEqual({ text: 'Merge não feito: A branch main tem alterações não commitadas.', next: commit });
  });

  it('translates failure reasons and drops an empty completed list', () => {
    expect(serverText('subtask s2 failed: needs_human; completed: []'))
      .toEqual({ text: 'A subtarefa s2 falhou: precisa de uma decisão sua', next: decide });
    expect(serverText('subtask s2 failed: unknown error; completed: [s1, s3]'))
      .toEqual({ text: 'A subtarefa s2 falhou: erro desconhecido. Concluídas: s1, s3.' });
    expect(serverText('needs_human')).toEqual({ text: 'precisa de uma decisão sua', next: decide });
    expect(serverText('job failed; completed: []')).toEqual({ text: 'o pedido falhou' });
  });

  it('keeps an unknown text as it came', () => {
    expect(serverText('something else.')).toEqual({ text: 'something else.' });
    expect(serverText(null)).toEqual({ text: '' });
  });
});
