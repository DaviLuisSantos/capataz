// Lightweight regex-based syntax highlighter with strict HTML escaping (zero dependencies).

const ESC: Record<string, string> = {
  '&': '&amp;',
  '<': '&lt;',
  '>': '&gt;',
  '"': '&quot;',
  "'": '&#39;',
};

const esc = (s: string) => s.replace(/[&<>"']/g, (c) => ESC[c]);

const HASH_EXTS = new Set(['py', 'ps1', 'psm1', 'sh', 'bash', 'zsh', 'yml', 'yaml', 'toml']);
const SUPPORTED_EXTS = new Set([
  'cs', 'ts', 'tsx', 'js', 'jsx', 'mjs', 'cjs', 'json', 'jsonc', 'css', 'scss',
  'html', 'xml', 'md', 'ps1', 'psm1', 'sh', 'bash', 'py', 'yml', 'yaml', 'rs', 'go',
  'sql', 'java', 'kotlin', 'c', 'cpp', 'h', 'hpp', 'diff', 'patch',
]);

const LANG_ALIASES: Record<string, string> = {
  typescript: 'ts',
  javascript: 'js',
  csharp: 'cs',
  'c#': 'cs',
  python: 'py',
  powershell: 'ps1',
  pwsh: 'ps1',
  shell: 'bash',
  zsh: 'bash',
  rust: 'rs',
  golang: 'go',
  markup: 'html',
  svg: 'html',
  yml: 'yaml',
  plaintext: '',
  text: '',
  txt: '',
};

const KW =
  'abstract|as|async|await|bool|break|case|catch|class|const|continue|default|def|delegate|do|elif|else|enum|export|extends|false|finally|for|foreach|from|fun|function|if|implements|import|in|interface|internal|is|let|lock|namespace|new|null|none|override|private|protected|public|readonly|record|return|sealed|static|struct|switch|this|throw|true|try|type|typeof|undefined|using|var|virtual|void|while|yield';

const SLASH_RE = new RegExp(
  `(\\/\\/.*$)|("(?:\\\\.|[^"\\\\])*"|'(?:\\\\.|[^'\\\\])*'|\`(?:\\\\.|[^\`\\\\])*\`)|(\\b0x[0-9a-fA-F]+\\b|\\b\\d+(?:\\.\\d+)?\\b)|(\\b(?:${KW})\\b)`,
  'g',
);

const HASH_RE = new RegExp(
  `(#.*$)|("(?:\\\\.|[^"\\\\])*"|'(?:\\\\.|[^'\\\\])*')|(\\b0x[0-9a-fA-F]+\\b|\\b\\d+(?:\\.\\d+)?\\b)|(\\b(?:${KW})\\b)`,
  'g',
);

export function fileExt(name: string): string {
  const dot = name.lastIndexOf('.');
  return dot >= 0 ? name.slice(dot + 1).toLowerCase() : '';
}

export function normalizeLang(lang: string): string {
  const clean = lang.trim().toLowerCase();
  return clean in LANG_ALIASES ? LANG_ALIASES[clean] : clean;
}

/** Returns HTML for one source line (safe to use with dangerouslySetInnerHTML). */
export function highlightLine(line: string, ext: string): string {
  if (!line) return ' ';
  if (!SUPPORTED_EXTS.has(ext) || line.length > 500) return esc(line);

  const re = HASH_EXTS.has(ext) ? HASH_RE : SLASH_RE;
  re.lastIndex = 0;

  let out = '';
  let pos = 0;
  let m: RegExpExecArray | null;
  while ((m = re.exec(line)) !== null) {
    if (m.index > pos) out += esc(line.slice(pos, m.index));
    const cls = m[1] ? 'hl-cmt' : m[2] ? 'hl-str' : m[3] ? 'hl-num' : 'hl-kw';
    out += `<span class="${cls}">${esc(m[0])}</span>`;
    pos = m.index + m[0].length;
  }
  if (pos < line.length) out += esc(line.slice(pos));
  return out || ' ';
}

/** Highlights a multi-line fenced code block safely. */
export function highlightCode(code: string, lang: string): string {
  const trimmed = code.endsWith('\n') ? code.slice(0, -1) : code;
  const norm = normalizeLang(lang);
  const lines = trimmed.split('\n');
  if (norm === 'diff' || norm === 'patch') {
    return lines
      .map((line) => {
        const escaped = esc(line);
        if (line.startsWith('@@')) return `<span class="hl-hunk">${escaped}</span>`;
        if (line.startsWith('+') && !line.startsWith('+++')) return `<span class="hl-add">${escaped}</span>`;
        if (line.startsWith('-') && !line.startsWith('---')) return `<span class="hl-del">${escaped}</span>`;
        return escaped || ' ';
      })
      .join('\n');
  }
  return lines.map((line) => highlightLine(line, norm)).join('\n');
}
