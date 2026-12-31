// English layer over ../reparo.ts, keyed by the same option paths.
const TRIES = 'Repair attempts';
const MODELS = 'Repair models';
const COST = 'Cost-based decision';
const FIX = 'Fixing and verification';
const DEPS = 'Dependencies';
const STUCK = 'Stuck workers';
const IDLE = 'Runs without progress';
const PAUSE = 'Pausing failing workers';

export const EN: Record<string, { label?: string; description?: string; group?: string }> = {
  'Repair.Rung1Attempts': { group: TRIES, label: 'Cheap repair attempts', description: 'How many times to try fixing a failure in the first stage, the cheapest one.' },
  'Repair.Rung2Attempts': { group: TRIES, label: 'Reinforced repair attempts', description: 'How many times to try in the second stage, with a stronger model, after the first one fails.' },
  'Repair.MaxClaudeCalls': { group: TRIES, label: 'Maximum Claude calls in repair', description: 'Limits how many times Claude can be called to repair a failure.' },
  'Repair.CrossModelRung1': { group: TRIES, label: 'Repair with another model family', description: 'The first repair attempt goes to a worker from a different model family than the one that failed. After "no changes" or a loop, with no other family, it goes to another worker of the same one.' },
  'Repair.RaceAfterRung2': { group: TRIES, label: 'Race if the reinforced repair fails', description: 'If the attempts run out, two workers from different families try in parallel and the work that passes verification is kept.' },
  'Repair.ShrinkOnFailure': { group: TRIES, label: 'Split the subtask that failed', description: 'If a large subtask fails for good (out of time or steps, or three files or more), a lead splits it into two or three smaller ones.' },

  'Repair.Rung1Worker': { group: MODELS, label: 'Fixed worker for cheap repair', description: 'Pins which worker does the first repair stage.' },
  'Repair.CleanCrossFamilyReset': { group: MODELS, label: 'Start over when switching family', description: 'When the next attempt is from another model family, the branch goes back to its starting point before it, unless a check found that the last attempt improved the delivery.' },
  'Repair.ClaudeRung1Model': { group: MODELS, label: 'Claude model in cheap repair', description: 'Model used when Claude does the first repair stage.' },
  'Repair.ClaudeRung1Effort': { group: MODELS, label: 'Claude effort in cheap repair', description: 'Reasoning level asked of Claude in the first repair stage.' },
  'Repair.ClaudeRung2Model': { group: MODELS, label: 'Claude model in reinforced repair', description: 'Model used when Claude does the second repair stage.' },
  'Repair.ClaudeRung2Effort': { group: MODELS, label: 'Claude effort in reinforced repair', description: 'Reasoning level asked of Claude in the second repair stage.' },

  'Repair.ByCostPerSuccess': { group: COST, label: 'Choose the repair from history', description: 'Leaves out the worker that usually fails on that type of error and picks the one with the lowest cost per working repair.' },
  'Repair.HistoryDays': { group: COST, label: 'Repair history window', description: 'How many days of repairs are counted; older ones are forgotten.' },
  'Repair.MinRunsToJudge': { group: COST, label: 'Minimum repairs to judge a worker', description: 'How many repairs by a worker are needed before it can be left out.' },
  'Repair.HalfLifeDays': { group: COST, label: 'History half-life', description: 'After how many days the weight of an old repair in the history drops by half.' },
  'Repair.RetestAfterDays': { group: COST, label: 'Give a new chance after', description: 'After this period, a worker left out for failing is tried again.' },
  'Repair.HandCostUsd': { group: COST, label: 'Cost of solving it by hand (US$)', description: 'An attempt whose expected cost per successful repair exceeds this value is not made; 0 turns the limit off.' },
  'Repair.DelayCostUsd': { group: COST, label: 'Cost of waiting per failure (US$)', description: 'Value of the time lost when the cheap repair fails; it weighs on the decision to go straight to the reinforced repair.' },

  'Repair.DeterministicFix': { group: FIX, label: 'Try an automatic fix before the model', description: "Before calling a model, runs the repository's fix command and keeps the result only if verification passes." },
  'Repair.AutoDetectFix': { group: FIX, label: 'Format .NET projects automatically', description: 'Without a fix command of its own, a .NET repository gets dotnet format on the changed C# files.' },
  'Repair.FailFastRepair': { group: FIX, label: 'Fast repair of test failures', description: 'When repairing an integration failure, first runs only the tests that failed; runs the full suite only if they pass.' },
  'Repair.JobVerifyTimeoutSeconds': { group: FIX, label: 'Job verification time limit', description: 'Maximum time the job verification can take.' },
  'Repair.FixTimeoutSeconds': { group: FIX, label: 'Automatic fix time limit', description: 'Maximum time the automatic fix command can take.' },
  'Repair.OutputTailLines': { group: FIX, label: 'Last lines of the failing output', description: 'How many lines from the end of the output of a failed verification are kept and used in the repair.' },

  'DependencySync.Enabled': { group: DEPS, label: 'Update lockfiles automatically', description: 'When a dependency manifest changes, runs the command that updates the lockfile before verification.' },
  'DependencySync.TimeoutSeconds': { group: DEPS, label: 'Lockfile update time limit', description: 'Maximum time the lockfile update command can take.' },
  'DependencySync.Rules': { group: DEPS, label: 'Lockfile update rules', description: 'Sets the manifest, lockfile and command of each rule; your own rules replace the default ones.' },

  'StuckDetection.Enabled': { group: STUCK, label: 'Detect stuck workers', description: 'Identifies a worker that keeps repeating the same actions or outputs without moving forward.' },
  'StuckDetection.RepeatToolThreshold': { group: STUCK, label: 'Repeats of the same tool', description: 'How many times in a row the same tool can repeat before the worker is considered stuck.' },
  'StuckDetection.RepeatOutputThreshold': { group: STUCK, label: 'Repeats of the same output', description: 'How many identical outputs in a row make the worker be considered stuck.' },
  'StuckDetection.MaxIdleSeconds': { group: STUCK, label: 'Maximum time without output', description: 'Time without any output, outside a running tool, until the worker is stopped and another one goes on from what it left; 0 turns it off.' },
  'StuckDetection.PingPongWindow': { group: STUCK, label: 'Window to detect back and forth', description: 'How many recent actions are looked at to detect a worker alternating between the same actions; 0 turns it off.' },

  'Trajectory.EarlyEscalate': { group: IDLE, label: 'Interrupt runs without progress', description: 'Cancels the run that is not advancing and passes the task on; when off, the rule only records what it would do.' },
  'Trajectory.MaxCallsWithoutFileChange': { group: IDLE, label: 'Actions without changing files', description: 'How many tool calls without changing any file count as lack of progress; 0 turns it off.' },
  'Trajectory.MaxRepeatedCall': { group: IDLE, label: 'Repeats of the same call', description: 'How many times the same call, other than edits, can be made in one run; 0 turns it off.' },
  'Trajectory.MaxRepeatedError': { group: IDLE, label: 'Repeats of the same error', description: 'How many times the same tool error can appear in one run; 0 turns it off.' },
  'Trajectory.NudgeCallsWithoutFileChange': { group: IDLE, label: 'First notice to the worker', description: 'After how many calls without changing any file the worker is told, in its session, to edit; 0 turns it off.' },
  'Trajectory.SecondNudgeCallsWithoutFileChange': { group: IDLE, label: 'Second notice to the worker', description: 'After how many calls without changing any file the firmer notice comes; 0 turns it off.' },
  'Trajectory.MaxEditThrashPerFile': { group: IDLE, label: 'Edits of one file with the same error', description: 'How many edits of a file, with the same error back after each one, make the worker be told to change approach; 0 turns it off.' },
  'Trajectory.MaxNoChangeNudges': { group: IDLE, label: 'Returns to a worker that changed nothing', description: 'How many times a worker that ended without changing files or saying why goes back to the same session before the task fails; 0 turns it off.' },

  'CircuitBreaker.Enabled': { group: PAUSE, label: 'Pause failing workers', description: 'Takes a repeatedly failing worker or provider out of use for a while.' },
  'CircuitBreaker.FailureThreshold': { group: PAUSE, label: 'Consecutive failures to pause', description: 'How many failures in a row make the worker be paused.' },
  'CircuitBreaker.CooldownSeconds': { group: PAUSE, label: 'Initial pause', description: 'Length of the first pause; the following ones grow exponentially.' },
  'CircuitBreaker.FatalCooldownSeconds': { group: PAUSE, label: 'Maximum and fatal failure pause', description: 'Cap on the growing pause and length of the pause after a fatal failure.' },
  'CircuitBreaker.WindowSeconds': { group: PAUSE, label: 'Failure rate window', description: "Recent period considered to compute a worker's failure rate." },
  'CircuitBreaker.MinimumRequests': { group: PAUSE, label: 'Minimum runs to measure the rate', description: 'How many runs in the window are needed before the failure rate can pause the worker.' },
  'CircuitBreaker.FailureRateThreshold': { group: PAUSE, label: 'Failure rate to pause', description: 'Fraction of failed runs in the window from which the worker is paused.' },
  'CircuitBreaker.HalfOpenSuccessesToClose': { group: PAUSE, label: 'Successes to return to normal', description: 'How many successful test runs, after the pause, bring the worker back to normal use.' },
  'CircuitBreaker.RateLimitDefaultSeconds': { group: PAUSE, label: 'Rate limit pause', description: 'Default length of the pause when the provider answers that there are too many requests.' },
  'CircuitBreaker.OutOfCreditCooldownSeconds': { group: PAUSE, label: 'Pause for an account without credit', description: 'How long a worker without credit stays out; it doubles while the account remains empty, up to four times.' },
  'CircuitBreaker.QuotaExhaustedMaxSeconds': { group: PAUSE, label: 'Maximum pause for exhausted quota', description: 'Cap on the block of a worker whose quota window has run out.' },
  'CircuitBreaker.QuotaKnownResetMaxSeconds': { group: PAUSE, label: 'Maximum pause with a reported reset', description: 'Cap on the quota block when the provider reports the date it resets.' },
  'Repair.WarmAttempts': { group: TRIES, label: 'Repair rounds in the same worktree', description: 'How many times the worker fixes a compile error in the still open worktree, before the repair rungs; 0 = none.' },
  'Repair.WarmCompileCheck': { group: FIX, label: 'Compile for the immediate repair', description: 'Compiles the subtask in its own worktree to decide whether the worker gets another round.' },
  'Repair.WorkerCompileTool': { group: FIX, label: 'Worker can compile while it edits', description: 'Gives the code worker a tool that compiles what it changed, without running tests. For Claude and the ACP workers.' },
};
