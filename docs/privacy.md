# Privacy policy

Capataz runs on your machine. The project operates no service that receives your data, and there is no telemetry by default.

Apart from the automatic version check described below, which can be turned off, this program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

## What can leave your machine

- GitHub (version check): the server asks the GitHub Releases API of this repository for newer versions a minute after start and every 12 hours. This is automatic and on by default. It is a standard HTTPS request: GitHub sees your IP address and the client name `Capataz-Update`; nothing about your jobs or code is sent. Turn it off with `Capataz:Update:Check=false`. The CLI `capataz update` contacts the same API when you run it.
- LLM providers: prompts, plans and code excerpts go only to the providers you configure and enable (Ollama, Gemini, OpenRouter, OpenAI-compatible endpoints, Copilot, Antigravity). A provider that is not configured receives nothing; their own privacy terms apply.
- CLIs `claude` and `codex`: when you use them as workers or lead, Capataz starts those programs locally. What they send is governed by their own settings and terms.
- OpenTelemetry (OTLP): spans are exported only when `Capataz:Telemetry:Otlp:Endpoint` is set, and only to that endpoint. Without it no exporter is registered.

Jobs, logs and settings stay in the local data folder. `winget uninstall` keeps them; `capataz uninstall` deletes them unless you pass `--keep-data`.
