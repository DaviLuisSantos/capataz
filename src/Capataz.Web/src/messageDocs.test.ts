import { describe, expect, it } from 'vitest';
import {
  ATTACH_EXT, ATTACH_LIMIT, canAttach, exportThread, isDocument, suggestTitle, withAttachments,
} from './messageDocs';

describe('canAttach', () => {
  it('accepts every listed extension, ignoring case', () => {
    for (const ext of ATTACH_EXT) expect(canAttach(`a${ext}`, 'x')).toBeNull();
    expect(canAttach('LEIA.MD', 'x')).toBeNull();
  });

  it('refuses unknown or missing extensions', () => {
    expect(canAttach('foto.png', 'x')).toContain('não aceito');
    expect(canAttach('Makefile', 'x')).toContain('não aceito');
  });

  it('refuses empty and binary files', () => {
    expect(canAttach('a.txt', '')).toContain('vazio');
    expect(canAttach('a.txt', ' \n ')).toContain('vazio');
    expect(canAttach('a.txt', 'ab\u0000cd')).toContain('não é de texto');
    expect(canAttach('a.txt', 'ab�cd')).toContain('não é de texto');
    expect(canAttach('a.txt', 'a\tb\r\nc')).toBeNull();
  });

  it('applies the size limit', () => {
    expect(canAttach('a.txt', 'x'.repeat(ATTACH_LIMIT))).toBeNull();
    expect(canAttach('a.txt', 'x'.repeat(ATTACH_LIMIT + 1))).toContain('limite');
  });
});

describe('withAttachments', () => {
  it('keeps the prompt without attachments', () => {
    expect(withAttachments('oi', [])).toBe('oi');
  });

  it('wraps each file in a fence', () => {
    expect(withAttachments('veja', [{ name: 'a.ts', text: 'const a = 1;' }]))
      .toBe('veja\n\nAnexo: a.ts\n\n```ts\nconst a = 1;\n```');
  });

  it('uses a fence longer than any inside the content', () => {
    const out = withAttachments('', [{ name: 'a.md', text: '````\n```js\nx\n```\n````\n' }]);
    expect(out).toBe('Anexo: a.md\n\n`````md\n````\n```js\nx\n```\n````\n`````');
  });
});

describe('exportThread', () => {
  it('keeps Markdown from the answers and closes open fences', () => {
    const out = exportThread({
      title: 'Conversa',
      project: 'Loja',
      turns: [
        { prompt: 'um', answer: '## Parte\n\n```js\nlet a', at: 'ontem' },
        { prompt: 'dois', answer: '- **item**', at: 'hoje' },
      ],
    });
    expect(out).toBe(
      '# Conversa\n\nProjeto: Loja\n\n**Pedido** (ontem)\n\num\n\n**Resposta**\n\n## Parte\n\n```js\nlet a\n```'
      + '\n\n---\n\n**Pedido** (hoje)\n\ndois\n\n**Resposta**\n\n- **item**\n',
    );
  });

  it('omits the project and an empty answer', () => {
    const out = exportThread({ title: 'T', turns: [{ prompt: 'p', answer: '', at: 'x' }] });
    expect(out).toBe('# T\n\n**Pedido** (x)\n\np\n');
  });
});

describe('suggestTitle', () => {
  it('prefers the first heading outside code', () => {
    expect(suggestTitle('```sh\n# comentário\n```\nintro\n## **Plano** de `uso` ##')).toBe('Plano de uso');
  });

  it('falls back to the first text line, then to a default', () => {
    expect(suggestTitle('\n- Ver [guia](http://x) agora')).toBe('Ver guia agora');
    expect(suggestTitle('')).toBe('Documento');
  });

  it('truncates long titles', () => {
    const title = suggestTitle(`# ${'a'.repeat(100)}`);
    expect(title).toHaveLength(60);
    expect(title.endsWith('…')).toBe(true);
  });
});

describe('isDocument', () => {
  const filler = 'x'.repeat(1_200);

  it('needs two headings and 1.200 characters', () => {
    expect(isDocument(`# A\n\n## B\n\n${filler}`)).toBe(true);
    expect(isDocument(`# A\n\n${filler}`)).toBe(false);
    expect(isDocument('# A\n\n## B')).toBe(false);
  });

  it('ignores headings inside code fences', () => {
    expect(isDocument(`# A\n\n\`\`\`\n# B\n\`\`\`\n\n${filler}`)).toBe(false);
  });
});
