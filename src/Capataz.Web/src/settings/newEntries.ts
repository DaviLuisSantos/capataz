/** Initial values of the entries the MCP and ACP editors create. */
export function newMcpServer(): Record<string, unknown> {
  return { Type: 'http', Url: 'https://' };
}

export function newAcpWorker(name: string): Record<string, unknown> {
  return { Enabled: true, Executable: name, Arguments: [], Pooled: false, CostRank: 20 };
}

export function newUsageMeter(): Record<string, unknown> {
  return { Enabled: true, Source: 'http', Url: 'https://' };
}

/** Key of a new usage meter: only `[a-z0-9-]`. Null when nothing is left after cleaning or the key is taken. */
export function newUsageMeterName(raw: string, taken: string[]): string | null {
  const clean = raw.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase()
    .replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
  if (!clean || taken.some((n) => n.toLowerCase() === clean)) return null;
  return clean;
}
