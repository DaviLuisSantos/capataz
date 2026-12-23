import { describe, expect, it, vi } from 'vitest';
import { serverLine, serverText, usageEntry } from './serverText';
import type { UsageEntry } from './types';

const dirty = "The working tree of 'main' has uncommitted changes; commit or stash them first.";
const commit = 'Faça commit ou stash e clique em Merge de novo.';
const decide = 'Abra a sessão e responda ou refaça o pedido.';

describe('serverText', () => {
  it('translates a dirty working tree and a held merge', () => {
    expect(serverText(dirty)).toEqual({ text: 'A branch main tem alterações não commitadas.', next: commit });
    expect(serverText('Not merged: nothing was tested.')).toEqual({ text: 'Merge não feito: nada foi testado.' });
    expect(serverText(`Not merged: ${dirty}`))
      .toEqual({ text: 'Merge não feito: A branch main tem alterações não commitadas.', next: commit });
  });

  it('names the file another program holds', () => {
    expect(serverText('Merging capataz/job-1/integration cannot replace: out/a.csv, b.md. Another program has it open: close it and merge again. Nothing was changed.').text)
      .toContain('substituir out/a.csv, b.md:');
  });

  it('translates why a folder without git is refused', () => {
    expect(serverText("'C:\\data' has more than 20000 files (PlainFolders:MaxFiles).").text)
      .toBe("'C:\\data' tem mais de 20000 arquivos (PlainFolders:MaxFiles).");
  });

  it('says which setting turns folders without git on', () => {
    expect(serverText("'C:\\data' is not a git repository and PlainFolders:Enabled is off.").text).toContain('Aceitar pastas sem git');
    expect(serverText("'C:\\data' is not a git repository. To work on a folder without git, send adoptFolder: true with PlainFolders:Enabled on.").text)
      .toContain('Aceitar pastas sem git');
  });

  it('translates failure reasons and drops an empty completed list', () => {
    expect(serverText('subtask s2 failed: needs_human; completed: []'))
      .toEqual({ text: 'A subtarefa s2 falhou: precisa de uma decisão sua', next: decide });
    expect(serverText('subtask s2 failed: unknown error; completed: [s1, s3]'))
      .toEqual({ text: 'A subtarefa s2 falhou: erro desconhecido. Concluídas: s1, s3.' });
    expect(serverText('needs_human')).toEqual({ text: 'precisa de uma decisão sua', next: decide });
    expect(serverText('job failed; completed: []')).toEqual({ text: 'o pedido falhou' });
    expect(serverText('the base commit already fails the dependency install').next)
      .toBe('Corrija as dependências na base e refaça o pedido.');
  });

  it('says the Claude login expired and what to do', () => {
    const login = 'The Claude login expired. Run /login in the Claude CLI to sign in again, then retry.';
    const next = 'Rode /login no CLI do Claude para entrar de novo e refaça o pedido.';
    expect(serverText(`subtask s2 failed: ${login}; completed: []`))
      .toEqual({ text: 'A subtarefa s2 falhou: o login do Claude expirou', next });
    expect(serverLine(login)).toBe(`o login do Claude expirou. ${next}`);
  });

  it('translates the merge messages', () => {
    expect(serverText('Merged capataz/j1 into release/1.2.').text).toBe('Merge de capataz/j1 em release/1.2 feito.');
    expect(serverText('Merging capataz/j1 into main conflicts in: a.cs, b.cs. Nothing was changed.').text)
      .toBe('O merge de capataz/j1 em main tem conflito em: a.cs, b.cs. Nada foi alterado.');
  });

  it('keeps an unknown text as it came', () => {
    expect(serverText('something else.')).toEqual({ text: 'something else.' });
    expect(serverText(null)).toEqual({ text: '' });
  });

  it('turns the Portuguese of the server into English', async () => {
    vi.stubGlobal('localStorage', { getItem: () => 'en' });
    vi.resetModules();
    const { serverText: english } = await import('./serverText');
    vi.unstubAllGlobals();

    expect(english('Valor inválido; opções: a, b.').text).toBe('Invalid value; options: a, b.');
    expect(english('Item "x: y": Esperado número.').text).toBe('Item "x: y": Expected a number.');
    expect(english('Not merged: the delivery is partial.').text).toBe('Not merged: the delivery is partial.');
  });
});

it('reads the usage texts of the server, keeping them as they were in Portuguese', () => {
  const entry = {
    name: 'Gemini (pago por uso)', windows: [{ label: 'Semana (Fable)', usedPercent: 1, ring: true, detail: 'US$ 1,00 de US$ 2,00 · 3 chamadas' }],
    balance: { label: 'Gasto no mês', amount: 1, currency: 'USD' }, breakdown: [],
  } as unknown as UsageEntry;
  expect(usageEntry(entry)).toMatchObject(entry);
});
