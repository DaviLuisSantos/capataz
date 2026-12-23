import { describe, expect, it } from 'vitest';
import {
  decodeText, formatJson, markdownPreview, MAX_BYTES, MAX_MARKDOWN, MAX_ROWS, parseTable, readText, textKind,
} from './filePreview';

describe('preview of text files', () => {
  it('hostile Markdown gives no tag, image or unsafe link of its own', () => {
    const html = markdownPreview([
      '# Olá, ação',
      '<script>fetch("https://evil.example")</script>',
      '',
      'a <b onclick="x()">b</b> <script>if (a <img src=x onerror=alert(1)//</script>',
      '',
      '![pixel](https://evil.example/p.png?d=1) ![d](data:text/html,x)',
      '',
      '[js](javascript:alert(1)) [ent](java&#115;cript:alert(1)) [data](data:text/html,x) [rel](../a.md) [proto](//evil.example)',
      '',
      '[ok](https://example.com/?a=1&b=2 "t")',
      '',
      '| a |\n|---|\n| <img src=x onerror=y> |',
      '',
      '```"><img src=x>\n</code><script>\n```',
    ].join('\n'))!;
    const tags = new Set([...html.matchAll(/<([a-z][a-z0-9]*)/gi)].map((m) => m[1]));
    expect([...tags].sort()).toEqual(['a', 'code', 'em', 'h1', 'p', 'pre', 'table', 'tbody', 'td', 'th', 'thead', 'tr']);
    expect(html.match(/<a /g)).toHaveLength(1);
    expect(html).toContain('<a href="https://example.com/?a=1&#38;b=2">ok</a>');
    expect(html).toContain('<h1>Olá, ação</h1>');
    expect(html).toContain('[imagem: pixel]');
    expect(html).not.toMatch(/<[^>]*\son\w+=/i);
  });

  it('Markdown that would break or freeze the page is not rendered', () => {
    expect(markdownPreview(`${'>'.repeat(5_000)}a`)).toBeNull();
    expect(markdownPreview('_a'.repeat(50_000))).toBeNull();
    expect(markdownPreview('Um parágrafo comum. '.repeat(900))).toContain('<p>');
  });

  it('Markdown with too many emphasis marks is not parsed, and a long report full of bold is', () => {
    expect(markdownPreview('*a_'.repeat(6_600)) === null).toBe(true);
    const line = '- **Item**: valor de **30 reais**, com _nota_ do setor.\n';
    const report = line.repeat(Math.floor(MAX_MARKDOWN / line.length));
    expect(markdownPreview(report)).toContain('<strong>30 reais</strong>');
    // A run of marks counts once: the lines of a form and a table full of bold are cheap.
    expect(markdownPreview(`Nome: ${'_'.repeat(60)}\n\n`.repeat(290))).toContain('<p>');
    expect(markdownPreview(`| a | b |\n|---|---|\n${'| **x** | **y** |\n'.repeat(700)}`)).toContain('<strong>x</strong>');
  });

  it('a CSV with a semicolon or a tab, quotes and a byte order mark', () => {
    const bytes = new TextEncoder().encode('\uFEFFnome;preço;nota\r\n"Ação; ""A""";1,50;"duas\nlinhas"\r\nB;2,00;\r\n');
    expect(parseTable(decodeText(bytes))).toMatchObject({
      header: ['nome', 'preço', 'nota'], rows: [['Ação; "A"', '1,50', 'duas\nlinhas'], ['B', '2,00', '']], moreRows: false,
    });
    expect(parseTable('a\tb\n1,5\t2\n').rows).toEqual([['1,5', '2']]);
    expect(parseTable('sep=;\na;b\n1;2').header).toEqual(['a', 'b']);
  });

  it('a large CSV is bounded, and a cut one loses its last, partial row', () => {
    const big = parseTable(`a,b\n${'1,2\n'.repeat(MAX_ROWS + 1)}`);
    expect([big.rows.length, big.moreRows]).toEqual([MAX_ROWS, true]);
    expect(parseTable(`a,b\n${'1,2\n'.repeat(MAX_ROWS)}`).moreRows).toBe(false);
    expect(parseTable('a,b\n1,2\n3,', true)).toMatchObject({ rows: [['1', '2']], moreRows: true });
  });

  it('JSON keeps its values as written; one that is not valid is left alone', () => {
    expect(formatJson('{"id":12345678901234567890,"a":[1.0,{}],"ç":"{, \\" é"}')).toBe(
      '{\n  "id": 12345678901234567890,\n  "a": [\n    1.0,\n    {}\n  ],\n  "ç": "{, \\" é"\n}');
    expect(formatJson('{"a": 1,}')).toBeNull();
  });

  it('only the beginning of a large file is asked for', async () => {
    let range: unknown;
    const get = (async (_: string, init?: RequestInit) => {
      range = (init?.headers as Record<string, string> | undefined)?.Range;
      return new Response(new TextEncoder().encode('ação').slice(0, 3));
    }) as typeof fetch;
    expect(await readText({ size: MAX_BYTES + 1 }, '/artifacts/a', get)).toEqual({ text: 'aç', cut: true });
    expect(range).toBe(`bytes=0-${MAX_BYTES - 1}`);
    await readText({ size: 3 }, '/artifacts/a', get);
    expect(range).toBeUndefined();
  });

  it('the extension decides the view', () => {
    expect(['out/a.MD', 'b.csv', 'c.tsv', 'd.json', 'e.txt', 'f.html', 'g'].map(textKind))
      .toEqual(['markdown', 'table', 'table', 'json', 'text', null, null]);
  });
});
