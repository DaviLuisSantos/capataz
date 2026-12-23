import { describe, expect, it } from 'vitest';
import { pickerRows, selectedRow } from './pickerRows';

describe('pickerRows', () => {
  it('puts the action on a folder without git last and never selects it by default', () => {
    const adopt = { adopt: true };
    const rows = pickerRows<{ adopt?: boolean }>([{}], {}, adopt);
    expect(rows.indexOf(adopt)).toBe(2);
    expect(selectedRow(rows, null)).toBe(0);
    expect(selectedRow([adopt], null)).toBe(-1);
    expect(selectedRow([adopt], 0)).toBe(0);
  });
});
