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
