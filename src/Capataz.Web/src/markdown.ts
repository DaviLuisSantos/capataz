import DOMPurify from 'dompurify';
import { marked } from 'marked';
import { highlightCode } from './highlight';
import { t } from './i18n';

const LANG_CLASS_RE = /^language-([a-z0-9_+#.-]+)$/i;

// A link never replaces the app. Relative ones (files of the repository) lead nowhere here, so they lose the address.
// Classes are stripped everywhere except `language-*` on <code> so untrusted HTML cannot inject arbitrary styling.
DOMPurify.addHook('afterSanitizeAttributes', (node) => {
  if (node.tagName === 'A') {
    if (/^https?:\/\//i.test(node.getAttribute('href') || '')) {
      node.setAttribute('target', '_blank');
      node.setAttribute('rel', 'noopener noreferrer');
    } else {
      node.removeAttribute('href');
    }
    node.removeAttribute('class');
    return;
  }
  if (node.tagName === 'CODE') {
    const cls = (node.getAttribute('class') || '').trim();
    const match = cls.split(/\s+/).find((c) => LANG_CLASS_RE.test(c));
    if (match) node.setAttribute('class', match);
    else node.removeAttribute('class');
  } else {
    node.removeAttribute('class');
  }
});

/** Model output as safe HTML. */
export const markdownHtml = (text: string): string => safeHtml(marked.parse(text, { async: false, gfm: true }));

/** Scripts, forms and anything that would load a remote resource are removed. */
export function safeHtml(html: string): string {
  return DOMPurify.sanitize(html, {
    USE_PROFILES: { html: true },
    FORBID_TAGS: ['img', 'picture', 'source', 'video', 'audio', 'style', 'form', 'button', 'textarea', 'select'],
    // `src` of an image input and `background` of a table load an address too.
    FORBID_ATTR: ['style', 'id', 'src', 'srcset', 'background'],
  });
}

/** Upgrades sanitized Markdown DOM with syntax highlighting, code block headers/copy, and scrollable tables. */
export function enhanceMarkdown(root: HTMLElement, onCopy?: () => void): void {
  root.querySelectorAll('pre > code').forEach((code) => {
    const pre = code.parentElement;
    if (!pre || pre.parentElement?.classList.contains('md-code')) return;

    const langMatch = LANG_CLASS_RE.exec(code.className.trim());
    const lang = langMatch ? langMatch[1] : '';
    const raw = code.textContent ?? '';
    code.innerHTML = highlightCode(raw, lang);

    const wrap = document.createElement('div');
    wrap.className = 'md-code';

    const head = document.createElement('div');
    head.className = 'md-code-head';

    const label = document.createElement('span');
    label.className = 'md-code-lang';
    label.textContent = lang || t('common.markdown.code');

    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'md-code-copy';
    btn.textContent = t('common.markdown.copy');
    let timer: ReturnType<typeof setTimeout> | undefined;
    btn.addEventListener('click', async () => {
      try {
        await navigator.clipboard.writeText(raw);
        btn.textContent = t('common.markdown.copied');
        btn.classList.add('copied');
        onCopy?.();
        if (timer) clearTimeout(timer);
        timer = setTimeout(() => {
          btn.textContent = t('common.markdown.copy');
          btn.classList.remove('copied');
        }, 1600);
      } catch {
        btn.textContent = t('common.markdown.copyError');
      }
    });

    head.append(label, btn);
    pre.replaceWith(wrap);
    wrap.append(head, pre);
  });

  root.querySelectorAll('table').forEach((table) => {
    if (table.parentElement?.classList.contains('md-table-wrap')) return;
    const wrap = document.createElement('div');
    wrap.className = 'md-table-wrap';
    table.replaceWith(wrap);
    wrap.append(table);
  });
}
