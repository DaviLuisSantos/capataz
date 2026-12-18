import { useState } from 'preact/hooks';
import { announce, dialog, discardJob, executePlan, planWorkers } from '../../store';
import type { JobState } from '../../types';

export function PlanReview({ job }: { job: JobState }) {
  if (job.status !== 'planned') return null;
  const subtasks = job.plan?.subtasks ?? [];
  const swaps = planWorkers.value[job.id] ?? {};
  const workerCount = new Set(subtasks.map((s) => swaps[s.id] || s.worker)).size;
  const taskCount = subtasks.length;
  return (
    <section class="team-sec" aria-label="Revisão do plano">
      <h3>Revisão do plano</h3>
      <p class="team-desc">Confira a equipe e aprove para iniciar a execução</p>
      <div class="team-plan">
        <div class="team-plan-steps">1 Revisar plano → 2 Executar</div>
        <p class="team-desc">
          Os executores só começam depois da aprovação. Aprovar cria {workerCount} {workerCount === 1 ? 'executor' : 'executores'} e agenda {taskCount} {taskCount === 1 ? 'tarefa' : 'tarefas'}.
        </p>
      </div>
    </section>
  );
}

/** Last child of the panel so `position: sticky` keeps it at the bottom while the long panel scrolls. */
export function PlanActions({ job, k }: { job: JobState; k: string }) {
  const [busy, setBusy] = useState(false);

  if (job.status !== 'planned') return null;

  const approve = async () => {
    if (busy) return;
    setBusy(true);
    try {
      await executePlan(job.id);
    } catch (err) {
      announce(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  };

  const backToChat = () => {
    document.getElementById(`ta-${k}`)?.focus();
  };

  const discard = () => {
    dialog.value = {
      text: 'Descartar este plano?',
      okLabel: 'Descartar',
      danger: true,
      onOk: () => {
        dialog.value = {
          text: 'Isso apaga as branches deste pedido. Não mexe na sua branch. Confirmar?',
          okLabel: 'Confirmar',
          danger: true,
          onOk: () => {
            void discardJob(job.id).catch((err) => announce(err instanceof Error ? err.message : String(err)));
          },
        };
      },
    };
  };

  return (
    <div class="team-plan-foot">
        <button type="button" class="btn btn-primary btn-sm" disabled={busy} onClick={() => void approve()}>
          Aprovar e executar
        </button>
        <button type="button" class="btn btn-sm" disabled={busy} onClick={backToChat}>
          Voltar ao chat para revisar
        </button>
        <button type="button" class="btn btn-danger btn-sm" disabled={busy} onClick={discard}>
          Descartar plano
        </button>
    </div>
  );
}
