import { describe, expect, it, vi } from 'vitest';
import { fileRef } from './Answer';

// The sanitizer needs a DOM, which these tests run without.
vi.mock('../markdown', () => ({ enhanceMarkdown: () => {}, markdownHtml: () => '' }));

describe('fileRef', () => {
  it('path and line; a range starts at its first line', () => {
    expect(fileRef('src/frete.ts:12')).toEqual({ path: 'src/frete.ts', line: 12 });
    expect(fileRef('src/frete.ts:10-20')).toEqual({ path: 'src/frete.ts', line: 10 });
  });

  it('refuses an address with a port and a path without a line', () => {
    expect(fileRef('example.com:8080')).toBeNull();
    expect(fileRef('localhost:5000')).toBeNull();
    expect(fileRef('src/frete.ts')).toBeNull();
  });
});
