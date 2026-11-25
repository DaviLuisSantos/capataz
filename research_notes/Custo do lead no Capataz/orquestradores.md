# Planner/executor splits in coding agents and orchestrators: how planning is done, how execution is delegated, what it costs (state as of Nov 2026)

Method note: ~17 searches/fetches. Primary sources fetched in full: Cursor blog, Aider architect post, Claude Code docs (sub-agents, model-config; both truncated at ~100k chars), Anthropic advisor post (via search result only). Everything else is search snippets or third-party blogs and is flagged. Several key tools (Devin, Kilo Code, Copilot coding agent, Factory, Claude Squad/Conductor/Orca/Vibe Kanban internals) could not be covered; see Gaps.

## 1. Aider architect/editor mode

### Takeaway
Architect (strong reasoner) writes the solution in free text, Editor (cheap/fast) turns it into edits; on the benchmark it lifted every pair above its solo baseline, with o1-preview+DeepSeek/o1-mini at 85% (Sep 2024). The best cost-oriented follow-up was R1 architect + Sonnet editor (Jan 2025). Aider's own post gives no dollar figures.

### Cited Findings
- Mechanism: Architect "describes how to solve the coding problem"; Editor "receives the solution and converts it into specific code edits". Rationale: one prompt forces a model to balance problem-solving against edit-format output. Enabled with `--architect`. Context for both is the aider repo map + chat files (single-shot per request, not agentic). The plan is free-form prose, not a structured artifact. — [aider.chat 2024-09-26](https://aider.chat/2024/09/26/architect.html)
- Code-editing benchmark (Sep 2024): o1-preview+o1-mini (whole) 85.0%; o1-preview+deepseek (whole) 85.0%; o1-preview+claude-3.5-sonnet (diff) 82.7%; o1-preview+deepseek (diff) 80.5%; o1-preview alone 79.7%; Sonnet+Sonnet 80.5% vs Sonnet alone 77.4%; Sonnet+deepseek 78.9%; gpt-4o+deepseek 74.4% vs gpt-4o alone 71.4%; o1-mini+deepseek 71.4% vs o1-mini alone 61.1%. — [aider.chat](https://aider.chat/2024/09/26/architect.html)
- The post states the top "whole"-format configs are slow, "probably not practical for interactive use"; no dollar costs are given. — [aider.chat](https://aider.chat/2024/09/26/architect.html)
- Jan 2025: R1 (architect) + Sonnet (editor) hit 64.0% on the polyglot benchmark at "14X less cost" than the previous o1 SOTA (Aider's claim). A leaderboard mirror lists that run at ~$13.29, and o3(high) architect + gpt-4.1 editor at 78.2%, ~$17.55 (mirror, not verified against aider.chat). — [aider.chat 2025-01-24](https://aider.chat/2025/01/24/r1-sonnet.html); search summary of [leaderboard mirror](https://leaderboard.steel.dev/leaderboards/aider/)
- Dated: all of this is 2024-early 2025 model generation; no late-2026 Aider architect numbers found.

### Inferences
- Aider's gain comes largely from separating reasoning from edit-format syntax, which matters less now that cheap models handle edit formats reliably; the cost argument (expensive model emits only prose) is the part that carries over to Capataz.

### Gaps
- No per-task dollar split between architect and editor in Aider's own materials; no 2026 refresh found.

## 2. Claude Code: plan mode, opusplan, subagents, advisor

### Takeaway
`opusplan` = Opus in plan mode, Sonnet for execution. Subagents are separate context windows; Explore/Plan skip CLAUDE.md and git status to stay cheap, but the Explore default model depends on the account type and can be forced to Haiku. Anthropic's newest positioning (advisor tool) inverts the split: cheap executor drives, Opus is consulted only when stuck.

### Cited Findings
- `opusplan`: "uses opus in plan mode for complex reasoning and architecture decisions, then switches to sonnet for execution"; `opusplan[1m]` for 1M context. For a hybrid where Claude consults a second model mid-task, docs point to the advisor tool. — [Claude Code model-config](https://code.claude.com/docs/en/model-config.md)
- Built-in subagents (docs fetched Nov 2026): Explore = read-only, quick/medium/very-thorough; on subscription/Console/gateway it runs on the Opus the `opus` alias resolves to (on Bedrock/Vertex/Foundry it stays on Fable); to make it cheaper, define a user/project subagent named `Explore` with `model: haiku`. Plan = read-only research agent used in plan mode, inherits the parent model unless `CLAUDE_CODE_SUBAGENT_MODEL` forces one. General-purpose inherits the parent model. claude-code-guide and web-fetch helpers run on Haiku; statusline-setup on Sonnet. — [sub-agents docs](https://code.claude.com/docs/en/sub-agents.md)
- Model resolution order: per-invocation `model` param > subagent frontmatter `model` > `CLAUDE_CODE_SUBAGENT_MODEL` > parent model. `CLAUDE_CODE_SUBAGENT_MODEL_FORCE=1` (v2.1.257+) makes the env var override frontmatter. — [sub-agents docs](https://code.claude.com/docs/en/sub-agents.md)
- Cost notes from docs: each subagent has its own context and requests, counted toward the same usage limits; "Explore and Plan skip your CLAUDE.md files and the git status snapshot to stay fast and inexpensive"; delegating high-volume output (test runs, logs) keeps it out of the main context; routing work to Haiku is the docs' main cost-control suggestion. No official token-per-task numbers found. — [sub-agents docs](https://code.claude.com/docs/en/sub-agents.md)
- Bug history (third-party issue trackers): with `opusplan`, subagents such as Explore (defined as haiku) were reported running on Opus in plan mode (filed June 2026, marked closed); another report says Explore inherited Opus instead of Haiku. Status of fix not verified. — [claudeissues.com #67942](https://claudeissues.com/issue/67942-bug-opusplan-haiku-in-plan-mode-subagents-e-g-explore-inherit-plan-upgrade-model); [#29768](https://claudeissues.com/issue/29768-bug-explore-subagent-inherits-parent-model-opus-instead-of-using-haiku-as-docume)
- Advisor strategy (Anthropic blog, 2026): cheap executor (Sonnet/Haiku) runs the task end-to-end and calls Opus as advisor only on decisions it cannot solve. Sonnet + Opus 4.6 advisor: +2.7 pp on SWE-bench Multilingual over Sonnet alone and -11.9% cost per task. Haiku + Opus advisor on BrowseComp 41.2% vs 19.7% solo; trails Sonnet solo by 29% in score at 85% lower cost. Billed at each model's own rate; API tool `advisor_20260301`, beta header `advisor-tool-2026-03-01`, `max_uses` caps advisor calls. Anthropic's own evals. — [claude.com blog](https://claude.com/blog/the-advisor-strategy)

### Inferences
- Anthropic's own data favors "executor leads, strong model advises" over "strong model plans everything up front" when the goal is lowest cost per task. For Capataz this suggests a lead that plans minimally and is re-invoked on test failure rather than planning exhaustively.

### Gaps
- No official token-use numbers for plan mode or subagents; Plan/Explore token footprints not published. Truncated docs (final ~15-35k chars) not read.

## 3. OpenAI Codex CLI / cloud

### Takeaway
Little published on a separate planning phase; cost figures are per-task credit averages, not plan/exec splits.

### Cited Findings
- OpenAI rate card: a typical Codex task on GPT-5.5 "may consume between 5-45 credits"; actual use varies with task size, model and reasoning. Average spend about $100-$200 per developer per month. — [help.openai.com rate card](https://help.openai.com/en/articles/20001106) (via search summary)
- GPT-5-Codex API list price $1.25 / $10 per 1M input/output tokens (directory, third-party). Output/reasoning tokens dominate the bill (InventiveHQ blog, third-party). — [opencode.ai data](https://opencode.ai/data/openai/gpt-5-codex.md); [inventivehq](https://inventivehq.com/blog/codex-cli-pricing-explained)
- Practitioner datapoint: Codex GPT-5.4 xHigh planner + medium-effort executor cut a run from ~$16 to ~$1-3 for 3 quality points (Akita, see section 6). — [akitaonrails](https://akitaonrails.com/en/2026/04/25/llm-benchmarks-vale-a-pena-misturar-2-modelos/)

### Gaps
- No OpenAI document describing Codex's planning behavior or a plan-vs-execute token split; Codex as worker in a Capataz-style flow has no published per-task cost beyond the rate card.

## 4. Other tools (OpenHands, SWE-agent/mini, Agentless, Cline, Roo, Amp, Cursor, others)

### Takeaway
Most single-agent systems (SWE-agent, mini-SWE-agent, OpenHands) are one model doing everything; explicit planner/executor splits appear in Cline (Plan/Act), Roo (Architect/Orchestrator), Amp (Oracle) and Cursor's swarm. Agentless is the "no agent" design with fixed localize-repair-validate pipeline.

### Cited Findings
- Agentless: fixed pipeline (localization, repair, patch validation), no agentic planning; authors report 27.33% on SWE-bench Lite at $0.34 per issue (GPT-4o era, mid-2024). A third-party re-measurement (IssueExec) puts Agentless at $0.70, OpenHands $1.14, SWE-agent $1.62, OrcaLoca $1.77 per issue with GPT-4o on Lite. — [arXiv 2407.01489](https://arxiv.org/abs/2407.01489); [IssueExec](https://arxiv.org/pdf/2607.17286)
- mini-SWE-agent (bash-only, ~100 lines, single model, no planner): Vals.ai "Cost/Test" column lists Claude Opus 5 at $1.29 (97.00%) and GPT-5 Mini at $0.05 (60.80%); unclear whether per instance. — [vals.ai](https://www.vals.ai/benchmarks/swebench-2025-09-24)
- OpenHands: one paper table lists ~$0.87 avg per task (64.8% pass@1, SWE-bench Pro) vs $0.41 (63.2%) for the paper's own cheaper config; different harness, indicative only. OpenHands supports delegation to sub-agents, but no cost data found. — [OpenCollab](https://arxiv.org/pdf/2609.38345)
- ManagerWorker (arXiv, 2026), 200 SWE-bench Lite instances: strong text-only manager (analyzes issue, dispatches exploration, reviews) + weak worker with repo access = 62% vs 60% for a strong single agent at "a fraction" of the strong model's tokens. Weak manager + weak worker = 42% vs 44% weak alone. Structured exploration/planning added ~11 pp; review-only loop only ~2 pp. Authors say splitting works against monolithic-agent training. — [arXiv 2603.26458](https://arxiv.org/abs/2603.26458) (abstract only; model names not seen)
- Cline: separate models per Plan and Act mode via a setting; docs suggest stronger reasoning model to plan, faster model to implement. Cline's own usage data: Opus 4.1 -> Sonnet 4 was the most common cross-mode pair (25.3% of cross-mode usage, 7-day sample, 2025). — [Cline docs](https://docs.cline.bot/core-workflows/plan-and-act); [Cline blog](https://cline.bot/blog/plan-act-model-usage-patterns-in-cline)
- Roo Code: Orchestrator (formerly Boomerang) only manages workflow, "cannot read or write files", delegates subtasks to other modes with isolated context; v3.41.1 (Jan 2026) added cumulative cost across the subtask tree. Users report confusing cost accumulation (~$100 spent in one Reddit anecdote, May 2025). One 2026 blog claims Roo Code shut down in May 2026; unverified. — [Roo docs](https://docs.roocode.com/features/boomerang-tasks); [v3.41.1](https://docs.roocode.com/update-notes/v3.41.1)
- Amp: Sonnet-class model is the main agent; "Oracle" is a read-only subagent on a stronger reasoning model (GPT-5 replaced o3, now GPT-5.4) for planning/hard debugging, runs in its own context so the main thread's tokens are not consumed. Amp found GPT-5 less persistent than Sonnet as primary driver. No Amp-published cost figure. — [Amp GPT-5.4 oracle](https://ampcode.com/news/gpt-5.4-the-new-oracle); [Amp models/subagents](https://ampcode.com/docs/models-and-subagents)
- Cursor agent swarm (Jul 20 2026): see section 6.

### Gaps
- Devin, Kilo Code, GitHub Copilot coding agent, Factory Droid, Cursor background agents: nothing usable found in searches (no published planner/executor split or cost). Not claimed.

## 5. Orchestrators similar to Capataz (Claude Squad, Conductor, Orca, Vibe Kanban, Claude Flow, Agent OS)

### Takeaway
These are mostly worktree/session managers for running several CLI agents in parallel; no source found shows them reducing expensive-model use. The relevant cost-control designs come from elsewhere (Cursor swarm, advisor pattern, vibe-flow tiers).

### Cited Findings
- Claude Squad: Go TUI managing tmux session + git worktree per agent; Orca: free open-source local Conductor replacement running Claude Code/Codex etc. in worktrees; Vibe Kanban listed as "unmaintained" (Bloop reportedly shut it down). Claude Squad yolo mode and Claude Flow autonomous mode require relaxed permissions. — [crystl.dev roundup](https://crystl.dev/blog/best-ai-agent-orchestration-tools/); [augmentcode](https://augmentcode.com/tools/open-source-agent-orchestrators)
- A GitHub project also called "Conductor" is a routing pattern: session's expensive model does only intent, decomposition, routing, judgment and synthesis; cheaper models do the labor. — [akaCT/conductor](https://github.com/akaCT/conductor)
- vibe-flow assigns executor tiers T0-T4 by task complexity and checks estimated spend against a budget before each wave. — [vibe-flow tiers](https://oai-labs.github.io/vibe-flow/docs/concepts/tiers)
- Arize reports a case of a cheaper executor fleet reaching comparable BrowseComp score at 46% of cost; Arize also says Sonnet 5 is ~1.7x cheaper than Opus 4.8 per token but cost more per task (1.9x more tokens). (Arize post returned 403 on fetch; figures from search summary.) — [Arize](https://arize.com/blog/how-cheap-models-changed-multi-agent-economics/)

### Gaps
- No token-use comparison across these tools; no evidence on Agent OS, Claude Flow's cost behavior.

## 6. Lessons: when a separate planner helps/hurts, failure modes, cost per resolved task

### Takeaway
Measured data is mixed and strongly suggests that in the planner+cheap-worker setup the planner's share of cost is large (Cursor: ~2/3 of bill from a small share of tokens), matching Capataz's 80-95%. Savings come from small, explicit, test-gated delegation, not from planning everything with the expensive model; when work is cohesive and the harness mature, solo frontier can win.

### Cited Findings
- Cursor swarm (first-party, Jul 2026): rebuild SQLite in Rust from 835-page manual, held-out sqllogictest, 4-hour cap. Opus 4.8 planner + Composer 2.5 workers = $1,339 total (worker fleet $411, so planner ~ two-thirds); Opus 4.8 solo $5,153; Grok 4.5 solo $1,928; Fable 5 + Composer $2,234 (workers used several times more tokens); GPT-5.5 solo $10,565 ($9,373 workers). Workers carried >=69% of tokens in every run, >90% in most. Every new-harness config eventually passed 100% of the suite; model mix changed cost far more than quality. One run per config. — [Cursor blog](https://cursor.com/blog/agent-swarm-model-economics); figures for solo runs from [secondary coverage](https://the-decoder.com/cursors-agent-swarm-suggests-cheaper-models-can-handle-most-coding-when-frontier-models-plan-the-work/) (paywalled)
- Cursor plan representation: work as a tree of goals subdivided recursively; planners own design decisions and record them in shared design docs referenced by compile-checked links; workers execute leaves; neutral agent resolves merge conflicts; stacked review with decorrelated models. "Frontier models are needed mainly for decomposition, design, and trade-offs; cheaper workers can execute explicit instructions." — [Cursor blog](https://cursor.com/blog/agent-swarm-model-economics)
- Cursor failure modes (old harness): split-brain design decisions, planner contention, 70,000+ merge conflicts, runaway commits, sprawl (54 crates vs 9); one frontier model spiraled on emphasized wording. — [Cursor blog](https://cursor.com/blog/agent-swarm-model-economics)
- Akita (Apr 2026, Rails app, single task, third-party): solo Opus 4.7 ~$4, 97 pts, 18 min. Opus + Kimi K2.6 forced delegation ~$2-3, 95; Opus + Sonnet 4.6 $5.77, 92; Opus + Haiku 4.5 $3.49, 90; Opus + GLM 5.1 ~$0.50, 93. Without forcing, none of 7 variants delegated anything. Manual orchestration (Opus in Claude Code driving opencode with cheap executor): Kimi 5 dispatches, 97 pts; Qwen 9 dispatches incl. 2 fix-ups; total ~$5-7 per run executor-side, planner Opus ~ $11 across both runs; ~3x solo Opus cost overall. DeepSeek V4 Pro failed as executor in that setup: opencode dropped the `reasoning_content` field the DeepSeek API requires on later turns; earlier "DeepSeek" results were actually Opus fallback. Conclusion: solo frontier in a mature harness wins on quality/time/cost; only clear saver was GPT-5.4 xHigh planner + medium executor (~$16 -> ~$1-3, -3 points). Lift greatest for weak executors. — [akitaonrails](https://akitaonrails.com/en/2026/04/25/llm-benchmarks-vale-a-pena-misturar-2-modelos/)
- Morph (vendor blog, Jun 2026, internal numbers; contains arithmetic errors, treat with caution): median per build planner 4M in/250K out, executor 10M in/650K out (~30/70 token split); all-Opus $92.50; Opus planner + Sonnet 4.6 executor $66; + Haiku 4.5 $39.50; planner cost fixed at $26.25. Cited PEAR benchmark: plan-execute vs Reflexion $1.24 vs $5.12 per task. Failure mode: executors that drop tool-call arguments or emit malformed JSON fail builds regardless of chat benchmarks. — [Morph](https://www.morphllm.com/multi-agent-model-routing)
- PaT (Microsoft, ACL 2026): run the cheap generator first, test it, call the planner only after verification failure; heterogeneous config comparable to a large homogeneous model at ~69% lower inference cost (i.e. ~31% of the cost). — [ACL Anthology](https://aclanthology.org/2026.acl-long.1703/); [MSR PDF](https://www.microsoft.com/en-us/research/wp-content/uploads/2026/05/acl26_PaTCodeGen2.pdf)
- ManagerWorker: a weak planner adds overhead and lowers accuracy (42% vs 44%); direction only helps with a real capability gap. — [arXiv 2603.26458](https://arxiv.org/abs/2603.26458)
- Anthropic advisor data (section 2): -11.9% cost/task on Sonnet with Opus advisor. — [claude.com](https://claude.com/blog/the-advisor-strategy)
- Per-token price is the wrong metric: a cheaper model that reads/reasons 1.9x more tokens can cost more per task (Arize, via search summary); cheap executors with 1-in-10 failure rates need an independent check (dev.to "cheaper per token is not cheaper per outcome", secondary). — [Arize](https://arize.com/blog/how-cheap-models-changed-multi-agent-economics/); [dev.to](https://dev.to/agentiknet/cheaper-per-token-is-not-cheaper-per-outcome-3b9b)

### Inferences
- Capataz's 80-95% lead share is consistent with Cursor's ~66% and Akita's ~$11 planner vs ~$3 executor figures; the lever is lead tokens and lead price, not worker price.
- Levers supported by evidence: (a) cap lead output to explicit, short, leaf-level task specs (Cursor: planner owns design, workers execute explicit instructions); (b) PaT-style escalation: let cheap worker attempt first, test, call lead only on failure; (c) advisor-style short consultations instead of full upfront plans; (d) avoid forced delegation on small cohesive tasks since solo frontier can be cheaper (Akita); (e) put an Opus-to-Sonnet or cheaper-planner tier for easy jobs, but not a weak planner on hard ones (ManagerWorker); (f) validate the worker CLI's protocol quirks (DeepSeek `reasoning_content` failure is directly relevant to Capataz's DeepSeek worker).
- Subscription billing (Claude Code via `claude -p` on a plan) changes the economics; Akita notes the split has little value if the marginal cost of solo Opus is zero.

### Gaps
- No controlled comparison of planner output length vs. total job cost; no published SWE-bench cost-per-resolved for planner/executor pairs with 2026 models; Akita and Morph numbers are single-task / vendor-internal; Cursor's solo-run costs sourced partly from secondary coverage. Devin/Factory/Copilot/Kilo unresolved.
