# Privacy policy

Capataz runs on your machine. The project operates no service that receives your data, and there is no telemetry by default.

Apart from the automatic version check described below, which can be turned off, this program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

## What can leave your machine

- GitHub (version check): the server asks the GitHub Releases API of this repository for newer versions a minute after start and every 12 hours. This is automatic and on by default. It is a standard HTTPS request: GitHub sees your IP address and the client name `Capataz-Update`; nothing about your jobs or code is sent. Turn it off with `Capataz:Update:Check=false`. The CLI `capataz update` contacts the same API when you run it.
- LLM providers: prompts, plans and code excerpts go only to the providers you configure and enable (Anthropic API, Ollama, Gemini, OpenRouter, OpenAI-compatible endpoints, Copilot, Antigravity). A provider that is not configured receives nothing; their own privacy terms apply.
- CLIs `claude` and `codex`: when you use them as workers or lead, Capataz starts those programs locally. What they send is governed by their own settings and terms.
- OpenTelemetry (OTLP): spans are exported only when `Capataz:Telemetry:Otlp:Endpoint` is set, and only to that endpoint. Without it no exporter is registered.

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
