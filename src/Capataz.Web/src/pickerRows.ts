// Row order and selection of the folder picker.

/** The rows of a browsed folder. The action on a folder without git goes last: it never moves the other rows. */
export function pickerRows<T>(folders: T[], up: T | null, adopt: T | null): T[] {
  return [...folders, ...(up ? [up] : []), ...(adopt ? [adopt] : [])];
}

/**
 * The selected row, or -1 for none. `index` is null until the arrows or the pointer choose: the default is the first
 * row, except the action on a folder without git, which is never selected on its own.
 */
export function selectedRow(rows: { adopt?: boolean }[], index: number | null): number {
  if (index != null) return Math.min(index, rows.length - 1);
  return rows.length && !rows[0].adopt ? 0 : -1;
}
