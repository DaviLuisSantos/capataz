import { useState } from 'preact/hooks';
import { mergeText } from '../derive';
import { dur, plural, stepLimited, unique, usd4 } from '../fmt';
import { announce, isDiscarded, isMerged, projectInfo, setProjectAutoMerge } from '../store';
import type { JobBaseSyncResult, JobState, MergeResponse } from '../types';
import { Elapsed } from '../ui';
import { Answer } from './Answer';

interface FinalProps {
  j: JobState;
  merge: { busy?: boolean; res?: MergeResponse } | null;
  sync: { busy?: boolean; res?: JobBaseSyncResult } | null;
  executing?: boolean;
  discardErr: string;
  onDiff: () => void;
  onSync: () => void;
  onExecutePlan: () => void;
  onAdjustPlan?: () => void;
  onMerge: () => void;
  onDiscard: () => void;
  onCancel: () => void;
  onResume: () => void;
  onRetryWithPlan?: () => void;
  onEditPrompt?: () => void;
}

export function FinalCard({ j, merge, sync, executing, discardErr, onDiff, onSync, onExecutePlan, onAdjustPlan, onMerge, onDiscard, onCancel, onResume, onRetryWithPlan, onEditPrompt }: FinalProps) {
  const [branchCopied, setBranchCopied] = useState(false);
  const [autoMergeBusy, setAutoMergeBusy] = useState(false);
  const cost = usd4(j.estimatedCostUsd);
  const time = dur(j.durationMs);

  if (!j.isTerminal) {
    return (
      <div class="card b-run run-bar" role="group" aria-label="Pedido em andamento">
        <span class="typing-dots" aria-hidden="true"><i /><i /><i /></span>
        <span class="t-run">{j.deferred ? 'aguardando cota ociosa' : j.status === 'preparing' ? 'preparando o repositório' : j.status === 'planning' ? 'planejando' : 'rodando'}</span>
        <span class="mono muted"><Elapsed since={j.createdAt} /></span>
        <span class="mono muted">{cost}</span>
        <span class="grow" />
        <button type="button" class="btn btn-danger" onClick={onCancel}>Cancelar</button>
      </div>
    );
  }

  const limited = stepLimited(j.warning);
  // Partial is what the worker declared left undone; the step limit is a separate warning.
  const partialNote = j.partial && <div class="warn-band">O worker informou que não terminou. Falta: {j.partial}</div>;

  if (j.status === 'completed' && (j.question || j.noChanges)) {
    return (
      <div class={`card final ${limited || j.partial ? 'b-warn' : 'b-ok'}`} role="group"
        aria-label={j.partial ? (j.noChanges ? 'Nada foi implementado' : 'Entregue parcialmente') : j.question ? 'Pergunta respondida' : 'Respondido sem alterar arquivos'}>
        <div class={`final-title ${limited || j.partial ? 't-warn' : 't-ok'}`}>{j.partial ? (j.noChanges ? 'Nada foi implementado' : 'Entregue parcialmente') : limited ? 'Entregue com aviso' : 'Respondido'}</div>
        <div class="card-meta mono">{time} · {cost}</div>
        {j.noChanges && <div class="card-meta">Nenhum arquivo foi alterado.</div>}
        {partialNote}
        {limited && <div class="warn-band">O worker atingiu o limite de passos; a resposta pode estar incompleta.</div>}
        {j.answer ? <Answer text={j.answer} /> : <div class="card-meta">O worker não deixou uma resposta final.</div>}
      </div>
    );
  }

  const stepWarning = limited && <div class="warn-band">O worker atingiu o limite de passos; o trabalho feito foi entregue. Revise o diff.</div>;

  if (j.status === 'completed' && j.integrationBranch) {
    if (isDiscarded(j.id)) {
      return (
        <div class="card b-info final" role="group" aria-label="Branches descartadas">
          <div class="final-title t-info">Branches descartadas</div>
          <div class="card-meta">As alterações deste pedido foram apagadas; sua branch não foi tocada.</div>
        </div>
      );
    }
    const files = unique(j.subtasks.flatMap((s) => s.files));
    const merged = j.merged || isMerged(j.id) || merge?.res?.status === 'merged';
    const autoMergeOn = !!projectInfo(j.repoPath)?.autoMerge;
    const warn = limited || !!j.unverified || !!j.partial;
    const title = j.partial ? 'Entregue parcialmente' : limited ? 'Entregue com aviso' : j.unverified ? 'Concluído sem verificação' : 'Entregue';
    const mt = merge?.res ? mergeText(merge.res) : null;
    return (
      <div class={`card final ${warn ? 'b-warn' : 'b-ok'}`} role="group" aria-label={title === 'Entregue' ? 'Pedido entregue' : title}>
        <div class={`final-title ${warn ? 't-warn' : 't-ok'}`}>{title}</div>
        <div class="card-meta mono">{[files.length ? plural(files.length, 'arquivo', 'arquivos') : null, time, cost].filter(Boolean).join(' · ')}</div>
        {partialNote}
        {stepWarning}
        {j.unverified && <div class="card-meta t-warn">Nada foi testado: este projeto não tem comando de teste. Confira o diff antes de juntar.</div>}
        <div class="branch-row">
          <code class="branch">{j.integrationBranch}</code>
          <button type="button" class="btn btn-sm" title="Copiar nome da branch"
            onClick={async () => {
              try {
                await navigator.clipboard.writeText(j.integrationBranch!);
                setBranchCopied(true);
                announce('Nome da branch copiado');
                setTimeout(() => setBranchCopied(false), 1800);
              } catch { /* ignore */ }
            }}>
            {branchCopied ? 'Copiada' : 'Copiar branch'}
          </button>
        </div>
        <div class="card-meta">{merged ? 'Sua branch recebeu este pedido.' : 'Sua branch não foi tocada. O merge junta com git merge --no-ff.'}</div>
        {!merged && j.autoMerge && <div class="card-meta t-warn">Merge automático não feito. {j.autoMerge.message}</div>}
        {!merged && !j.autoMerge && autoMergeOn && <div class="card-meta">Merge automático ativado para os próximos pedidos.</div>}
        <div class="row-btns">
          <button type="button" class="btn" onClick={onDiff}>Ver diff</button>
          {!merged && (
            <>
              <button type="button" class="btn" disabled={!!sync?.busy || !!j.syncing} onClick={onSync}>{sync?.busy || j.syncing ? 'Sincronizando…' : 'Atualizar base'}</button>
              <button type="button" class="btn btn-green" disabled={!!merge?.busy} onClick={onMerge}>{merge?.busy ? 'Juntando…' : 'Merge'}</button>
              {!autoMergeOn && (
                <button type="button" class="btn" disabled={autoMergeBusy}
                  title="Ativa o merge automático para os próximos pedidos deste projeto (quando os testes passarem e a entrega estiver completa)"
                  onClick={async () => {
                    setAutoMergeBusy(true);
                    try { await setProjectAutoMerge(j.repoPath, true); }
                    catch (e) { announce((e as Error).message); }
                    finally { setAutoMergeBusy(false); }
                  }}>
                  {autoMergeBusy ? 'Ativando…' : 'Ativar merge automático'}
                </button>
              )}
            </>
          )}
          <button type="button" class="btn" onClick={onDiscard}>Descartar</button>
        </div>
        {sync?.res && <p class="msg-res t-bad" role="alert">{sync.res.reason || sync.res.status}</p>}
        {!sync?.res && !j.syncing && j.lastSync && (
          <p class={`msg-res ${j.lastSync.verified || !j.lastSync.reason ? 't-ok' : 't-warn'}`} role="status">
            {j.lastSync.reason || (j.lastSync.repaired ? 'Base atualizada com reparo.' : 'Base atualizada com o HEAD atual.')}
          </p>
        )}
        {mt && <p class={`msg-res ${mt.ok ? 't-ok' : 't-bad'}`} role="status">{mt.text}</p>}
        {!mt && merged && <p class="msg-res t-ok">Merge feito.</p>}
        {discardErr && <p class="msg-res t-bad" role="alert">{discardErr}</p>}
      </div>
    );
  }

  if (j.status === 'completed') {
    return (
      <div class={`card ${j.partial ? 'b-warn' : 'b-info'} final`} role="group" aria-label={j.partial ? 'Entregue parcialmente' : 'Concluído sem alterações'}>
        <div class={`final-title ${j.partial ? 't-warn' : 't-info'}`}>{j.partial ? 'Entregue parcialmente' : j.unverified ? 'Concluído sem verificação' : 'Concluído'}</div>
        <div class="card-meta">Este pedido não deixou alterações para juntar. {time} · {cost}</div>
        {partialNote}
        {stepWarning}
      </div>
    );
  }
  if (j.status === 'planned') {
    return (
      <div class="card b-info final" role="group" aria-label="Plano pronto para revisão">
        <div class="final-title t-info">Plano pronto — pronto para implementar?</div>
        <div class="card-meta">Revise o plano acima. Você pode aprovar e executar essas subtarefas agora (sem replanejar) ou ajustar o plano abaixo. {time} · {cost}</div>
        <div class="row-btns">
          <button type="button" class="btn btn-green" disabled={executing} onClick={onExecutePlan}>
            {executing ? 'Iniciando execução…' : 'Executar plano'}
          </button>
          {onAdjustPlan && (
            <button type="button" class="btn" disabled={executing} onClick={onAdjustPlan}>Ajustar plano</button>
          )}
        </div>
      </div>
    );
  }
  if (j.status === 'failed' && j.escalatedTo) {
    return (
      <div class="card b-info final" role="group" aria-label="Pedido replanejado">
        <div class="final-title t-info">Replanejado</div>
        <div class="card-meta">{j.reason ? j.reason + '. ' : ''}O Capataz abriu um pedido novo com o lead para refazer o trabalho; ele aparece logo abaixo.</div>
      </div>
    );
  }
  if (j.status === 'failed') {
    const interrupted = /^interrupted/.test(j.reason || '');
    const kept = j.completedSubtasks.length;
    const total = j.subtasks.length;
    const title = interrupted ? 'Interrompido'
      : 'Falhou' + (j.failureKind === 'needs_human' ? ' · precisa de você' : j.failureKind === 'budget_exceeded' ? ' · orçamento'
        : j.failureKind === 'worker_out_of_credit' ? ' · worker sem saldo' : '');
    const out = (j.lastTestOutput || []).slice(-12);
    return (
      <div class={`card final ${interrupted ? 'b-warn' : 'b-bad'}`} role="group" aria-label="Motivo da falha">
        <div class={`final-title ${interrupted ? 't-warn' : 't-bad'}`}>{title}</div>
        {j.reason && <div class="card-meta">{j.reason}</div>}
        <div class="card-meta mono">{time} · {cost}</div>
        {j.question && j.answer && (
          <>
            <div class="card-meta">Resposta parcial:</div>
            <Answer text={j.answer} />
          </>
        )}
        {out.length > 0 && <pre class="fail-out" tabIndex={0} aria-label="Final da saída dos testes">{out.join('\n')}</pre>}
        {interrupted ? (
          <>
            <div class="card-meta">
              {total
                ? `O servidor parou no meio. ${kept} de ${total} ${total === 1 ? 'subtarefa' : 'subtarefas'} já estava pronta e será mantida.`
                : 'O servidor parou antes do plano ficar pronto.'}
            </div>
            <div class="row-btns"><button type="button" class="btn btn-green" onClick={onResume}>Retomar</button></div>
          </>
        ) : !j.escalatedTo && (onRetryWithPlan || onEditPrompt) && (
          <div class="row-btns">
            {onRetryWithPlan && !j.question && <button type="button" class="btn btn-primary btn-sm" onClick={onRetryWithPlan}>Tentar com plano</button>}
            {onEditPrompt && <button type="button" class="btn btn-sm" onClick={onEditPrompt}>Editar e reenviar</button>}
          </div>
        )}
      </div>
    );
  }
  return (
    <div class="card b-muted final" role="group" aria-label="Cancelado">
      <div class="final-title t-muted">Cancelado</div>
      {j.reason && <div class="card-meta">{j.reason}</div>}
      {j.question && j.answer && <Answer text={j.answer} />}
    </div>
  );
}
