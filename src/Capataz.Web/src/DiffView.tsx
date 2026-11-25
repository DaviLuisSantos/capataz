import { useEffect, useRef, useState } from 'preact/hooks';
import { parseDiff } from './derive';
import { clip, plural } from './fmt';
import { fetchDiff, isDiscarded, threadOfJob } from './store';
import type { DiffFile } from './types';
import { Icon } from './ui';

type Load = { state: 'loading' } | { state: 'error'; msg: string } | { state: 'ready'; files: DiffFile[] };

/** The changes of a delivered job, shown over its pane. */
export function DiffView({ id, onClose }: { id: string; onClose: () => void }) {
  const [load, setLoad] = useState<Load>({ state: 'loading' });
  const [sel, setSel] = useState(0);
  const close = useRef<HTMLButtonElement>(null);
  const prompt = threadOfJob.value.get(id)?.jobs.find((j) => j.id === id)?.prompt ?? id;

  useEffect(() => {
    let live = true;
    fetchDiff(id)
      .then((txt) => live && setLoad({ state: 'ready', files: parseDiff(txt) }))
      .catch((e) => live && setLoad({ state: 'error', msg: (e as Error).message }));
    close.current?.focus();
    return () => { live = false; };
  }, [id]);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape' && !document.querySelector('.modal-back')) { e.preventDefault(); onClose(); } };
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
  }, [onClose]);

  let body;
  if (isDiscarded(id)) body = <div class="panel-msg">As branches foram descartadas; as alterações não estão mais disponíveis.</div>;
  else if (load.state === 'loading') body = <div class="panel-msg">Carregando as alterações…</div>;
  else if (load.state === 'error') body = <div class="panel-msg t-bad">Não foi possível carregar as alterações: {load.msg}</div>;
  else if (!load.files.length) body = <div class="panel-msg">Nenhuma alteração.</div>;
  else {
    const f = load.files[Math.min(sel, load.files.length - 1)];
    body = (
      <>
        <ul class="diff-files" aria-label={`Arquivos alterados: ${plural(load.files.length, 'arquivo', 'arquivos')}`}>
          {load.files.map((x, i) => (
            <li key={x.name}>
              <button type="button" class={`diff-file${x === f ? ' sel' : ''}`} aria-pressed={x === f} onClick={() => setSel(i)}>
                <span class="fname">{x.name}</span>
                <span class="nums">{x.add > 0 && <span class="add-n">+{x.add}</span>}{x.del > 0 && <span class="del-n">-{x.del}</span>}</span>
              </button>
            </li>
          ))}
        </ul>
        <pre class="diff-code" tabIndex={0} aria-label={`Alterações de ${f.name}`}>
          {f.lines.map((l, i) => <span key={i} class={`dl ${l.k}`}>{l.t === '' ? ' ' : l.t}</span>)}
        </pre>
      </>
    );
  }

  return (
    <div class="diffpanel" role="dialog" aria-label="Alterações do pedido">
      <div class="diff-head">
        <Icon name="diff" />
        <span class="diff-title">Alterações · {clip(prompt, 70)}</span>
        <button type="button" class="icon-btn" ref={close} aria-label="Fechar as alterações" onClick={onClose}><Icon name="close" /></button>
      </div>
      <div class="diff-body">{body}</div>
    </div>
  );
}
