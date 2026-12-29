import { describe, expect, it } from 'vitest';
import { installationOptions } from './fleet';
import type { FleetStatus } from './types';

const at = '2026-03-09T12:00:00Z';
const other = (id: string, name: string) => ({ id, name, version: '1', firstSeenAt: at, lastSeenAt: at, events: 1 });
const fleet = (...installations: FleetStatus['installations']): FleetStatus =>
  ({ installation: { id: 'aaaaaaaa', name: 'desk', version: '1' }, receiving: true, installations });

describe('installationOptions', () => {
  it('offers no choice when nobody sends data here', () => {
    expect(installationOptions(null)).toEqual([]);
    expect(installationOptions(fleet())).toEqual([]);
  });

  it('puts this installation first and tells apart those with the same name', () => {
    expect(installationOptions(fleet(other('bbbbbbbb', 'Desk'), other('cccccccc', 'notebook'))).map((o) => o.name))
      .toEqual(['desk (aaaaaa)', 'Desk (bbbbbb)', 'notebook']);
  });
});
