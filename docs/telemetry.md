# Telemetry

Moved from the README.

## Telemetry

Usage and cost come from the event log. The period defaults to the current month (UTC), and costs are estimates.

| Command | Endpoint | What it shows |
|---|---|---|
| `capataz stats [--from D] [--to D]` | `GET /stats?from=&to=` | Requests and approval; totals by role, worker and day; lead and routes; how the changes were delivered ([metrics.md](metrics.md)); what splitting jobs gave (see "Split jobs") |
| `capataz stats --installation <name\|all>` | `GET /stats?installation=` | The same for another installation, or for all together (see "Several installations") |
| `capataz stats --advisor [--from D] [--to D]` | `GET /stats/advisor?from=&to=` | Advisor agreement (see "Rule advisor") |
| `capataz stats --trajectory [--from D] [--to D]` | `GET /stats/trajectory?from=&to=` | Trajectory rule in shadow mode over the history (all of it by default) |
| `capataz stats --quota-weights [--window 5h\|7d]` | `GET /stats/quota-weights?window=` | Token weights of the Claude quota by NNLS (see "Quota weights by token kind") |
| `capataz golden init\|run\|report` | `POST /golden/init`, `GET /golden`, `GET /golden/report` | Golden set (see "Golden set") |
| `capataz golden eval [--run <name>]` | `GET /golden/eval?run=` | Grades the trajectory of a golden run (default: the last) against the one before; exits with 1 when it regressed |
| `capataz review <id> <verdict> [--note T]` | `POST /jobs/{id}/review` | Records a person's check of an approved job (`job.reviewed`) |
| `capataz budget` | `GET /budget` | Money for the month, subscription equivalent and Claude calls for the day and the week, with the limits |
| (Web UI sidebar) | `GET /usage` | Subscription quotas |

`D` is a `yyyy-MM-dd` date. A cancelled repair attempt also counts in the totals: it writes `repair.finished`
with `succeeded: false`, `reason: "cancelled"` and the partial tokens and cost known so far.

**Statistics screen.** The **Estatísticas** link (the UI label is in Portuguese) in the Web UI sidebar (or
`#/estatisticas`) opens the view for the chosen month (UTC): requests and approval, money and subscription equivalent,
calls and tokens, tables by role, worker and day, cache and calls without usage data, lead, routes and advisor. The
budget and quotas block always shows the current state, whatever the month.

**Several installations.** With Capataz on more than one machine, one of them (the central installation) can gather the
usage data of the others. Off by default. Each one keeps working alone: with the central one off, what is pending goes
when it is back.

1. On the central one, set `Capataz:Fleet:Receive` to `true` and `Capataz:Remote:Listen` (see "Remote access" in
   [api.md](api.md)), restart the server and run `capataz remote fleet-token`.
2. On each of the others, set `Capataz:Fleet:Hub` to the address of the central one (`http://10.147.17.5:5317`) and
   `Capataz:Fleet:Token` to that token, and restart. `Capataz:Fleet:Name` is the name it shows (default: the name of the
   computer). The whole history goes the first time, then what is new every `Capataz:Fleet:IntervalSeconds` (60).

The traffic is plain HTTP: use a private network (a VPN such as ZeroTier or Tailscale) or HTTPS. The Statistics screen of
the central one gets a filter (all the installations by default), and a table with the last contact of each; on the
others it says where the data goes and whether the last sending worked. `capataz stats` and `GET /stats` show only the
installation of the server unless `installation` is given: `all`, a name or an id (`GET /fleet` lists them).

- An installation is a data directory, identified by `<data>/installation.json`. Two servers of one machine are two
  installations. When copying a data directory to another machine, delete that file in the copy.
- What is sent is in [privacy.md](privacy.md). The central one keeps it in `<data>/fleet.db`, apart from its own log:
  deleting that file (server stopped) forgets the others, and they send everything again.
- Of the split jobs of the others, `changed` and `outOfScope` are zero, since file names are not sent. What is money and
  what is subscription follows the settings of the central one.
- Budget limits, free quotas, the advisor and what the router learns stay per installation.

**Cache and calls without usage.** Each `/stats` total carries `cachedInputTokens` (input read from the cache),
`cacheWriteInputTokens` (input written to the cache; Claude events also keep the split in `tokens.cacheWrite5mInputTokens`
and `tokens.cacheWrite1hInputTokens` when the CLI reports it) and `callsWithoutUsage` (calls that did not record tokens: they
count in `calls` but add zero tokens, so the totals may be underestimated). In `capataz stats` they appear as
`cache read X, write Y` and, when there are any, `N without usage data`.

**Codex cost** (`Capataz:CodexPrice`). The `codex` worker uses a subscription; Capataz estimates the cost of each run
that reports tokens and adds it to the subscription equivalent, not to money. The default, in USD per million tokens,
is `CachedInputPerMillion` 0.10, `InputPerMillion` 2 and `OutputPerMillion` 10, with no peak multiplier: the standard
API price of GPT-6.2 Sol, checked on the OpenAI pricing page on 2026-12-10 (cache writes, fast mode and long-context
rates are not modelled). Change it if Codex runs another model for you. The same price estimates the Codex lead and the
Codex critic.

**False green.** Nothing in Capataz can tell that an approved job was wrong, so a person checks a sample by hand and
records the verdict with `capataz review <id> correct|wrong|partial` (`POST /jobs/{id}/review` with
`{"verdict": "...", "note": "..."}`). Only a job that completed with its subtasks run can be reviewed (not a plan or a
question: 409). The latest review of a job replaces the earlier ones, `GET /jobs/{id}` shows it as `humanReview`, and
`/stats` gains `reviews` (`reviewed`, `correct`, `wrong`, `partial`, `falseGreenRate` = wrong / reviewed) for the
reviews made in the period; `capataz stats` prints it as `reviewed by hand`. Choosing the sample is up to you.

**Split jobs.** `/stats` has `swarm` when a job of the period with more than one subtask completed or failed (races and
questions apart). It comes from the events alone, so older jobs count too:

| Field | Meaning |
|---|---|
| `jobs`, `subtasks` | How many jobs, and the subtasks of their plans |
| `ceiling` | Median of the work of the job (worker and repair time of all its subtasks) divided by its longest chain of dependencies: the speedup it could reach |
| `speedup` | Median of the same work divided by the time from the first worker to the last, waits included. Resumed jobs are left out: the pause would count |
| `ready`, `lost` | Subtasks that succeeded, and those of them in a job that failed |
| `failedAtJoin` | Jobs that failed with every subtask succeeded |
| `changed`, `outOfScope` | Files changed by the subtasks that declared theirs, and those they had not declared |
| `amended`, `amendedDelivered` | Subtasks added to the plan while the jobs ran, and those of them that succeeded in a job that completed |
| `accepted`, `costPerAccepted` | Jobs that delivered the whole plan and were neither discarded nor reviewed as wrong, and the cost of all the split jobs by accepted one |

A job is the baseline of another only when both have the same kind of work: compare periods, not single jobs.

**Spend by outcome.** `/stats` has `byOutcome`, the spend of the period by what became of each job up to now (the merge
may come after the period). `capataz stats` and the Statistics screen show it too.

| `outcome` | The job |
|---|---|
| `used` | was merged |
| `answered` | completed and had nothing to merge: a question, a chat, a plan only or a git sync |
| `pending` | is still running, or completed and was neither merged nor discarded |
| `discarded` | was discarded |
| `failed` | failed or was cancelled |
| `experiment` | is an arm of a paired set |
| `none` | no job: spend outside of one |

A job that was neither merged nor discarded takes the outcome of the job that continued it; a question asked about a
change does not decide the outcome of the change. A merge made by hand, outside Capataz, writes no event, so the job
stays `pending`.

**Spend by activity.** In `/stats`, `byActivity` counts each call in the selected period once. The activity totals
sum to `total`. The report uses the full job history, including jobs created before the period and plans approved
later. The first matching rule applies.

| `activity` | Calls |
|---|---|
| `unclassified` | The call has a job ID but the log has no creation event for that job. |
| `conversation` | All calls in a chat, even when the job is also marked as a question. |
| `question` | All calls in a question job. |
| `planning` | Lead calls, including the entry router and amendments, and all calls in a plan-only job whose plan was never approved. |
| `code` | All remaining calls, including standalone worker tasks, repairs, escalations, advisor calls and reviews. |

`jobs` counts distinct job IDs per activity. A job can contribute to both planning and code. A standalone task
adds no job. `averageLatencyMs` divides the activity's total duration in milliseconds by its call count.
`byModel` groups the same totals by recorded model, most calls first, with `unknown` for missing models.
When there are no calls, `byActivity` is null.

**OpenTelemetry traces (off by default).** Capataz emits spans for each job, each subtask run and each repair attempt
from the "Capataz" `ActivitySource`, built on the same data the events already carry. Nothing is exported, and no
exporter is registered, until you set an OTLP endpoint, for example a local Jaeger or Tempo:

```json
{
  "Capataz": {
    "Telemetry": {
      "Otlp": {
        "Endpoint": "http://localhost:4317",
        "Protocol": "grpc",
        "Headers": "x-api-key=...",
        "ServiceName": "capataz"
      }
    }
  }
}
```

Keys (all under `Capataz:Telemetry:Otlp`, so the environment variable form is `Capataz__Telemetry__Otlp__Endpoint`):
`Endpoint` (empty = off), `Protocol` (`grpc`, the default, or `http` for http/protobuf, where `/v1/traces` is appended
to the endpoint when missing), `Headers` (`name=value,name2=value2`, optional) and `ServiceName` (default `capataz`).
To try it with Jaeger: `docker run --rm -p 16686:16686 -p 4317:4317 jaegertracing/all-in-one`, set the endpoint to
`http://localhost:4317`, restart the server, run a job and open `http://localhost:16686`.

| Span | Per | Main tags |
|---|---|---|
| `capataz.job` | job | `capataz.job.id`, `capataz.job.question`, `capataz.job.plan_only`, `capataz.job.race`, `capataz.job.escalated`, `capataz.job.subtasks_completed`, `capataz.outcome` (`completed`, `failed`, `cancelled`), `capataz.failure_kind`, `capataz.reason` |
| `capataz.task` | subtask or task run (child of the job span) | `capataz.task.id`, `capataz.job.id`, `capataz.subtask.id`, `capataz.worker`, `capataz.model`, `capataz.effort`, `capataz.tokens.input`, `.cached_input`, `.output`, `.total`, `capataz.cost_usd`, `capataz.exit_code`, `capataz.timed_out`, `capataz.duration_ms`, `capataz.outcome` |
| `capataz.repair` | repair attempt (including the deterministic fix) | `capataz.job.id`, `capataz.subtask.id`, `capataz.repair.target`, `.rung`, `.attempt`, `capataz.worker`, `capataz.model`, tokens and cost as above, `capataz.outcome` (`succeeded`, `failed`), `capataz.reason` |

Agent runs that are neither a task nor a repair have their own span, `capataz.{role}` (`capataz.lead`, `capataz.critic`,
`capataz.scout`), with `capataz.job.id`, `capataz.subtask.id`, `capataz.worker`, `capataz.model`, tokens, cost and
`capataz.outcome`.

Every agent span (task, repair, lead, critic, scout) also carries the OpenTelemetry GenAI attributes:
`gen_ai.operation.name` (`invoke_agent`), `gen_ai.agent.name` (`worker`, `repair`, `lead`, `critic`, `scout`),
`gen_ai.conversation.id` (the job id), `gen_ai.provider.name` (and the older `gen_ai.system`), `gen_ai.request.model`
and, when the run reports usage, `gen_ai.usage.input_tokens` (cached ones included), `gen_ai.usage.output_tokens`,
`gen_ai.usage.cache_read.input_tokens` and `gen_ai.usage.cache_creation.input_tokens`. No prompt or answer goes on a
span. A failed one has `error.type`, the class of the failure.

A failed job, task or repair attempt has span status `Error`. Costs are the same estimates as in the statistics.

**Server log.** Besides the console, the server writes to `<DataDirectory>/logs/server.log`, with the same level
filters as the host. Each line is `yyyy-MM-ddTHH:mm:ss.fffZ LEVEL Category: message`, followed by the exception, if
any. When it exceeds 5 MB the file becomes `server.log.1` (only one is kept). If the server started by the CLI does not
come up, look at that file.

**Budget example** in `<DataDirectory>/config.json` (on Windows, `%LOCALAPPDATA%\Capataz\config.json`), read when the
server starts. Without `Budget` there is no limit; the meaning of each limit is under **Budget**, above.

```json
{
  "Capataz": {
    "Budget": {
      "MonthlyMoneyUsd": 10,
      "ClaudeCallsPerDay": 40,
      "ClaudeCallsPerWeek": 150
    },
    "CodexPrice": {
      "CachedInputPerMillion": 0.10,
      "InputPerMillion": 2,
      "OutputPerMillion": 10
    }
  }
}
```
