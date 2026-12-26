import type { Plan } from '../types';

/** The full plan sent by the staged editor, retaining fields the editor does not change. */
export function planEditPayload(plan: Plan, workers: Record<string, string> = {}): Plan {
  return {
    ...plan,
    subtasks: plan.subtasks.map((task) => ({
      ...task,
      description: task.description ?? '',
      acceptance: task.acceptance ?? '',
      files: [...(task.files ?? [])],
      dependsOn: [...(task.dependsOn ?? [])],
      worker: workers[task.id] ?? task.worker,
      model: task.model?.trim() || null,
      effort: task.effort?.trim() || null,
      rolePrompt: task.rolePrompt?.trim() || null,
    })),
  };
}

/** Removing a task also removes incoming dependency edges to it. */
export function removePlanTask(plan: Plan, id: string): Plan {
  return {
    ...plan,
    subtasks: plan.subtasks.filter((task) => task.id !== id).map((task) => ({
      ...task,
      dependsOn: (task.dependsOn ?? []).filter((dependency) => dependency !== id),
    })),
  };
}
