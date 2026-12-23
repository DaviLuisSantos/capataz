import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { locale, t } from '../i18n';
import { enhanceMarkdown, safeHtml } from '../markdown';
import { announce } from '../store';
import {
  firstChars, formatJson, markdownPreview, MAX_CELL, MAX_CHARS, MAX_COLUMNS, parseTable, readText,
  type LoadedText, type TextKind,
} from './filePreview';
import { artifactUrl, type Artifact } from './previewState';

const chars = () => t('job.previewTab.firstChars', { n: MAX_CHARS.toLocaleString(locale()) });

function Cut({ notes }: { notes: (string | false)[] }) {
  const shown = notes.filter(Boolean);
  return shown.length > 0 ? <p class="muted" role="note">{shown.join(' ')} {t('job.previewTab.downloadRest')}</p> : null;
}

function pageOf(text: string): string | null {
  const html = markdownPreview(text);
  try {
    return html === null ? null : safeHtml(html);
  } catch {
    return null;
  }
}

function Markdown({ file }: { file: LoadedText }) {
  const ref = useRef<HTMLDivElement>(null);
  const html = useMemo(() => pageOf(file.text), [file]);
  useEffect(() => { if (ref.current) enhanceMarkdown(ref.current, () => announce(t('job.shared.codeCopied'))); }, [html]);
  if (html === null) return <Plain file={file} note={t('job.previewTab.plainMarkdown')} />;
  return <div ref={ref} class="md file-text" dangerouslySetInnerHTML={{ __html: html }} />;
}

function Table({ file }: { file: LoadedText }) {
  const table = useMemo(() => parseTable(file.text, file.cut), [file]);
  return (
    <>
      <Cut notes={[
        table.moreRows && t('job.previewTab.firstRows', { n: table.rows.length }),
        table.moreColumns && t('job.previewTab.firstColumns', { n: MAX_COLUMNS }),
        table.cutCells && t('job.previewTab.cutCells', { n: MAX_CELL.toLocaleString(locale()) }),
      ]} />
      <div class="md md-table-wrap file-text">
        <table>
          <thead><tr>{table.header.map((cell, i) => <th key={i} scope="col">{cell}</th>)}</tr></thead>
          <tbody>{table.rows.map((row, r) => <tr key={r}>{row.map((cell, i) => <td key={i}>{cell}</td>)}</tr>)}</tbody>
        </table>
      </div>
    </>
  );
}

function Json({ file }: { file: LoadedText }) {
  const text = useMemo(() => (file.cut ? file.text : formatJson(file.text)), [file]);
  return text === null ? <Plain file={file} note={t('job.previewTab.invalidJson')} /> : <Plain file={{ ...file, text }} />;
}

function Plain({ file, note }: { file: LoadedText; note?: string }) {
  const { text } = file;
  return (
    <>
      {note && <p class="t-warn" role="note">{note}</p>}
      <Cut notes={[(file.cut || text.length > MAX_CHARS) && chars()]} />
      <pre class="mono file-text">{firstChars(text, MAX_CHARS)}</pre>
    </>
  );
}

/** A text file of the job, read and shown only while it is open; the only file of a job starts open. */
export function TextFile({ a, kind, alone }: { a: Artifact; kind: TextKind; alone: boolean }) {
  const [open, setOpen] = useState(alone);
  return (
    <details open={open} onToggle={(e) => setOpen(e.currentTarget.open)}>
      <summary>{t('job.previewTab.showContent')}</summary>
      {open && <Content a={a} kind={kind} />}
    </details>
  );
}

function Content({ a, kind }: { a: Artifact; kind: TextKind }) {
  const [state, setState] = useState<{ id: string; file?: LoadedText } | null>(null);
  useEffect(() => {
    let live = true;
    readText(a, artifactUrl(a.id)).then(
      (file) => { if (live) setState({ id: a.id, file }); },
      () => { if (live) setState({ id: a.id }); },
    );
    return () => { live = false; };
  }, [a.id]);
  if (state?.id !== a.id) return <p class="muted">{t('job.previewTab.loading')}</p>;
  if (!state.file) return <p class="t-bad" role="alert">{t('job.previewTab.loadFailed')}</p>;
  if (!state.file.text.trim()) return <p class="muted">{t('job.previewTab.blank')}</p>;
  if (kind === 'markdown') return <Markdown file={state.file} />;
  if (kind === 'table') return <Table file={state.file} />;
  return kind === 'json' ? <Json file={state.file} /> : <Plain file={state.file} />;
}
