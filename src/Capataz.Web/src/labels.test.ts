import { describe, expect, it } from 'vitest';
import { yourTurnText } from './labels';

describe('yourTurnText', () => {
  it('agrees in number', () => {
    expect(yourTurnText(1)).toBe('1 sessão na sua vez');
    expect(yourTurnText(3)).toBe('3 sessões na sua vez');
  });
});
