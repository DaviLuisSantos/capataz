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

function Markdown({ file }: { file: LoadedText }) {
  const ref = useRef<HTMLDivElement>(null);
  const html = useMemo(() => safeHtml(markdownPreview(firstChars(file.text, MAX_CHARS))), [file]);
  useEffect(() => { if (ref.current) enhanceMarkdown(ref.current, () => announce(t('job.shared.codeCopied'))); }, [html]);
  return (
    <>
      <Cut notes={[(file.cut || file.text.length > MAX_CHARS) && chars()]} />
      <div ref={ref} class="md file-text" dangerouslySetInnerHTML={{ __html: html }} />
    </>
  );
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
      <div class="md file-text">
        <table>
          <thead><tr>{table.header.map((cell, i) => <th key={i} scope="col">{cell}</th>)}</tr></thead>
          <tbody>{table.rows.map((row, r) => <tr key={r}>{row.map((cell, i) => <td key={i}>{cell}</td>)}</tr>)}</tbody>
        </table>
      </div>
    </>
  );
}

function Plain({ file, json }: { file: LoadedText; json: boolean }) {
  const formatted = useMemo(() => (json && !file.cut ? formatJson(file.text) : null), [file, json]);
  const text = formatted ?? file.text;
  return (
    <>
      {json && !file.cut && formatted === null && <p class="t-warn">{t('job.previewTab.invalidJson')}</p>}
      <Cut notes={[(file.cut || text.length > MAX_CHARS) && chars()]} />
      <pre class="mono file-text">{firstChars(text, MAX_CHARS)}</pre>
    </>
  );
}

/** A text file of the job, read once: a version of an artifact never changes. */
export function TextFile({ a, kind }: { a: Artifact; kind: TextKind }) {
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
  return <Plain file={state.file} json={kind === 'json'} />;
}
