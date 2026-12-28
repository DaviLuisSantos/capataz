import { createContext, type ComponentChildren } from 'preact';
import { useContext, useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { docName, docs, isDirty, openDoc } from '../docState';
import { t } from '../i18n';
import { enhanceMarkdown, markdownHtml } from '../markdown';
import { isDocument, suggestTitle } from '../messageDocs';
import { openPanel } from '../panel';
import { announce, dialog, focused, panes, threadOfJob } from '../store';
import { Icon } from '../ui';

/** Opens the diff at a file an answer cites; false when no delivery has it, and the path is copied instead. */
export const FileRefContext = createContext<((path: string, line: number) => Promise<boolean>) | null>(null);

const FILE_REF = /^((?:[A-Za-z]:)?[\w./\\@()[\]-]*\.(?=\d*[A-Za-z])[A-Za-z0-9]{1,8}):(\d+)(?:[:-]\d+)?$/;

/** The path and first line of a `file:line` reference, or null. A bare host with a port is not one. */
export function fileRef(text: string): { path: string; line: number } | null {
  const [, path, line] = FILE_REF.exec(text.trim()) ?? [];
  if (!path || (!/[\\/]/.test(path) && /\.(com|net|org|io|br|local)$/i.test(path))) return null;
  return { path, line: Number(line) };
}

export function MarkdownBody({ text }: { text: string }) {
  const openRef = useContext(FileRefContext);
  const ref = useRef<HTMLDivElement>(null);
  const html = useMemo(() => markdownHtml(text), [text]);

  useEffect(() => {
    if (!ref.current) return;
    enhanceMarkdown(ref.current, () => announce(t('job.shared.codeCopied')));
    ref.current.querySelectorAll<HTMLElement>('code').forEach((code) => {
      if (code.closest('pre, a') || !fileRef(code.textContent ?? '')) return;
      code.classList.add('file-ref');
      code.setAttribute('role', 'button');
      code.tabIndex = 0;
      code.title = t('job.answer.fileRefTitle');
    });
  }, [html]);

  const follow = async (e: Event) => {
    const code = (e.target as Element).closest<HTMLElement>('code.file-ref');
    const ref = code && fileRef(code.textContent ?? '');
    if (!code || !ref) return;
    const { path, line } = ref;
    e.preventDefault();
    // A diff that cannot be read still leaves the path to copy.
    if (await openRef?.(path, line).catch(() => false)) return;
    try {
      await navigator.clipboard.writeText(path);
      code.classList.add('copied');
      setTimeout(() => code.classList.remove('copied'), 1600);
      announce(t('job.answer.pathCopied'));
    } catch {
      announce(t('job.answer.pathCopyFailed'));
    }
  };

  return (
    <div ref={ref} class="answer md" tabIndex={0} aria-label={t('job.answer.label')} dangerouslySetInnerHTML={{ __html: html }}
      onClick={follow} onKeyDown={(e) => { if (e.key === 'Enter' || e.key === ' ') void follow(e); }} />
  );
}

export function CopyButton({ text, label = t('job.answer.copy'), spoken = t('job.answer.copiedSpoken') }: { text: string; label?: string; spoken?: string }) {
  const [copied, setCopied] = useState<'ok' | 'bad' | null>(null);
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);

  useEffect(() => () => { if (timer.current) clearTimeout(timer.current); }, []);

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text);
      setCopied('ok');
      announce(spoken);
      if (timer.current) clearTimeout(timer.current);
      timer.current = setTimeout(() => setCopied(null), 1800);
    } catch {
      setCopied('bad');
    }
  };

  return (
    <>
      <button type="button" class={`act-btn${copied === 'ok' ? ' copied' : ''}`} onClick={copy}>
        <Icon name={copied === 'ok' ? 'check' : 'copy'} size={13} />
        <span>{copied === 'ok' ? t('job.answer.copied') : label}</span>
      </button>
      {copied === 'bad' && <span class="msg-res t-bad" role="alert">{t('job.answer.copyFailed')}</span>}
    </>
  );
}

/** The pane that shows the conversation of this element: the one in focus first, when it is that conversation. */
function paneKeyOf(el: Element): string | null {
  const id = el.closest('section.msg')?.id.replace(/^job-/, '');
  const root = id ? threadOfJob.value.get(id)?.rootId : undefined;
  if (!root) return null;
  const same = (k: string) => threadOfJob.value.get(k)?.rootId === root;
  return same(focused.value) ? focused.value : panes.value.find(same) ?? null;
}

/** Opens the answer as a document beside the conversation; another document with unsaved edits asks first. */
function OpenDocButton({ text }: { text: string }) {
  const open = (e: Event) => {
    const k = paneKeyOf(e.currentTarget as Element);
    if (!k) { announce(t('job.answer.noSession')); return; }
    const cur = docs.value[k];
    const go = () => {
      // The same answer already open keeps what was done to it.
      if (cur?.base !== text) openDoc(k, { name: docName(suggestTitle(text)), text });
      openPanel(k, { tab: 'doc' });
    };
    if (isDirty(cur) && cur?.base !== text) {
      dialog.value = { text: t('job.answer.replaceDoc', { name: String(cur?.name) }), okLabel: t('job.answer.replace'), danger: true, onOk: go };
    } else go();
  };
  return (
    <button type="button" class="act-btn" onClick={open} title={t('job.answer.openDocTitle')}>
      <Icon name="eye" size={13} /> <span>{t('job.answer.openDoc')}</span>
    </button>
  );
}

/** `live` is an answer still being written: the same place, without the copy button until it is final. */
export function Answer({ text, footerExtra, live }: { text: string; footerExtra?: ComponentChildren; live?: boolean }) {
  return (
    <>
      <MarkdownBody text={text} />
      <div class="answer-actions">
        {!live && <CopyButton text={text} />}
        {!live && isDocument(text) && <OpenDocButton text={text} />}
        {footerExtra}
      </div>
    </>
  );
}
