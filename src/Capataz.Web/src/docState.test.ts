import { beforeEach, describe, expect, it } from 'vitest';
import {
  closeDoc, copyName, docName, docs, implementPrompt, isDirty, moveDoc, openDoc, reloadDoc, saveDoc, saveDocAsNew, setDocText,
  type DocIo, type PutResult,
} from './docState';
import { movePanel, openPanel, panels } from './panel';

/** A project held in memory, with the server's rule: a different hash is a 409 and nothing is written. */
function fakeProject() {
  const files: Record<string, { name: string; content: string; hash: string }> = {};
  let n = 0;
  const hashOf = (s: string) => `h${s.length}:${s.slice(0, 8)}`;
  const calls: string[] = [];
  const io: DocIo = {
    async put(_ws, id, content, expected): Promise<PutResult> {
      calls.push(`put ${id}`);
      const f = files[id];
      if (!f) return { ok: false, conflict: false, error: 'não é arquivo' };
      if (f.hash !== expected) return { ok: false, conflict: true, error: 'mudou' };
      f.content = content; f.hash = hashOf(content);
      return { ok: true, hash: f.hash };
    },
    async upload(_ws, name, content) {
      calls.push(`upload ${name}`);
      const id = `f${++n}`;
      files[id] = { name, content, hash: hashOf(content) };
      return { id };
    },
    async read(_ws, id) {
      const f = files[id];
      return f ? { content: f.content, hash: f.hash } : null;
    },
  };
  /** Someone else changes the file in the project. */
  const touch = (id: string, content: string) => { files[id].content = content; files[id].hash = hashOf(content); };
  return { files, io, calls, touch };
}

beforeEach(() => { docs.value = {}; panels.value = {}; });

describe('names and prompt', () => {
  it('makes a file name from a title, and numbered copies', () => {
    expect(docName('Avise-me quando voltar')).toBe('avise-me-quando-voltar.md');
    expect(docName('Ação é ótima!')).toBe('acao-e-otima.md');
    expect(docName('')).toBe('documento.md');
    expect(copyName('plano.md')).toBe('plano-2.md');
    expect(copyName('plano-2.md')).toBe('plano-3.md');
  });

  it('takes only the document to the composer', () => {
    expect(implementPrompt({ name: 'a.md', text: '# A\n\ntexto\n' })).toBe('Implemente o que está descrito no documento a.md:\n\n# A\n\ntexto');
  });
});

describe('unsaved edits', () => {
  it('a document opened from an answer has no edit until it is changed', () => {
    openDoc('k', { name: 'a.md', text: '# A' });
    expect(isDirty(docs.value.k)).toBe(false);
    setDocText('k', '# A\n\nmais');
    expect(isDirty(docs.value.k)).toBe(true);
    setDocText('k', '# A');
    expect(isDirty(docs.value.k)).toBe(false);
  });

  it('follows the pane when a draft becomes a session, and leaves on close', () => {
    openDoc('draft:1', { name: 'a.md', text: 'x' });
    openPanel('draft:1', { tab: 'doc' });
    movePanel('draft:1', 'job1');
    expect(docs.value['draft:1']).toBeUndefined();
    expect(docs.value.job1?.name).toBe('a.md');
    moveDoc('job1', 'job1');
    closeDoc('job1');
    expect(docs.value.job1).toBeUndefined();
  });
});

describe('saving', () => {
  it('without a project, asks for one and writes nothing', async () => {
    const p = fakeProject();
    openDoc('k', { name: 'a.md', text: 'x' });
    expect(await saveDoc('k', p.io, null)).toBe('no-project');
    expect(p.calls).toEqual([]);
  });

  it('creates the file the first time, then saves over it with the hash', async () => {
    const p = fakeProject();
    openDoc('k', { name: 'a.md', text: '# A' });
    setDocText('k', '# A\n\num');
    expect(await saveDoc('k', p.io, 'ws')).toBe('saved');
    const d = docs.value.k!;
    expect(d.file).toEqual({ workspaceId: 'ws', itemId: 'f1', hash: p.files.f1.hash });
    expect(isDirty(d)).toBe(false);

    setDocText('k', '# A\n\ndois');
    expect(await saveDoc('k', p.io, 'outro')).toBe('saved');
    expect(p.calls).toEqual(['upload a.md', 'put f1']);
    expect(p.files.f1.content).toBe('# A\n\ndois');
    expect(docs.value.k!.file?.hash).toBe(p.files.f1.hash);
  });

  it('keeps what was typed while saving as an edit', async () => {
    const p = fakeProject();
    openDoc('k', { name: 'a.md', text: 'um' });
    const saving = saveDoc('k', p.io, 'ws');
    setDocText('k', 'um e mais');
    expect(await saving).toBe('saved');
    expect(p.files.f1.content).toBe('um');
    expect(docs.value.k!.text).toBe('um e mais');
    expect(isDirty(docs.value.k)).toBe(true);
  });

  it('reports an error and keeps the text when the server refuses', async () => {
    const p = fakeProject();
    openDoc('k', { name: 'a.md', text: 'x', file: { workspaceId: 'ws', itemId: 'nada', hash: 'h' } });
    setDocText('k', 'y');
    expect(await saveDoc('k', p.io)).toBe('error');
    expect(docs.value.k!.text).toBe('y');
    expect(docs.value.k!.conflict).toBeFalsy();
  });
});

describe('conflict', () => {
  async function conflicted() {
    const p = fakeProject();
    openDoc('k', { name: 'a.md', text: 'base' });
    await saveDoc('k', p.io, 'ws');
    p.touch('f1', 'mudado por outro');
    setDocText('k', 'minha versão');
    expect(await saveDoc('k', p.io)).toBe('conflict');
    return p;
  }

  it('a changed file is not overwritten', async () => {
    const p = await conflicted();
    expect(p.files.f1.content).toBe('mudado por outro');
    expect(docs.value.k!.conflict).toBe(true);
    expect(docs.value.k!.text).toBe('minha versão');
  });

  it('reloading takes the project version and clears the conflict', async () => {
    const p = await conflicted();
    expect(await reloadDoc('k', p.io)).toBe(true);
    const d = docs.value.k!;
    expect(d.text).toBe('mudado por outro');
    expect(d.conflict).toBe(false);
    expect(isDirty(d)).toBe(false);
    setDocText('k', 'de novo');
    expect(await saveDoc('k', p.io)).toBe('saved');
    expect(p.files.f1.content).toBe('de novo');
  });

  it('saving as new keeps the changed file and writes a copy', async () => {
    const p = await conflicted();
    expect(await saveDocAsNew('k', p.io)).toBe('saved');
    expect(p.files.f1.content).toBe('mudado por outro');
    expect(p.files.f2).toMatchObject({ name: 'a-2.md', content: 'minha versão' });
    const d = docs.value.k!;
    expect(d.name).toBe('a-2.md');
    expect(d.file?.itemId).toBe('f2');
    expect(d.conflict).toBe(false);
    expect(isDirty(d)).toBe(false);
  });

  it('a file whose hash was not known is checked before writing over it', async () => {
    const p = fakeProject();
    await p.io.upload('ws', 'a.md', 'base');
    openDoc('k', { name: 'a.md', text: 'base', file: { workspaceId: 'ws', itemId: 'f1' } });
    p.touch('f1', 'outro');
    setDocText('k', 'meu');
    expect(await saveDoc('k', p.io)).toBe('conflict');
    expect(p.files.f1.content).toBe('outro');
  });
});
