---
name: delegate-to-capataz
description: Use when a coding change in a git repository can be specified precisely and handed off, especially several independent changes that could run in parallel, or when a read-only question about a repository should be answered without filling this conversation. Covers the Capataz job flow (create, wait, diff, merge) and what a good job request contains.
---

# Delegating to Capataz

Capataz runs a coding request with another agent (a worker) in an isolated git worktree. The result is tested and comes
back as a branch; the user's checkout does not change until the job is merged.

## When to delegate

- A self-contained change you can describe precisely: files, expected result, what must not change.
- Several independent changes: one job each, created together so they run in parallel.
- A question about a repository that needs wide reading (`question: true`): you get the answer, not the file dumps.

Do it yourself instead when the edit is a few lines: writing the request and reading the diff costs more.

## Flow

1. **Commit first.** The worker starts from a commit (`baseRef`, default `HEAD`); uncommitted changes are not included.
2. `capataz_create_job` with `repoPath` (absolute), `prompt`, `question` and, for a change, `testCommand`.
3. `capataz_wait_job` until the job ends. Follow `nextStep` in each answer.
4. `capataz_diff_job`: read the diff before deciding.
5. `capataz_merge_job`, or `capataz_discard_job` if the result is wrong. Commit pending work before merging.

## Writing the request

The worker does not see this conversation. The prompt must stand alone:

- the files or area to change;
- the behavior expected when it is done;
- what must not change (public APIs, other files, formats);
- how to check it: always pass `testCommand` (and `buildCommand` if needed). Without it the job ends `completed` with
  `unverified: true` and nothing was tested.

## Parallel and sequential jobs

- Jobs touching different files run in parallel: create them all, then wait on each.
- Jobs touching the same files conflict at merge: chain them with `continuesFrom` instead.

## Before merging

- Never merge a job marked `unverified: true` without running its test locally first.
- If `capataz_create_job` fails without a reason, call it again with the same arguments: an existing job comes back with
  `duplicate: true`, it is not created twice.

## Requirements

The `capataz` command must be on the `PATH` (install from https://github.com/DaviLuisSantos/capataz#install). The MCP
server (`capataz mcp`) starts the local Capataz server if it is not running. For a server on another machine, set
`CAPATAZ_URL` and `CAPATAZ_TOKEN` in the environment before starting Claude Code.
