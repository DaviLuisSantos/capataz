// The installations whose usage data this server has, for the filter of the statistics screen.
import type { FleetStatus } from './types';

/** Value of the filter for every installation together; the server knows it by the same word. */
export const ALL_INSTALLATIONS = 'all';

export interface InstallationOption { id: string; name: string }

/**
 * This installation first, then the others by name. Empty when nobody sends data here: there is nothing to choose.
 * Two with the same name (two servers of one machine) get the start of their ids.
 */
export function installationOptions(fleet: FleetStatus | null): InstallationOption[] {
  if (!fleet || fleet.installations.length === 0) return [];
  const all = [fleet.installation, ...fleet.installations];
  const repeated = (name: string) => all.filter((i) => i.name.toLowerCase() === name.toLowerCase()).length > 1;
  return all.map(({ id, name }) => ({ id, name: repeated(name) ? `${name} (${id.slice(0, 6)})` : name }));
}
