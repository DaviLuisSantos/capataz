# Privacy policy

Capataz runs on your machine. The project operates no service that receives your data, and there is no telemetry by default.

Apart from the automatic version check described below, which can be turned off, this program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

## What can leave your machine

- GitHub (version check): the server asks the GitHub Releases API of this repository for newer versions a minute after start and every 12 hours. This is automatic and on by default. It is a standard HTTPS request: GitHub sees your IP address and the client name `Capataz-Update`; nothing about your jobs or code is sent. Turn it off with `Capataz:Update:Check=false`. The CLI `capataz update` contacts the same API when you run it.
- LLM providers: prompts, plans and code excerpts go only to the providers you configure and enable (Anthropic API, Ollama, Gemini, OpenRouter, OpenAI-compatible endpoints, Copilot, Antigravity). A provider that is not configured receives nothing; their own privacy terms apply.
- CLIs `claude` and `codex`: when you use them as workers or lead, Capataz starts those programs locally. What they send is governed by their own settings and terms.
- OpenTelemetry (OTLP): spans are exported only when `Capataz:Telemetry:Otlp:Endpoint` is set, and only to that endpoint. Without it no exporter is registered.

- Central installation: usage data is sent only when `Capataz:Fleet:Hub` is set, and only to that address, another
  Capataz of yours. For each job, subtask, worker run, repair and review it has: ids, times, durations, tokens, estimated
  cost, worker, provider and model names, effort, outcome and codes such as the kind of delivery, plus the name you gave the
  installation (default: the name of the computer) and the version of Capataz. Requests, answers, plans, code, diffs,
  error messages, file names and paths, branches, commits and notes are not sent. The names of the subtasks and the
  repository (address of `origin`, or its folder) go as a hash: it does not show the name, but whoever guesses the name can check it.

## Limiting where a repository may go

Each repository has a level, set in `Capataz:Privacy` ([config.md](config.md#code-privacy-privacy)) or in the `privacy`
section of its `.capataz.json`:

| Level | Who may receive its content |
|---|---|
| `any` (default) | every provider you configured |
| `no-training` | providers whose terms say they do not train on it, those you state in `NoTrainingProviders`, and local models |
| `local` | models on this machine: Ollama at a loopback address (not its `cloud` models), an OpenAI-compatible endpoint at a loopback address, and those you state in `LocalProviders` |

`.capataz.json` can also hold a list of its own: `"privacy": { "level": "no-training", "providers": ["anthropic", "codex"] }`.
A provider must be allowed by the configuration and by the file, so the file only tightens. A level written wrong, or a file
that cannot be read, counts as `local`. A worktree follows its repository.

The level holds for every call Capataz makes with the content of the repository: lead, explorers, workers, repairs,
escalation, critics, titles, router, summaries, web research and memory. A failover only goes to a provider, or a model, the
level allows. With none left the job stops with `failureKind: "privacy"` and the reason. The job records each provider
and model before its content goes (event `data.sent`, field `sentTo`), and the Web UI lists them in the decision of the job.

No lead built into Capataz runs on this machine. In a `local` repository ask for the job without a plan (`skipPlan`) and
state a worker of yours in `LocalProviders`, such as an ACP agent or OpenCode over a local model; otherwise the job stops.

What Capataz knows of each provider, read on 2027-01-01. Terms change: check the source before relying on it.

| Provider | Policy | Source |
|---|---|---|
| `anthropic` (API) | does not train | <https://code.claude.com/docs/en/data-usage> |
| `claude` (CLI) | setting of the account | <https://code.claude.com/docs/en/data-usage> |
| `codex` | setting of the account; Business and Enterprise do not train | <https://help.openai.com/en/articles/11369540-using-codex-with-your-chatgpt-plan> |
| `gemini` | unpaid use trains, paid use does not; with `Gemini:FreeTierOnly` it counts as training | <https://aistudio.google.com/docs/terms> |
| `dsh` (DeepSeek) | may train | <https://cdn.deepseek.com/policies/en-US/deepseek-privacy-policy.html> |
| `openrouter` | setting of the account, and terms of who serves each model | <https://openrouter.ai/docs/guides/privacy/data-collection> |
| `copilot` | setting of the account; Business does not train | <https://docs.github.com/en/copilot/how-tos/manage-your-account/manage-policies> |
| `antigravity` and its profiles | setting of the account | <https://antigravity.google/terms> |
| `ollama` | local; `cloud` models do not train | <https://docs.ollama.com/faq> |
| `groq`, `cerebras` | not stated (the pages speak only of retention) | <https://console.groq.com/docs/your-data>, <https://www.cerebras.ai/privacy-policy> |
| any other | not known | |

"Setting of the account" and "not known" are refused by `no-training`. Capataz cannot read those settings: if yours has
training turned off, add the provider, or `provider/model`, to `NoTrainingProviders`. Your statement wins over the table.

What the level does not cover: calls a CLI makes on its own (a smaller model for titles, for instance, follows the settings
of that CLI), MCP servers and web searches you turned on, the commands and hooks of the repository, `git push` and pull
requests, and the notifications and remote access you configured.

## Repository memory

Stored in the local data folder:

- memories (lesson, reason, cited file paths, source job) and job episodes (start of the request, files changed, outcome,
  repair and failure lines, with known secret patterns masked), in `capataz.db`;
- `memory-eval.json`, only if you run the evaluation: it holds past requests in full, not masked, with repository and file
  paths.

The memory search runs locally. Memory leaves the machine in these cases:

- the memories and past-job notes chosen for a job are part of the prompt sent to the provider or CLI running that job;
- with a remote provider in `Memory:Providers`, writing the lessons of a job sends it an excerpt of the request, the
  critic findings, the repair results and the names of the changed files. For the repositories in `Memory:LocalOnlyRepos`
  only `ollama` is used;
- refreshing the instructions of a project uses the same provider list (plus `gemini`) and sends it, with the rest of the
  project context, recent lessons of its repository. When the repository of the project is in `Memory:LocalOnlyRepos`,
  only `ollama` is used here too.

With no provider configured for memory (the default), nothing is sent to write lessons or instructions.

Jobs, logs and settings stay in the local data folder. `winget uninstall` keeps them; `capataz uninstall` deletes them unless you pass `--keep-data`.
