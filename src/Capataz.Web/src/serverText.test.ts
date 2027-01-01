import { describe, expect, it, vi } from 'vitest';
import { serverLine, serverText, usageEntry } from './serverText';
import type { UsageEntry } from './types';
import { mergeText } from './derive';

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

  it('says why a job that waited for another did not start', () => {
    expect(serverText('not started: job a1 failed: subtask s2 failed: unknown error; completed: []').text)
      .toBe('Não começou: o job a1, que ele esperava, falhou. A subtarefa s2 falhou: erro desconhecido.');
    expect(serverText('not started: job a1 was discarded').text).toContain('foi descartado');
    expect(serverText("subtask main failed: privacy: 'codex' may not receive this repository (level local): it is not on this machine.").text)
      .toBe("O nível de privacidade deste repositório (local) não deixa o conteúdo ir para 'codex'.");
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
    expect(serverText('the same tests already fail at the base commit')).toEqual({
      text: 'Os mesmos testes já falham no commit base: não foi a mudança do job que os quebrou.',
      next: 'Corrija esses testes na base ou use um comando de teste que não os inclua. O trabalho do job continua na branch de integração.',
    });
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

  it('says what the merge renamed, after any result', () => {
    const kept = ' What was there was kept as out/a.anterior.md, b.anterior.csv.';
    const notice = 'O que já estava na pasta foi mantido como out/a.anterior.md, b.anterior.csv.';
    const failed = ' These could not get their name back: c.anterior.md (in use).';
    const failedNotice = 'Não foi possível devolver o nome original a: c.anterior.md (in use).';
    expect(serverText('Merged capataz/j1 into main.' + kept).text).toBe(`Merge de capataz/j1 em main feito. ${notice}`);
    expect(serverText('Merged capataz/j1 into main.' + failed).text).toBe(`Merge de capataz/j1 em main feito. ${failedNotice}`);
    // The server takes "Nothing was changed." out of these.
    expect(serverText('Merging capataz/j1 into main conflicts in: a.cs, b.cs.' + kept + failed).text)
      .toBe(`O merge de capataz/j1 em main tem conflito em: a.cs, b.cs. ${notice} ${failedNotice}`);
    expect(serverText('Merging capataz/j1 cannot replace: a.csv. Another program has it open: close it and merge again.' + failed).text)
      .toBe(`O merge não consegue substituir a.csv: outro programa está com o arquivo aberto. Feche e faça o merge de novo. ${failedNotice}`);
    expect(serverText('Not merged: git merge failed (1): boom.' + kept).text).toBe(`Merge não feito: git merge failed (1): boom. ${notice}`);

    expect(mergeText({ status: 'merged', commit: 'a1b2c3d4e5', message: 'Merged capataz/j1 into main.' + kept }))
      .toEqual({ ok: true, text: `Merge feito na sua branch · a1b2c3d4. ${notice}` });
    expect(mergeText({ status: 'merged', message: 'Merged capataz/j1 into main.' }).text).toBe('Merge feito na sua branch.');
    expect(mergeText({ status: 'conflict', message: 'Merging capataz/j1 into main conflicts in: a.cs.' + kept }))
      .toEqual({ ok: false, text: `O merge de capataz/j1 em main tem conflito em: a.cs. ${notice}` });
  });

  it('translates what a machine with no voice lacks', () => {
    const missing = (what: string) => `subtask A failed: narration cannot be made: this machine is missing ${what}. `
      + 'Run: pip install kokoro-onnx soundfile (or point HYPERFRAMES_PYTHON at a venv python that has them); completed: []';
    expect(serverText(missing('the Python packages kokoro-onnx and soundfile'))).toEqual({
      text: 'A subtarefa A falhou: a narração não pode ser feita: esta máquina não tem os pacotes Python kokoro-onnx e soundfile',
      next: 'Rode: pip install kokoro-onnx soundfile (ou aponte HYPERFRAMES_PYTHON para o python de um venv que os tenha).',
    });
    expect(serverText(missing('Python 3 with the packages kokoro-onnx and soundfile')).text).toContain('não tem o Python 3 com os pacotes');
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
    expect(english('Merged capataz/j1 into main. What was there was kept as a.anterior.md.').text)
      .toBe('Merged capataz/j1 into main. What was already in the folder was kept as a.anterior.md.');
    expect(english("Merging capataz/j1 into main conflicts in: a.md. The job changed the same lines as your uncommitted changes: commit them and merge again. Nothing was changed.").text
      .match(/Nothing was changed/g)).toHaveLength(1);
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

it('translates OpenCode Free usage details in English', async () => {
  vi.stubGlobal('localStorage', { getItem: () => 'en' });
  vi.resetModules();
  const { usageEntry: englishUsage } = await import('./serverText');
  vi.unstubAllGlobals();

  const entry = {
    name: 'OpenCode Free',
    windows: [{ label: 'Hoje', usedPercent: 33.3, ring: true, detail: '2 de 3 modelos livres · 5 chamadas' }],
    note: 'Esgotados hoje: big-pickle',
    breakdown: [],
  } as unknown as UsageEntry;
  expect(englishUsage(entry)).toMatchObject({
    windows: [{ label: 'Today', detail: '2 of 3 free models · 5 calls' }],
    note: 'Exhausted today: big-pickle',
  });
});
