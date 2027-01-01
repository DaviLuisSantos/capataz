# Result metrics

What each number about the result of a job means, where it comes from and whether it may be used as a limit. Shown by
`capataz stats` and `GET /stats`.

**No metric here is a criterion yet.** A limit on a number that does not tell a good delivery from a bad one leads to wrong
choices of route and model. Until it is shown to tell them apart, a number only informs.

| Metric | Definition | Source | Reliability | Decision |
| --- | --- | --- | --- | --- |
| Right the first time (`delivery.firstTry`) | Delivered whole, with no repair, retry, subtask split after a failure or resume after a failure, and not the escalation of another job | Job events | Depends on the checks: without a test command, little can fail | Informative |
| With help (`delivery.helped`) | The caller corrected a running worker, asked for a retry, edited the plan, answered a question or resumed a job that had failed | Job events | The caller may be an AI client; the log does not tell it from a person. A new message that fixes the delivery is not counted | Informative |
| Rework (`delivery.repairs`) | Repair attempts, those in the same worktree included | `repair.started`, `task.warm_repair` | Exact count; one attempt may be a typo or a whole rewrite | Informative |
| Time to the result (`delivery.medianMinutes`) | Median from the request to the end | `job.created` and the last end | Includes waits for quota and for the caller | Informative |
| Cost per task | Spend of the jobs by what became of them (`byOutcome`) | Calls recorded with usage | Estimate; calls without usage count as zero (`callsWithoutUsage`) | Informative; not yet compared with the reviews |
| Tokens | Input, output and cache by role and worker | The same calls | As reported by each provider | Informative |
| Failures | Jobs that failed or delivered only part (`approvalRate`) | `job.failed`, `job.completed` | Counts a job the server interrupted as a failure | Informative |
| Timeouts | Runs cut by their time limit | `worker.finished` (`timedOut`) | In the events, without a number of its own in `/stats` | Not shown |
| Defects introduced | Approved jobs a person found wrong (`reviews.falseGreenRate`) | `capataz review` | The only one that looks at the result itself; covers only what was reviewed | The reference for the others |
| Saving against doing it by hand | Time and cost a person would have taken | None | Cannot be known from the events | Out |

`delivery` covers the change jobs that **ended** in the period. Questions, chats, git syncs, plans not executed, paired
experiments and cancelled jobs are out, and so are a job created more than 30 days before the period and one the server
interrupted and nobody resumed. It is only of the installation itself: what others send to a central one leaves out some of
the events it needs, such as the corrections and the reason of a failure. A job the server resumed by itself after a restart counts as if it had never stopped.

## Does a metric tell good from bad?

`capataz review <id> <verdict>` records what a person thought of an approved job. Once the period has a job reviewed as
correct and another as wrong or partial, `delivery.checks` (and `capataz stats`) puts each number side by side for the two
groups, with how many jobs each one has.

- A number that is about the same in both says nothing of quality: it stays informative or goes.
- One that differs clearly, with dozens of reviewed jobs in each group, may become a criterion. Record the decision, the
  period and the sizes in the table above.
- Only approved jobs can be reviewed, so the comparison is among deliveries that passed the checks.

On 31/12/2026 there was no reviewed job to compare, so no decision could be taken from data.
