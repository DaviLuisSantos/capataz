// English layer over ../orquestracao.ts, keyed by the same option paths.
const PLAN = 'Planning';
const EXPLORE = 'Exploration and research';
const REUSE = 'Plan reuse';
const CRITIC = 'Critic';
const ADVISOR = 'Advisor';
const QUESTIONS = 'Worker questions';
const SCOUT = 'Scout';
const REPRO = 'Reproduction test';
const STRENGTH = 'Test strength';
const RACE = 'Race';
const COSTS = 'Costs and limits';
const VISUAL = 'Visual critic';
const TEXT = 'Text critic';
const KINDS = 'Tools by kind of delivery';

export const EN: Record<string, { label?: string; description?: string; group?: string }> = {
  'Team.Profiles': { group: PLAN, label: 'Team profiles', description: 'Named seed or captain teams, members, roles and initial tasks. Repositories may override profiles in .capataz.json.' },
  'Team.ToolPolicies': { group: PLAN, label: 'Tools by role', description: 'Allowed and denied tool lists by team role. Denials take precedence.' },
  // Planning
  'Lead.Provider': { group: PLAN, label: 'Who plans (Lead)', description: 'The Lead is the agent that splits the request into steps before execution; choose its provider here.' },
  'Lead.Fallback': { group: PLAN, label: 'Backup planner', description: 'Provider that plans when the budget refuses the call to Claude; empty means there is no backup.' },
  'Lead.EscalationProvider': { group: PLAN, label: 'Planner on the second attempt', description: 'Provider used from the second planning attempt on, if the first one did not work.' },
  'Lead.Model': { group: PLAN, label: 'Planner model', description: 'Model the Lead uses to write the plan.' },
  'Lead.Effort': { group: PLAN, label: 'Planner effort', description: 'How much the Lead model reasons before delivering the plan.' },
  'Lead.EscalationModel': { group: PLAN, label: 'Model on the second attempt', description: 'Model used from the second planning attempt on.' },
  'Lead.EscalatePriorFailure': { group: PLAN, label: 'Escalate right after a failure without a plan', description: 'When planning a job that already failed running directly, starts with the second-attempt planner.' },
  'Lead.EscalateSkipPlanFailures': { group: PLAN, label: 'Escalate if direct execution fails', description: 'Allows escalating a change job that skipped planning and failed.' },
  'Lead.AutoSkipPlan': { group: PLAN, label: 'Skip the plan for trivial changes', description: 'A classifier decides whether the job runs directly, without planning, when the request does not say.' },
  'Lead.PlanSkipSignals': { group: PLAN, label: 'Require extra signals to skip the plan', description: 'A short change only skips the plan if the repository is already known and the request brings no new dependency.' },
  'Lead.KnownProjectMinJobs': { group: PLAN, label: 'Jobs for a repository to be known', description: 'How many approved change jobs a repository needs to count as known.' },
  'Lead.KnownProjectDays': { group: PLAN, label: 'Known repository window', description: 'How many days back approved jobs count toward the repository being known.' },
  'Lead.CodexModel': { group: PLAN, label: 'Planner model on Codex', description: 'Model used when Codex does the planning.' },
  'Lead.GeminiModel': { group: PLAN, label: 'Planner model on Gemini', description: "Model used when Gemini does the planning; empty uses Gemini's default model." },
  'Lead.DshModel': { group: PLAN, label: 'Planner model on Dsh', description: 'DeepSeek model used when Dsh does the planning.' },
  'Lead.FallbackModel': { group: PLAN, label: 'Claude backup model', description: 'Model passed to Claude as an alternative to the chosen model.' },
  'Lead.Executable': { group: PLAN, label: 'Planner executable', description: 'Command used to call Claude as the planner.' },
  'Lead.Lean': { group: PLAN, label: 'Plan in safe mode', description: 'Runs the Claude planner with the --safe-mode option.' },
  'Lead.ExcludeDynamicSections': { group: PLAN, label: 'Omit dynamic prompt sections', description: 'Runs the planner with --exclude-dynamic-system-prompt-sections.' },
  'Lead.GeminiGoogleSearch': { group: PLAN, label: 'Gemini can use Google Search', description: 'Lets the Gemini planner query Google Search when it needs to.' },

  // Exploration and research
  'Lead.Explorer': { group: EXPLORE, label: 'Explore the code before planning', description: 'Worker that reads the project and points out files, tests and risks to the Lead before the plan; empty turns it off.' },
  'Lead.WebResearch': { group: EXPLORE, label: 'Search the web before planning', description: 'When the request mentions external APIs, SDKs or versions, researches with Gemini before planning.' },
  'Lead.WebResearchMaxChars': { group: EXPLORE, label: 'Maximum size of the web research', description: 'How many characters of the web research go into the planner prompt.' },
  'Lead.ExplorerTrialRate': { group: EXPLORE, label: 'Fraction of jobs with exploration', description: 'Randomly drawn share of planned jobs that goes through exploration, to compare with and without it.' },
  'Lead.ExplorerSingleShot': { group: EXPLORE, label: 'Plan from the exploration report only', description: 'The first planning attempt runs without tools, using the exploration report; if it fails, the tools come back.' },
  'Lead.ExplorerMaxHandoffChars': { group: EXPLORE, label: 'Maximum size of the report', description: 'How many characters of the exploration report go into the planner prompt.' },
  'Lead.ExplorerMaxContextChars': { group: EXPLORE, label: 'Maximum file excerpts', description: 'How many characters of excerpts from the pointed-out files are read to plan without tools.' },
  'Lead.RepoMap': { group: EXPLORE, label: 'Send the repository map', description: "Includes a map of the repository's files in the planner prompt." },
  'Lead.RepoMapSymbols': { group: EXPLORE, label: 'Include symbols in the map', description: 'Adds a summary of public symbols to the map, when the file list fits within the limit.' },
  'Lead.RepoMapMaxChars': { group: EXPLORE, label: 'Maximum size of the map', description: 'Character limit of the repository map sent to the planner.' },

  // Plan reuse
  'Lead.ReusePlans': { group: REUSE, label: 'Reuse plans from identical jobs', description: 'Uses the plan of a job with the same request, commit, workers and model, without calling the Lead again.' },
  'Lead.ReusePlanDays': { group: REUSE, label: 'Lifetime of a reusable plan', description: 'How many days back a plan can be reused.' },
  'Lead.Primer': { group: REUSE, label: 'Cached base session (Claude)', description: 'Sends the fixed part of the prompt once per commit, and each planning run starts from it, reading from cache.' },
  'Lead.PrimerTtlMinutes': { group: REUSE, label: 'Base session lifetime', description: 'For how many minutes the base session is reused; keep it below the prompt cache duration.' },
  'Lead.StablePrefix': { group: REUSE, label: 'Keep the start of the prompt stable', description: "Keeps the beginning of the prompt the same across runs so the provider's cache can be reused." },
  'Lead.StreamPlan': { group: REUSE, label: 'Start before the plan is finished', description: 'Reads the plan while Claude writes it and starts independent subtasks as soon as they are ready.' },

  // Critic
  'Critic.Enabled': { group: CRITIC, label: 'Review the result with the Critic', description: 'The Critic is a second agent that checks the diff against the request, to find missing requirements.' },
  'Critic.Provider': { group: CRITIC, label: 'Who does the review', description: 'Provider used by the Critic.' },
  'Critic.FallbackProvider': { group: CRITIC, label: 'Backup reviewer', description: 'Alternative provider for the Critic, for when the main one cannot serve.' },
  'Critic.AutoRepairBlocking': { group: CRITIC, label: 'Fix serious findings automatically', description: 'When the Critic points out a blocking problem, automatic repair tries to fix it.' },
  'Critic.Model': { group: CRITIC, label: 'Critic model', description: 'Model used to review the diff.' },
  'Critic.MaxDiffChars': { group: CRITIC, label: 'Size of each reviewed part', description: 'How many characters of the diff go in each call to the Critic. A larger diff is reviewed in up to 8 parts.' },
  'Critic.Executable': { group: CRITIC, label: 'Critic executable', description: "Command used to call the Critic's provider." },
  'WaveReview.Enabled': { group: CRITIC, label: 'Review between subtask waves', description: 'Does an intermediate review for each wave of subtasks, without waiting for the whole job to finish.' },
  'WaveReview.MinSubtasks': { group: CRITIC, label: 'Minimum subtasks to review', description: 'The review between waves only runs on jobs with at least this number of subtasks.' },

  // Visual critic
  'VisualCritic.Enabled': { group: VISUAL, label: 'Review how the delivery looks', description: 'On jobs that produce images or video, a model looks at the frames and points out visual problems.' },
  'VisualCritic.Provider': { group: VISUAL, label: 'Who looks at the images', description: 'Provider used by the visual critic; it must accept images.' },
  'VisualCritic.FallbackProvider': { group: VISUAL, label: 'Backup visual reviewer', description: 'Alternative provider for the visual critic, for when the main one cannot serve.' },
  'VisualCritic.Model': { group: VISUAL, label: 'Visual critic model', description: "Model used for the visual review; empty uses the provider's default." },
  'VisualCritic.MaxImagePx': { group: VISUAL, label: 'Maximum image size', description: 'Longest side, in pixels, of the image sent to the model.' },
  'VisualCritic.TimeoutSeconds': { group: VISUAL, label: 'Maximum visual critic time', description: 'How long one visual review can take.' },

  // Text critic
  'TextCritic.Enabled': { group: TEXT, label: 'Review the text of the delivery', description: 'On jobs that deliver text or data, a model reads the files and checks them against the request. Without it, the delivery stays unverified.' },
  'TextCritic.Provider': { group: TEXT, label: 'Who reads the text', description: 'Provider used by the text critic.' },
  'TextCritic.FallbackProvider': { group: TEXT, label: 'Backup text reviewer', description: 'Alternative provider for the text critic, for when the main one cannot serve.' },
  'TextCritic.Model': { group: TEXT, label: 'Text critic model', description: "Model used for the text review; empty uses the provider's default." },
  'TextCritic.MaxInputChars': { group: TEXT, label: 'Maximum reading size', description: 'Characters of the request, the files and the attachments sent to the model; above it, the longest are cut.' },
  'TextCritic.TimeoutSeconds': { group: TEXT, label: 'Maximum text critic time', description: 'How long one text review can take.' },

  // Tools by kind of delivery
  'Kinds.Motion.CommandPolicy': { group: KINDS, label: 'Worker commands in video jobs', description: 'Whether the worker runs only the listed commands or any command.' },
  'Kinds.Motion.Commands': { group: KINDS, label: 'Allowed commands in video jobs', description: 'Beginnings of the commands the worker may run, such as ffprobe; when empty, it runs none.' },
  'Kinds.Motion.McpServers': { group: KINDS, label: 'MCP servers in video jobs', description: 'Servers the worker may use, among those the project already uses; when empty, none.' },
  'Kinds.Document.CommandPolicy': { group: KINDS, label: 'Worker commands in document jobs', description: 'Whether the worker runs only the listed commands or any command.' },
  'Kinds.Document.Commands': { group: KINDS, label: 'Allowed commands in document jobs', description: 'Beginnings of the commands the worker may run, such as ffprobe; when empty, it runs none.' },
  'Kinds.Document.McpServers': { group: KINDS, label: 'MCP servers in document jobs', description: 'Servers the worker may use, among those the project already uses; when empty, none.' },
  'Kinds.General.CommandPolicy': { group: KINDS, label: 'Worker commands in general jobs', description: 'Whether the worker runs only the listed commands or any command.' },
  'Kinds.General.Commands': { group: KINDS, label: 'Allowed commands in general jobs', description: 'Beginnings of the commands the worker may run, such as ffprobe; when empty, it runs none.' },
  'Kinds.General.McpServers': { group: KINDS, label: 'MCP servers in general jobs', description: 'Servers the worker may use, among those the project already uses; when empty, none.' },

  // Advisor
  'WorkerQuestions.Enabled': { group: QUESTIONS, label: 'Allow worker questions', description: 'The worker may ask whoever created the job while it works.' },
  'WorkerQuestions.TimeoutSeconds': { group: QUESTIONS, label: 'Time to answer', description: 'With no answer in this time, the worker goes on by itself.' },
  'WorkerQuestions.InjectCapatazMcp': { group: QUESTIONS, label: 'Give the worker the Capataz MCP', description: 'Gives the worker the Capataz MCP server, through which it asks.' },
  'Advisor.Enabled': { group: ADVISOR, label: 'Allow consulting the Advisor', description: 'The Advisor is a stronger model that the worker can consult, on demand, when in doubt.' },
  'Advisor.Model': { group: ADVISOR, label: 'Advisor model', description: "Model that answers the workers' questions." },
  'Advisor.Executable': { group: ADVISOR, label: 'Advisor executable', description: 'Command used to call Claude for Advisor consultations.' },

  // Scout
  'Scout.Enabled': { group: SCOUT, label: 'Enable the Scout', description: 'The Scout is a read pass over the project before direct tasks, so the worker starts already oriented.' },
  'Scout.Worker': { group: SCOUT, label: 'Scout worker', description: "Who does the reading; empty uses the policy's cheapest read-only worker." },
  'Scout.MaxHandoffChars': { group: SCOUT, label: 'Maximum size of the Scout report', description: "How many characters of the Scout's report are passed on to the worker." },

  // Reproduction test
  'Repro.Mode': { group: REPRO, label: 'Reproduction test (Repro)', description: 'Repro checks that the new tests fail without the fix, that is, that they reproduce the problem.' },
  'Repro.HoldOnCompileError': { group: REPRO, label: 'Hold the job if the test does not compile', description: 'Holds the job when the new tests do not even compile without the fix.' },

  // Test strength
  'TestStrength.Enabled': { group: STRENGTH, label: 'Check that the tests catch defects', description: 'When the request is to write tests, the code they cover is broken on purpose and the tests run on each break. It only informs: it does not fail the job.' },
  'TestStrength.MaxMutants': { group: STRENGTH, label: 'Maximum breaks', description: 'How many breaks are tried, with one test run for each.' },
  'TestStrength.TimeoutSeconds': { group: STRENGTH, label: 'Maximum time of the check', description: 'When it runs out, what was already measured stands; 0 means no limit.' },

  // Race
  'Race.MaxContestants': { group: RACE, label: 'Maximum workers in a race', description: 'In a race, several workers do the same task and the best result is kept; this is the maximum number of them.' },
  'Race.UseCritic': { group: RACE, label: 'Critic picks the winner', description: "Uses the Critic as the judge between the race's results." },
  'Race.ReproPerCandidate': { group: RACE, label: 'Reproduction test per contestant', description: 'If more than one result passes, the reproduction test runs for each contestant to help choose.' },
  'Race.TieTolerance': { group: RACE, label: 'Tie tolerance', description: 'Diffs whose size differs by up to this fraction count as a tie.' },

  // Costs and limits
  'Lead.MaxBudgetUsd': { group: COSTS, label: 'Cost cap per planning', description: 'Maximum spend of one call to the planner; 0 or empty means no cap.' },
  'Lead.MaxTurns': { group: COSTS, label: 'Maximum planner turns', description: 'How many turns the Lead can use to reach the plan; 0 means no limit.' },
  'Lead.ReplanOnMaxTurns': { group: COSTS, label: 'Ask for the plan when turns run out', description: 'If the Lead runs out of turns, it is called once more to answer with what it has already read.' },
  'Lead.TimeoutSeconds': { group: COSTS, label: 'Maximum planning time', description: 'How long one call to the planner can take.' },
  'Lead.GeminiFreeTimeoutSeconds': { group: COSTS, label: 'Wait for the free Gemini', description: 'Maximum wait for a plan from the free Gemini when there is a backup planner; 0 uses the normal time.' },
  'Lead.ExplorerTimeoutSeconds': { group: COSTS, label: 'Maximum exploration time', description: 'How long the exploration before the plan can take.' },
  'Critic.TimeoutSeconds': { group: COSTS, label: 'Maximum Critic time', description: 'How long one Critic review can take.' },
  'Advisor.MaxBudgetUsd': { group: COSTS, label: 'Cap per Advisor consultation', description: 'Maximum spend of one Advisor consultation; 0 or empty means no cap.' },
  'Advisor.MaxTurns': { group: COSTS, label: 'Maximum Advisor turns', description: 'How many turns the Advisor can use to answer one consultation.' },
  'Advisor.TimeoutSeconds': { group: COSTS, label: 'Maximum Advisor time', description: 'How long one Advisor consultation can take.' },
  'Scout.TimeoutSeconds': { group: COSTS, label: 'Maximum Scout time', description: "How long the Scout's reading can take." },
  'Lead.DshPrice.InputPerMillion': { group: COSTS, label: 'Dsh: input price per million', description: 'Price per million input tokens of the Dsh planner, used to compute the cost.' },
  'Lead.DshPrice.CachedInputPerMillion': { group: COSTS, label: 'Dsh: cached input price', description: 'Price per million input tokens read from cache on the Dsh planner.' },
  'Lead.DshPrice.OutputPerMillion': { group: COSTS, label: 'Dsh: output price per million', description: 'Price per million output tokens of the Dsh planner.' },
  'Lead.DshPrice.PeakMultiplier': { group: COSTS, label: 'Dsh: peak multiplier', description: "Factor applied to the Dsh planner's price during peak hours." },
  'Lead.DshPrice.PeakWindowsUtc': { group: COSTS, label: 'Dsh: peak hours (UTC)', description: "The Dsh planner's peak time ranges, in HH:mm-HH:mm format in UTC." },
  'Lead.DshPrice.PeakDays': { group: COSTS, label: 'Dsh: peak days', description: "Days on which the Dsh planner's peak hours apply." },
  'Critic.MaxParallelParts': { group: CRITIC, label: 'Parts reviewed in parallel', description: 'How many parts of a large diff the Critic reviews at once.' },
  'SpeculativeReview': { group: CRITIC, label: 'Review during verification', description: 'Runs the Critic and the repro check alongside the integration verification instead of after it.' },
  'Lead.LexicalSingleShot': { group: EXPLORE, label: 'Plan from a word search', description: 'The plan comes from one call without tools, with the files that a search for the words of the request points to.' },
  'ContextPacket.Enabled': { group: EXPLORE, label: 'Send the files to the subtask', description: 'Puts the contents of the files the subtask will change into the worker prompt.' },
  'ContextPacket.MaxChars': { group: EXPLORE, label: 'Maximum size of the file packet', description: 'How many characters of files, in total, go into the prompt of a subtask.' },
  'ContextPacket.MaxFileChars': { group: EXPLORE, label: 'Maximum characters per file', description: 'How many characters of each file go into the packet.' },
  'Hedge.Enabled': { group: COSTS, label: 'Second call when slow', description: 'When a model call is slow, starts another and keeps the first good answer.' },
  'Hedge.AfterSeconds': { group: COSTS, label: 'Wait before the second call', description: 'Seconds without an answer before the second call starts.' },
  'Swarm.Mode': { group: PLAN, label: 'Split the work in parallel', description: 'Automatic: uses the history of the repository so that files that change together are not separated, and runs in parallel only when the gain is worth it; otherwise, one subtask at a time. On: always in parallel, with the same check. Off: follows the plan as the Lead wrote it.' },
  'Swarm.MaxImplementers': { group: PLAN, label: 'Most subtasks at the same time', description: 'How many subtasks of one job can run together when the parallel split is not off.' },
  'Swarm.Approval': { group: PLAN, label: 'Team plan approval', description: 'automatic runs the plan immediately; staged waits for review and approval.' },
  'Swarm.MaxMembers': { group: PLAN, label: 'Most team members', description: 'The member limit per team.' },
  'Swarm.MemberMaxDepth': { group: PLAN, label: 'Member delegation depth', description: 'How many levels of delegation a member may create. Zero disables it.' },
  'Swarm.SlashCommand': { group: PLAN, label: '/team command', description: 'Allows starting teams with /team in interactive sessions.' },
  'Swarm.MailboxEnabled': { group: PLAN, label: 'Member messages', description: 'Enables direct messages between team members.' },
  'Swarm.MaxReviewRounds': { group: PLAN, label: 'Most review rounds', description: 'How many review rounds may run before requesting human input.' },
  'Swarm.Explorers': { group: EXPLORE, label: 'Explorers before the plan', description: 'With the parallel split on or automatic, how many workers read the project at the same time before the plan, each looking for one thing. Free ones go first. Zero turns it off.' },
  'Swarm.MinSpeedup': { group: PLAN, label: 'Least gain to split', description: 'In automatic mode, how many times faster the plan must be able to get to run in parallel.' },
  'Swarm.MaxAmendments': { group: PLAN, label: 'Plan changes during the job', description: 'With the parallel split on or automatic, how many times the plan may change while the job runs: more files for a subtask, or new subtasks for what was missing. Zero turns it off.' },
  'Swarm.MaxAddedSubtasks': { group: PLAN, label: 'Subtasks added during the job', description: 'The most subtasks those changes add to a job.' },
  'Swarm.OutOfScope': { group: PLAN, label: 'Change outside the scope', description: 'What to do when a subtask changes files it did not declare: only tell it, or make the ones that have not started and use the same files wait for it.' },
  'Swarm.PartialDelivery': { group: PLAN, label: 'Deliver what passed', description: 'When some subtasks fail, delivers the ones that passed, marked as partial and never merged automatically; what is missing can be run later.' },
};
