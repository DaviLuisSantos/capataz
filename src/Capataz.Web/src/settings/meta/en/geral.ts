// English layer over ../geral.ts, keyed by the same option paths.
export const EN: Record<string, { label?: string; description?: string; group?: string }> = {
  'Profile': {
    group: 'Profile & concurrency',
    label: 'Execution profile',
    description: 'Sets whether the system uses several providers or focuses on a single one (auto detects how many workers are active).',
  },
  'Port': {
    group: 'Profile & concurrency',
    label: 'Local server port',
    description: 'Loopback port where the web interface and the API listen.',
  },
  'DirectAnswer': {
    group: 'Workflow & Git',
    label: 'Allow direct answers',
    description: 'Allows simple questions to be answered directly without opening a full pipeline.',
  },
  'GitSync': {
    group: 'Workflow & Git',
    label: 'Run simple pull/push on the server',
    description: 'Requests that only ask for a git pull or push are run directly on the current branch.',
  },
  'AutoResumeInterrupted': {
    group: 'Workflow & Git',
    label: 'Resume interrupted jobs on restart',
    description: 'Automatically resumes jobs that were in progress when the server was closed.',
  },
};
