using System.Text.RegularExpressions;
using Capataz.Core.Kinds;

namespace Capataz.Core.Jobs;

public static partial class PlanValidator
{
    private static readonly HashSet<string> ReadOnlySubtaskIdPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "read-plan", "read-spec", "read-doc", "read-docs", "read-file", "read-files", "read-repo",
        "explore", "inspect", "analyze", "analyse", "understand", "review-plan"
    };

    // Leads often number their subtask ids ("1-explore-files"); the number says nothing about what the subtask does.
    [GeneratedRegex(@"^\d+[-_.]+")]
    private static partial Regex StepNumberPrefix();

    [GeneratedRegex(
        @"^(?:read|inspect|explore|analy[sz]e|review|understand|study|ler|inspecionar|explorar|analisar|revisar|entender)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReadOnlyTitleStart();

    [GeneratedRegex(
        @"\b(?:implement(?:ar|e)?|add|adicionar|adicione|update|atualizar|atualize|fix|corrigir|corrija|create|criar|crie|edit|editar|edite|refactor|refatorar|refatore|write|escrever|escreva|remove|remover|remova|delete|change|alterar|altere|modify|modificar|build|wire|migrate|migrar)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EditTitleVerb();

    [GeneratedRegex(
        @"\b(?:understood|read\s+and|requirements\s+identified|plan\s+read|compreendido|entendido|lido)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReadOnlyAcceptance();

    [GeneratedRegex(
        @"\b(?:implement(?:e|ar|s|ed|ing)?|cri[ae]r?|create|adicion[ae]r?|add|corrij[ae]|corrigir|fix|build|develop|desenvolv[ea]r?|refactor|refator[ea]r?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImplementationPromptVerb();

    [GeneratedRegex(
        @"\b(?:atualiz[ea]r?|edite?|editar|modifi(?:que|car)|reescrev[ea]r?|revise?|revisar|expanda|expandir|escrev[ea]r?|update|edit|modify|rewrite|revise|expand|append|write)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DocEditVerb();

    /// <summary>What a subtask must meet when the lead only repeated its description and the job has a command that checks it.</summary>
    internal const string VerifiableAcceptance = "Compiles and passes the repository verification command without regressions.";

    /// <param name="exclusive">What the repository lets only one subtask at a time use (<see cref="ExclusiveResources.Of"/>).</param>
    /// <param name="verified">The job has a build or test command, so an acceptance that repeats the description can be replaced.</param>
    public static PlanValidationResult Validate(
        Plan? plan, IReadOnlyCollection<string> allowedWorkers, string? jobPrompt = null, Func<string, bool>? fileExists = null,
        KindDefinition? kind = null, bool qualityGates = false, bool verified = false,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? exclusive = null)
    {
        var errors = new List<string>();
        if (plan?.Subtasks is not { Count: > 0 } subtasks)
        {
            errors.Add("The plan has no subtasks.");
            return new(false, plan, errors, []);
        }

        if (verified && subtasks.Any(RepeatsDescription))
        {
            subtasks = [.. subtasks.Select(s => RepeatsDescription(s) ? s with { Acceptance = VerifiableAcceptance } : s)];
            plan = plan with { Subtasks = subtasks };
        }

        // A reading step beside real work goes away instead of failing the plan; a plan of reading steps only is still rejected.
        var dropped = subtasks.Where(s => s is not null && IsReadOnlyExplorationSubtask(s)).ToList();
        if (dropped.Count > 0 && dropped.Count < subtasks.Count(s => s is not null))
        {
            subtasks = WithoutReadOnly(subtasks, dropped);
            plan = plan with { Subtasks = subtasks };
            return Validate(plan, allowedWorkers, jobPrompt, fileExists, kind, qualityGates, verified, exclusive) with { DroppedSubtasks = dropped.Select(s => s.Id).ToList() };
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < subtasks.Count; i++)
        {
            var s = subtasks[i];
            if (s is null)
            {
                errors.Add($"Subtask #{i + 1} is null.");
                continue;
            }
            if (!string.IsNullOrWhiteSpace(s.Id) && !string.Equals(s.Id, "integration", StringComparison.OrdinalIgnoreCase)
                && !ids.Add(s.Id))
                errors.Add($"Duplicate subtask id '{s.Id}'.");
            errors.AddRange(SubtaskErrors(s, i, allowedWorkers));
            if (qualityGates)
            {
                if (string.IsNullOrWhiteSpace(s.Objective)) errors.Add($"Subtask {s.Id}: objective is required by quality gates.");
                if (s.InScope is not { Count: > 0 } || s.InScope.Any(string.IsNullOrWhiteSpace))
                    errors.Add($"Subtask {s.Id}: inScope is required by quality gates.");
                if (string.IsNullOrWhiteSpace(s.Verify)) errors.Add($"Subtask {s.Id}: verify is required by quality gates.");
            }
        }
        if (plan.Atomic && subtasks.Count != 1)
            errors.Add($"The plan is atomic but has {subtasks.Count} subtasks; an atomic (coupled) change must be exactly one subtask listing every file.");
        if (errors.Count > 0)
            return new(false, plan, errors, []) { Exploration = dropped };

        var contract = kind?.ContractOf(subtasks.Count);
        string? owner = null;
        if (contract is not null && !(kind?.Name == "motion" && IsSceneRevision(plan, contract, fileExists)))
        {
            plan = WithoutRepeatedContractFiles(plan, contract);
            subtasks = plan.Subtasks;
            errors.AddRange(ContractErrors(plan, contract));
            if (errors.Count > 0)
                return new(false, plan, errors, []);
            owner = ContractPlan.Owner(plan, contract);
        }

        if (!string.IsNullOrWhiteSpace(jobPrompt) && ReferencedDocOnlyPlanError(subtasks, jobPrompt, fileExists) is { } docOnlyError)
        {
            errors.Add(docOnlyError);
            return new(false, plan, errors, []);
        }

        foreach (var s in subtasks)
        {
            foreach (var d in s.DependsOn)
            {
                if (d == s.Id) errors.Add($"Subtask {s.Id} depends on itself.");
                else if (!ids.Contains(d)) errors.Add($"Subtask {s.Id} depends on unknown subtask '{d}'.");
            }
        }
        if (errors.Count > 0)
            return new(false, plan, errors, []);

        var cycle = FindCycle(subtasks);
        if (cycle is not null)
        {
            errors.Add($"Dependency cycle: {string.Join(" -> ", cycle)}.");
            return new(false, plan, errors, []);
        }

        // Add ordering between subtasks that declare the same file, or write the same resource, and are not already ordered.
        var deps = subtasks.ToDictionary(s => s.Id, s => new HashSet<string>(s.DependsOn, StringComparer.Ordinal));
        var added = new List<AddedDependency>();
        // The contract comes first: every other subtask waits for the one that writes it.
        if (owner is not null && subtasks.Count > 1)
        {
            var file = Normalize(subtasks.First(s => s.Id == owner).Files).First(f => ContractPlan.Matches(f, contract!));
            foreach (var s in subtasks)
                if (s.Id != owner && deps[s.Id].Add(owner))
                    added.Add(new AddedDependency(s.Id, owner, file));
        }
        for (var i = 0; i < subtasks.Count; i++)
        {
            for (var j = i + 1; j < subtasks.Count; j++)
            {
                var a = subtasks[i];
                var b = subtasks[j];
                if (ExclusiveResources.Shared(a.Files, b.Files, exclusive) is not { } shared) continue;
                if (Reaches(deps, a.Id, b.Id) || Reaches(deps, b.Id, a.Id)) continue;
                deps[b.Id].Add(a.Id);
                added.Add(new AddedDependency(b.Id, a.Id, shared.Before, Overlaps(shared.Before, shared.After) ? null : shared.After));
            }
        }

        var result = new Plan(
            subtasks.Select(s => s with
            {
                DependsOn = deps[s.Id].OrderBy(d => IndexOf(subtasks, d)).ToList(),
                ContextFiles = UsefulContextFiles(s, fileExists),
            }).ToList(),
            plan.Summary,
            plan.Atomic);
        return new(true, result, [], added);
    }

    // Only a single, existing scene can reuse the contract. Contract protection still applies in the scheduler.
    private static bool IsSceneRevision(Plan plan, IReadOnlyList<string> globs, Func<string, bool>? exists)
    {
        if (!plan.Atomic || exists is null || plan.Subtasks is not [{ Files: [var file] }]) return false;
        var path = file.Replace('\\', '/');
        if (path.Split('/') is not [.., "scenes", var scene] || path.Split('/').Any(p => p is "" or "." or "..")
            || path.Contains(':') || path.IndexOfAny(['*', '?']) >= 0
            || Path.GetExtension(scene) is not (".html" or ".tsx" or ".jsx" or ".js" or ".ts")
            || ContractPlan.Matches(path, globs)) return false;
        return exists(path) && exists("timeline.json") && exists("DESIGN.md");
    }

    /// <summary>
    /// Takes off a later subtask the contract files the first one already lists: who writes them is not in doubt, and a rejected plan
    /// costs another call to the lead. A subtask left with no file, or that lists another contract file, stays for the error.
    /// </summary>
    private static Plan WithoutRepeatedContractFiles(Plan plan, IReadOnlyList<string> globs)
    {
        var owned = plan.Subtasks[0] is { DependsOn.Count: 0 } first
            ? Normalize([.. first.Files.Where(f => ContractPlan.Matches(f, globs))]).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        if (owned.Count == 0)
            return plan;
        return plan with
        {
            Subtasks = plan.Subtasks.Select((s, i) =>
                i > 0 && s.Files.Where(f => !Normalize([f]).Any(owned.Contains)).ToList() is { Count: > 0 } left && left.Count < s.Files.Count
                    ? s with { Files = left }
                    : s).ToList(),
        };
    }

    /// <summary>
    /// A film whose scenes share a subtask loses what splitting gives: each one drawn, looked at and corrected on its own, and all at
    /// once. Small leads group them by type, so the rule of the prompt is also checked here.
    /// </summary>
    private static IEnumerable<string> GroupedScenes(Plan plan, IReadOnlyList<string> globs)
    {
        if (!globs.Contains("timeline.json"))
            yield break;
        var files = plan.Subtasks.Select(s => (s.Id, Files: Normalize(s.Files))).ToList();
        foreach (var (id, own) in files)
        {
            var scenes = own.Where(f => SceneFile().IsMatch(f)
                && !files.Any(o => o.Id != id && o.Files.Contains(f, StringComparer.OrdinalIgnoreCase))).ToList();
            if (scenes.Count > 1)
                yield return $"Subtask {id} writes {scenes.Count} scenes ({string.Join(", ", scenes)}): give each scene a subtask of its own, with one file.";
        }
    }

    [GeneratedRegex(@"(?:^|/)(?:scenes|compositions)/[^/]+\.(?:tsx|jsx|html)$", RegexOptions.IgnoreCase)]
    private static partial Regex SceneFile();

    private static IEnumerable<string> ContractErrors(Plan plan, IReadOnlyList<string> globs)
    {
        foreach (var error in GroupedScenes(plan, globs))
            yield return error;
        if (plan.Atomic)
            yield return "a plan of this kind is never atomic: one contract subtask, then one subtask per scene";

        if (ContractPlan.Owner(plan, globs) is { } owner)
        {
            if (plan.Subtasks.First(s => s.Id == owner).DependsOn.Count > 0)
                yield return $"Subtask {owner} writes the contract files, so it comes first and cannot depend on other subtasks.";
            yield break;
        }

        var owners = plan.Subtasks
            .Select(s => (s.Id, Files: s.Files.Where(f => ContractPlan.Matches(f, globs)).ToList()))
            .Where(s => s.Files.Count > 0)
            .ToList();
        yield return owners.Count == 0
            ? $"No subtask lists a contract file ({string.Join(", ", globs)}); exactly one subtask must write them."
            : "More than one subtask lists contract files, exactly one must: "
              + string.Join("; ", owners.Select(o => $"{o.Id} ({string.Join(", ", o.Files)})")) + ".";
    }

    // Context files are a hint: one that does not exist, or that the subtask already edits, is left out without an error.
    private static IReadOnlyList<string>? UsefulContextFiles(Subtask s, Func<string, bool>? fileExists) =>
        s.ContextFiles?
            .Where(f => !string.IsNullOrWhiteSpace(f) && !s.Files.Any(own => Overlaps(own, f))
                        && (fileExists is null || fileExists(f)))
            .DistinctBy(NormalizePath)
            .Take(PlanSchema.MaxContextFiles)
            .ToList();

    /// <summary>
    /// The errors of one subtask that can be told without the rest of the plan: empty fields, a reserved id, a worker that
    /// is not allowed. Uniqueness of the id, dependencies, cycles and shared files need the whole plan.
    /// </summary>
    /// <param name="index">Position of the subtask in the plan (0-based), used to name a subtask without an id.</param>
    public static IReadOnlyList<string> SubtaskErrors(Subtask s, int index, IReadOnlyCollection<string> allowedWorkers)
    {
        var errors = new List<string>();
        var label = string.IsNullOrWhiteSpace(s.Id) ? $"#{index + 1}" : s.Id;
        if (string.IsNullOrWhiteSpace(s.Id)) errors.Add($"Subtask {label}: id is empty.");
        else if (string.Equals(s.Id, "integration", StringComparison.OrdinalIgnoreCase))
            errors.Add("Subtask id 'integration' is reserved.");
        if (string.IsNullOrWhiteSpace(s.Title)) errors.Add($"Subtask {label}: title is empty.");
        if (string.IsNullOrWhiteSpace(s.Description)) errors.Add($"Subtask {label}: description is empty.");
        if (string.IsNullOrWhiteSpace(s.Acceptance)) errors.Add($"Subtask {label}: acceptance is empty.");
        if (s.Files is null) errors.Add($"Subtask {label}: files is missing.");
        if (s.DependsOn is null) errors.Add($"Subtask {label}: dependsOn is missing.");
        if (string.IsNullOrWhiteSpace(s.Worker)) errors.Add($"Subtask {label}: worker is empty.");
        else if (!allowedWorkers.Contains(s.Worker, StringComparer.OrdinalIgnoreCase))
            errors.Add($"Subtask {label}: worker '{s.Worker}' is not allowed (allowed: {string.Join(", ", allowedWorkers)}).");
        if (PlaceholderField(s) is var (field, value))
            errors.Add($"Subtask {label}: {field} is a placeholder ('{value}'); write the real title, description and acceptance of the change.");
        else if (RepeatsDescription(s))
            errors.Add($"Subtask {label}: acceptance repeats the description; say how to check that the change works.");
        if (IsReadOnlyExplorationSubtask(s))
        {
            errors.Add(
                $"Subtask {label}: read-only exploration/reading subtask is not allowed ('{s.Title}'). Every subtask must change files. What is still unknown goes in the description of the subtask that makes the change, for its worker to look up.");
        }
        return errors;
    }

    private static bool RepeatsDescription(Subtask? s) =>
        !string.IsNullOrWhiteSpace(s?.Description)
        && string.Equals(s.Description.Trim(), s.Acceptance?.Trim(), StringComparison.OrdinalIgnoreCase);

    // Words a model writes in place of content ("invalid", "TODO"): a plan made of them carries no task, and its title
    // would end up as the commit subject.
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "invalid", "placeholder", "wait", "todo", "tbd", "n/a", "null", "undefined", "...", "…",
    };

    private static (string Field, string Value)? PlaceholderField(Subtask s) =>
        IsPlaceholder(s.Title) ? ("title", s.Title)
        : IsPlaceholder(s.Description) ? ("description", s.Description)
        : IsPlaceholder(s.Acceptance) ? ("acceptance", s.Acceptance)
        : null;

    // A lead that fills the schema without planning also answers with single letters ("t", "d", "a").
    private static bool IsPlaceholder(string? text) =>
        text?.Trim() is { Length: > 0 } value
        && (Placeholders.Contains(value.TrimEnd('.', ':')) || value.Count(char.IsLetterOrDigit) < 2);

    private static bool IsReadOnlyExplorationSubtask(Subtask s)
    {
        if (s.Kind is SubtaskKinds.Review or SubtaskKinds.Requirements or SubtaskKinds.Verification)
            return false;
        var id = StepNumberPrefix().Replace((s.Id ?? "").Trim().ToLowerInvariant(), "");
        if (id.Length > 0)
        {
            foreach (var prefix in ReadOnlySubtaskIdPrefixes)
            {
                if (id == prefix || id.StartsWith(prefix + "-", StringComparison.Ordinal) || id.StartsWith(prefix + "_", StringComparison.Ordinal))
                    return true;
            }
        }

        var title = (s.Title ?? "").Trim();
        if (title.Length > 0 && ReadOnlyTitleStart().IsMatch(title) && !EditTitleVerb().IsMatch(title))
        {
            var acceptance = (s.Acceptance ?? "").Trim();
            if ((s.Files is not { Count: > 0 }) || (acceptance.Length > 0 && ReadOnlyAcceptance().IsMatch(acceptance)))
                return true;
        }

        return false;
    }

    private static string? ReferencedDocOnlyPlanError(IReadOnlyList<Subtask> subtasks, string jobPrompt, Func<string, bool>? fileExists)
    {
        var referencedDocs = ReferencedFilesReader.ExtractPaths(jobPrompt)
            .Where(p => p.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            .Where(p => fileExists is null || fileExists(p))
            .Select(NormalizePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (referencedDocs.Count == 0)
            return null;

        if (!PromptAsksForImplementation(jobPrompt, referencedDocs))
            return null;

        var allFiles = new List<string>();
        foreach (var s in subtasks)
        {
            if (s.Files is not { Count: > 0 })
                return null;
            foreach (var f in s.Files)
            {
                var norm = NormalizePath(f);
                if (norm.Length > 0)
                    allFiles.Add(norm);
            }
        }

        if (allFiles.Count == 0 || !allFiles.All(referencedDocs.Contains))
            return null;

        var distinct = allFiles.Distinct(StringComparer.OrdinalIgnoreCase);
        return $"The plan only targets referenced plan/documentation files ({string.Join(", ", distinct)}) instead of implementation files. Produce subtasks that create or edit the actual source and test files required by the plan.";
    }

    private static bool PromptAsksForImplementation(string jobPrompt, HashSet<string> referencedDocs)
    {
        if (!ImplementationPromptVerb().IsMatch(jobPrompt))
            return false;

        foreach (Match m in DocEditVerb().Matches(jobPrompt))
        {
            var tailStart = m.Index + m.Length;
            var tailLen = Math.Min(60, jobPrompt.Length - tailStart);
            if (tailLen <= 0)
                continue;
            var window = jobPrompt.Substring(tailStart, tailLen);
            var stop = window.IndexOfAny(['.', '!', '?', '\n', '\r']);
            if (stop >= 0)
                window = window[..stop];
            var normalizedWindow = window.Replace('\\', '/');
            foreach (var doc in referencedDocs)
            {
                var fileName = Path.GetFileName(doc);
                if (normalizedWindow.Contains(doc, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(fileName) && normalizedWindow.Contains(fileName, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// The plan without the read-only subtasks; a subtask that waited on one waits instead on what that one waited on.
    /// </summary>
    private static List<Subtask> WithoutReadOnly(IReadOnlyList<Subtask> subtasks, IReadOnlyList<Subtask> dropped)
    {
        var removed = dropped.Where(s => !string.IsNullOrWhiteSpace(s.Id))
            .GroupBy(s => s.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().DependsOn ?? [], StringComparer.Ordinal);

        IEnumerable<string> Resolve(string id, HashSet<string> seen)
        {
            if (!removed.TryGetValue(id, out var deps)) return [id];
            if (!seen.Add(id)) return [];
            return deps.SelectMany(d => Resolve(d, seen));
        }

        return subtasks
            .Where(s => s is null || !dropped.Contains(s))
            .Select(s => s?.DependsOn is null ? s! : s with
            {
                DependsOn = s.DependsOn.SelectMany(d => Resolve(d, new HashSet<string>(StringComparer.Ordinal)))
                    .Distinct(StringComparer.Ordinal).ToList(),
            })
            .ToList();
    }

    private static int IndexOf(IReadOnlyList<Subtask> list, string id)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i].Id == id) return i;
        return int.MaxValue;
    }

    internal static IEnumerable<string> Normalize(IReadOnlyList<string> files) =>
        files.Select(NormalizePath).Where(f => f.Length > 0);

    /// <summary>True when the paths are equal, or one is a folder (ends with "/") that contains the other.</summary>
    public static bool Overlaps(string a, string b)
    {
        var x = NormalizePath(a);
        var y = NormalizePath(b);
        if (x.Length == 0 || y.Length == 0) return false;
        if (x == y) return true;
        return (x.EndsWith('/') && y.StartsWith(x, StringComparison.Ordinal))
            || (y.EndsWith('/') && x.StartsWith(y, StringComparison.Ordinal));
    }

    private static string NormalizePath(string path)
    {
        var p = path.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        return p.ToLowerInvariant();
    }

    /// <summary>True when <paramref name="from"/> depends, directly or not, on <paramref name="to"/>.</summary>
    internal static bool Reaches(Dictionary<string, HashSet<string>> deps, string from, string to)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>();
        stack.Push(from);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            foreach (var d in deps[cur])
            {
                if (d == to) return true;
                if (seen.Add(d)) stack.Push(d);
            }
        }
        return false;
    }

    private static List<string>? FindCycle(IReadOnlyList<Subtask> subtasks)
    {
        var byId = subtasks.ToDictionary(s => s.Id);
        var state = new Dictionary<string, int>(); // 1 = visiting, 2 = done
        var path = new List<string>();

        List<string>? Visit(string id)
        {
            state[id] = 1;
            path.Add(id);
            foreach (var d in byId[id].DependsOn)
            {
                if (state.GetValueOrDefault(d) == 1)
                {
                    var start = path.IndexOf(d);
                    var cycle = path.Skip(start).ToList();
                    cycle.Add(d);
                    return cycle;
                }
                if (state.GetValueOrDefault(d) == 0 && Visit(d) is { } found)
                    return found;
            }
            path.RemoveAt(path.Count - 1);
            state[id] = 2;
            return null;
        }

        foreach (var s in subtasks)
            if (state.GetValueOrDefault(s.Id) == 0 && Visit(s.Id) is { } c)
                return c;
        return null;
    }
}
