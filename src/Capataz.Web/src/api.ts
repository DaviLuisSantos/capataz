export class ApiError extends Error {
  constructor(message: string, public status: number) {
    super(message);
  }
}

/** Turns a ProblemDetails / ValidationProblemDetails body into one readable line (the field errors win over the generic title). */
function messageOf(status: number, text: string): string {
  try {
    const j = JSON.parse(text);
    if (j.detail) return String(j.detail);
    if (j.errors) return Object.values(j.errors as Record<string, string[] | string>).map((v) => [].concat(v as never).join(', ')).join('; ');
    if (j.title) return String(j.title);
  } catch {
    /* not JSON */
  }
  return text || `HTTP ${status}`;
}

export async function api(path: string, init?: RequestInit): Promise<Response> {
  const r = await fetch(path, init);
  if (r.ok) return r;
  throw new ApiError(messageOf(r.status, await r.text()), r.status);
}

export async function getJson<T>(path: string): Promise<T> {
  return (await api(path)).json() as Promise<T>;
}

export function sendJson(method: string, path: string, body?: unknown): Promise<Response> {
  return api(path, { method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body ?? {}) });
}

export async function postJson<T>(path: string, body?: unknown): Promise<T> {
  return (await sendJson('POST', path, body)).json() as Promise<T>;
}
