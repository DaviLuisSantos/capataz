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
  'PlainFolders.Enabled': {
    group: 'Folders without git',
    label: 'Accept folders without git',
    description: 'Allows jobs on a folder that is not a git repository; its history is kept in the data directory.',
  },
  'PlainFolders.MaxFiles': {
    group: 'Folders without git',
    label: 'Most files in a folder',
    description: 'A folder with more files than this is not adopted.',
  },
  'PlainFolders.MaxTrackedFileMb': {
    group: 'Folders without git',
    label: 'Largest file in the history',
    description: 'Files above this size are left out of the folder\'s history.',
  },
  'PlainFolders.MaxCopiedFileMb': {
    group: 'Folders without git',
    label: 'Largest file copied for the worker',
    description: 'Of the files left out of the history, the worker gets a copy up to this size. Above it, it gets a link to the original file.',
  },
};
