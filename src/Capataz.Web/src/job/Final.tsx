import type { ComponentChildren } from 'preact';
import { useState } from 'preact/hooks';
import { canContinue, mergeText } from '../derive';
import { dur, plural, stepLimited, unique, usd4 } from '../fmt';
import { serverText } from '../serverText';
import { announce, isDiscarded, isMerged, projectInfo, setProjectAutoMerge } from '../store';
import { needsYou } from '../threadRows';
import type { JobBaseSyncResult, JobState, MergeResponse, Tone } from '../types';
import { Elapsed } from '../ui';
import { Answer } from './Answer';
import { Glyph } from './Thread';

interface FinalProps {
  j: JobState;
  merge: { busy?: boolean; res?: MergeResponse } | null;
  sync: { busy?: boolean; res?: JobBaseSyncResult } | null;
  executing?: boolean;
  discardErr: string;
  /** False when the thread already shows the test output on its tests row. */
  showTestOutput?: boolean;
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

/** The plumb line's weight: where the thread ends when the next move is the user's. */
function Prumo() {
  return (
    <svg class="prumo" viewBox="0 0 16 24" width="16" height="24" aria-hidden="true">
      <path d="M8 0v7M3 7h10L8 23z" />
    </svg>
  );
}

/**
 * The one box at the end of the thread. The striped ribbon and the amber weight appear only when the user decides
 * (`needsYou`); every other ending uses the same box without them.
 */
function Box({ tone, vez, label, title, meta, children }: {
  tone: Tone; vez: boolean; label: string; title: string; meta?: ComponentChildren; children?: ComponentChildren;
}) {
  return (
    <div class={`th-end${vez ? ' vez' : ''}`}>
      {vez && <Prumo />}
      <div class={`fbox${vez ? ' vez' : ''}`} role="group" aria-label={label}>
        <div class="fbox-head">
          <h3 class={`fbox-title t-${tone}`}>{title}</h3>
          {meta && <span class="fbox-meta mono">{meta}</span>}
        </div>
        {children}
      </div>
    </div>
  );
}

export function FinalCard({ j, merge, sync, executing, discardErr, showTestOutput = true, onDiff, onSync, onExecutePlan, onAdjustPlan, onMerge, onDiscard, onCancel, onResume, onRetryWithPlan, onEditPrompt }: FinalProps) {
  const [branchCopied, setBranchCopied] = useState(false);
  const [autoMergeBusy, setAutoMergeBusy] = useState(false);
  const cost = usd4(j.estimatedCostUsd);
  const time = dur(j.durationMs);
  // Server reasons come in English; `next` goes on its own line below.
  const why = serverText(j.reason);
  const whyNext = why.next && <p class="fbox-text">{why.next}</p>;

  if (!j.isTerminal) {
    return (
      <div class="th-end run">
        <div class="th-row th-running" role="group" aria-label="Pedido em andamento">
          <Glyph name="spin" tone="run" spin />
          <div class="th-head">
            <span class="th-main">
              <span class="th-title t-run">{j.deferred ? 'aguardando cota ociosa' : j.status === 'preparing' ? 'preparando o repositório' : j.status === 'planning' ? 'planejando' : 'rodando'}</span>
              <span class="th-sub mono"><Elapsed since={j.createdAt} /> · {cost}</span>
            </span>
            <button type="button" class="btn btn-danger btn-sm" onClick={onCancel}>Cancelar</button>
          </div>
        </div>
      </div>
    );
  }

  const merged = j.merged || isMerged(j.id) || merge?.res?.status === 'merged';
  const discarded = isDiscarded(j.id);
  const vez = needsYou(j, { merged, discarded });
  // One main button per box: amber only when the decision is the user's.
  const main = vez ? 'btn btn-vez' : 'btn';
  const limited = stepLimited(j.warning);
  // Partial is what the worker declared left undone; the step limit is a separate warning.
  const partialNote = j.partial && <div class="warn-band">O executor informou que não terminou. Falta: {j.partial}</div>;

  if (j.status === 'completed' && (j.question || j.noChanges)) {
    const title = j.partial ? (j.noChanges ? 'Nada foi implementado' : 'Entregue parcialmente') : limited ? 'Entregue com aviso' : 'Respondido';
    const warn = limited || !!j.partial;
    return (
      <Box tone={warn ? 'warn' : 'ok'} vez={vez} title={title} meta={`${time} · ${cost}`}
        label={j.partial ? title : j.question ? 'Pergunta respondida' : 'Respondido sem alterar arquivos'}>
        {j.noChanges && <p class="fbox-text">Nenhum arquivo foi alterado.</p>}
        {partialNote}
        {limited && <div class="warn-band">O executor atingiu o limite de passos; a resposta pode estar incompleta.</div>}
        {j.answer ? <Answer text={j.answer} /> : <p class="fbox-text">O executor não deixou uma resposta final.</p>}
      </Box>
    );
  }

  const stepWarning = limited && <div class="warn-band">O executor atingiu o limite de passos; o trabalho feito foi entregue. Revise o diff.</div>;

  if (j.status === 'completed' && j.integrationBranch) {
    if (discarded) {
      return (
        <Box tone="muted" vez={false} label="Branches descartadas" title="Branches descartadas">
          <p class="fbox-text">As alterações deste pedido foram apagadas; sua branch não foi tocada.</p>
        </Box>
      );
    }
    const files = unique(j.subtasks.flatMap((s) => s.files));
    const autoMergeOn = !!projectInfo(j.repoPath)?.autoMerge;
    const warn = limited || !!j.unverified || !!j.partial;
    const title = j.partial ? 'Entregue parcialmente' : limited ? 'Entregue com aviso' : j.unverified ? 'Concluído sem verificação' : 'Entregue';
    const mt = merge?.res ? mergeText(merge.res) : null;
    const held = !merged && j.autoMerge ? serverText(j.autoMerge.message) : null;
    // With a step-limit warning the diff comes first; otherwise the merge is the decision left.
    const diffFirst = merged || limited;
    const diffBtn = <button type="button" class={diffFirst ? main : 'btn'} onClick={onDiff}>Ver diff</button>;
    return (
      <Box tone={merged ? 'ok' : warn ? 'warn' : 'ok'} vez={vez} title={title}
        label={warn ? title : 'Pedido entregue'}
        meta={[files.length ? plural(files.length, 'arquivo', 'arquivos') : null, time, cost].filter(Boolean).join(' · ')}>
        {partialNote}
        {stepWarning}
        {j.unverified && <p class="fbox-text t-warn">Nada foi testado: este projeto não tem comando de teste. Confira o diff antes de juntar.</p>}
        <p class="fbox-text">{merged ? 'Sua branch recebeu este pedido.' : 'Sua branch não foi tocada. O Merge junta este pedido a ela.'}</p>
        {held && <p class="fbox-text t-warn">Merge automático não feito. {held.text}</p>}
        {held?.next && <p class="fbox-text">{held.next}</p>}
        {!merged && !j.autoMerge && autoMergeOn && <p class="fbox-text">Merge automático ativado para os próximos pedidos.</p>}
        <div class="branch-row">
          <code class="branch">{j.integrationBranch}</code>
          <button type="button" class="btn btn-sm btn-quiet" title="Copiar nome da branch"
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
        <div class="row-btns">
          {diffFirst && diffBtn}
          {!merged && (
            <>
              <button type="button" class={diffFirst ? 'btn' : main} disabled={!!merge?.busy} onClick={onMerge}>{merge?.busy ? 'Juntando…' : 'Merge'}</button>
              {!diffFirst && diffBtn}
              <button type="button" class="btn" disabled={!!sync?.busy || !!j.syncing} onClick={onSync}>{sync?.busy || j.syncing ? 'Sincronizando…' : 'Atualizar base'}</button>
              {!autoMergeOn && (
                <button type="button" class="btn btn-quiet" disabled={autoMergeBusy}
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
          <button type="button" class="btn btn-quiet" onClick={onDiscard}>Descartar</button>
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
      </Box>
    );
  }

  if (j.status === 'completed') {
    const title = j.partial ? 'Entregue parcialmente' : j.unverified ? 'Concluído sem verificação' : 'Concluído';
    return (
      <Box tone={j.partial ? 'warn' : 'info'} vez={vez} title={title} meta={`${time} · ${cost}`}
        label={j.partial ? 'Entregue parcialmente' : 'Concluído sem alterações'}>
        <p class="fbox-text">Este pedido não deixou alterações para juntar.</p>
        {partialNote}
        {stepWarning}
      </Box>
    );
  }
  if (j.status === 'planned') {
    return (
      <Box tone="info" vez={vez} label="Plano pronto para revisão" title="Plano pronto — pronto para implementar?" meta={`${time} · ${cost}`}>
        <p class="fbox-text">Revise o plano acima. Você pode aprovar e executar essas subtarefas agora (sem replanejar) ou ajustar o plano abaixo.</p>
        <div class="row-btns">
          <button type="button" class={main} disabled={executing} onClick={onExecutePlan}>
            {executing ? 'Iniciando execução…' : 'Executar plano'}
          </button>
          {onAdjustPlan && (
            <button type="button" class="btn" disabled={executing} onClick={onAdjustPlan}>Ajustar plano</button>
          )}
        </div>
      </Box>
    );
  }
  if (j.status === 'failed' && j.escalatedTo) {
    return (
      <Box tone="info" vez={false} label="Pedido replanejado" title="Replanejado">
        <p class="fbox-text">{why.text ? why.text.replace(/\.$/, '') + '. ' : ''}O Capataz abriu um pedido novo com o Planejamento para refazer o trabalho; ele aparece logo abaixo.</p>
        {whyNext}
      </Box>
    );
  }
  if (j.status === 'failed') {
    const interrupted = /^interrupted/.test(j.reason || '');
    const kept = j.completedSubtasks.length;
    const total = j.subtasks.length;
    const title = interrupted ? 'Interrompido'
      : 'Falhou' + (j.failureKind === 'needs_human' ? ' · sua vez' : j.failureKind === 'budget_exceeded' ? ' · orçamento'
        : j.failureKind === 'worker_out_of_credit' ? ' · executor sem saldo' : '');
    const out = showTestOutput ? (j.lastTestOutput || []).slice(-12) : [];
    const retry = onRetryWithPlan && !j.question;
    const go = canContinue(j);
    return (
      <Box tone={interrupted ? 'warn' : 'bad'} vez={vez} label="Motivo da falha" title={title} meta={`${time} · ${cost}`}>
        {why.text && <p class="fbox-text">{why.text}</p>}
        {whyNext}
        {j.question && j.answer && (
          <>
            <p class="fbox-text">Resposta parcial:</p>
            <Answer text={j.answer} />
          </>
        )}
        {out.length > 0 && <pre class="fail-out" tabIndex={0} aria-label="Final da saída dos testes">{out.join('\n')}</pre>}
        {interrupted ? (
          <>
            <p class="fbox-text">
              {total
                ? `O servidor parou no meio. ${kept} de ${total} ${total === 1 ? 'subtarefa' : 'subtarefas'} já estava pronta e será mantida.`
                : 'O servidor parou antes do plano ficar pronto.'}
            </p>
            <div class="row-btns"><button type="button" class={main} onClick={onResume}>Retomar</button></div>
          </>
        ) : (go || retry || onEditPrompt) && (
          <div class="row-btns">
            {go && <button type="button" class={main} onClick={onResume}>Continuar</button>}
            {retry && <button type="button" class={go ? 'btn' : main} onClick={onRetryWithPlan}>Tentar com plano</button>}
            {onEditPrompt && <button type="button" class={go || retry ? 'btn' : main} onClick={onEditPrompt}>Editar e reenviar</button>}
          </div>
        )}
      </Box>
    );
  }
  return (
    <Box tone="muted" vez={false} label="Cancelado" title="Cancelado">
      {why.text && <p class="fbox-text">{why.text}</p>}
      {whyNext}
      {j.question && j.answer && <Answer text={j.answer} />}
      {canContinue(j) && (
        <div class="row-btns"><button type="button" class="btn" onClick={onResume}>Continuar</button></div>
      )}
    </Box>
  );
}
