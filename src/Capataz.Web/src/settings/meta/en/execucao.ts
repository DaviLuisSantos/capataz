// English layer over ../execucao.ts, keyed by the same option paths.
const PROFILE = 'Profile & concurrency';
const FLOW = 'Workflow & Git';
const SAFETY = 'Verification & code safety';

export const EN: Record<string, { label?: string; description?: string; group?: string }> = {
  'MaxConcurrency': { group: PROFILE, label: 'Simultaneous workers (cap)', description: 'Maximum number of subtasks and workers running at the same time.' },
  'AutoConcurrency': { group: PROFILE, label: 'Adjust concurrency to free RAM', description: "Automatically limits parallelism according to the machine's available memory." },
  'MaxConcurrentVerifications': { group: PROFILE, label: 'Simultaneous verifications', description: 'Builds/tests running at the same time (0 = no limit).' },
  'ConcurrencyRecheckSeconds': { group: PROFILE, label: 'RAM recalculation interval', description: 'How often to recalculate the concurrency limit (0 = only at startup).' },
  'ConcurrencyReserveMb': { group: PROFILE, label: 'RAM reserved for the system', description: 'Free memory kept for the operating system when computing concurrency.' },
  'ConcurrencyPerWorkerMb': { group: PROFILE, label: 'Estimated RAM per worker', description: 'Memory assumed for each parallel worker when computing the automatic cap.' },
  'ReuseQuestionWorktree': { group: FLOW, label: 'Reuse worktree for questions', description: 'Keeps a dedicated worktree per repository for read-only questions.' },
  'SubtaskTimeoutSeconds': { group: FLOW, label: 'Default subtask timeout', description: 'Hard time limit for one worker run.' },
  'InterruptGraceSeconds': { group: FLOW, label: 'Grace period when interrupting a process', description: 'Seconds to wait for a worker to exit after an interrupt before forcing a kill (0 = immediate).' },
  'ContextMaxChars': { group: FLOW, label: 'History limit in follow-ups', description: 'Maximum size, in characters, of the previous conversation sent to workers.' },
  'Mergiraf': { group: FLOW, label: 'Merge conflict resolution', description: 'Program that resolves merge conflicts: "auto" looks for mergiraf on PATH, a path uses that executable, empty turns it off.' },
  'TestGuard': { group: SAFETY, label: 'Protect existing tests', description: 'Restores existing tests tampered with by workers and flags skipped or removed assertions.' },
  'VerifyEachWave': { group: SAFETY, label: 'Verify the build at each plan wave', description: 'Merges and compiles at the end of each wave before starting the next one.' },
  'FastGate': { group: SAFETY, label: 'Run a quick gate before the full suite', description: 'Runs a quick compile/check before running all the tests.' },
  'ValidateCommands': { group: SAFETY, label: 'Validate build and test before the plan', description: 'Checks that the test/build executable exists before spending tokens on planning.' },
  'WarmPool': { group: SAFETY, label: 'Warm pool of verification worktrees', description: 'Keeps worktrees ready to be reused between verifications.' },
  'PrewarmOnPlan': { group: SAFETY, label: 'Prewarm verification during planning', description: 'Prepares the verification worktree in parallel while the Lead is still planning.' },
  'DotnetSharedRestore': { group: SAFETY, label: '.NET: share restore between verifications', description: 'Runs dotnet restore once and passes --no-restore to the following verifications.' },
  'DotnetSlotArtifacts': { group: SAFETY, label: '.NET: isolate build outputs per worktree', description: 'Each worktree in the warm pool compiles into its own output folder.' },
  'ProtectedFiles.Ci': { group: SAFETY, label: 'Protect CI/CD files', description: 'Blocks changes to workflows (.github/workflows, .gitlab-ci, etc.) unless the request mentions CI.' },
  'ProtectedFiles.Lockfiles': { group: SAFETY, label: 'Protect lockfiles without a manifest change', description: 'Flags changes to package-lock.json, pnpm-lock.yaml, Cargo.lock etc. without a manifest change.' },
  'VerifyOnlyAtEnd': { group: SAFETY, label: 'Verify only at the final integration', description: 'Skips build/verify for each subtask and wave; runs a single verification at the final integration.' },
  'FocusedIntegration': { group: SAFETY, label: 'Integration focused on the diff', description: 'At the final integration, runs only the tests affected by the changes (BaseCommit..commit).' },
  'FocusedIntegrationFallbackToFull': { group: SAFETY, label: 'Fall back to the full suite if no test matches', description: 'If the focused integration finds no tests for the diff: false = accepts a clean build; true = runs all tests.' },
};
