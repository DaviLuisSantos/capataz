// English layer over ../provedores.ts, keyed by the same option paths.
export const EN: Record<string, { label?: string; description?: string; group?: string }> = {
  // Claude Code CLI
  'ClaudeWorker.Model': {
    group: 'Models',
    label: 'Default model',
    description: 'Model used by the Claude Code workers.',
  },
  'ClaudeWorker.ChatModel': {
    group: 'Models',
    label: 'Chat model',
    description: 'Claude model used in a chat when no model is requested; empty = the default model.',
  },
  'ClaudeWorker.ChatEffort': {
    group: 'Models',
    label: 'Chat effort',
    description: 'Effort used in a chat when none is requested (low, medium, high, xhigh or max); empty = the Claude Code default.',
  },
  'ClaudeWorker.FallbackModel': {
    group: 'Models',
    label: 'Fallback model',
    description: 'Alternative model passed to Claude Code for when the default model cannot serve the request.',
  },
  'ClaudeWorker.Executable': {
    group: 'Access',
    label: 'Claude Code executable',
    description: 'Command or path of the program used to start Claude Code.',
  },
  'ClaudeWorker.AllowWebSearch': {
    group: 'Access',
    label: 'Allow web search (chat/question)',
    description: 'Allows only the WebSearch tool on Claude in chat or question mode when enabled on the message; WebFetch remains denied.',
  },
  'ClaudeWorker.MaxBudgetUsd': {
    group: 'Limits',
    label: 'Spending cap per run',
    description: 'When the cap is reached, the run ends and hands over the partial work for verification; empty = no cap.',
  },
  'ClaudeWorker.MaxTurns': {
    group: 'Limits',
    label: 'Maximum turns per run',
    description: 'Maximum number of Claude Code turns in one run; empty = no limit set here.',
  },
  'ClaudeWorker.TimeoutSeconds': {
    group: 'Limits',
    label: 'Time limit per run',
    description: 'Maximum time for one Claude Code run.',
  },
  'ClaudeWorker.Lean': {
    group: 'Performance',
    label: 'Lean mode',
    description: 'Starts Claude Code with the lean configuration, with less additional context.',
  },
  'ClaudeWorker.StablePrefix': {
    group: 'Performance',
    label: 'Stable prompt prefix',
    description: "Keeps the start of the prompt identical between runs so the provider's cache is reused.",
  },
  'ClaudeWorker.ResumeSessions': {
    group: 'Performance',
    label: 'Resume session from previous turn',
    description: 'When enabled (default), the chat resumes the agent session from the previous turn instead of starting from scratch.',
  },
  'ClaudeWorker.LiveSessions': {
    group: 'Performance',
    label: 'Keep the conversation open',
    description: "Keeps the conversation's Claude process alive between messages: the next answer does not wait for Claude and the MCP servers to start again. Needs \"Resume session from previous turn\".",
  },
  'ClaudeWorker.LiveIdleSeconds': {
    group: 'Performance',
    label: 'Close an idle conversation after (s)',
    description: 'Time without a new message before the conversation process is closed. The next message resumes the session in a new process.',
  },
  // OpenAI Codex CLI
  'CodexExecutable': {
    group: 'Access',
    label: 'Codex executable',
    description: 'Command or path of the program used to start Codex.',
  },
  'CodexUseAppServer': {
    group: 'Performance',
    label: 'Use persistent process',
    description: 'Runs the Codex workers and quota reading in a single process that is kept warm.',
  },
  'CodexAppServerReuseThreads': {
    group: 'Performance',
    label: 'Reuse conversations within a job',
    description: 'Consecutive runs of the same job, worktree and model continue the same conversation and benefit from the cache.',
  },
  'CodexAppServerIdleSeconds': {
    group: 'Performance',
    label: 'Persistent process idle time',
    description: 'How long the Codex process stays alive while unused.',
  },
  'CodexPrice.InputPerMillion': {
    group: 'Prices',
    label: 'Input price (1M tokens)',
    description: 'Price in dollars per million input tokens, used to estimate the equivalent cost of the Codex workers.',
  },
  'CodexPrice.CachedInputPerMillion': {
    group: 'Prices',
    label: 'Cached input price (1M tokens)',
    description: 'Price in dollars per million input tokens read from the cache, used to estimate the equivalent cost of the Codex workers.',
  },
  'CodexPrice.OutputPerMillion': {
    group: 'Prices',
    label: 'Output price (1M tokens)',
    description: 'Price in dollars per million output tokens, used to estimate the equivalent cost of the Codex workers.',
  },
  'CodexPrice.PeakMultiplier': {
    group: 'Prices',
    label: 'Peak-hour multiplier',
    description: 'Factor applied to the prices within the peak windows and peak days.',
  },
  'CodexPrice.PeakWindowsUtc': {
    group: 'Prices',
    label: 'Peak windows (UTC)',
    description: 'Time ranges in UTC, in HH:mm-HH:mm format, during which the peak multiplier applies.',
  },
  'CodexPrice.PeakDays': {
    group: 'Prices',
    label: 'Peak days',
    description: 'Days of the week on which the peak windows apply.',
  },
  // Anthropic (API billed per use)
  'Anthropic.Enabled': {
    group: 'Access',
    label: 'Enable the Anthropic API',
    description: 'Allows Claude billed per use, with a key of its own, in the roles you choose it for. It does not use the subscription.',
  },
  'Anthropic.ApiKeyVariable': {
    group: 'Access',
    label: 'Key environment variable',
    description: 'Name of the environment variable the API key is read from.',
  },
  'Anthropic.MonthlyLimitUsd': {
    group: 'Limits',
    label: 'Monthly spend limit (US$)',
    description: 'Once reached, no new call starts until the month turns (UTC). Empty = no limit.',
  },
  'Anthropic.MaxRunUsd': {
    group: 'Limits',
    label: 'Limit per code run (US$)',
    description: 'The run stops when it reaches this amount. Empty = up to the monthly limit.',
  },
  'Anthropic.AutoSelectModel': {
    group: 'Models',
    label: 'Choose the model by task',
    description: 'Uses the fast, balanced or main model depending on the task; off = always the main model.',
  },
  'Anthropic.FastModel': {
    group: 'Models',
    label: 'Fast model',
    description: 'Model of the fast tier; empty = the main model. The model for short texts takes its place when set.',
  },
  'Anthropic.BalancedModel': {
    group: 'Models',
    label: 'Balanced model',
    description: 'Model of the balanced tier; empty = the main model.',
  },
  'Anthropic.Model': {
    group: 'Models',
    label: 'Main model (strong)',
    description: 'Model of the strong tier; the only one used when choosing by task is off, except for the short texts model.',
  },
  'Anthropic.TextModel': {
    group: 'Models',
    label: 'Model for short texts',
    description: 'Model for the router, titles, memory, instructions and the fast tier; empty = the fast model, or the main model for short texts when choosing by task is off.',
  },
  // Google Gemini (REST API)
  'Gemini.Enabled': {
    group: 'Access',
    label: 'Enable Google Gemini',
    description: 'Allows the Google Gemini API to be used.',
  },
  'Gemini.ApiKeyVariable': {
    group: 'Access',
    label: 'Key environment variable',
    description: 'Name of the environment variable the Gemini API key is read from.',
  },
  'Gemini.BaseUrl': {
    group: 'Access',
    label: 'API address',
    description: 'Base URL for calls to the Gemini API.',
  },
  'Gemini.Model': {
    group: 'Models',
    label: 'Main model',
    description: 'Gemini model used by default.',
  },
  'Gemini.ChatModel': {
    group: 'Models',
    label: 'Chat model',
    description: 'Gemini model used in a chat when no model is requested; empty = the main model.',
  },
  'Gemini.ModelRotation': {
    group: 'Models',
    label: 'Rotate between models',
    description: 'When a model fails for a reason unrelated to the account, try the next one on the list.',
  },
  'Gemini.RotationModels': {
    group: 'Models',
    label: 'Rotation models',
    description: 'Models to try, in order; empty = the free tier models, except gemma.',
  },
  'Gemini.RouterModel': {
    group: 'Models',
    label: 'Router model',
    description: 'Gemini model used for routing calls.',
  },
  'Gemini.CriticModel': {
    group: 'Models',
    label: 'Critic model',
    description: "Gemini model used for the critic's reviews.",
  },
  'Gemini.ResearchModel': {
    group: 'Models',
    label: 'Web research model',
    description: 'Gemini model used for research with Google Search.',
  },
  'Gemini.RouterEffort': {
    group: 'Models',
    label: 'Router reasoning',
    description: "Reasoning level for routing calls; empty = the model's default.",
  },
  'Gemini.CriticEffort': {
    group: 'Models',
    label: 'Critic reasoning',
    description: "Reasoning level for critic calls; empty = the model's default.",
  },
  'Gemini.FreeTierOnly': {
    group: 'Limits',
    label: 'Free models only',
    description: 'Only sends the models on the free list to the API, to avoid accidental charges in AI Studio.',
  },
  'Gemini.FreeModels': {
    group: 'Limits',
    label: 'Models allowed in free mode',
    description: 'Models served by the free tier, matched by the start of the name, ignoring case.',
  },
  'Gemini.FreeLimits.gemini-4-hydrogen.RequestsPerMinute': {
    group: 'Limits',
    label: 'Gemini 4 Hydrogen: requests per minute',
    description: 'Requests-per-minute limit of this model on the free tier.',
  },
  'Gemini.FreeLimits.gemini-4-hydrogen.TokensPerMinute': {
    group: 'Limits',
    label: 'Gemini 4 Hydrogen: tokens per minute',
    description: 'Tokens-per-minute limit of this model on the free tier.',
  },
  'Gemini.FreeLimits.gemini-4-hydrogen.RequestsPerDay': {
    group: 'Limits',
    label: 'Gemini 4 Hydrogen: requests per day',
    description: 'Requests-per-day limit of this model on the free tier.',
  },
  'Gemini.TimeoutSeconds': {
    group: 'Limits',
    label: 'Time limit per call',
    description: 'Maximum time to wait for a call to Gemini.',
  },
  'Gemini.FirstAnswerSeconds': {
    group: 'Limits',
    label: 'Wait for the first answer',
    description: 'How long a streaming call waits for the first answer when there is another model to try; 0 = no limit of its own.',
  },
  'Gemini.Price.InputPerMillion': {
    group: 'Prices',
    label: 'Input price (1M tokens)',
    description: 'Price in dollars per million input tokens, used to estimate the cost of Gemini.',
  },
  'Gemini.Price.CachedInputPerMillion': {
    group: 'Prices',
    label: 'Cached input price (1M tokens)',
    description: 'Price in dollars per million input tokens read from the cache, used to estimate the cost of Gemini.',
  },
  'Gemini.Price.OutputPerMillion': {
    group: 'Prices',
    label: 'Output price (1M tokens)',
    description: 'Price in dollars per million output tokens, used to estimate the cost of Gemini.',
  },
  'Gemini.Price.PeakMultiplier': {
    group: 'Prices',
    label: 'Peak-hour multiplier',
    description: 'Factor applied to the prices within the peak windows and peak days.',
  },
  'Gemini.Price.PeakWindowsUtc': {
    group: 'Prices',
    label: 'Peak windows (UTC)',
    description: 'Time ranges in UTC, in HH:mm-HH:mm format, during which the peak multiplier applies.',
  },
  'Gemini.Price.PeakDays': {
    group: 'Prices',
    label: 'Peak days',
    description: 'Days of the week on which the peak windows apply.',
  },
  // OpenRouter
  'OpenRouter.Enabled': {
    group: 'Access',
    label: 'Enable OpenRouter',
    description: 'Allows the OpenRouter API to be used.',
  },
  'OpenRouter.ApiKeyVariable': {
    group: 'Access',
    label: 'Key environment variable',
    description: 'Name of the environment variable the OpenRouter key is read from.',
  },
  'OpenRouter.BaseUrl': {
    group: 'Access',
    label: 'API address',
    description: 'Base URL for calls to the OpenRouter API.',
  },
  'OpenRouter.Models': {
    group: 'Models',
    label: 'Model queue',
    description: 'Models tried in order; the next one takes over when one is unavailable or rate limited.',
  },
  'OpenRouter.RouterModel': {
    group: 'Models',
    label: 'Router model',
    description: 'OpenRouter model used for routing calls.',
  },
  'OpenRouter.CriticModel': {
    group: 'Models',
    label: 'Critic model',
    description: "OpenRouter model used for the critic's reviews.",
  },
  'OpenRouter.VisionModels': {
    group: 'Models',
    label: 'Models that accept images',
    description: 'Calls with images only go to one of these models; empty means OpenRouter gets no images.',
  },
  'OpenAiCompatible.groq.VisionModels': {
    label: 'Models that accept images',
    description: 'Calls with images only go to one of these models; empty means Groq gets no images.',
  },
  'OpenAiCompatible.cerebras.VisionModels': {
    label: 'Models that accept images',
    description: 'Calls with images only go to one of these models; empty means Cerebras gets no images.',
  },
  'OpenAiCompatible.nvidia.VisionModels': {
    label: 'Models that accept images',
    description: 'Calls with images only go to one of these models; empty means NVIDIA NIM gets no images.',
  },
  'OpenRouter.DailyFreeLimit': {
    group: 'Limits',
    label: 'Daily free limit',
    description: 'Number of free requests per day considered available on the account.',
  },
  'OpenRouter.MaxRequestsPerMinute': {
    group: 'Limits',
    label: 'Per-minute limit',
    description: 'Maximum number of requests per minute sent to OpenRouter.',
  },
  'OpenRouter.SyncKeyEndpoint': {
    group: 'Limits',
    label: 'Read the quota from the account',
    description: "Syncs the used and remaining quota with the key's data on OpenRouter.",
  },
  'OpenRouter.TimeoutSeconds': {
    group: 'Limits',
    label: 'Time limit per call',
    description: 'Maximum time to wait for a call to OpenRouter.',
  },
  // Ollama
  'Ollama.Enabled': {
    group: 'Access',
    label: 'Enable local Ollama',
    description: 'Allows an Ollama server to be used for short, low-cost tasks.',
  },
  'Ollama.BaseUrl': {
    group: 'Access',
    label: 'Ollama server address',
    description: 'URL where the Ollama server responds.',
  },
  'Ollama.Model': {
    group: 'Models',
    label: 'Default model',
    description: 'Ollama model used for the calls.',
  },
  'Ollama.Think': {
    group: 'Models',
    label: 'Reasoning mode',
    description: 'Turns on reasoning mode (think) in calls to Ollama.',
  },
  'Ollama.TimeoutSeconds': {
    group: 'Limits',
    label: 'Time limit per call',
    description: 'Maximum time to wait for a response from Ollama.',
  },
  'Ollama.KeepAlive': {
    group: 'Performance',
    label: 'Time the model stays in memory',
    description: 'How long Ollama keeps the model loaded after a call.',
  },
  'Ollama.NumCtx': {
    group: 'Performance',
    label: 'Context window',
    description: 'Context window size requested from Ollama.',
  },
  // OpenCode CLI
  'OpenCode.Enabled': {
    group: 'Access',
    label: 'Enable OpenCode',
    description: 'Enables the worker that runs through the OpenCode CLI.',
  },
  'OpenCode.Executable': {
    group: 'Access',
    label: 'OpenCode executable',
    description: 'Command or path of the program used to start OpenCode.',
  },
  'OpenCode.Arguments': {
    group: 'Access',
    label: 'Extra arguments',
    description: 'Additional arguments passed to OpenCode.',
  },
  'OpenCode.Models': {
    group: 'Models',
    label: 'Models in order of preference',
    description: 'Models used by OpenCode, tried in list order.',
  },
  'OpenCode.TimeoutSeconds': {
    group: 'Limits',
    label: 'Time limit per run',
    description: 'Maximum time for one OpenCode run.',
  },
  'OpenCode.IdleTimeoutSeconds': {
    group: 'Limits',
    label: 'Maximum time without a response',
    description: 'If a model goes this long without producing output, the next one on the list takes over; 0 = off.',
  },
  'OpenCode.FirstOutputTimeoutSeconds': {
    group: 'Limits',
    label: 'Maximum time until the first response',
    description: 'If a model does not start answering within this time, the next one on the list takes over; 0 = the maximum time without a response applies.',
  },
  'OpenCode.MaxContextTokens': {
    group: 'Limits',
    label: 'Maximum context',
    description: 'Context size, in tokens, assumed for the OpenCode models.',
  },
  // Free models over HTTP
  'FreeHttp.Enabled': {
    group: 'HTTP worker',
    label: 'Enable the HTTP worker',
    description: 'Turns on the free-http worker, which calls the free models straight through their API, without a CLI. An alternative to OpenCode.',
  },
  'FreeHttp.Models': {
    group: 'HTTP worker',
    label: 'Models in order of preference',
    description: 'Each as provider/model. The provider is openrouter or one of the OpenAI-compatible ones, enabled and with a key. From OpenRouter, only free models.',
  },
  'FreeHttp.TimeoutSeconds': {
    group: 'HTTP worker',
    label: 'Time limit per run',
    description: 'Maximum time for one run of the HTTP worker.',
  },
  'FreeHttp.MaxTurns': {
    group: 'HTTP worker',
    label: 'Maximum answers per run',
    description: 'How many answers one run may ask of the models. At the limit, what it changed is kept and goes to verification.',
  },
  'FreeHttp.FirstTokenTimeoutSeconds': {
    group: 'HTTP worker',
    label: 'Maximum time until the answer starts',
    description: 'If a model does not start answering within this time, the next one on the list takes over; 0 = the maximum silence applies.',
  },
  'FreeHttp.InterTokenTimeoutSeconds': {
    group: 'HTTP worker',
    label: 'Maximum silence in the middle of an answer',
    description: 'If a model stops answering for this long, the next one on the list takes over; 0 = no limit.',
  },
  'FreeHttp.MaxContextTokens': {
    group: 'HTTP worker',
    label: 'Maximum context',
    description: 'Context size, in tokens, assumed for the models of the HTTP worker. Close to it, old tool results leave the conversation.',
  },
  'FreeHttp.HarnessProfile': {
    group: 'HTTP worker',
    label: 'Help from the tools',
    description: 'compact-anchored: edits by checked line numbers and compiles after each round of edits. frontier: edits by exact text and compiles only when the model asks.',
  },
  'FreeHttp.FrontierFamilies': {
    group: 'HTTP worker',
    label: 'Families that always use frontier',
    description: 'Model families (openai, google, qwen...) that get the frontier profile whatever the option above says.',
  },
  // DeepSeek
  'Dsh.Model': {
    group: 'Models',
    label: 'Default model',
    description: 'Model used by the DeepSeek workers.',
  },
  'Dsh.Executable': {
    group: 'Access',
    label: 'DeepSeek executable',
    description: 'Command or path of the program used to start the DeepSeek worker.',
  },
  'Dsh.ApiKeyVariable': {
    group: 'Access',
    label: 'Key environment variable',
    description: 'Name of the environment variable holding the DeepSeek key; without it the balance is not read.',
  },
  'Dsh.BalanceUrl': {
    group: 'Access',
    label: 'Balance lookup address',
    description: 'URL queried to read the DeepSeek account balance.',
  },
  'Dsh.CheckBalance': {
    group: 'Limits',
    label: 'Check balance before running',
    description: 'Reads the balance before offering or starting DeepSeek; an account without balance is left out.',
  },
  'Dsh.MinBalance': {
    group: 'Limits',
    label: 'Minimum balance',
    description: 'With a total balance equal to or below this value, the account is considered empty.',
  },
  'Dsh.BalanceCacheSeconds': {
    group: 'Limits',
    label: 'Balance reading lifetime',
    description: 'How long a balance reading is reused before querying again.',
  },
  'Dsh.MaxSteps': {
    group: 'Limits',
    label: 'Maximum steps',
    description: 'Maximum number of steps in one DeepSeek run.',
  },
  'Dsh.Price.InputPerMillion': {
    group: 'Prices',
    label: 'Input price (1M tokens)',
    description: 'Price in dollars per million input tokens, used to estimate the cost of the DeepSeek workers.',
  },
  'Dsh.Price.CachedInputPerMillion': {
    group: 'Prices',
    label: 'Cached input price (1M tokens)',
    description: 'Price in dollars per million input tokens read from the cache, used to estimate the cost of the DeepSeek workers.',
  },
  'Dsh.Price.OutputPerMillion': {
    group: 'Prices',
    label: 'Output price (1M tokens)',
    description: 'Price in dollars per million output tokens, used to estimate the cost of the DeepSeek workers.',
  },
  'Dsh.Price.PeakMultiplier': {
    group: 'Prices',
    label: 'Peak-hour multiplier',
    description: 'Factor applied to the prices within the peak windows and peak days.',
  },
  'Dsh.Price.PeakWindowsUtc': {
    group: 'Prices',
    label: 'Peak windows (UTC)',
    description: 'Time ranges in UTC, in HH:mm-HH:mm format, during which the peak multiplier applies.',
  },
  'Dsh.Price.PeakDays': {
    group: 'Prices',
    label: 'Peak days',
    description: 'Days of the week on which the peak windows apply.',
  },
  // GitHub Copilot CLI
  'Copilot.Enabled': {
    group: 'Access',
    label: 'Enable GitHub Copilot',
    description: 'Enables the worker that runs through the GitHub Copilot CLI.',
  },
  'Copilot.Executable': {
    group: 'Access',
    label: 'Copilot executable',
    description: 'Command or path of the program used to start Copilot.',
  },
  'Copilot.Arguments': {
    group: 'Access',
    label: 'Extra arguments',
    description: 'Additional arguments passed to Copilot when starting it.',
  },
  'Copilot.Model': {
    group: 'Models',
    label: 'Model',
    description: 'Model requested from Copilot; empty leaves the choice to Copilot itself.',
  },
  'Copilot.MaxAiCredits': {
    group: 'Limits',
    label: 'AI credits per run',
    description: 'Cap on AI credits per run (minimum 30); empty = no cap.',
  },
  'Copilot.TimeoutSeconds': {
    group: 'Limits',
    label: 'Time limit per run',
    description: 'Maximum time for one Copilot run.',
  },
  // Antigravity
  'Antigravity.Executable': {
    group: 'Access',
    label: 'Antigravity executable',
    description: 'Command or path of the program used to start Antigravity.',
  },
  'Antigravity.TimeoutSeconds': {
    group: 'Limits',
    label: 'Time limit per run',
    description: 'Maximum time for one Antigravity run.',
  },
  'Antigravity.Pooled': {
    group: 'Performance',
    label: 'Keep processes warm',
    description: 'Keeps one process open per profile between runs, so the response starts sooner.',
  },
  'Antigravity.IdleSeconds': {
    group: 'Performance',
    label: 'Process idle time',
    description: 'How long a warm process stays alive while unused.',
  },
  'Gemini.FirstTokenTimeoutSeconds': { group: 'Limits', label: 'Wait for the first token', description: 'How long a call waits for the first piece of the answer before trying something else; 0 = no limit of its own.' },
  'OpenRouter.FirstTokenTimeoutSeconds': { group: 'Limits', label: 'Wait for the first token', description: 'How long a call waits for the first piece of the answer before trying something else; 0 = no limit of its own.' },
  'OpenRouter.SseFirstTokenTimeoutSeconds': { group: 'Limits', label: 'Wait for the first token in a CLI', description: 'How long a free model used by OpenCode may take to start answering before another one is tried; 0 = the limit below.' },
  'OpenRouter.SseInterTokenTimeoutSeconds': { group: 'Limits', label: 'Silence in the middle of the answer', description: 'How long a free model used by OpenCode may stop in the middle of its answer before it is cut and another one tried; 0 = no limit.' },
  'OpenRouter.FallbackModels': { group: 'Models', label: 'Models OpenRouter may switch to', description: 'Free models OpenRouter itself uses when the one OpenCode asked for does not answer. At most two are sent.' },
};
