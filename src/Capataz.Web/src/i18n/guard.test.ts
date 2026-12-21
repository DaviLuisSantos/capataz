// No visible text is written straight into a component: it goes to the catalogs of i18n/, in both languages.
import ts from 'typescript';
import { describe, expect, it } from 'vitest';

const SOURCES = import.meta.glob(['../**/*.tsx', '!../dev/**', '!../test/**', '!../**/*.test.tsx'], {
  query: '?raw', import: 'default', eager: true,
}) as Record<string, string>;

const ATTRIBUTES = new Set(['title', 'aria-label', 'placeholder', 'label', 'alt']);

/** Text that reads the same in every language. Keep it short: proper names, shortcuts, and values typed as they are. */
const EXCEPTIONS = new Set<string>([
  'Capataz', 'Ollama', 'OpenCode', 'Antigravity (agy)', 'DSH', 'git', 'USD',
  'Ctrl K',
  'npx', 'package.json', 'package-lock.json', 'Authorization', 'https://discord.com/api/webhooks/...',
  'inherit:', 'project_only:',
]);

/** Commands and keys inside these are not language. */
const VERBATIM_TAGS = new Set(['code', 'kbd', 'pre']);
const SLASH_COMMAND = /^\/[a-z-]+$/;

const hasWord = (text: string) => /\p{L}{3,}/u.test(text.replace(/&#?\w+;/g, ' '));

/** The literals an expression can put on screen: the values of its branches, not what it compares or passes to calls. */
function shown(e: ts.Expression): string[] {
  if (ts.isStringLiteralLike(e)) return [e.text];
  if (ts.isTemplateExpression(e)) {
    return [e.head.text, ...e.templateSpans.flatMap((s) => [...shown(s.expression), s.literal.text])];
  }
  if (ts.isParenthesizedExpression(e) || ts.isAsExpression(e) || ts.isNonNullExpression(e)) return shown(e.expression);
  if (ts.isConditionalExpression(e)) return [...shown(e.whenTrue), ...shown(e.whenFalse)];
  if (ts.isBinaryExpression(e)) {
    switch (e.operatorToken.kind) {
      case ts.SyntaxKind.PlusToken:
      case ts.SyntaxKind.BarBarToken:
      case ts.SyntaxKind.QuestionQuestionToken: return [...shown(e.left), ...shown(e.right)];
      case ts.SyntaxKind.AmpersandAmpersandToken: return shown(e.right);
    }
  }
  return [];
}

export function literalTexts(source: string): { line: number; text: string }[] {
  const file = ts.createSourceFile('x.tsx', source, ts.ScriptTarget.Latest, true, ts.ScriptKind.TSX);
  const found: { line: number; text: string }[] = [];
  const report = (node: ts.Node, texts: string[]) => {
    for (const raw of texts) {
      const text = raw.replace(/\s+/g, ' ').trim();
      if (hasWord(text) && !EXCEPTIONS.has(text) && !SLASH_COMMAND.test(text)) {
        found.push({ line: file.getLineAndCharacterOfPosition(node.getStart(file)).line + 1, text });
      }
    }
  };
  const verbatim = (node: ts.Node) => ts.isJsxElement(node.parent) && VERBATIM_TAGS.has(node.parent.openingElement.tagName.getText(file));
  const visit = (node: ts.Node) => {
    if (ts.isJsxText(node)) { if (!verbatim(node)) report(node, [node.text]); }
    else if (ts.isJsxExpression(node) && node.expression && !ts.isJsxAttribute(node.parent) && !verbatim(node)) report(node, shown(node.expression));
    else if (ts.isJsxAttribute(node) && ATTRIBUTES.has(node.name.getText(file)) && node.initializer) {
      const value = node.initializer;
      if (ts.isStringLiteral(value)) report(node, [value.text]);
      else if (ts.isJsxExpression(value) && value.expression) report(node, shown(value.expression));
    }
    ts.forEachChild(node, visit);
  };
  visit(file);
  return found;
}

describe('literal text guard', () => {
  it('finds text nodes, attributes and the branches of an expression', () => {
    const source = `const a = <div title={open ? 'Fechar' : t('x.open')} aria-label="Menu">Olá {n || 'nada'} {kind === 'skip' && x} ok <code>git log</code> /planejar</div>;`;
    expect(literalTexts(source).map((f) => f.text)).toEqual(['Fechar', 'Menu', 'Olá', 'nada']);
  });

  it('finds no literal text in the components', () => {
    expect(Object.keys(SOURCES).length).toBeGreaterThan(30);
    const offenders = Object.entries(SOURCES)
      .flatMap(([path, source]) => literalTexts(source).map((f) => `${path.slice(3)}:${f.line} ${f.text}`));
    expect(offenders).toEqual([]);
  });
});
