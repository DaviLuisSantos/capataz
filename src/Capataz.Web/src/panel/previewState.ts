import { signal, type Signal } from '@preact/signals';
import { getJson } from '../api';
import type { CheckFinished, VisualFinished } from '../types';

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

export type Kind = 'code' | 'motion' | 'document' | 'general';
export const KINDS: readonly Kind[] = ['code', 'motion', 'document', 'general'];

/** The `kind` field of a request body: `code` is what the server assumes, so it is left out. */
export const kindBody = (kind: string | null | undefined): { kind?: string } =>
  (kind && kind !== 'code' ? { kind } : {});

/**
 * Whether the next request ends without verification for lack of a test command: only code is verified by one; the other kinds have
 * their own checks and reviews. Left as code, a request takes the kind of the one it continues, then the one of the folder.
 */
export const needsTestCommand = (
  chosen: string, continued: string | null | undefined, folder: string | null | undefined,
): boolean => (chosen !== 'code' ? chosen : continued || folder || 'code') === 'code';

/**
 * The kind the next request of a thread takes, as the server decides it: the one of the last job that is not a question of code.
 * Undefined while that job is not loaded, or without jobs.
 */
export function continuedKind(jobs: readonly { question?: boolean; kind?: string }[]): string | undefined {
  const last = jobs.filter((j) => !(j.question && (j.kind ?? 'code') === 'code')).at(-1);
  return last ? last.kind : jobs.length ? 'code' : undefined;
}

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

/** A finding about one frame, from a check or from the visual critic; `label` is the rule or the criterion. */
export interface FrameFinding {
  origin: 'check' | 'critic';
  severity: string;
  label: string;
  message: string;
  x?: number | null;
  y?: number | null;
  width?: number | null;
  height?: number | null;
}

/** Seconds between a finding and a frame for the two to be the same moment. */
const SAME_TIME = 0.15;

/** The findings at the time of the frame (and in its scene, when the finding names one): checks first, then the critic. */
export function findingsFor(
  frame: Artifact['meta'], checks: readonly CheckFinished[] | null | undefined, visual: VisualFinished | null | undefined,
): FrameFinding[] {
  const at = Number(frame?.seconds || NaN);
  const here = (f: { timeSeconds?: number | null; scene?: string | null }) =>
    f.timeSeconds != null && Math.abs(f.timeSeconds - at) <= SAME_TIME + 1e-9 && (!f.scene || f.scene === frame?.scene);
  return [
    ...(checks ?? []).flatMap((c) => c.findings).filter(here).map((f): FrameFinding => ({
      origin: 'check', severity: f.severity, label: f.rule, message: f.message, x: f.x, y: f.y, width: f.width, height: f.height,
    })),
    ...(visual?.review?.findings ?? []).filter(here).map((f): FrameFinding => ({
      origin: 'critic', severity: f.severity, label: f.file, message: f.message,
    })),
  ];
}

export interface Box { left: number; top: number; width: number; height: number }

/** The box of a finding as fractions (0 to 1) of the composition; null without a box or without the size. */
export function boxOf(finding: Pick<FrameFinding, 'x' | 'y' | 'width' | 'height'>, meta: Artifact['meta']): Box | null {
  const w = Number(meta?.width);
  const h = Number(meta?.height);
  const { x, y, width, height } = finding;
  if (!(w > 0 && h > 0) || x == null || y == null || width == null || height == null) return null;
  const unit = (n: number) => Math.min(1, Math.max(0, n));
  const left = unit(x / w);
  const top = unit(y / h);
  return { left, top, width: unit((x + width) / w) - left, height: unit((y + height) / h) - top };
}

export type Severity = 'blocking' | 'warning' | 'note';

/** How many findings of each severity; an unknown one counts as a note. */
export function countBySeverity(findings: readonly { severity: string }[]): Record<Severity, number> {
  const out = { blocking: 0, warning: 0, note: 0 };
  for (const f of findings) out[f.severity === 'blocking' || f.severity === 'warning' ? f.severity : 'note']++;
  return out;
}
