---
name: delegate-to-capataz
description: Use when a coding change in a git repository can be specified precisely and handed off, especially several independent changes that could run in parallel, or when a read-only question about a repository should be answered without filling this conversation. Covers the Capataz job flow (create, wait, diff, merge) and what a good job request contains.
---

# Delegating to Capataz

Capataz runs a coding request with another agent (a worker) in an isolated git worktree. The result is tested and comes
back as a branch; the user's checkout does not change until the job is merged.

## When to delegate

- A self-contained change you can describe precisely: files, expected result, what must not change.
- Several independent changes: one job each, created together with `capataz_create_batch` so they run in parallel.
- A question about a repository that needs wide reading (`question: true`): you get the answer, not the file dumps.

Do it yourself instead when the edit is a few lines: writing the request and reading the diff costs more.

## Flow

1. **Commit first**, or pass `includeUncommitted: true` (default `baseRef`, not for a question): a worker starts from a
   commit.
2. `capataz_create_job` with `repoPath` (absolute), `prompt`, `question` and, for a change, `testCommand`.
3. `capataz_wait_job`. A finished job with a branch already comes with its diff `stat`. It also returns at once when the
   job fails or asks for an approval or an answer. Follow `nextStep`, then wait again.
4. `capataz_diff_job` with `files: [...]` for only what the stat does not explain.
5. `capataz_merge_job`, or `capataz_discard_job` if the result is wrong. Commit pending work before merging.

While a job runs:

- `capataz_job_activity` shows what the workers are doing; `capataz_steer_job` corrects a running one.
- A worker's question comes in `pendingQuestions`: answer with `capataz_reply_question` (`jobId`, `questionId`,
  `answer`), or it goes on with its own assumption after a time limit.
- `capataz_job_artifacts` lists and fetches the files a job delivered.

## Executor mode

When you already read the code, say what you decided so nobody redoes it:

- One change: `skipPlan: true` with `files`, `contextFiles`, `decisions` and `acceptance`.
- Several parts: `plan.subtasks[]` (`id`, `title`, `description`, `files`, `dependsOn`, `acceptance`, `worker`,
  `decisions`, `contextFiles`) replaces the lead. The top-level `files`, `contextFiles`, `decisions` and `acceptance`
  are refused with it: put them in the subtasks.

Leave `review` out (off by default). With `skipPlan: true` or `plan`, a failed job is not retried with a lead unless you
pass `escalateOnFailure: true`.

## Writing the request

The worker does not see this conversation. The prompt must stand alone:

- the files or area to change;
- the behavior expected when it is done;
- what must not change (public APIs, other files, formats);
- how to check it: always pass `testCommand` (and `buildCommand` if needed). Without it the job ends `completed` with
  `unverified: true` and nothing was tested;
- the existing tests whose assertions the request changes on purpose: list each file in `testsMayChange`. Every other existing
  test is verified in its original version, so a change that contradicts one fails. If the job failed for that, `nextStep`
  names the files: check in the diff that the request really asks for it, then continue the job with them.

## Parallel and sequential jobs

- Jobs touching different files run in parallel: `capataz_create_batch` (1 to 8 jobs, each with the arguments of
  `capataz_create_job`), then `capataz_wait_all`, which returns the diff stat of each instead of the diff. With
  `any: true` it returns when the first one ends.
- Jobs touching the same files conflict at merge: chain them with `continuesFrom` instead.
- To correct a job that failed as `needs_human` and has an `integrationBranch`, also use `continuesFrom`: the new job starts
  from that work, and its diff shows only what it adds. After any other failure, or a cancelled job, it starts over.

## Videos, documents and text

- Pass `kind: "motion"` for a video made with code (HyperFrames or Remotion), `kind: "document"` for a PDF (Typst or Marp),
  or `kind: "general"` when the result is text or data to be read or used, not a program: a report, a summary, a table
  (`.md`, `.txt`, `.csv`, `.json`, `.html`). Leave it out for a change to code, its README and docs included. A new project
  starts with `capataz new motion|document|general <folder>`.
- The workers of `general` run no commands and write the files in `out/` by hand; the merge brings them to the repository. Keep the
  inputs in the repository, or attached to the project, and name them in the prompt.
- `testCommand` is optional there: the stages of the kind check the result (and compile and render it, for a video or a PDF).
- Say what the piece is for, its length or number of pages, format, language and what it has to show; attach nothing to the
  prompt that is not a file of the repository or of the project.
- Read the result in `capataz_get_job`: the delivered files and the findings of the checks. The diff does not show how it
  looks. Videos and documents often end `unverified: true` because only a model looked at them: open the final file
  (`capataz artifacts <jobId> --save <folder>`) before merging.
- Remotion is free for teams of up to 3; larger companies need a license.

## Before merging

- Never merge a job marked `unverified: true` without running its test locally first.
- If `capataz_create_job` fails without a reason, call it again with the same arguments: an existing job comes back with
  `duplicate: true`, it is not created twice.

## Requirements

The `capataz` command must be on the `PATH` (install from https://github.com/DaviLuisSantos/capataz#install). The MCP
server (`capataz mcp`) starts the local Capataz server if it is not running. For a server on another machine, set
`CAPATAZ_URL` and `CAPATAZ_TOKEN` in the environment before starting Claude Code.
