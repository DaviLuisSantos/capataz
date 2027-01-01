import { fixOemDeep } from './fixOem';
import { serverText } from './serverText';

export class ApiError extends Error {
  constructor(message: string, public status: number, public body: string = '') {
    super(message);
  }
}

/** Turns a ProblemDetails / ValidationProblemDetails body into one readable line (the field errors win over the generic title). */
function messageOf(status: number, text: string): string {
  try {
    const j = JSON.parse(text);
    if (j.detail) return String(j.detail);
    if (j.errors) {
      return Object.entries(j.errors as Record<string, string[] | string>)
        .map(([k, v]) => `${k ? k + ': ' : ''}${[].concat(v as never).map((m) => serverText(String(m)).text).join(', ')}`).join('; ');
    }
    if (j.title) return String(j.title);
  } catch {
    /* not JSON */
  }
  return text || `HTTP ${status}`;
}

export async function api(path: string, init?: RequestInit): Promise<Response> {
  const r = await fetch(path, init);
  if (r.ok) return r;
  const text = await r.text();
  throw new ApiError(messageOf(r.status, text), r.status, text);
}

export async function getJson<T>(path: string, init?: RequestInit): Promise<T> {
  const text = await (await api(path, init)).text();
  const value = JSON.parse(text) as T;
  // The marks of fixOem, as text or as the escapes the server writes.
  return /[├Γ]|\\u251[Cc]|\\u0393/.test(text) ? fixOemDeep(value) : value;
}

export function sendJson(method: string, path: string, body?: unknown): Promise<Response> {
  return api(path, { method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body ?? {}) });
}

/** No answer came back: the request may have reached the server or not (a proxy answers 502 to 504 for it). */
export const isLostAnswer = (e: unknown) => !(e instanceof ApiError) || (e.status >= 502 && e.status <= 504);

export async function postJson<T>(path: string, body?: unknown): Promise<T> {
  return (await sendJson('POST', path, body)).json() as Promise<T>;
}
