using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class PlanValidatorTests
{
    [Fact]
    public void Subtasks_that_use_the_same_resource_of_the_repository_are_ordered()
    {
        var plan = new Plan([S("A", ["e2e/login.ts"]), S("B", ["e2e/cart.ts"]), S("C", ["src/c.ts"])]);
        var exclusive = new Dictionary<string, IReadOnlyList<string>> { ["staging"] = ["e2e/**"] };

        Assert.Equal(new AddedDependency("B", "A", "e2e/login.ts", "e2e/cart.ts"),
            Assert.Single(PlanValidator.Validate(plan, Workers, exclusive: exclusive).AddedDependencies));
        Assert.Empty(PlanValidator.Validate(plan, Workers).AddedDependencies);
    }

    [Fact]
    public void Quality_gates_require_contract_fields_without_changing_ordinary_plans()
    {
        var task = S("A");
        Assert.True(PlanValidator.Validate(new Plan([task]), Workers).IsValid);
        var missing = PlanValidator.Validate(new Plan([task]), Workers, qualityGates: true);
        Assert.False(missing.IsValid);
        Assert.Contains(missing.Errors, error => error.Contains("objective"));
        Assert.Contains(missing.Errors, error => error.Contains("inScope"));
        Assert.Contains(missing.Errors, error => error.Contains("verify"));
        var complete = task with { Objective = "Ship the change", InScope = ["src/A.cs"], Verify = "dotnet test" };
        Assert.True(PlanValidator.Validate(new Plan([complete]), Workers, qualityGates: true).IsValid);
        Assert.False(PlanValidator.Validate(new Plan([complete with { Acceptance = "" }]), Workers, qualityGates: true).IsValid);
    }

    private static readonly string[] Workers = ["dsh", "codex"];

    private static Subtask S(string id, string[]? files = null, string[]? dependsOn = null, string worker = "dsh") =>
        new(id, $"Title {id}", $"Do {id}", files ?? [$"src/{id}.cs"], dependsOn ?? [], $"{id} works", worker);

    private static PlanValidationResult Run(params Subtask[] subtasks) =>
        PlanValidator.Validate(new Plan(subtasks), Workers, fileExists: _ => true);

    [Fact]
    public void Valid_independent_plan_passes_unchanged()
    {
        var r = Run(S("A"), S("B"));
        Assert.True(r.IsValid);
        Assert.Empty(r.AddedDependencies);
        Assert.Empty(r.Plan!.Subtasks[1].DependsOn);
    }

    [Fact]
    public void Placeholder_subtask_from_the_lead_is_rejected()
    {
        // A lead once answered id, title, description and acceptance all "invalid"; the job ran and committed "capataz: invalid".
        var r = Run(new Subtask("invalid", "invalid", "invalid", [], [], "invalid", "dsh"));
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("placeholder", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("TODO", "Do A", "A works")]
    [InlineData("Title A", "Same text", "Same text")]
    [InlineData("t", "Do A", "A works")]
    [InlineData("Title A", "d", "A works")]
    public void Placeholder_or_repeated_fields_are_rejected(string title, string description, string acceptance)
    {
        var r = Run(new Subtask("A", title, description, ["src/A.cs"], [], acceptance, "dsh"));
        Assert.False(r.IsValid);
    }

    [Fact]
    public void Atomic_plan_must_have_exactly_one_subtask()
    {
        var split = PlanValidator.Validate(new Plan([S("A"), S("B"), S("C")], "rename", Atomic: true), Workers);
        Assert.False(split.IsValid);
        Assert.Contains(split.Errors, e => e.Contains("atomic", StringComparison.Ordinal));

        var single = PlanValidator.Validate(new Plan([S("A", ["src/a.cs", "src/b.cs"])], "rename", Atomic: true), Workers);
        Assert.True(single.IsValid);
        Assert.True(single.Plan!.Atomic);
    }

    [Fact]
    public void Lead_answer_without_new_fields_defaults_to_not_atomic_and_verify_alone()
    {
        var plan = System.Text.Json.JsonSerializer.Deserialize<Plan>(
            """{"subtasks":[{"id":"A","title":"t","description":"d","files":["a.cs"],"dependsOn":[],"acceptance":"x","worker":"dsh"}]}""",
            Capataz.Core.CapatazJson.Options)!;
        Assert.False(plan.Atomic);
        Assert.True(plan.Subtasks[0].VerifyAlone);

        var schema = PlanSchema.For(Workers);
        Assert.Contains("\"atomic\"", schema);
        Assert.Contains("\"verifyAlone\"", schema);
    }

    [Fact]
    public void Empty_or_null_plan_is_rejected()
    {
        Assert.False(PlanValidator.Validate(null, Workers).IsValid);
        Assert.False(Run().IsValid);
    }

    [Fact]
    public void Duplicate_id_is_rejected_and_cited()
    {
        var r = Run(S("A"), S("A"));
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("'A'"));
    }

    [Fact]
    public void Reserved_integration_id_is_rejected()
    {
        var r = Run(S("A"), S("integration"));
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("'integration'") && e.Contains("reserved"));
    }

    [Fact]
    public void Unknown_dependency_is_rejected()
    {
        var r = Run(S("A", dependsOn: ["Z"]));
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("A") && e.Contains("'Z'"));
    }

    [Fact]
    public void Self_dependency_is_rejected()
    {
        var r = Run(S("A", dependsOn: ["A"]));
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("depends on itself"));
    }

    [Fact]
    public void Cycle_is_rejected_and_names_the_ids()
    {
        var r = Run(S("A", dependsOn: ["C"]), S("B", dependsOn: ["A"]), S("C", dependsOn: ["B"]));
        Assert.False(r.IsValid);
        var error = Assert.Single(r.Errors);
        Assert.Contains("cycle", error);
        Assert.Contains("A", error);
        Assert.Contains("B", error);
        Assert.Contains("C", error);
    }

    [Fact]
    public void Worker_outside_the_list_is_rejected()
    {
        var r = Run(S("A", worker: "gemini"));
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("gemini"));
    }

    [Fact]
    public void Empty_required_fields_are_rejected()
    {
        var r = Run(new Subtask("A", "", "d", [], [], "a", "dsh"));
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("title"));
    }

    [Fact]
    public void Shared_file_adds_a_dependency_with_normalized_paths()
    {
        var r = Run(S("A", files: ["src/Foo.cs"]), S("B", files: ["./SRC\\foo.cs"]));
        Assert.True(r.IsValid);
        var added = Assert.Single(r.AddedDependencies);
        Assert.Equal("B", added.Subtask);
        Assert.Equal("A", added.DependsOn);
        Assert.Equal(["A"], r.Plan!.Subtasks[1].DependsOn);
    }

    [Theory]
    [InlineData("src/Data/Migrations/01_Users.cs", "src/Data/Migrations/02_Orders.cs", true)]
    [InlineData("src/Data/Migrations/", "src/data/migrations/02_Orders.cs", true)]
    [InlineData("src/A/Migrations/01.cs", "src/B/Migrations/01.cs", false)]
    [InlineData("web/src/generated/a.ts", "web/src/generated/deep/b.ts", true)]
    [InlineData("web/package.json", "web/package-lock.json", true)]
    [InlineData("pnpm-lock.yaml", "packages/ui/package.json", true)]
    [InlineData("a/package.json", "b/package.json", false)]
    [InlineData("a/package-lock.json", "b/package.json", false)]
    [InlineData("docs/migrations.md", "docs/other.md", false)]
    public void Two_files_of_one_exclusive_resource_are_ordered(string first, string second, bool ordered)
    {
        var r = Run(S("A", files: [first]), S("B", files: [second]));

        Assert.True(r.IsValid);
        Assert.Equal(ordered ? ["A"] : [], r.Plan!.Subtasks[1].DependsOn);
        Assert.Equal(ordered ? 1 : 0, r.AddedDependencies.Count);
    }

    [Fact]
    public void Shared_file_already_linked_does_not_duplicate()
    {
        var r = Run(S("A", files: ["x.cs"]), S("B", files: ["x.cs"], dependsOn: ["A"]));
        Assert.True(r.IsValid);
        Assert.Empty(r.AddedDependencies);
        Assert.Equal(["A"], r.Plan!.Subtasks[1].DependsOn);
    }

    [Fact]
    public void Transitive_link_counts_and_reachability_is_recomputed()
    {
        // B -> A already; C shares a file with A and B: only the first addition is needed
        // for A, and C->A is implied by C->B once B->A exists.
        var r = Run(
            S("A", files: ["x.cs"]),
            S("B", files: ["x.cs"], dependsOn: ["A"]),
            S("C", files: ["x.cs"]));
        Assert.True(r.IsValid);
        // C has no path to/from A yet: A-C adds C->A; then B-C is already ordered? no, C->A only, B->A.
        // B and C are still unordered, so a second dependency is added.
        Assert.Equal(2, r.AddedDependencies.Count);
        Assert.Equal(["A", "B"], r.Plan!.Subtasks[2].DependsOn);
    }

    [Fact]
    public void Folder_and_file_inside_it_add_a_dependency()
    {
        var r = Run(S("A", ["src/Core/"]), S("B", ["src/Core/X.cs"]));
        Assert.True(r.IsValid);
        Assert.Equal(["A"], r.Plan!.Subtasks[1].DependsOn);
        Assert.Single(r.AddedDependencies);
    }

    [Fact]
    public void Overlaps_requires_equal_paths_or_folder_prefix()
    {
        Assert.True(PlanValidator.Overlaps("a/b.cs", "./A/B.cs"));
        Assert.True(PlanValidator.Overlaps("a/", "a/b/c.cs"));
        Assert.False(PlanValidator.Overlaps("a/b", "a/bc.cs"));
        Assert.False(PlanValidator.Overlaps("a/", "b/a.cs"));
    }

    [Fact]
    public void Plan_without_decisions_parses_and_schema_requires_it_in_both_modes()
    {
        var plan = System.Text.Json.JsonSerializer.Deserialize<Plan>(
            """{"subtasks":[{"id":"A","title":"t","description":"d","files":["a.cs"],"dependsOn":[],"acceptance":"x","worker":"dsh"}]}""",
            Capataz.Core.CapatazJson.Options)!;
        Assert.Null(plan.Subtasks[0].Decisions);
        Assert.Null(plan.Subtasks[0].ContextFiles);
        Assert.Equal(5, PlanSchema.Version);

        foreach (var schema in new[] { PlanSchema.For(Workers), PlanSchema.ForStrict(Workers) })
        {
            var doc = System.Text.Json.JsonDocument.Parse(schema);
            var items = doc.RootElement.GetProperty("properties").GetProperty("subtasks").GetProperty("items");
            Assert.True(items.GetProperty("properties").TryGetProperty("decisions", out _));
            Assert.Contains(items.GetProperty("required").EnumerateArray(), e => e.GetString() == "decisions");
            Assert.Contains(items.GetProperty("required").EnumerateArray(), e => e.GetString() == "contextFiles");
        }
    }

    [Fact]
    public void Context_files_that_do_not_exist_or_repeat_files_are_dropped()
    {
        var subtask = S("A", ["src/A.cs"]) with { ContextFiles = ["./SRC/a.cs", "src/Missing.cs", "src/B.cs", "src/B.cs"] };

        var r = PlanValidator.Validate(new Plan([subtask]), Workers, fileExists: p => p != "src/Missing.cs");

        Assert.True(r.IsValid, string.Join("; ", r.Errors));
        Assert.Equal(["src/B.cs"], r.Plan!.Subtasks[0].ContextFiles);
    }

    [Fact]
    public void Read_plan_subtask_is_rejected()
    {
        var r = PlanValidator.Validate(
            new Plan([new Subtask("read-plan", "Read plan", "Read docs/projects-chat-ux-implementation-plan.md", ["docs/projects-chat-ux-implementation-plan.md"], [], "Plan read and understood", "dsh")]),
            Workers);

        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("read-only exploration/reading subtask is not allowed"));
    }

    // A free lead (Nemotron on OpenRouter, 2026-12-21) planned "explore" before the real work twice in a row and the job
    // failed: the reading step goes away, and whoever waited on it waits on what it waited on.
    [Fact]
    public void Read_only_subtask_beside_real_work_is_dropped_and_its_dependents_rewired()
    {
        var r = PlanValidator.Validate(
            new Plan([
                new Subtask("options", "Add ConnectTimeout option", "Add the property", ["src/Options.cs"], [], "Option exists with a 5 s default", "dsh"),
                new Subtask("explore-1", "Explore repository structure", "Look at the code", [], ["options"], "Understand the current implementation", "dsh"),
                new Subtask("handler", "Apply ConnectTimeout in the handler", "Use the option", ["src/Handler.cs"], ["explore-1"], "Connect fails after the timeout", "dsh"),
            ]),
            Workers);

        Assert.True(r.IsValid, string.Join("; ", r.Errors));
        Assert.Equal(["options", "handler"], r.Plan!.Subtasks.Select(s => s.Id));
        Assert.Equal(["options"], r.Plan.Subtasks[1].DependsOn);
        Assert.Equal(["explore-1"], r.DroppedSubtasks);
    }

    [Theory]
    // Leads number their subtasks; "1-explore-files" is one that reached a real plan.
    [InlineData("1-explore-files", false)]
    [InlineData("02_read-plan", false)]
    [InlineData("3.inspect", false)]
    [InlineData("2-write-tests", true)]
    [InlineData("2fa-login", true)]
    [InlineData("2024-export", true)]
    public void Read_only_id_is_recognized_behind_a_step_number(string id, bool valid)
    {
        var r = PlanValidator.Validate(
            new Plan([new Subtask(id, "Explore PlanValidator and JobRunner", "Look at the code", ["src/Foo.cs"], [], "Understand the current Validate signature", "dsh")]),
            Workers);

        Assert.Equal(valid, r.IsValid);
    }

    [Fact]
    public void Title_only_read_subtask_with_understood_acceptance_is_rejected()
    {
        var r = PlanValidator.Validate(
            new Plan([new Subtask("step-1", "Read Phase 4 of docs/plan.md", "Read the plan file", ["docs/plan.md"], [], "Plan read and understood", "dsh")]),
            Workers);

        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("read-only exploration/reading subtask is not allowed"));
    }

    [Fact]
    public void Plan_targeting_only_referenced_plan_doc_on_implementation_prompt_is_rejected()
    {
        var r = PlanValidator.Validate(
            new Plan([new Subtask("step-1", "Apply Phase 2 notes", "Edit docs/plan.md", ["docs/plan.md"], [], "Updated", "dsh")]),
            Workers,
            "Implemente a Fase 2 do plano em docs/plan.md",
            _ => true);

        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("only targets referenced plan/documentation files"));
    }

    [Fact]
    public void Doc_update_prompt_and_read_plus_implement_subtask_are_allowed()
    {
        var docUpdate = PlanValidator.Validate(
            new Plan([new Subtask("step-1", "Update section 5", "Add section 5 to docs/plan.md", ["docs/plan.md"], [], "Section 5 present", "dsh")]),
            Workers,
            "Atualize docs/plan.md adicionando a seção 5",
            _ => true);
        Assert.True(docUpdate.IsValid);

        var impl = PlanValidator.Validate(
            new Plan([new Subtask("step-1", "Read config and implement parser", "Implement Parser.cs", ["src/Parser.cs"], [], "Parser tests pass", "dsh")]),
            Workers,
            "Implemente o parser seguindo docs/plan.md",
            _ => true);
        Assert.True(impl.IsValid);
    }

    [Theory]
    [InlineData("Crie o arquivo ola.txt na raiz contendo exatamente a linha: ola capataz.", "ola.txt", "", true)]
    [InlineData("Create CHANGELOG.md with a first entry", "CHANGELOG.md", "", true)]
    [InlineData("Crie ola.txt conforme docs/plan.md", "ola.txt", "docs/plan.md", true)]
    [InlineData("Implemente a Fase 2 do plano em docs/plan.md", "docs/plan.md", "docs/plan.md", false)]
    [InlineData("Crie o endpoint descrito em docs/Plan.md", "docs/Plan.md", "docs/Plan.md", false)]
    public void Only_existing_files_count_as_referenced_docs(string prompt, string target, string existing, bool valid)
    {
        var r = PlanValidator.Validate(
            new Plan([new Subtask("step-1", "Apply the request", "Write the file", [target], [], "File present", "dsh")]),
            Workers,
            prompt,
            path => string.Equals(path, existing, StringComparison.Ordinal));

        Assert.Equal(valid, r.IsValid);
    }

    [Fact]
    public void Referenced_file_exists_only_inside_the_repo()
    {
        var root = Directory.CreateTempSubdirectory("capataz-ref-");
        try
        {
            var repo = root.CreateSubdirectory("repo").FullName;
            File.WriteAllText(Path.Combine(repo, "in.md"), "x");
            File.WriteAllText(Path.Combine(root.FullName, "out.md"), "x");

            Assert.True(ReferencedFilesReader.Exists(repo, "in.md"));
            Assert.False(ReferencedFilesReader.Exists(repo, "missing.md"));
            Assert.False(ReferencedFilesReader.Exists(repo, "../out.md"));
        }
        finally { root.Delete(recursive: true); }
    }
}
