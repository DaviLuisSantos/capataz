// English layer over ../sistema.ts, keyed by the same option paths.
export const EN: Record<string, { label?: string; description?: string; group?: string }> = {
  'Update.Repository': {
    group: 'Capataz updates',
    label: 'Source code folder',
    description: 'Copy of the repository used to publish a new version; empty uses the last destination or the source repository.',
  },
  'Update.InstallDirectory': {
    group: 'Capataz updates',
    label: 'Installation folder',
    description: "Folder where the new version is installed; empty uses the user's default folder.",
  },
  'Update.Channel': {
    group: 'Capataz updates',
    label: 'Release channel',
    description: 'stable follows only stable versions; beta also follows pre-releases.',
  },
  'Update.Check': {
    group: 'Capataz updates',
    label: 'Notify about new versions',
    description: 'The server looks for a newer version every 12 hours and notifies you; it never updates on its own.',
  },
  'Golden.AlertDropPoints': {
    group: 'Testing and debugging',
    label: 'Quality drop alert',
    description: 'Drop in the pass rate of the reference tasks, in percentage points, from which the report raises an alert.',
  },
  'EnableFakeWorker': {
    group: 'Testing and debugging',
    label: 'Enable fake worker',
    description: 'Registers a simulated worker, inside the server itself, for local experiments.',
  },
};
