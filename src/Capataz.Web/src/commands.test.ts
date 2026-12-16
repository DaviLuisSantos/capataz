import { describe, expect, it } from 'vitest';
import { CHAT_COMMANDS, parseInput, sessionCommands } from './commands';

describe('sessionCommands', () => {
  const all = ['planejar', 'executar', 'merge', 'diff', 'novo', 'separar', 'cancelar', 'corrigir'].map((name) => ({ name }));

  it('offers only the conversational commands without a folder', () => {
    const names = sessionCommands(all, false).map((c) => c.name);
    expect(names).toEqual(['novo', 'separar', 'cancelar', 'corrigir']);
    expect(names.every((n) => CHAT_COMMANDS.has(n))).toBe(true);
  });

  it('offers every command with a folder', () => {
    expect(sessionCommands(all, true)).toEqual(all);
    expect(sessionCommands(all, true)).not.toBe(all);
  });
});

const names = ['planejar', 'merge', 'cancelar', 'sem-plano'];

describe('parseInput', () => {
  it('text without a leading slash is a prompt', () => {
    expect(parseInput('  corrigir o login ', names)).toEqual({ kind: 'prompt', text: 'corrigir o login' });
  });

  it('a known command is matched ignoring case, with its argument', () => {
    expect(parseInput('/Planejar  ajustar a API ', names)).toEqual({ kind: 'command', name: 'planejar', arg: 'ajustar a API' });
    expect(parseInput('/merge', names)).toEqual({ kind: 'command', name: 'merge', arg: '' });
  });

  it('a path-like first term is a prompt', () => {
    expect(parseInput('/api/users devolve 500', names)).toEqual({ kind: 'prompt', text: '/api/users devolve 500' });
    expect(parseInput('/src. tem um erro', names)).toEqual({ kind: 'prompt', text: '/src. tem um erro' });
  });

  it('letters only with no more text is an unknown command', () => {
    expect(parseInput('/mergee', names)).toEqual({ kind: 'unknown', name: 'mergee' });
  });

  it('a lone slash is an unknown command', () => {
    expect(parseInput('/', names)).toEqual({ kind: 'unknown', name: '' });
  });

  it('with more text, a prefix of a command or a term starting with one is unknown', () => {
    expect(parseInput('/mer algo', names)).toEqual({ kind: 'unknown', name: 'mer' });
    expect(parseInput('/mergex algo', names)).toEqual({ kind: 'unknown', name: 'mergex' });
  });

  it('with more text and no relation to a command, it is a prompt', () => {
    expect(parseInput('/etc tem o arquivo', names)).toEqual({ kind: 'prompt', text: '/etc tem o arquivo' });
  });
});
