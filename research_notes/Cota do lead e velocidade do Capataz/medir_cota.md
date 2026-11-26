# Measuring Claude subscription quota consumption with better resolution than integer `/usage` (as of 2026-11-25)

Scope note: research done 2026-11-25 via web search and fetch. Sources are tagged DOCUMENTED (official Anthropic docs) or REVERSE-ENGINEERED (community code, issues, blogs). Nothing here was tested on the user's machine, so the real resolution of each channel still has to be checked empirically (see Gaps).

## 1. Is there an API returning fractional utilization for the 5h and weekly windows?

### Takeaway
Yes, but it is undocumented. `GET https://api.anthropic.com/api/oauth/usage` returns `five_hour` and `seven_day` objects with `utilization` and `resets_at`, and it is used by many community tools. The same data is also returned as `anthropic-ratelimit-unified-*` headers on ordinary `/v1/messages` calls made with the OAuth token. Using Claude Code's token from a script that is not Claude Code is a grey area under the ToS, and Anthropic's wording on this tightened in 2026.

### Cited Findings
- REVERSE-ENGINEERED: the endpoint is `GET https://api.anthropic.com/api/oauth/usage`, with header `Authorization: Bearer <oauth access token>` and `anthropic-beta: oauth-2025-04-20`. Its response struct has optional `five_hour`, `seven_day`, `seven_day_opus`, `seven_day_sonnet`, `seven_day_cowork`, `seven_day_oauth_apps` and `extra_usage`. Each period holds `utilization: f64` and `resets_at: Option<String>`. — [cship usage_limits.rs](https://docs.rs/crate/cship/1.7.0/source/src/usage_limits.rs)
- REVERSE-ENGINEERED: the cship client uses a 1.5 s timeout and treats any non-200 as an error. It has no 429-specific handling, and no rate limit for this endpoint was found in any source. — [cship usage_limits.rs](https://docs.rs/crate/cship/1.7.0/source/src/usage_limits.rs)
- REVERSE-ENGINEERED: units are disputed. One parser comment says `utilization` is 0–100, not 0–1, and a cship test fixture agrees (6195/20000 gives `"utilization": 30.975`). The unit is therefore a percentage, probably with decimals, which is finer than the integers from `/usage`. — [cship 1.5.1 source](https://docs.rs/crate/cship/1.5.1/source/src/usage_limits.rs), [cship 1.7.0](https://docs.rs/crate/cship/1.7.0/source/src/usage_limits.rs). Other parsers treat `five_hour` and `seven_day` as nullable. — [ai-usagebar types](https://docs.rs/ai-usagebar/0.5.1/src/ai_usagebar/anthropic/types.rs.html)
- REVERSE-ENGINEERED (macOS): the credentials are in the Keychain under service `Claude Code-credentials`. The JSON is `claudeAiOauth.{accessToken, refreshToken, expiresAt(ms)}`. Refresh goes through `POST https://platform.claude.com/v1/oauth/token`. The page calls these APIs undocumented and says the client_id and betas come from Claude Code v2.1.87 and may change. — [Reverse-Engineering Claude Code's OAuth & Usage API](https://apoorva87.github.io/RevEng101/UsageDashboard/Claude/docs/claude_oauth_guide.html). That page covers only macOS. No source I fetched gave the Windows credentials location.
- ToS, DOCUMENTED: "OAuth authentication is intended exclusively for purchasers of Claude Free, Pro, Max, Ultra, Team, and Enterprise subscription plans and is designed to support ordinary use of Claude Code and other native Anthropic applications." Developers building products "may not collect, store, or intermediate Claude.ai credentials or session tokens". Anthropic "may [enforce] without prior notice". Advertised limits "assume ordinary, individual usage". — [Claude Code legal and compliance](https://code.claude.com/docs/en/legal-and-compliance)
- Secondary reporting dates a February 2026 clarification that consumer OAuth tokens may not be used in third-party tools or the Agent SDK, and one source says server-side blocks began 2026-01-09. — [The Register, 2026-02-20](https://www.theregister.com/2026/02/20/anthropic_clarifies_ban_third_party_claude_access), [Winbuzzer, 2026-02-19](https://winbuzzer.com/2026/02/19/anthropic-bans-claude-subscription-oauth-in-third-party-apps-xcxwbn/). That focus is on third-party harnesses sending inference. A third-party reference to an April 2026 ban comes from one source only and looks unreliable.

### Inferences
- ToS risk: reading your own usage from your own machine with your own token is the mildest case, but it is still "a non-Claude-Code client using the OAuth token". The cship and statusline-style tools do exactly this. Risk is low-to-moderate and unquantified. The safest route is to avoid handling the token at all, using the statusline or stream-json channels below, which run inside the unmodified Claude Code binary.
- Calling the endpoint once before and once after each job (two calls per job) is trivially light traffic. A 429 is still possible, so retry with a delay.

### Gaps
- No official documentation of `/api/oauth/usage`, its rate limits, or a Windows credentials path (my recollection is `%USERPROFILE%\.claude\.credentials.json`, but I found no source, so verify on the machine).
- I could not confirm the number of decimals the endpoint returns. Decimals are plausible, but only a live call on the user's machine will show whether the fractions are real (for example 30.975) or rounded.

## 2. Does Claude Code expose rate-limit utilization to statusline scripts or hooks?

### Takeaway
Yes. Statusline scripts receive `rate_limits.five_hour.used_percentage` and `rate_limits.seven_day.used_percentage` (0–100) plus `resets_at` (epoch seconds), documented officially. The docs example shows a float (23.5), but whether real values carry decimals is not stated. Hooks were not documented as receiving this. Headless `-p` runs do not run a statusline, but stream-json emits a `rate_limit_event` with fractional `unifiedWindows` (reverse-engineered, CLI 2.1.283).

### Cited Findings
- DOCUMENTED: the statusline JSON includes `rate_limits.five_hour.used_percentage` and `rate_limits.seven_day.used_percentage` ("from 0 to 100"), and `rate_limits.five_hour.resets_at` and `rate_limits.seven_day.resets_at` (Unix epoch seconds). The doc's sample payload shows `"used_percentage": 23.5` and `41.2`. — [Customize your status line](https://code.claude.com/docs/en/statusline)
- DOCUMENTED: `rate_limits` appears only for claude.ai Pro, Max and Ultra subscribers (or behind a Claude apps gateway), and only after the first API response in a session. Each window may be absent on its own, and a window is dropped once its `resets_at` passes. — [statusline docs](https://code.claude.com/docs/en/statusline)
- DOCUMENTED: the statusline script reruns on message and tool events, with a 300 ms debounce, on an optional `refreshInterval`, and when a rate-limit window's `resets_at` is reached. — [statusline docs](https://code.claude.com/docs/en/statusline)
- DOCUMENTED: the statusline docs also list `rate_limits.spend_limit.*` (v2.1.251 and v2.1.284, gateway only), `prompt_cache`, `cost.*` and `context_window.*`. — [statusline docs](https://code.claude.com/docs/en/statusline)
- A community issue says the `rate_limits` field was added in v2.1.80 and that the docs initially lacked it. — [claudeissues.com #36383](https://claudeissues.com/issue/36383-docs-status-line-docs-missing-rate-limits-field-for-claude-ai-usage-windows). This is a secondary summary, not confirmed against the changelog.
- REVERSE-ENGINEERED: `claude -p --output-format stream-json` emits `{"type":"rate_limit_event","rate_limit_info":{status, resetsAt, rateLimitType, ..., "unifiedWindows":{"five_hour":{"utilization":0.09,"resetsAt":...},"seven_day":{"utilization":0.15,...}}}}`. Utilization is a 0–1 fraction. `unifiedWindows` is absent for API-key, Bedrock and Vertex sessions. The sample is from CLI 2.1.283 (cheatsheet dated October 2026). — [Untether stream-json cheatsheet](https://littlebearapps.com/help/untether/claude-stream-json-cheatsheet/)
- Older issues say `utilization` was only present at `allowed_warning` or `rejected`, so older CLIs may not have `unifiedWindows`. Another issue reports the event being written in the middle of another NDJSON line, so parse defensively. — [claudeissues #41185](https://claudeissues.com/issue/41185-rate-limit-event-include-utilization-in-allowed-status), [#49640](https://claudeissues.com/issue/49640-bug-rate-limit-event-injected-mid-ndjson-line-in-stream-json-output-corrupting-a), [Elixir RateLimitEvent docs](https://hexdocs.pm/claude_code/ClaudeCode.Message.RateLimitEvent.html)
- Open requests for headless utilization (#77018, #78476) and for exposing headers to hooks and statuslines (#33820, #42108, #55333) show that, at their dates, this was not exposed through documented headless or hook channels. #55333 was opened 2026-05-01 on v2.1.126 and closed as a duplicate. — [#55333](https://github.com/anthropics/claude-code/issues/55333), [#77018](https://claudeissues.com/issue/77018-expose-rate-limit-utilization-used-percentage-in-headless-contexts-stream-json-o)

### Inferences
- Best low-risk path for an orchestrator: run each job through `claude -p --output-format stream-json --verbose` and record the last `rate_limit_event.unifiedWindows` before and after the job. The values are fractions (0.09 = 9%), so a fraction with 2 decimals would give 1% steps and 3+ decimals would give about 0.1% steps. The actual number of digits has not been verified.
- A statusline script that appends `rate_limits` to a log file is a second sampling channel for interactive sessions. For `-p` runs the statusline is likely not rendered, which I did not confirm.
- Both channels can show the percentage of the whole account window, which also moves when other sessions, claude.ai or Cowork use quota. Jobs must be run serially, or on an otherwise idle account, to attribute deltas.

### Gaps
- No official documentation of `rate_limit_event` or `unifiedWindows`, and no confirmation of the minimum CLI version for `unifiedWindows` (2.1.283 is the only version cited).
- Unknown whether the statusline `used_percentage` is rounded to an integer or has decimals in practice, and whether hooks receive any `rate_limits` field. I found no documentation saying they do.

## 3. Response headers on Claude Code requests

### Takeaway
Each `/v1/messages` response made with a subscription OAuth token carries `anthropic-ratelimit-unified-*` headers, with utilization as a 0.0–1.0 float. These are the likely source for the other channels, and the captured values show many decimal places (reverse-engineered).

### Cited Findings
- REVERSE-ENGINEERED: headers seen include `anthropic-ratelimit-unified-5h-utilization` (example 0.25), `-7d-utilization` (0.71), `-5h-reset` and `-7d-reset` (epoch seconds), `-representative-claim`, `-overage-status`. A minimal request (`max_tokens: 1`, Haiku) to `/v1/messages` with the OAuth bearer token and `anthropic-beta: oauth-2025-04-20` returns them. — [Reverse-Engineering guide](https://apoorva87.github.io/RevEng101/UsageDashboard/Claude/docs/claude_oauth_guide.html)
- REVERSE-ENGINEERED: one proxy capture shows `anthropic-ratelimit-unified-5h-utilization: "0.018416969696969696"` and a 7-day value of about 0.737, with `representative-claim` set to `five_hour`. — [gist by andrew-kramer-inno](https://gist.github.com/andrew-kramer-inno/34f9303a5cc29a14af7c2e729b676fc9), as summarized by search (not opened in full)
- REVERSE-ENGINEERED: Claude Code reads these headers internally (a source dump of `claudeAiLimits.ts` reads `anthropic-ratelimit-unified-${abbrev}-utilization`, with a `surpassed-threshold` header). I could not verify the dump against an official release. — [tangled.org dump](https://tangled.org/nonbinary.computer/claude-code/blob/main/services/claudeAiLimits.ts)
- Per the bug thread, the `representative-claim` header names which window is binding. — [claude-code #12829](https://github.com/anthropics/claude-code/issues/12829)
- The author of one third-party tool says the API reports whole percentages only (ccmeter), which conflicts with the 0.0184... capture. — [ccmeter on PyPI](https://pypi.org/project/ccmeter/), as summarized by search

### Inferences
- The 0.0184... capture indicates headers carry a full float (about 6e-6 per step if they are not rounded server-side). If so, per-job attribution at 0.01% or finer is possible in principle. The conflict with ccmeter's claim is unresolved, so test it.
- Calling `/v1/messages` yourself spends a few tokens of quota and uses the OAuth token outside Claude Code (same ToS grey area as the usage endpoint). A local proxy (`ANTHROPIC_BASE_URL`) in front of Claude Code would read the headers without touching the token, but I did not research proxy support or its ToS standing.

### Gaps
- I did not open the gist or the issue threads with captured header values, so the decimal precision rests on one search summary.
- No official documentation of these headers.

## 4. ccusage, Claude-Code-Usage-Monitor and similar tools: how they estimate quota and how accurate they are

### Takeaway
Local-log tools (ccusage, Claude-Code-Usage-Monitor) compute token counts and a virtual dollar cost from `~/.claude/projects` JSONL files. They do not read the real quota, and their plan limits are guesses. They are useful for relative cost, not for percent-of-window.

### Cited Findings
- ccusage (npm) reports costs as virtual estimates from token counts and model pricing, with no accuracy guarantee. — [ccusage on npm](https://npmjs.com/package/ccusage)
- Claude-Code-Usage-Monitor plan ceilings are approximations that changed between versions (Pro about 7,000 tokens in one, about 44,000 in another). The default now infers limits from the user's history (P90), and the newer README marks the Team plan as unverified. — [Claude-Code-Usage-Monitor README](https://github.com/Maciek-roboblog/Claude-Code-Usage-Monitor)
- Local logs cannot see usage from claude.ai or Cowork, which share the same limits, so they under-count the window. — [ccmeter](https://pypi.org/project/ccmeter/), as summarized by search
- Some tools (cship, a PyPI "ccusage" 0.1.9, ai-usagebar, claude-usage) fetch real utilization via the usage endpoint instead. — [PyPI ccusage 0.1.9](https://pypi.org/project/ccusage/0.1.9/)
- I found no independent test of the accuracy of any log-based estimate.

### Inferences
- For the orchestrator, ccusage-style JSONL parsing is still valuable as the per-job token source (input, output, cache read and cache write tokens by model) that gets regressed against the quota deltas from sections 2 and 3.

### Gaps
- No measured error figures for any of these tools.

## 5. Estimating per-job quota: token weights calibrated against the windows

### Takeaway
There is no official formula. A community analysis found that cache reads weigh very little and that price-weighted tokens track utilization roughly, with wide scatter. A per-job estimate should be fitted on your own workload: measure fractional deltas on isolated runs, then regress against token counts by type and model.

### Cited Findings
- REVERSE-ENGINEERED: one analysis assumed API list prices as weights (Opus 4.6 per million tokens: input $5, output $25, cache write $6.25, cache read $0.50). Of 2.27B tokens in a week, 95.2% were cache reads and "utilization barely moved during cache-heavy sessions", so raw token counts do not work. The weights were an assumption, not confirmed. — [claudecodecamp](https://www.claudecodecamp.com/p/i-tried-to-reverse-engineer-claude-code-s-usage-limits)
- Same source: the implied 5-hour budget had median $164 over 63 reset cycles (P25–P75 $104–$272, range $3–$705), and the 7-day budget had median $1,378 over 8 sessions. The author calls this "rough order of magnitude, not a measurement" and lists error sources: prices may not match internal cost, the ceiling may shift with peak hours, thinking tokens are invisible to the proxy, and utilization may update in batches. — [claudecodecamp](https://www.claudecodecamp.com/p/i-tried-to-reverse-engineer-claude-code-s-usage-limits)
- Its method: use utilization drops at resets as boundaries, sum weighted cost per window, and filter to single-model intervals of at most 10 requests and 20 minutes. — [claudecodecamp](https://www.claudecodecamp.com/p/i-tried-to-reverse-engineer-claude-code-s-usage-limits)
- A feature request for per-session contribution to the 5h and 7d windows exists, so Anthropic does not provide it. — [claudeissues #29721](https://claudeissues.com/issue/29721-feature-request-per-session-usage-contribution-to-5h-and-7d-rate-limit-windows)

### Inferences
These are my proposals, not from any source.
- Model: delta_util(job) = a_in·in + a_out·out + a_cw·cache_write + a_cr·cache_read, fitted per model (Opus, Sonnet, Haiku), starting from list-price ratios as priors (output about 5x input, cache read about 0.1x input, cache write about 1.25x input).
- Experimental design: (1) idle the account, run nothing else; (2) read before and after utilization via stream-json (or the endpoint) around each job; (3) run N identical jobs per model, sized so each costs at least 1–2% (a 0.4% job needs a precision better than about 0.05%); (4) vary mix (output-heavy, input-heavy, cache-heavy) to identify the coefficients, then fit by non-negative least squares; (5) validate on held-out real jobs; (6) skip windows that reset mid-job; (7) re-calibrate periodically, since the ceiling may drift with peak hours.
- Once calibrated, per-job cost can be computed from the JSONL token counts alone, which also works for parallel jobs where before/after deltas cannot be attributed.
- Effects to check explicitly: the lead's effort level, fast mode, long-context surcharge, and whether quota updates lag the request (sample after a short delay).

### Gaps
- No published official weights, and no source on whether weights differ between plans (Pro, Max 5x, Max 20x).
- The blog's data came from one user and a proxy, so its dollar figures should not be reused as constants.
