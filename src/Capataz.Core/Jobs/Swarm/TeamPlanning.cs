using System.Text;
using Capataz.Core.Contracts;

namespace Capataz.Core.Jobs;

public static class TeamPlanning
{
    public static Plan SeedPlan(TeamProfile profile)
    {
        if (profile.SeedTasks is not { Count: > 0 }) throw new ArgumentException("Seed profiles require initial tasks.");
        return ApplyMembers(new Plan([.. profile.SeedTasks.Select((task, index) => new Subtask(
            task.Id ?? $"task-{index + 1}", task.Title ?? "", task.Description ?? "", task.Files ?? [], task.DependsOn ?? [],
            task.Acceptance ?? "", task.Worker ?? "", task.VerifyAlone ?? true, task.Decisions, task.ContextFiles,
            Model: task.Model, Effort: task.Effort, RolePrompt: task.RolePrompt, Assignee: task.Assignee,
            Kind: task.Kind, Objective: task.Objective, InScope: task.InScope, Verify: task.Verify))], $"Team {profile.Name}"), profile);
    }

    public static Plan ApplyMembers(Plan plan, TeamProfile? profile)
    {
        if (profile?.Members is not { Count: > 0 } members) return plan;
        return plan with
        {
            Subtasks = [.. plan.Subtasks.Select((task, index) =>
            {
                var member = task.Assignee is { } assigned
                    ? members.FirstOrDefault(member => member.Id == assigned)
                        ?? throw new ArgumentException($"Unknown team member '{assigned}'.")
                    : members[index % members.Count];
                return task with
                {
                    Assignee = member.Id,
                    Worker = string.IsNullOrWhiteSpace(task.Worker) ? member.Worker ?? "" : task.Worker,
                    Model = task.Model ?? member.Model, Effort = task.Effort ?? member.Effort,
                    RolePrompt = task.RolePrompt ?? member.RolePrompt,
                };
            })],
        };
    }

    public static string CaptainContext(TeamProfile profile)
    {
        var text = new StringBuilder("## Team roster\nAssign tasks to member IDs using assignee. Respect roles and their tool policies.\n");
        foreach (var member in profile.Members ?? [])
            text.AppendLine($"- {member.Id}: role={member.Role}; worker={member.Worker}; model={member.Model}; effort={member.Effort}; role prompt={member.RolePrompt}");
        if (profile.QualityGates)
            text.AppendLine("Quality gates are enabled. Every task requires objective, acceptance, inScope and verify. Use kind=review or requirements for gates; they must return JSON {verdict,summary,findings:[{severity,file,line,message}]}, with pass, needs_revision or reject.");
        return text.ToString();
    }
}
