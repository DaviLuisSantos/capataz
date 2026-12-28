using System.Text;

namespace Capataz.Core.Jobs;

/// <summary>
/// The lead prompt, ordered so that the longest possible prefix is identical between jobs of the same repository
/// (provider prompt caches match by prefix): fixed rules, answer format, repository map, then everything that
/// changes per job (workers, signals, build command), the request and the previous error last.
/// </summary>
public static class LeadPrompt
{
    /// <summary>Marks where the stable prefix ends: the dynamic part of the prompt starts after the repository map.</summary>
    public const string DynamicSectionHeader = "Job-specific constraints:";

    /// <summary>Appended when the previous attempt hit the turn limit.</summary>
    public const string OutOfTurnsInstruction =
        "You ran out of turns on the previous attempt. Do not explore any further and call no tools: produce the plan now from what you already know and the repository map, naming the files you are confident about.";

    /// <summary>Title of the files found by <see cref="LexicalPrefetch"/>, which the request did not name.</summary>
    public const string LikelyFilesHeader = "## Likely relevant files (found by searching the repository for words of the request)";

    public static string Build(LeadRequest request) =>
        request.Amendment is null ? StablePrefix(request) + JobPart(request) : AmendmentPrompt.Build(request);

    /// <summary>
    /// Sections 1 to 3 (rules, answer format, repository map): the same for every job of one repository at one commit.
    /// <see cref="ClaudeLead"/> sends it alone in a primer session (<see cref="LeadOptions.Primer"/>).
    /// </summary>
    public static string StablePrefix(LeadRequest request)
    {
        var sb = new StringBuilder();
        // Told to search, a model without tools plans the search, or fills the format with nothing.
        var tools = !request.NoTools;

        // 1. Fixed rules, the same for every job and every worker.
        sb.AppendLine(tools
            ? "You are the technical lead of a small team of coding agents. Inspect the repository in the current directory (read-only) and break the job below into subtasks. Do not edit anything."
            : "You are the technical lead of a small team of coding agents. Break the job below into subtasks. You have no tools and this is your only answer: you cannot open, search or run anything, and all you will ever know about the repository is in this message.");
        sb.AppendLine();
        sb.AppendLine("Rules:");
        sb.AppendLine("- Coupled changes are ONE subtask. A rename, a moved or renamed type, a changed signature used across files, or anything where a part of the edits does not compile without the rest: set \"atomic\": true and return exactly ONE subtask whose \"files\" lists every file involved. Otherwise set \"atomic\": false.");
        sb.AppendLine("- Each subtask is built on its own before integration. Set \"verifyAlone\": false only for a subtask that cannot compile until other subtasks are merged (it is then checked only at integration); otherwise true.");
        sb.AppendLine("- Subtasks that can run in parallel must NOT touch the same files. If two subtasks need the same file, make one depend on the other via dependsOn.");
        sb.AppendLine("- \"files\" must list every file the subtask creates or edits (paths relative to the repository root, using forward slashes).");
        sb.AppendLine("- Each subtask needs a short unique id, a title, a self-contained description (the worker sees only its own subtask, the job prompt and the earlier conversation, when there is one), and an acceptance criterion.");
        sb.AppendLine("- Keep each description short, under 900 characters: do not restate the job (the worker already has it), do not paste code beyond signatures, and point to an example file instead of describing what it shows.");
        sb.AppendLine(!tools
            ? "- Plan with what this message gives you. When you cannot see a detail (a line, a signature, the exact file), choose the most likely path of the repository map or of the job, and tell the worker in the description what to look up before editing: the workers do have the repository."
            : "- Explore only as far as needed to name files and signatures: search first, read the relevant part of a large file instead of all of it, ask for several reads in the same turn, and write no text between tool calls.");
        sb.AppendLine("- The job may be followed by the earlier conversation it continues. Use it to resolve what the job refers to, cover every item the job asks for, and name in each description the items that subtask handles.");
        // Each of these comes from a delivery that passed build and tests and still missed what was asked.
        sb.AppendLine("- Pass every requirement of the job, and of the GitHub issues behind it, to the workers with its exact conditions (order such as \"before X\", \"never\", limits). Do not weaken one; if part of it cannot be met, say so in the summary. When a subtask implements an issue, cite it as #N in its description: the issue text is then attached for the worker.");
        sb.AppendLine("- The acceptance criterion names each of those conditions and how each is verified. Tests by risk: bug fixes (with a reproduction test), domain logic, parsers, concurrency, security and contracts need 1 to 3 short, direct tests; UI/CSS, copy, config, simple wiring and pure refactors already covered by existing tests need no new tests, only validation by compilation and the existing tests they impact. A test of the failure path does not prove an order or limit on the success path.");
        sb.AppendLine("- When a behaviour changes or gains an option, " + (tools ? "search for" : "name") + " every public entry point that has it (overloads, single-item and batch variants, interfaces) and every document that describes it, and include them: each caller must be able to reach both the new and the previous behaviour.");
        sb.AppendLine("- When the job says \"every\", \"all\", \"everywhere\" or \"across the interface\", or replaces how something is shown or computed, first " + (tools ? "search for" : "list") + " ALL the places it happens today (every page, component, query and message), and put the complete list in the files and the description. A place you leave out on purpose is named in the summary with the reason.");
        sb.AppendLine("- Check what is already done at the base commit before planning it, and plan only what is missing. When a sort, filter or calculation uses a field that can be null or empty, say in the description what happens with those rows.");
        sb.AppendLine("- Every security or privacy requirement (masking, authorization, secrets, personal data) is an acceptance criterion of a subtask, with the real names and formats the data arrives in (" + (tools ? "read them in the code and the docs" : "or have the worker read them in the code") + "; an existing list of sensitive fields was made for another input and may not have them: name the ones to add) and a test that fails if it leaks. When several subtasks build one feature, the last of them has an acceptance criterion that exercises the whole path, not only its own part.");
        sb.AppendLine("- When the job asks for tests, the description lists the behaviours to cover by file (normal case, errors, limits, empty input), most important first: pure rules (calculation, parsing, dates, validation, errors) before screens, then the components with the most states. The acceptance requires each one. A test that would still pass with that behaviour broken does not count. The limit of 1 to 3 tests above does not apply to such a job.");
        sb.AppendLine("- Code that calls user-supplied code (hook, observer, callback) while someone waits for an answer needs a stated time limit and what happens when it throws or exceeds it.");
        sb.AppendLine("- Fill \"decisions\" of each subtask with the design decisions already taken (names, signatures, approach, what to reuse), so the worker does not have to decide them; use an empty list when there are none.");
        sb.AppendLine($"- \"contextFiles\" of each subtask: up to {PlanSchema.MaxContextFiles} existing files the worker needs to READ and will not edit (the ones you read to decide). Never repeat a path of \"files\"; use an empty list when there are none.");
        sb.AppendLine("- \"files\" is a closed list: the worker edits only those files and must stop and say so if it needs another one. " + (tools ? "So search before closing it, and include" : "So include") + " the existing tests of the code that changes and the files that call, implement or construct what changes its signature.");
        sb.AppendLine("- Chained work (each step needs the result of the previous one) goes into ONE subtask. Parallelize only across disjoint sets of files.");
        sb.AppendLine("- Effort rules: a small request is 1 subtask; a medium one, 2 to 3; a large one, up to 6. Never split work only to parallelize what is sequential.");
        sb.AppendLine("- Never create read-only exploration or \"read the plan\" subtasks. Every subtask must produce concrete file changes; " + (tools ? "exploration belongs to planning, not to a subtask." : "the worker that makes a change looks up what it needs in the same subtask."));
        sb.AppendLine("- Workers only edit files. They do not run tests, builds or any command that compiles or executes the project; verification happens afterwards.");

        // 2. Format. The order lets a plan read while it is written (PlanStreamParser) start subtasks early.
        sb.AppendLine("- Write \"atomic\" first. Write the subtasks with no \"dependsOn\" before the others.");
        sb.AppendLine("- Answer only with the JSON object that matches the required schema.");
        sb.AppendLine();

        // 3. Repository map (stable per repository and commit).
        if (!string.IsNullOrWhiteSpace(request.RepoMap))
        {
            sb.AppendLine(tools
                ? "Repository map (files at the base commit) — use it instead of exploring; open only files you need:"
                : "Repository map (files at the base commit):");
            sb.AppendLine(request.RepoMap);
            sb.AppendLine();
        }

        // 3b. Guide and skill list of the repository (stable per repository and commit).
        if (!string.IsNullOrWhiteSpace(request.Standards))
        {
            sb.AppendLine(request.Standards.TrimEnd());
            sb.AppendLine();
        }

        // 4. Project context (stable per project, shared across sessions).
        if (!string.IsNullOrWhiteSpace(request.ProjectContext))
        {
            sb.AppendLine(request.ProjectContext.TrimEnd());
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>Sections 4 onwards: everything that changes per job, sent after <see cref="StablePrefix"/>.</summary>
    public static string JobPart(LeadRequest request)
    {
        var sb = new StringBuilder();
        if (request.Team is { } team)
            sb.AppendLine(TeamPlanning.CaptainContext(team));

        // 4. Earlier failure of a direct attempt.
        if (!string.IsNullOrWhiteSpace(request.PriorFailure))
        {
            sb.AppendLine("A direct attempt without a plan already failed:");
            sb.AppendLine(request.PriorFailure);
            sb.AppendLine();
        }

        // 5. Dynamic signals: everything below changes from job to job.
        sb.AppendLine(DynamicSectionHeader);
        if (request.ExecutesPlan)
            AppendPlanExecutionRules(sb);
        if (request.CentralFiles is { } central)
        {
            if (!request.ExecutesPlan)
            {
                sb.AppendLine("- When the job does split into independent parts, subtasks without dependsOn between them run at the same time:");
                AppendSharedFileRules(sb);
            }
            if (central.Count > 0)
                sb.AppendLine($"- Central files of this repository, which changes all over it touch: {string.Join(", ", central)}. In a split plan, each one the job needs belongs to ONE subtask.");
        }
        if (request.AllowedWorkers is [var only] && string.Equals(only, "dsh", StringComparison.OrdinalIgnoreCase))
        {
            // A cheap worker delivers small, precise steps; larger ones are where it fails.
            sb.AppendLine("- If the job is small (one main change, in a few files), return exactly ONE subtask, even though the worker is cheap. Small chained steps are only for a large job.");
            sb.AppendLine("- The only worker is a SMALL, CHEAP model. Break the job into SMALL steps: each subtask creates or edits at most 5 files and does one precise thing. A large job should have many subtasks (8 or more is fine).");
            sb.AppendLine("- Steps without dependencies between them run at the same time, so a long chain is what makes the job slow. Split a large job by feature, each step going from the data to the screen when it fits the file limit. Add dependsOn only when a step cannot compile without another or edits the same file; when several steps need the same shared type or member, add it in one first step. Aim for a longest chain of 3 steps.");
            sb.AppendLine("- Each step must leave the project compiling once its dependencies are merged, with its own tests when it adds behaviour. Add new types and members before the code that uses them.");
            sb.AppendLine("- In each description, spell out what to do so that no design decision is left to the worker: the files, the types and signatures, the behaviour, and an existing file to follow as an example.");
        }
        // Files the search found alone say nothing about the size of the job.
        else if (!request.ExecutesPlan && !string.IsNullOrWhiteSpace(request.ReferencedFiles)
            && !request.ReferencedFiles.StartsWith(LikelyFilesHeader, StringComparison.Ordinal))
        {
            sb.AppendLine("- When the request implements multiple items from the referenced files across more than 5 files, do NOT bundle everything into one atomic subtask. Split into parallel waves of 1 to 6 files per subtask over disjoint file sets so workers finish fast without timing out.");
            sb.AppendLine("- Sharing a stylesheet (such as styles.css), a store, or a registration/wiring file does NOT make the whole job atomic: put shared contracts/types in a first small subtask and shared wiring/styles in a final integration subtask with dependsOn.");
        }
        else if (!request.ExecutesPlan)
        {
            sb.AppendLine("- Use the SMALLEST number of subtasks that makes sense. If the job is small, return exactly ONE subtask.");
        }
        sb.AppendLine($"- Pick \"worker\" only from this list: {string.Join(", ", request.AllowedWorkers)}. The list is ordered from the cheapest to the most expensive worker; prefer the cheapest one that can do the subtask.");
        if (request.SimpleWorkers is { Count: > 0 } simple && request.AllowedWorkers.Except(simple, StringComparer.OrdinalIgnoreCase).Any())
            sb.AppendLine($"- Use {string.Join(", ", simple)} only for simple subtasks: free small models. Give them EVERY simple subtask (text, styles, config, boilerplate, DTOs, small mechanical edits, simple tests) and keep the other workers for what needs real design, debugging, concurrency, security or delicate integration.");
        if (request.ReproTest)
            sb.AppendLine("- This job is a bug fix: the test that reproduces the bug stays in the SAME subtask as the fix, never in a separate one.");
        if (!string.IsNullOrWhiteSpace(request.Signals))
            sb.AppendLine(request.Signals.TrimEnd());
        if (!string.IsNullOrWhiteSpace(request.BuildCommand))
            sb.AppendLine($"- For context, the project is built with: {request.BuildCommand}");
        if (!string.IsNullOrWhiteSpace(request.Memory))
        {
            sb.AppendLine();
            sb.AppendLine(SubtaskPrompt.MemoryBlock(request.Memory));
        }
        if (!string.IsNullOrWhiteSpace(request.Sessions))
        {
            sb.AppendLine();
            sb.AppendLine(request.Sessions);
        }
        if (request.ProtectedPaths is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("Protected paths: workers cannot change these files in this job; do not plan edits to them:");
            foreach (var p in request.ProtectedPaths)
                sb.AppendLine($"- {p}");
        }
        sb.AppendLine();

        // 6. What a read-only explorer found before the lead (Lead:Explorer): per job, so after the stable prefix.
        if (!string.IsNullOrWhiteSpace(request.Explorer))
        {
            sb.AppendLine(request.Explorer.TrimEnd());
            sb.AppendLine();
        }

        // 6b. Optional external web research (Gemini + Google Search): per job, so after the stable prefix.
        if (!string.IsNullOrWhiteSpace(request.WebResearch))
        {
            sb.AppendLine(request.WebResearch.TrimEnd());
            sb.AppendLine();
        }

        // 6c. Repository files cited in the request or likely for it (crucial for tool-less REST leads like OpenRouter/Gemini).
        if (!string.IsNullOrWhiteSpace(request.ReferencedFiles))
        {
            sb.AppendLine(request.ReferencedFiles.TrimEnd());
            sb.AppendLine();
        }

        // 7. The request.
        sb.AppendLine("Job:");
        sb.AppendLine(request.Prompt);

        // 7b. What the kind of delivery asks of the plan.
        if (!string.IsNullOrWhiteSpace(request.KindRules))
        {
            sb.AppendLine();
            sb.AppendLine("Rules for this kind of job:");
            sb.AppendLine(request.KindRules.TrimEnd());
        }

        if (request.NoTools)
        {
            sb.AppendLine();
            sb.AppendLine("Write the complete plan now, with the real title, description, files and acceptance of every subtask: there is no later step in which to fill it in.");
        }

        // 8. Error of the previous attempt, always last.
        if (!string.IsNullOrWhiteSpace(request.PreviousError))
        {
            sb.AppendLine();
            sb.AppendLine("Your previous plan was rejected with this error. Fix it and answer again:");
            sb.AppendLine(request.PreviousError);
        }

        // 9. The previous attempt ran out of turns while exploring: this one must answer straight away.
        if (request.OutOfTurns)
        {
            sb.AppendLine();
            sb.AppendLine(OutOfTurnsInstruction);
        }
        return sb.ToString();
    }

    /// <summary>Marks the rules of a job that carries out an earlier plan.</summary>
    public const string PlanExecutionHeader = "This job carries out the plan in the earlier conversation.";

    /// <summary>
    /// A job that carries out an earlier plan is large by definition, and what makes it slow is a short list of big,
    /// chained subtasks. These rules replace the effort rules of the stable prefix (kept there for the prompt cache): the
    /// plan is split in waves over disjoint files, with shared contracts first and the registration files last.
    /// </summary>
    private static void AppendPlanExecutionRules(StringBuilder sb)
    {
        sb.AppendLine($"- {PlanExecutionHeader} For this job the rules below REPLACE the effort rules above (smallest number of subtasks, up to 6, never split only to parallelize, chained work in one subtask):");
        sb.AppendLine("  - Cover every step of that plan. Each description names the plan items it carries out; drop none, and say in the summary which one cannot be done and why.");
        sb.AppendLine("  - Subtasks without dependsOn between them run at the same time. Split by disjoint sets of files so that independent steps run together: aim for waves of up to 5 subtasks and a longest dependsOn chain of 3.");
        sb.AppendLine("  - A phase of the plan is not a subtask and not a barrier: split each phase by files, and make a later subtask depend only on the subtasks whose results it needs.");
        AppendSharedFileRules(sb);
        sb.AppendLine($"  - Size each subtask for one worker: one coherent change in about 1 to 6 files. Up to {PlanSchema.MaxSubtasks} subtasks.");
        sb.AppendLine("  - Pick each subtask's worker by its difficulty: boilerplate, DTOs and config go to the cheapest; concurrency, security and delicate integration to a stronger one.");
    }

    /// <summary>What parallel subtasks would write at the same time gets one owner.</summary>
    private static void AppendSharedFileRules(StringBuilder sb)
    {
        sb.AppendLine("  - Wave 0: when several subtasks need the same new type, interface, DTO, schema or signature, ONE first subtask creates only those contracts; the others depend on it and list the names it creates in their decisions.");
        sb.AppendLine("  - Registration files that several steps would edit (DI setup, routes, project files, DbContext, barrel/index files, lockfiles, migrations, a shared document) belong to ONE subtask, preferably a final integration subtask that depends on the ones it wires up.");
    }
}
