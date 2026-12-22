import { signal, type Signal } from '@preact/signals';
import { getJson } from '../api';

// What a request delivered as files (artifacts), one list per job id, and the kind of delivery asked for.

export interface Artifact {
  id: string;
  name: string;
  role: string;
  mime: string;
  size: number;
  version: number;
  stage?: string | null;
  subtaskId?: string | null;
  meta?: Record<string, string> | null;
}

/** One name with its versions, the newest first. */
export interface ArtifactGroup { name: string; versions: Artifact[] }
export interface ArtifactGroups { finals: ArtifactGroup[]; previews: ArtifactGroup[]; intermediates: ArtifactGroup[] }

export type Kind = 'code' | 'motion' | 'document';
export const KINDS: readonly Kind[] = ['code', 'motion', 'document'];

/** The `kind` field of a request body: `code` is what the server assumes, so it is left out. */
export const kindBody = (kind: string | null | undefined): { kind?: string } =>
  (kind && kind !== 'code' ? { kind } : {});

export const artifactUrl = (id: string) => '/artifacts/' + encodeURIComponent(id);

export const artifacts: Signal<Record<string, Artifact[] | undefined>> = signal<Record<string, Artifact[] | undefined>>({});

const seconds = (g: ArtifactGroup) => {
  const n = Number(g.versions[0].meta?.seconds ?? NaN);
  return Number.isFinite(n) ? n : Number.MAX_SAFE_INTEGER;
};

/** The role of a name is the one of its newest version; previews follow the time they show. */
export function groupArtifacts(list: readonly Artifact[]): ArtifactGroups {
  const byName = new Map<string, Artifact[]>();
  for (const a of list) byName.set(a.name, [...(byName.get(a.name) ?? []), a]);
  const out: ArtifactGroups = { finals: [], previews: [], intermediates: [] };
  for (const [name, versions] of byName) {
    versions.sort((a, b) => b.version - a.version);
    const role = versions[0].role;
    const where = role === 'final' ? out.finals : role === 'preview' ? out.previews : out.intermediates;
    where.push({ name, versions });
  }
  out.previews.sort((a, b) => seconds(a) - seconds(b));
  return out;
}

const loading = new Map<string, Promise<void>>();
const stale = new Set<string>();

/** Reads every version of the job's artifacts. A call while one is running asks for another read after it. */
export function loadArtifacts(jobId: string): Promise<void> {
  const running = loading.get(jobId);
  if (running) { stale.add(jobId); return running; }
  const run = (async () => {
    try {
      do {
        stale.delete(jobId);
        const list = await getJson<Artifact[]>('/jobs/' + encodeURIComponent(jobId) + '/artifacts?all=true');
        if (Array.isArray(list)) artifacts.value = { ...artifacts.value, [jobId]: list };
      } while (stale.has(jobId));
    } catch {
      // What was already read stays; the next event or opening reads again.
    } finally {
      stale.delete(jobId);
      loading.delete(jobId);
    }
  })();
  loading.set(jobId, run);
  return run;
}
