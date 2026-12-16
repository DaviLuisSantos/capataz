import { signal } from '@preact/signals';
import { Fragment } from 'preact';
import { useEffect, useRef, useState } from 'preact/hooks';
import { buildSideBySide, mergeText, parseDiff } from './derive';
import {
  appendToDraft, clearNotes, diffNotes, followUpText, noteSpot, sameSpot, setNote, type NoteSpot,
} from './diffNotes';
import { clip, plural } from './fmt';
import { fileExt, highlightLine } from './highlight';
import {
  activeDiff, announce, closeDiff, dialog, diffSidebarWidth, discardJob, fetchDiff, getDraftText, isDiscarded, isMerged,
  jobData, liveSummary, mergeJob, openDiff, openSession, setDiffSidebarWidth, setDraftText, syncJobBase, threadOfJob,
} from './store';
import { closePanel } from './panel';
import type { DiffFile, DiffLine } from './types';
import { Icon, startPointerResize } from './ui';

type Load = { state: 'loading' } | { state: 'error'; msg: string } | { state: 'ready'; raw: string; files: DiffFile[] };
type ViewMode = 'unified' | 'split';

function savedMode(): ViewMode {
  try { return localStorage.getItem('capataz.diffMode') === 'split' ? 'split' : 'unified'; } catch { return 'unified'; }
}
// Shared by the panel tab and the full screen view, as are the bumps that make both reload after a base update.
const viewMode = signal<ViewMode>(savedMode());
const revisions = signal<Record<string, number>>({});

function setViewMode(m: ViewMode) {
  viewMode.value = m;
  try { localStorage.setItem('capataz.diffMode', m); } catch { /* ignore */ }
}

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
  if (!req) return null;
  return (
    <div class="modal-back diff-back" onMouseDown={(e) => { if (e.target === e.currentTarget && !dialog.value) closeDiff(); }}>
      <div class="modal diffmodal" role="dialog" aria-modal="true" aria-label="Alterações do pedido">
        <DiffContent key={`${req.key}:${req.id}`} paneKey={req.key} id={req.id} file={req.file} full />
      </div>
    </div>
  );
}

/** The editor keeps its own text, so typing does not render the whole diff again. */
function NoteEditor({ initial, onText, onSave, onCancel }: {
  initial: string; onText: (text: string) => void; onSave: () => void; onCancel: () => void;
}) {
  const ref = useRef<HTMLTextAreaElement>(null);
  useEffect(() => { ref.current?.focus(); }, []);
  return (
    <div class="diff-note diff-note-edit">
      <textarea class="field" ref={ref} rows={3} defaultValue={initial} aria-label="Comentário da linha"
        placeholder="O que ajustar nesta linha?"
        onInput={(e) => onText(e.currentTarget.value)}
        onKeyDown={(e) => {
          if (e.isComposing) return;
          if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); onCancel(); }
          else if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); onSave(); }
        }} />
      <div class="diff-note-actions">
        <button type="button" class="btn btn-sm btn-primary" onClick={onSave}>Salvar comentário</button>
        <button type="button" class="btn btn-sm" onClick={onCancel}>Cancelar</button>
      </div>
    </div>
  );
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

/** The diff of one request, the same in the side panel tab and (with `full`) in the full screen view. */
export function DiffContent({ paneKey, id, file, full = false }: { paneKey: string; id: string; file?: string; full?: boolean }) {
  const [load, setLoad] = useState<Load>({ state: 'loading' });
  const [sel, setSel] = useState(0);
  const [filter, setFilter] = useState('');
  const [copied, setCopied] = useState(false);
  const [syncBusy, setSyncBusy] = useState(false);
  const [syncNote, setSyncNote] = useState('');
  const mode = viewMode.value;
  const [stacked, setStacked] = useState(
    () => typeof window !== 'undefined' && !!window.matchMedia?.('(max-width: 780px)').matches,
  );
  const closeRef = useRef<HTMLButtonElement>(null);
  const prevFocus = useRef<Element | null>(null);

  const thread = threadOfJob.value.get(id);
  const sum = thread?.jobs.find((j) => j.id === id) ?? jobData.value[id]?.j ?? null;
  const liveJob = sum ? liveSummary(sum) : null;
  const prompt = liveJob?.prompt ?? id;
  const revision = revisions.value[id] ?? 0;
  const narrow = !full || stacked;
  const [editing, setEditing] = useState<NoteSpot | null>(null);
  const editText = useRef('');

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
    let live = true;
    fetchDiff(id)
      .then((raw) => live && setLoad({ state: 'ready', raw, files: parseDiff(raw) }))
      .catch((e) => live && setLoad({ state: 'error', msg: (e as Error).message }));
    return () => { live = false; };
  }, [id, revision]);

  // Only the full screen view takes the focus, and gives it back on close.
  useEffect(() => {
    if (!full) return;
    prevFocus.current = document.activeElement;
    closeRef.current?.focus();
    return () => { (prevFocus.current as HTMLElement | null)?.focus?.(); };
  }, []);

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
    if (!full) return;
    const onKey = (e: KeyboardEvent) => {
      if (dialog.value) return;
      // Escape in the comment editor only cancels the comment.
      if (e.key === 'Escape' && (e.target as Element | null)?.closest?.('.diff-note-edit')) return;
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

  const saveEditing = () => {
    if (!editing) return;
    setNote(id, { ...editing, text: editText.current });
    setEditing(null);
  };

  const editNote = (spot: NoteSpot) => {
    if (editing && sameSpot(editing, spot)) return;
    saveEditing();
    editText.current = diffNotes.value[id]?.find((n) => sameSpot(n, spot))?.text ?? '';
    setEditing(spot);
  };

  const askFollowUp = () => {
    const targetFile = curFile?.name;
    saveEditing();
    const request = followUpText(diffNotes.value[id] ?? []);
    closeDiff();
    // A panel drawn over the conversation would hide the text box.
    const panel = document.getElementById(`ta-${paneKey}`)?.closest('.pane')?.querySelector('.side-panel');
    if (panel && getComputedStyle(panel).position === 'absolute') closePanel(paneKey);
    openSession(paneKey);
    if (request) {
      setDraftText(paneKey, appendToDraft(getDraftText(paneKey), request));
      clearNotes(id);
    } else if (targetFile && !getDraftText(paneKey).trim()) {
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
      if (res.status === 'ok') revisions.value = { ...revisions.value, [id]: (revisions.value[id] ?? 0) + 1 };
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

  const notes = diffNotes.value[id] ?? [];
  const canComment = delivered;

  const lineNumber = (spot: NoteSpot | null, value: number | null | undefined) =>
    canComment && spot && value != null ? (
      <button type="button" class="ln" aria-label={`Comentar a linha ${value}`}>{value}</button>
    ) : <span class="ln">{value ?? ''}</span>;

  const lineClick = (spot: NoteSpot | null) => {
    if (!canComment || !spot) return undefined;
    // A drag to select code is not a request to comment.
    return () => { if (!window.getSelection()?.toString()) editNote(spot); };
  };

  const noteBox = (spot: NoteSpot | null) => {
    if (!spot) return null;
    const key = `${spot.line}${spot.removed ? 'r' : ''}`;
    if (editing && sameSpot(editing, spot)) {
      return (
        <NoteEditor key={`edit-${key}`} initial={editText.current} onText={(t) => { editText.current = t; }}
          onSave={saveEditing} onCancel={() => setEditing(null)} />
      );
    }
    const note = notes.find((n) => sameSpot(n, spot));
    if (!note) return null;
    return (
      <div key={`note-${key}`} class="diff-note">
        <div class="diff-note-text"><Icon name="diff" /> {note.text}</div>
        {canComment && (
          <div class="diff-note-actions">
            <button type="button" class="btn btn-sm" onClick={() => editNote(spot)}>Editar</button>
            <button type="button" class="btn btn-sm" onClick={() => setNote(id, { ...spot, text: '' })}>Remover</button>
          </div>
        )}
      </div>
    );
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
          style={narrow ? undefined : { width: `${diffSidebarWidth.value}px` }}>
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

        {!narrow && (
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
                <div class={`diff-code unified${canComment ? ' commentable' : ''}`}>
                  {curFile.lines.map((l, i) => {
                    if (l.k === 'hunk') {
                      return <div key={i} class="dl hunk"><span class="ln" /><span class="ln" /><span class="dl-sig" /><span class="dl-txt">{l.t}</span></div>;
                    }
                    const { sig, html } = renderCodeHtml(l, ext);
                    const spot = noteSpot(curFile.name, l);
                    return (
                      <Fragment key={`${curFile.name}:${i}`}>
                        <div class={`dl ${l.k}`} onClick={lineClick(spot)}>
                          {lineNumber(l.k === 'del' ? spot : null, l.oldNum)}
                          {lineNumber(l.k === 'del' ? null : spot, l.newNum)}
                          <span class="dl-sig">{sig}</span>
                          <span class="dl-txt" dangerouslySetInnerHTML={{ __html: html }} />
                        </div>
                        {noteBox(spot)}
                      </Fragment>
                    );
                  })}
                </div>
              ) : (
                <div class={`diff-code split${canComment ? ' commentable' : ''}`}>
                  {sbsRows.map((r, i) => {
                    if (r.kind === 'hunk') {
                      return <div key={i} class="sbs-hunk">{r.hunk}</div>;
                    }
                    const L = r.left;
                    const R = r.right;
                    const lc = L ? renderCodeHtml(L, ext) : null;
                    const rc = R ? renderCodeHtml(R, ext) : null;
                    const ls = L ? noteSpot(curFile.name, L) : null;
                    const rs = R ? noteSpot(curFile.name, R) : null;
                    return (
                      <Fragment key={`${curFile.name}:${i}`}>
                        <div class="sbs-row">
                          <div class={`sbs-cell ${L ? L.k : 'empty'}`} onClick={lineClick(ls)}>
                            {lineNumber(L?.k === 'del' ? ls : null, L?.oldNum)}
                            <span class="dl-sig">{lc?.sig ?? ''}</span>
                            {lc ? <span class="dl-txt" dangerouslySetInnerHTML={{ __html: lc.html }} /> : <span class="dl-txt"> </span>}
                          </div>
                          <div class={`sbs-cell ${R ? R.k : 'empty'}`} onClick={lineClick(rs)}>
                            {lineNumber(rs, R?.newNum)}
                            <span class="dl-sig">{rc?.sig ?? ''}</span>
                            {rc ? <span class="dl-txt" dangerouslySetInnerHTML={{ __html: rc.html }} /> : <span class="dl-txt"> </span>}
                          </div>
                        </div>
                        {ls?.removed ? noteBox(ls) : null}
                        {noteBox(rs)}
                      </Fragment>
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

  const totals = files.length > 0 && (
    <span class="chip">{plural(files.length, 'arquivo', 'arquivos')} · +{totalAdd} -{totalDel}</span>
  );
  const modeSwitch = (
    <div class="layout-switch" role="group" aria-label="Modo de visualização do diff">
      <button type="button" class={`btn btn-sm${mode === 'unified' ? ' btn-primary' : ''}`}
        aria-pressed={mode === 'unified'} onClick={() => setViewMode('unified')}>Unificado</button>
      <button type="button" class={`btn btn-sm${mode === 'split' ? ' btn-primary' : ''}`}
        aria-pressed={mode === 'split'} onClick={() => setViewMode('split')}>Lado a lado</button>
    </div>
  );
  const copyButton = load.state === 'ready' && (
    <button type="button" class="btn btn-sm" onClick={copyRaw}>{copied ? 'Copiado' : 'Copiar diff'}</button>
  );

  const content = (
    <>
      <div class="diff-head">
        {full ? (
          <>
            <Icon name="diff" />
            <span class="diff-title" title={prompt}>Alterações · {clip(prompt, 70)}</span>
            {totals}
            {modeSwitch}
            {copyButton}
            <button type="button" class="icon-btn" ref={closeRef} title="Fechar (Esc)" aria-label="Fechar as alterações" onClick={closeDiff}>
              <Icon name="close" />
            </button>
          </>
        ) : (
          <>
            {modeSwitch}
            {totals}
            {copyButton}
            <button type="button" class="btn btn-sm" onClick={() => openDiff(paneKey, id, curFile?.name ?? file)}>Tela cheia</button>
          </>
        )}
      </div>
      <div class="diff-body">{body}</div>
      {delivered && (
        <div class="diff-foot">
          <span class="diff-hint" role="status">
            {notes.length
              ? `${plural(notes.length, 'comentário', 'comentários')}: "Pedir ajuste" leva para a caixa de texto, sem enviar.`
              : 'Clique numa linha para comentar nela.'}
          </span>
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
        </div>
      )}
    </>
  );

  return full ? content : <div class="diff-tab">{content}</div>;
}
