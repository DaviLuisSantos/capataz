import { expect, test } from 'vitest';
import { fixOem, fixOemDeep } from './fixOem';

test('turns OEM-read UTF-8 back into the typed text', () => {
  expect(fixOem('S├│ n├úo ├⌐ a├º├úo ΓÇö t1ΓåÆt2')).toBe('Só não é ação — t1→t2');
});

test('leaves correct text alone, including a lone mark', () => {
  expect(fixOem('Só não é ação')).toBe('Só não é ação');
  expect(fixOem('├ árvore e Γ(x)')).toBe('├ árvore e Γ(x)');
});

test('walks parsed JSON', () => {
  expect(fixOemDeep({ title: 'S├│', n: 1, list: ['n├úo', null] })).toEqual({ title: 'Só', n: 1, list: ['não', null] });
});
