import { describe, expect, it, vi } from 'vitest';
import { usd, usd2, usd4 } from './fmt';

describe('usd', () => {
  it('uses 4 places only below one cent, the same through usd2 and usd4', () => {
    for (const f of [usd, usd2, usd4]) {
      expect([0, 2.85, 0.0004, null].map(f)).toEqual(['US$ 0,00', 'US$ 2,85', 'US$ 0,0004', 'US$ 0,00']);
    }
  });

  it('writes dollars the English way in English', async () => {
    vi.stubGlobal('localStorage', { getItem: () => 'en' });
    vi.resetModules();
    const english = await import('./fmt');
    vi.unstubAllGlobals();

    expect([english.usd(2.85), english.tokensLabel(12000)]).toEqual(['$2.85', '12k tokens']);
  });
});
