import { useEffect, useRef, useState } from 'preact/hooks';
import { buildSideBySide, mergeText, parseDiff } from './derive';
import { clip, plural } from './fmt';
import { fileExt, highlightLine } from './highlight';
import {
  activeDiff, announce, closeDiff, dialog, diffSidebarWidth, discardJob, fetchDiff, getDraftText, isDiscarded, isMerged,
  jobData, liveSummary, mergeJob, openSession, setDiffSidebarWidth, setDraftText, syncJobBase, threadOfJob,
} from './store';
import type { DiffFile, DiffLine } from './types';
import { Icon, startPointerResize } from './ui';

type Load = { state: 'loading' } | { state: 'error'; msg: string } | { state: 'ready'; raw: string; files: DiffFile[] };
type ViewMode = 'unified' | 'split';

function splitPathParts(name: string): { dir: string; base: string } {
  const i = Math.max(name.lastIndexOf('/'), name.lastIndexOf('\\'));
  return i >= 0 ? { dir: name.slice(0, i), base: name.slice(i + 1) } : { dir: '', base: name };
}

function renderCodeHtml(line: DiffLine, ext: string): { sig: string; html: string } {
  if (line.k === 'add' || line.k === 'del' || line.k === 'ctx') {
    const first = line.t[0] ?? ' ';
    const sig = first === '+' || first === '-' || first === ' ' ? first : ' ';
    const code = first === '+' || first === '-' || first === ' ' ? line.t.slice(1) : line.t;
    return { sig, html: highlightLine(code, ext) };
  }
  return { sig: '', html: highlightLine(line.t, ext) };
}

export function DiffView() {
  const req = activeDiff.value;
  return req ? <DiffModal key={`${req.key}:${req.id}`} paneKey={req.key} id={req.id} file={req.file} /> : null;
}

function normDiffPath(p: string): string {
  const n = p.replace(/\\/g, '/');
  const marker = '/worktrees/';
  const idx = n.indexOf(marker);
  if (idx >= 0) {
    const after = n.slice(idx + marker.length);
    const slash = after.indexOf('/');
    if (slash >= 0) return after.slice(slash + 1);
  }
  return n.replace(/^\.\//, '').replace(/^\/+/, '');
}

function DiffModal({ paneKey, id, file }: { paneKey: string; id: string; file?: string }) {
  const [load, setLoad] = useState<Load>({ state: 'loading' });
  const [sel, setSel] = useState(0);
  const [filter, setFilter] = useState('');
  const [copied, setCopied] = useState(false);
  const [syncBusy, setSyncBusy] = useState(false);
  const [syncNote, setSyncNote] = useState('');
  const [mode, setMode] = useState<ViewMode>(() => {
    try { return localStorage.getItem('capataz.diffMode') === 'split' ? 'split' : 'unified'; } catch { return 'unified'; }
  });
  const [stacked, setStacked] = useState(
    () => typeof window !== 'undefined' && !!window.matchMedia?.('(max-width: 780px)').matches,
  );
  const closeRef = useRef<HTMLButtonElement>(null);
  const prevFocus = useRef<Element | null>(null);

  const thread = threadOfJob.value.get(id);
  const sum = thread?.jobs.find((j) => j.id === id) ?? jobData.value[id]?.j ?? null;
  const liveJob = sum ? liveSummary(sum) : null;
  const prompt = liveJob?.prompt ?? id;

  const setViewMode = (m: ViewMode) => {
    setMode(m);
    try { localStorage.setItem('capataz.diffMode', m); } catch { /* ignore */ }
  };

  useEffect(() => {
    const mq = window.matchMedia?.('(max-width: 780px)');
    if (!mq) return;
    const onChange = () => setStacked(mq.matches);
    onChange();
    mq.addEventListener?.('change', onChange);
    return () => mq.removeEventListener?.('change', onChange);
  }, []);

  const startDiffResize = (e: PointerEvent) => {
    startPointerResize(e, {
      axis: 'x',
      initial: diffSidebarWidth.value,
      min: 200,
      max: 480,
      onMove: setDiffSidebarWidth,
      onReset: () => setDiffSidebarWidth(268),
      dragTarget: (e.currentTarget as HTMLElement | null)?.closest('.diff-body') ?? null,
    });
  };

  useEffect(() => {
    prevFocus.current = document.activeElement;
    let live = true;
    fetchDiff(id)
      .then((raw) => live && setLoad({ state: 'ready', raw, files: parseDiff(raw) }))
      .catch((e) => live && setLoad({ state: 'error', msg: (e as Error).message }));
    closeRef.current?.focus();
    return () => {
      live = false;
      (prevFocus.current as HTMLElement | null)?.focus?.();
    };
  }, [id]);

  const files = load.state === 'ready' ? load.files : [];
  useEffect(() => {
    if (load.state !== 'ready') return;
    const want = file ? normDiffPath(file) : '';
    const i = want ? load.files.findIndex((f) => normDiffPath(f.name) === want) : -1;
    setFilter('');
    setSel(i >= 0 ? i : 0);
  }, [load, file]);
  const words = filter.toLowerCase().split(/\s+/).filter(Boolean);
  const visible = words.length ? files.filter((f) => words.every((w) => f.name.toLowerCase().includes(w))) : files;
  const safeSel = Math.min(sel, Math.max(0, visible.length - 1));
  const curFile = visible[safeSel] ?? null;

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (dialog.value) return;
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); closeDiff(); return; }
      const tag = (e.target as HTMLElement | null)?.tagName;
      if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return;
      if ((e.key === 'j' || e.key === 'ArrowDown') && visible.length > 0) {
        e.preventDefault();
        setSel((s) => Math.min(visible.length - 1, s + 1));
      } else if ((e.key === 'k' || e.key === 'ArrowUp') && visible.length > 0) {
        e.preventDefault();
        setSel((s) => Math.max(0, s - 1));
      }
    };
    document.addEventListener('keydown', onKey, true);
    return () => document.removeEventListener('keydown', onKey, true);
  }, [visible.length]);

  const totalAdd = files.reduce((a, f) => a + f.add, 0);
  const totalDel = files.reduce((a, f) => a + f.del, 0);
  const delivered = !!liveJob && liveJob.status === 'completed' && !!liveJob.integrationBranch && !isDiscarded(id);
  const merged = isMerged(id);

  const copyRaw = async () => {
    if (load.state !== 'ready') return;
    try {
      await navigator.clipboard.writeText(load.raw);
      setCopied(true);
      announce('Diff copiado');
      setTimeout(() => setCopied(false), 1800);
    } catch { /* ignore */ }
  };

  const askFollowUp = () => {
    const targetFile = curFile?.name;
    closeDiff();
    openSession(paneKey);
    if (targetFile && !getDraftText(paneKey).trim()) {
      setDraftText(paneKey, `Sobre ${targetFile}: `);
    }
    setTimeout(() => document.getElementById(`ta-${paneKey}`)?.focus(), 30);
  };

  const askMerge = () => {
    dialog.value = {
      text: `Juntar ${liveJob?.integrationBranch ?? 'a branch de integração'} na branch atual do seu repositório com git merge --no-ff?`,
      okLabel: 'Fazer merge',
      onOk: async () => { const res = await mergeJob(id); announce(mergeText(res).text); },
    };
  };

  const askSync = async () => {
    setSyncBusy(true);
    setSyncNote('');
    try {
      const res = await syncJobBase(id);
      const msg = res.reason || res.status;
      setSyncNote(msg);
      announce(msg);
      if (res.status === 'ok') {
        const raw = await fetchDiff(id);
        setLoad({ state: 'ready', raw, files: parseDiff(raw) });
      }
    } catch (e) {
      setSyncNote((e as Error).message);
    } finally {
      setSyncBusy(false);
    }
  };

  const askDiscard = () => {
    dialog.value = {
      text: 'Apagar as branches deste pedido? Isso não mexe na sua branch.',
      okLabel: 'Apagar',
      danger: true,
      onOk: () => { discardJob(id).then(() => closeDiff()).catch(() => {}); },
    };
  };

  let body;
  if (isDiscarded(id)) body = <div class="panel-msg">As branches foram descartadas; as alterações não estão mais disponíveis.</div>;
  else if (load.state === 'loading') body = <div class="panel-msg">Carregando as alterações…</div>;
  else if (load.state === 'error') body = <div class="panel-msg t-bad">Não foi possível carregar as alterações: {load.msg}</div>;
  else if (!files.length) body = <div class="panel-msg">Nenhuma alteração.</div>;
  else {
    // Group visible files by directory while preserving selection index.
    const groups: { dir: string; items: { file: DiffFile; idx: number; base: string }[] }[] = [];
    const byDir = new Map<string, { file: DiffFile; idx: number; base: string }[]>();
    visible.forEach((f, idx) => {
      const { dir, base } = splitPathParts(f.name);
      const key = dir || '(raiz)';
      let arr = byDir.get(key);
      if (!arr) { arr = []; byDir.set(key, arr); groups.push({ dir: key, items: arr }); }
      arr.push({ file: f, idx, base });
    });

    const ext = curFile ? fileExt(curFile.name) : '';
    const sbsRows = curFile && mode === 'split' ? buildSideBySide(curFile.lines) : [];

    body = (
      <>
        <aside class="diff-sidebar" aria-label="Arquivos alterados"
          style={stacked ? undefined : { width: `${diffSidebarWidth.value}px` }}>
          <div class="diff-filter">
            <input class="field" value={filter} placeholder="Filtrar arquivos…" aria-label="Filtrar arquivos no diff"
              onInput={(e) => { setFilter(e.currentTarget.value); setSel(0); }} />
          </div>
          <div class="diff-select-bar">
            <select class="field mono" aria-label="Selecionar arquivo" value={String(safeSel)}
              onChange={(e) => setSel(Number(e.currentTarget.value))}>
              {visible.map((x, i) => (
                <option key={x.name} value={String(i)}>{`${x.name} (+${x.add} -${x.del})`}</option>
              ))}
            </select>
          </div>
          <div class="diff-files" role="listbox" aria-label={`Arquivos alterados: ${plural(visible.length, 'arquivo', 'arquivos')}`}>
            {visible.length === 0 && <p class="side-empty">Nenhum arquivo corresponde.</p>}
            {groups.map((g) => (
              <div class="diff-dir-group" key={g.dir}>
                <div class="diff-dir mono" title={g.dir}>{g.dir}</div>
                {g.items.map(({ file: x, idx: i, base }) => (
                  <button key={x.name} type="button" class={`diff-file${x === curFile ? ' sel' : ''}`}
                    title={x.name} aria-selected={x === curFile} onClick={() => setSel(i)}>
                    <span class="fname">{base}</span>
                    <span class="nums">
                      {x.add > 0 && <span class="add-n">+{x.add}</span>}
                      {x.del > 0 && <span class="del-n">-{x.del}</span>}
                    </span>
                  </button>
                ))}
              </div>
            ))}
          </div>
        </aside>

        {!stacked && (
          <div class="diff-resizer" role="separator" aria-orientation="vertical"
            aria-label="Redimensionar lista de arquivos" title="Arraste para redimensionar; duplo-clique restaura 268px"
            style={{ width: '5px', flex: 'none', cursor: 'col-resize', touchAction: 'none' }}
            onPointerDown={startDiffResize} />
        )}

        <div class="diff-main" tabIndex={0} aria-label={curFile ? `Alterações de ${curFile.name}` : 'Alterações'}>
          {!curFile ? (
            <div class="panel-msg">Nenhum arquivo selecionado.</div>
          ) : (
            <>
              <div class="diff-file-bar mono">
                <span class="diff-file-path">{curFile.name}</span>
                <span class="nums">
                  {curFile.add > 0 && <span class="add-n">+{curFile.add}</span>}
                  {curFile.del > 0 && <span class="del-n">-{curFile.del}</span>}
                </span>
              </div>
              {mode === 'unified' ? (
                <div class="diff-code unified">
                  {curFile.lines.map((l, i) => {
                    if (l.k === 'hunk') {
                      return <div key={i} class="dl hunk"><span class="ln" /><span class="ln" /><span class="dl-sig" /><span class="dl-txt">{l.t}</span></div>;
                    }
                    const { sig, html } = renderCodeHtml(l, ext);
                    return (
                      <div key={i} class={`dl ${l.k}`}>
                        <span class="ln">{l.oldNum ?? ''}</span>
                        <span class="ln">{l.newNum ?? ''}</span>
                        <span class="dl-sig">{sig}</span>
                        <span class="dl-txt" dangerouslySetInnerHTML={{ __html: html }} />
                      </div>
                    );
                  })}
                </div>
              ) : (
                <div class="diff-code split">
                  {sbsRows.map((r, i) => {
                    if (r.kind === 'hunk') {
                      return <div key={i} class="sbs-hunk">{r.hunk}</div>;
                    }
                    const L = r.left;
                    const R = r.right;
                    const lc = L ? renderCodeHtml(L, ext) : null;
                    const rc = R ? renderCodeHtml(R, ext) : null;
                    return (
                      <div key={i} class="sbs-row">
                        <div class={`sbs-cell ${L ? L.k : 'empty'}`}>
                          <span class="ln">{L?.oldNum ?? ''}</span>
                          <span class="dl-sig">{lc?.sig ?? ''}</span>
                          {lc ? <span class="dl-txt" dangerouslySetInnerHTML={{ __html: lc.html }} /> : <span class="dl-txt"> </span>}
                        </div>
                        <div class={`sbs-cell ${R ? R.k : 'empty'}`}>
                          <span class="ln">{R?.newNum ?? ''}</span>
                          <span class="dl-sig">{rc?.sig ?? ''}</span>
                          {rc ? <span class="dl-txt" dangerouslySetInnerHTML={{ __html: rc.html }} /> : <span class="dl-txt"> </span>}
                        </div>
                      </div>
                    );
                  })}
                </div>
              )}
            </>
          )}
        </div>
      </>
    );
  }

  return (
    <div class="modal-back diff-back" onMouseDown={(e) => { if (e.target === e.currentTarget && !dialog.value) closeDiff(); }}>
      <div class="modal diffmodal" role="dialog" aria-modal="true" aria-label="Alterações do pedido">
        <div class="diff-head">
          <Icon name="diff" />
          <span class="diff-title" title={prompt}>Alterações · {clip(prompt, 70)}</span>
          {files.length > 0 && (
            <span class="chip">{plural(files.length, 'arquivo', 'arquivos')} · +{totalAdd} -{totalDel}</span>
          )}
          <div class="layout-switch" role="group" aria-label="Modo de visualização do diff">
            <button type="button" class={`btn btn-sm${mode === 'unified' ? ' btn-primary' : ''}`}
              aria-pressed={mode === 'unified'} onClick={() => setViewMode('unified')}>Unificado</button>
            <button type="button" class={`btn btn-sm${mode === 'split' ? ' btn-primary' : ''}`}
              aria-pressed={mode === 'split'} onClick={() => setViewMode('split')}>Lado a lado</button>
          </div>
          {load.state === 'ready' && (
            <button type="button" class="btn btn-sm" onClick={copyRaw}>{copied ? 'Copiado' : 'Copiar diff'}</button>
          )}
          {delivered && (
            <>
              <button type="button" class="btn btn-sm" onClick={askFollowUp}>Pedir ajuste</button>
              {!merged && (
                <>
                  <button type="button" class="btn btn-sm" disabled={syncBusy} onClick={askSync} title={syncNote || 'Sincronizar com HEAD atual'}>
                    {syncBusy ? 'Sincronizando…' : 'Atualizar base'}
                  </button>
                  <button type="button" class="btn btn-green btn-sm" onClick={askMerge}>Merge</button>
                </>
              )}
              <button type="button" class="btn btn-sm" onClick={askDiscard}>Descartar</button>
            </>
          )}
          <button type="button" class="icon-btn" ref={closeRef} title="Fechar (Esc)" aria-label="Fechar as alterações" onClick={closeDiff}>
            <Icon name="close" />
          </button>
        </div>
        <div class="diff-body">{body}</div>
      </div>
    </div>
  );
}
