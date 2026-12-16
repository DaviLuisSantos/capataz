import type { ComponentChildren } from 'preact';
import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { enhanceMarkdown, markdownHtml } from '../markdown';
import { announce } from '../store';
import { Icon } from '../ui';

export function MarkdownBody({ text }: { text: string }) {
  const ref = useRef<HTMLDivElement>(null);
  const html = useMemo(() => markdownHtml(text), [text]);

  useEffect(() => {
    if (ref.current) enhanceMarkdown(ref.current, () => announce('Código copiado'));
  }, [html]);

  return <div ref={ref} class="answer md" tabIndex={0} aria-label="Resposta" dangerouslySetInnerHTML={{ __html: html }} />;
}

/** `live` is an answer still being written: the same place, without the copy button until it is final. */
export function Answer({ text, footerExtra, live }: { text: string; footerExtra?: ComponentChildren; live?: boolean }) {
  const [copied, setCopied] = useState<'ok' | 'bad' | null>(null);
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);

  useEffect(() => () => { if (timer.current) clearTimeout(timer.current); }, []);

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text);
      setCopied('ok');
      announce('Resposta copiada');
      if (timer.current) clearTimeout(timer.current);
      timer.current = setTimeout(() => setCopied(null), 1800);
    } catch {
      setCopied('bad');
    }
  };

  return (
    <>
      <MarkdownBody text={text} />
      <div class="answer-actions">
        {!live && (
          <button type="button" class={`act-btn${copied === 'ok' ? ' copied' : ''}`} onClick={copy}>
            <Icon name={copied === 'ok' ? 'check' : 'copy'} size={13} />
            <span>{copied === 'ok' ? 'Copiado' : 'Copiar'}</span>
          </button>
        )}
        {footerExtra}
        {copied === 'bad' && <span class="msg-res t-bad" role="alert">Não consegui copiar; selecione o texto.</span>}
      </div>
    </>
  );
}
