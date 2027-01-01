// English layer over ../memoria.ts, keyed by the same option paths.
export const EN: Record<string, { label?: string; description?: string; group?: string }> = {
  'Memory.Enabled': {
    group: 'Repository memory',
    label: 'Remember lessons from each repository',
    description: "Saves what was learned from a repository's jobs and uses those lessons in the next ones.",
  },
  'Memory.Providers': {
    group: 'Repository memory',
    label: 'Who writes the lessons',
    description: 'Providers tried in order to write the lessons after a job; if none answers, a fixed text template is used.',
  },
  'Memory.MaxItems': {
    group: 'Repository memory',
    label: 'Maximum lessons in the prompt',
    description: "How many lessons, at most, are included in a job's prompt.",
  },
  'Memory.TtlDays': {
    group: 'Repository memory',
    label: 'Lesson lifetime',
    description: 'After how many days a saved lesson expires.',
  },
  'Memory.MaxChars': {
    group: 'Repository memory',
    label: 'Maximum size of the lessons in the prompt',
    description: "How many characters, at most, the lessons take in a job's prompt.",
  },
  'Memory.HoldoutPercent': {
    group: 'Repository memory',
    label: 'Jobs without memory, for comparison (%)',
    description: 'Percentage of jobs that get no lessons, to measure what the memory is worth. With 0, all of them get lessons.',
  },
  'Memory.LocalOnlyRepos': {
    group: 'Repository memory',
    label: 'Repositories limited to the local model',
    description: 'Repositories whose lessons may only be written by Ollama, sending nothing to outside providers.',
  },
  'Memory.UseOllama': {
    group: 'Repository memory',
    label: 'Write lessons with Ollama (legacy)',
    description: 'Old option that uses the local Ollama model to write the lessons; prefer the provider list.',
  },
  'Memory.UseOpenRouter': {
    group: 'Repository memory',
    label: 'Write lessons with OpenRouter (legacy)',
    description: 'Old option that uses an OpenRouter model to write the lessons; prefer the provider list.',
  },
  'Privacy.Default': {
    group: 'Code privacy',
    label: 'Where the code may go',
    description: 'Applies to the repositories not listed below. With no provider allowed, the job stops and explains.',
  },
  'Privacy.LocalOnlyRepos': {
    group: 'Code privacy',
    label: 'Repositories that never leave this machine',
    description: 'Path, a folder that contains them, or folder name. Only local models receive the content.',
  },
  'Privacy.NoTrainingRepos': {
    group: 'Code privacy',
    label: 'Repositories only for providers that do not train',
    description: 'Path, a folder that contains them, or folder name. A provider whose policy is unknown does not receive the content.',
  },
  'Privacy.NoTrainingProviders': {
    group: 'Code privacy',
    label: 'Providers you state do not train',
    description: 'Provider name, or provider/model. Use it when your account has training turned off.',
  },
  'Privacy.LocalProviders': {
    group: 'Code privacy',
    label: 'Providers you state are local',
    description: 'Name of the provider, or provider/model, that runs only on this machine, such as an ACP agent over a local model.',
  },
  'Workspaces.AutoTitleEnabled': {
    group: 'Projects',
    label: 'Title jobs automatically',
    description: 'Generates a title for each new job that does not come from another job.',
  },
  'Workspaces.InstructionsRefreshEveryJobs': {
    group: 'Projects',
    label: 'Refresh instructions every',
    description: 'After how many completed jobs in the project Capataz tries to refresh its instructions.',
  },
  'Workspaces.InstructionsRefreshMinHours': {
    group: 'Projects',
    label: 'Minimum interval between refreshes',
    description: "Minimum time between two attempts to refresh a project's instructions.",
  },
  'Workspaces.MaxInstructionsChars': {
    group: 'Projects',
    label: 'Maximum instructions size',
    description: 'Maximum number of characters in the instructions generated for a project.',
  },
  'Workspaces.MaxUploadedFileBytes': {
    group: 'Projects',
    label: 'Maximum size per uploaded file',
    description: 'Largest size accepted for a single file uploaded to a project.',
  },
  'Workspaces.MaxWorkspaceFilesBytes': {
    group: 'Projects',
    label: 'Total file space per project',
    description: 'Maximum combined size of all files uploaded to a project.',
  },
  'Workspaces.MaxUploadedBinaryBytes': {
    group: 'Projects',
    label: 'Maximum size per uploaded binary file',
    description: 'Largest size accepted for a single binary file uploaded to a project.',
  },
  'Workspaces.MaxWorkspaceBinaryBytes': {
    group: 'Projects',
    label: 'Total binary file space per project',
    description: 'Maximum combined size of all binary files uploaded to a project.',
  },
  'Sessions.Board': {
    group: 'Other sessions of the project',
    label: 'Show agents what the other sessions are doing',
    description: 'Puts in the prompt a short list of the jobs changing the same repository and of the ones that finished recently. No model is called.',
  },
  'Sessions.RecentHours': {
    group: 'Other sessions of the project',
    label: 'Hours a finished job stays in the list',
    description: 'After that time a finished job leaves the list. With 0, only the running ones appear.',
  },
  'Sessions.MaxChars': {
    group: 'Other sessions of the project',
    label: 'Maximum size of the list in the prompt',
    description: 'Most characters the list takes. Above it, the oldest finished jobs leave first.',
  },
};
