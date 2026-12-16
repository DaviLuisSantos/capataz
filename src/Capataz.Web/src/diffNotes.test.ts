import { beforeEach, describe, expect, it } from 'vitest';
import { appendToDraft, clearNotes, diffNotes, followUpText, noteSpot, setNote } from './diffNotes';

beforeEach(() => { diffNotes.value = {}; });

describe('noteSpot', () => {
  it('uses the new number, and the old one for removed lines', () => {
    expect(noteSpot('a.cs', { k: 'add', t: '+x', oldNum: null, newNum: 4 })).toEqual({ file: 'a.cs', line: 4 });
    expect(noteSpot('a.cs', { k: 'ctx', t: ' x', oldNum: 3, newNum: 5 })).toEqual({ file: 'a.cs', line: 5 });
    expect(noteSpot('a.cs', { k: 'del', t: '-x', oldNum: 7, newNum: null })).toEqual({ file: 'a.cs', line: 7, removed: true });
  });

  it('has nothing for hunk headers and unnumbered lines', () => {
    expect(noteSpot('a.cs', { k: 'hunk', t: '@@ -1 +1 @@' })).toBeNull();
    expect(noteSpot('a.cs', { k: 'ctx', t: 'Binary files differ' })).toBeNull();
  });
});

describe('setNote', () => {
  it('adds, replaces and removes by file, line and side, per request', () => {
    setNote('j1', { file: 'a.cs', line: 4, text: ' primeiro ' });
    setNote('j1', { file: 'a.cs', line: 4, text: 'removida', removed: true });
    setNote('j2', { file: 'a.cs', line: 4, text: 'outro pedido' });
    setNote('j1', { file: 'a.cs', line: 4, text: 'segundo' });
    expect(diffNotes.value.j1?.map((n) => n.text)).toEqual(['segundo', 'removida']);

    setNote('j1', { file: 'a.cs', line: 4, text: '  ' });
    expect(diffNotes.value.j1?.map((n) => n.text)).toEqual(['removida']);
    expect(diffNotes.value.j2).toHaveLength(1);

    clearNotes('j1');
    expect(diffNotes.value.j1).toBeUndefined();
    expect(diffNotes.value.j2).toHaveLength(1);
  });
});

describe('followUpText', () => {
  it('is empty without comments', () => {
    expect(followUpText([])).toBe('');
  });

  it('orders by file and line and indents multiline comments', () => {
    expect(followUpText([
      { file: 'b.cs', line: 2, text: 'b' },
      { file: 'a.cs', line: 9, text: 'nove\nsegunda linha' },
      { file: 'a.cs', line: 3, text: 'três', removed: true },
    ])).toBe(
      'Ajuste estes pontos do diff:\n\n'
      + '- a.cs, linha 3 (removida): três\n'
      + '- a.cs, linha 9: nove\n  segunda linha\n'
      + '- b.cs, linha 2: b',
    );
  });
});

describe('appendToDraft', () => {
  it('keeps what was already typed', () => {
    expect(appendToDraft('', 'pedido')).toBe('pedido');
    expect(appendToDraft('  \n', 'pedido')).toBe('pedido');
    expect(appendToDraft('antes\n', 'pedido')).toBe('antes\n\npedido');
    expect(appendToDraft('antes', '')).toBe('antes');
  });
});
