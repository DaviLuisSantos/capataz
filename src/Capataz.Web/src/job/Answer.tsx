import { createContext, type ComponentChildren } from 'preact';
import { useContext, useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { enhanceMarkdown, markdownHtml } from '../markdown';
import { announce } from '../store';
import { Icon } from '../ui';

/** Opens the diff at a file an answer cites; false when no delivery has it, and the path is copied instead. */
export const FileRefContext = createContext<((path: string) => Promise<boolean>) | null>(null);

const FILE_REF = /^((?:[A-Za-z]:)?[\w./\\@()[\]-]*\.(?=\d*[A-Za-z])[A-Za-z0-9]{1,8}):\d+(?:[:-]\d+)?$/;

/** The path of a `file:line` reference, or null. A bare host with a port is not one. */
export function fileRefPath(text: string): string | null {
  const path = FILE_REF.exec(text.trim())?.[1];
  if (!path || (!/[\\/]/.test(path) && /\.(com|net|org|io|br|local)$/i.test(path))) return null;
  return path;
}

export function MarkdownBody({ text }: { text: string }) {
  const openRef = useContext(FileRefContext);
  const ref = useRef<HTMLDivElement>(null);
  const html = useMemo(() => markdownHtml(text), [text]);

  useEffect(() => {
    if (!ref.current) return;
    enhanceMarkdown(ref.current, () => announce('Código copiado'));
    ref.current.querySelectorAll<HTMLElement>('code').forEach((code) => {
      if (code.closest('pre, a') || !fileRefPath(code.textContent ?? '')) return;
      code.classList.add('file-ref');
      code.setAttribute('role', 'button');
      code.tabIndex = 0;
      code.title = 'Abrir no diff ou copiar o caminho';
    });
  }, [html]);

  const follow = async (e: Event) => {
    const code = (e.target as Element).closest<HTMLElement>('code.file-ref');
    const path = code && fileRefPath(code.textContent ?? '');
    if (!code || !path) return;
    e.preventDefault();
    // A diff that cannot be read still leaves the path to copy.
    if (await openRef?.(path).catch(() => false)) return;
    try {
      await navigator.clipboard.writeText(path);
      code.classList.add('copied');
      setTimeout(() => code.classList.remove('copied'), 1600);
      announce('Caminho copiado');
    } catch {
      announce('Não consegui copiar o caminho');
    }
  };

  return (
    <div ref={ref} class="answer md" tabIndex={0} aria-label="Resposta" dangerouslySetInnerHTML={{ __html: html }}
      onClick={follow} onKeyDown={(e) => { if (e.key === 'Enter' || e.key === ' ') void follow(e); }} />
  );
}

export function CopyButton({ text, label = 'Copiar', spoken = 'Resposta copiada' }: { text: string; label?: string; spoken?: string }) {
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
        <span>{copied === 'ok' ? 'Copiado' : label}</span>
      </button>
      {copied === 'bad' && <span class="msg-res t-bad" role="alert">Não consegui copiar; selecione o texto.</span>}
    </>
  );
}

/** `live` is an answer still being written: the same place, without the copy button until it is final. */
export function Answer({ text, footerExtra, live }: { text: string; footerExtra?: ComponentChildren; live?: boolean }) {
  return (
    <>
      <MarkdownBody text={text} />
      <div class="answer-actions">
        {!live && <CopyButton text={text} />}
        {footerExtra}
      </div>
    </>
  );
}
