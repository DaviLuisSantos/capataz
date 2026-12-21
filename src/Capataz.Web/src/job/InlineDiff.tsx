// The changed files of a delivery, inside the conversation ("só a conversa"). Nothing is read until it is opened,
// and only the lines on screen are rendered, so a large diff does not weigh on the scroll.
import { useEffect, useState } from 'preact/hooks';
import { parseDiff } from '../derive';
import { fileExt, highlightLine } from '../highlight';
import { t, tn } from '../i18n';
import { fetchDiff } from '../store';
import type { DiffFile, DiffLine } from '../types';
import { Icon } from '../ui';

const PREVIEW_LINES = 8;
const MORE_LINES = 200;
const OPEN_FILES = 2;
const FILE_STEP = 20;

type Load = { state: 'loading' } | { state: 'error'; msg: string } | { state: 'ready'; files: DiffFile[] };

function Line({ line, ext }: { line: DiffLine; ext: string }) {
  if (line.k === 'hunk') {
    return <div class="dl hunk"><span class="ln" /><span class="dl-sig" /><span class="dl-txt">{line.t}</span></div>;
  }
  const marked = /^[+\- ]/.test(line.t);
  return (
    <div class={`dl ${line.k}`}>
      <span class="ln">{line.newNum ?? line.oldNum ?? ''}</span>
      <span class="dl-sig">{marked ? line.t[0] : ''}</span>
      <span class="dl-txt" dangerouslySetInnerHTML={{ __html: highlightLine(marked ? line.t.slice(1) : line.t, ext) }} />
    </div>
  );
}

function FileBlock({ file, startOpen, onComment }: { file: DiffFile; startOpen: boolean; onComment: () => void }) {
  const [open, setOpen] = useState(startOpen);
  const [shown, setShown] = useState(PREVIEW_LINES);
  // The card header already names the file: the first hunk header adds nothing to it.
  const lines = file.lines[0]?.k === 'hunk' ? file.lines.slice(1) : file.lines;
  const left = Math.max(0, lines.length - shown);
  const ext = fileExt(file.name);

  return (
    <div class="idiff-file">
      <div class="idiff-head">
        <button type="button" class="idiff-name mono" aria-expanded={open} title={file.name} onClick={() => setOpen(!open)}>
          <span class={`chev${open ? ' open' : ''}`}><Icon name="chevron" size={12} /></span>
          <span class="idiff-path">{file.name}</span>
        </button>
        <span class="nums mono"><span class="add-n">+{file.add}</span> <span class="del-n">-{file.del}</span></span>
        <button type="button" class="act-btn" aria-label={t('job.inlineDiff.commentFile', { name: file.name })} onClick={onComment}>{t('job.inlineDiff.comment')}</button>
      </div>
      {open && (
        <>
          <div class="idiff-code" tabIndex={0} aria-label={t('job.inlineDiff.hunks', { name: file.name })}>
            {lines.slice(0, shown).map((l, i) => <Line key={i} line={l} ext={ext} />)}
          </div>
          {left > 0 && (
            <button type="button" class="idiff-more" onClick={() => setShown(shown + MORE_LINES)}>
              {tn('job.inlineDiff.moreLines', Math.min(left, MORE_LINES))}
            </button>
          )}
        </>
      )}
    </div>
  );
}

/** `auto` loads right away (the last request); older deliveries wait for a click. */
export function InlineDiff({ jobId, auto, onOpen }: { jobId: string; auto?: boolean; onOpen: (file: string) => void }) {
  const [wanted, setWanted] = useState(!!auto);
  const [load, setLoad] = useState<Load>({ state: 'loading' });
  const [count, setCount] = useState(FILE_STEP);

  useEffect(() => {
    if (!wanted) return;
    let live = true;
    setLoad({ state: 'loading' });
    fetchDiff(jobId)
      .then((raw) => live && setLoad({ state: 'ready', files: parseDiff(raw) }))
      .catch((e) => live && setLoad({ state: 'error', msg: (e as Error).message }));
    return () => { live = false; };
  }, [jobId, wanted]);

  if (!wanted) {
    return <div class="idiff"><button type="button" class="link-btn" onClick={() => setWanted(true)}>{t('job.inlineDiff.show')}</button></div>;
  }
  if (load.state === 'loading') return <div class="idiff card-meta">{t('job.inlineDiff.loading')}</div>;
  if (load.state === 'error') return <div class="idiff card-meta t-bad">{t('job.inlineDiff.loadFailed', { error: load.msg })}</div>;
  if (!load.files.length) return <div class="idiff card-meta">{t('job.inlineDiff.none')}</div>;

  const left = load.files.length - count;
  return (
    <div class="idiff" role="group" aria-label={t('job.inlineDiff.changedFiles')}>
      {load.files.slice(0, count).map((f, i) => (
        <FileBlock key={f.name} file={f} startOpen={i < OPEN_FILES} onComment={() => onOpen(f.name)} />
      ))}
      {left > 0 && (
        <button type="button" class="link-btn" onClick={() => setCount(count + FILE_STEP)}>
          {tn('job.inlineDiff.moreFiles', Math.min(left, FILE_STEP))}
        </button>
      )}
    </div>
  );
}
