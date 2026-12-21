// Requests sent through `capataz mcp` before 0.1.0-beta.4 were read in the console's OEM code page, so "Só" was stored
// as "S├│". The event log is append-only, so the stored text stays; this undoes the damage when it is shown.
const CP437 =
  'ÇüéâäàåçêëèïîìÄÅÉæÆôöòûùÿÖÜ¢£¥₧ƒáíóúñÑªº¿⌐¬½¼¡«»░▒▓│┤╡╢╖╕╣║╗╝╜╛┐└┴┬├─┼╞╟╚╔╩╦╠═╬╧╨╤╥╙╘╒╓╫╪┘┌█▄▌▐▀αßΓπΣσµτΦΘΩδ∞φε∩≡±≥≤⌠⌡÷≈°∙·√ⁿ²■\u00a0';
const BYTE = new Map([...CP437].map((ch, i) => [ch, 0x80 + i]));
const MARKS = /[├Γ]/; // the UTF-8 lead bytes C3 and E2 as CP437 shows them
const utf8 = new TextDecoder('utf-8', { fatal: true });

function fixRun(run: string): string {
  if (!MARKS.test(run)) return run;
  const bytes: number[] = [];
  for (const ch of run) {
    const b = BYTE.get(ch);
    if (b === undefined) return run;
    bytes.push(b);
  }
  try { return utf8.decode(new Uint8Array(bytes)); } catch { return run; }
}

/** Text with the OEM-read runs turned back into what was typed; anything else is returned as it came. */
export function fixOem(text: string): string {
  return MARKS.test(text) ? text.replace(/[^\x00-\x7f]+/g, fixRun) : text;
}

/** fixOem over every string of a parsed JSON value. */
export function fixOemDeep<T>(value: T): T {
  if (typeof value === 'string') return fixOem(value) as T;
  if (Array.isArray(value)) return value.map(fixOemDeep) as T;
  if (value && typeof value === 'object') {
    const out: Record<string, unknown> = {};
    for (const [k, v] of Object.entries(value)) out[k] = fixOemDeep(v);
    return out as T;
  }
  return value;
}
