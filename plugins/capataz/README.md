# Capataz plugin for Claude Code and Codex

Connects Claude Code to [Capataz](https://github.com/DaviLuisSantos/capataz): Claude hands coding jobs to workers that edit
in isolated git worktrees; each result is tested and comes back as a branch to review and merge.

## What it adds

- **MCP server `capataz`** (`capataz mcp`): tools to create (also with your own plan), wait for, follow, correct,
  review, merge and discard jobs, answer a worker's question and fetch delivered files, plus workspaces, workers and
  memory recall.
- **Skill `delegate-to-capataz`**: when to delegate and how to write a job request that a worker can do without this
  conversation.
- **Passive mode** (Claude Code): hooks that suggest delegating when a session gets expensive (see below).

## Passive mode

On by default. It adds a short note to Claude's context suggesting to delegate to a Capataz worker when the session spent
another US$ 5 (estimate at list prices), when 15 minutes passed with at least US$ 1 of new spend, or when a Claude quota
window passes 80%; and only if a worker other than Claude has headroom. It never creates a job by itself. It stays silent
in subagents, in Capataz workers, when the server does not answer and on any error.

What it reads:

- the hook input and the transcript of the session (and of its subagents), only the model and token counts of each
  answer;
- the quotas of `GET /usage` of your Capataz server, only when it is on this machine (with a `CAPATAZ_URL` that points
  elsewhere, no request is made and nothing is suggested).

Nothing leaves your machine: the only request goes to loopback (with `CAPATAZ_TOKEN`, when set). It keeps its settings
and one small state file per session in `~/.claude/capataz-passive/`.

Turn it off with `/capataz:passive off` (this project) or `/capataz:passive off --everywhere`, or with the environment
variable `CAPATAZ_PASSIVE=0`. `/capataz:passive status` shows the current state. The thresholds are `minutes`, `usdStep`
and `quotaLowPercent` in `~/.claude/capataz-passive/config.json`.

## Requirements

- Capataz installed ([install](https://github.com/DaviLuisSantos/capataz#install)): the plugin's `server/index.js` finds
  the `capataz` command in the install folder or on the `PATH` (or at `CAPATAZ_EXE`) and runs `capataz mcp`.
- Node.js 18 or later, to run that launcher and passive mode.
- git, and at least one worker provider configured in Capataz.
- Remote server (optional): set `CAPATAZ_URL` and `CAPATAZ_TOKEN` before starting Claude Code.

## Install

Claude Code:

```
/plugin marketplace add DaviLuisSantos/capataz
/plugin install capataz@capataz
```

Codex (its plugin is [`plugins/capataz-codex`](../capataz-codex), with the same skill and a one-hour tool timeout
for `capataz_wait_job`):

```
codex plugin marketplace add DaviLuisSantos/capataz
codex plugin add capataz@capataz
```

Antigravity (its plugin is [`plugins/capataz-antigravity`](../capataz-antigravity)):

```
agy plugin install https://github.com/DaviLuisSantos/capataz/tree/main/plugins/capataz-antigravity
```

Gemini CLI uses `gemini-extension.json` at the root of the repository:
`gemini extensions install https://github.com/DaviLuisSantos/capataz`. Gemini turns MCP servers off in a folder that is not
trusted: if the `capataz` tools are missing, run `/permissions` in Gemini and trust the folder.

## Data

The plugin itself sends nothing anywhere. The MCP server talks only to the Capataz server you run (local by default);
which model providers see your code depends on the workers you configure in Capataz.

## License

MIT
