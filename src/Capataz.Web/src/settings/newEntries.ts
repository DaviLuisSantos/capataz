/** Initial values of the entries the MCP and ACP editors create. */
export function newMcpServer(): Record<string, unknown> {
  return { Type: 'http', Url: 'https://' };
}

export function newAcpWorker(name: string): Record<string, unknown> {
  return { Enabled: true, Executable: name, Arguments: [], Pooled: false, CostRank: 20 };
}
