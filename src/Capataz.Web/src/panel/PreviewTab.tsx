import type { RefObject } from 'preact';
import { useEffect, useRef, useState } from 'preact/hooks';
import { t, tn } from '../i18n';
import type { PanelState } from '../panel';
import { jobData } from '../store';
import type { Thread } from '../types';
import { Icon } from '../ui';
import { textKind } from './filePreview';
import {
  artifacts, artifactUrl, boxOf, countBySeverity, findingsFor, groupArtifacts,
  type Artifact, type ArtifactGroup, type FrameFinding, type Severity,
} from './previewState';
import { TextFile } from './TextFile';

export interface ComparePair {
  primary: Artifact;
  secondary: Artifact;
}

export function canCompareVersions(versions: readonly Artifact[]): boolean {
  return versions.length > 1;
}

/** Resolves the two distinct versions shown side by side, or null when only one version exists. */
export function resolveComparePair(
  versions: readonly Artifact[],
  primaryId: string,
  secondaryId: string,
): ComparePair | null {
  if (!canCompareVersions(versions)) return null;
  const primary = versions.find((v) => v.id === primaryId) ?? versions[0];
  const secondary = (secondaryId && secondaryId !== primary.id
    ? versions.find((v) => v.id === secondaryId)
    : undefined)
    ?? versions.find((v) => v.id !== primary.id)
    ?? versions[0];
  return { primary, secondary };
}

export function isImageArtifact(a: Pick<Artifact, 'name' | 'mime'>): boolean {
  return !textKind(a.name) && a.mime.startsWith('image/');
}

export function isLightboxCloseKey(e: Pick<KeyboardEvent, 'key' | 'defaultPrevented' | 'isComposing'>): boolean {
  return e.key === 'Escape' && !e.defaultPrevented && !e.isComposing;
}

export function shouldCloseLightboxOnBackdropClick(target: unknown, currentTarget: unknown): boolean {
  return target === currentTarget;
}

export function Media({ a, alone = false, onOpenImage }: {
  a: Artifact;
  alone?: boolean;
  onOpenImage?: (a: Artifact) => void;
}) {
  const text = textKind(a.name);
  if (text) return <TextFile a={a} kind={text} alone={alone} />;
  const src = artifactUrl(a.id);
  const style = { width: '100%', display: 'block' };
  if (a.mime.startsWith('video/')) return <video controls preload="metadata" src={src} style={style} />;
  if (a.mime.startsWith('audio/')) return <audio controls preload="metadata" src={src} style={style} />;
  if (a.mime.startsWith('image/')) {
    const img = <img src={src} alt={a.name} loading="lazy" style={style} />;
    if (!onOpenImage) return img;
    return (
      <button
        type="button"
        class="preview-img-btn"
        aria-label={t('job.previewTab.openLightbox', { name: a.name })}
        title={t('job.previewTab.openLightbox', { name: a.name })}
        onClick={() => onOpenImage(a)}
      >
        {img}
      </button>
    );
  }
  // No sandbox attribute: with it Edge and Chrome refuse to open their PDF reader. The server sends the file with CSP "sandbox".
  if (a.mime === 'application/pdf') return <iframe src={`${src}#toolbar=0&navpanes=0&view=FitH`} title={a.name} style={{ ...style, height: '60vh', border: 0 }} />;
  return null;
}

const SEVERITIES: Severity[] = ['blocking', 'warning', 'note'];

/** The frame with a numbered box on each finding that has one; the list carries the same numbers. */
function Marked({ a, findings, onOpenImage }: {
  a: Artifact;
  findings: FrameFinding[];
  onOpenImage?: (a: Artifact) => void;
}) {
  const percent = (n: number) => `${n * 100}%`;
  return (
    <div class="frame-marked">
      <Media a={a} onOpenImage={onOpenImage} />
      {findings.map((f, i) => {
        const box = boxOf(f, a.meta);
        return box && (
          <span key={i} class={`frame-box ${f.severity}`} aria-hidden="true"
            style={{ left: percent(box.left), top: percent(box.top), width: percent(box.width), height: percent(box.height) }}>
            <b>{i + 1}</b>
          </span>
        );
      })}
    </div>
  );
}

export function CompareGrid({ pair, findings, shown, onOpenImage }: {
  pair: ComparePair;
  findings: FrameFinding[];
  shown: boolean;
  onOpenImage?: (a: Artifact) => void;
}) {
  return (
    <div class="preview-compare">
      <div class="preview-compare-col">
        <span class="preview-compare-ver mono">v{pair.primary.version}</span>
        {shown
          ? <Marked a={pair.primary} findings={findings} onOpenImage={onOpenImage} />
          : <Media a={pair.primary} onOpenImage={onOpenImage} />}
      </div>
      <div class="preview-compare-col">
        <span class="preview-compare-ver mono">v{pair.secondary.version}</span>
        <Media a={pair.secondary} onOpenImage={onOpenImage} />
      </div>
    </div>
  );
}

export function LightboxView({ artifact, onClose, closeRef }: {
  artifact: Artifact;
  onClose: () => void;
  closeRef?: RefObject<HTMLButtonElement>;
}) {
  return (
    <div
      class="modal-back preview-lightbox-back"
      role="dialog"
      aria-modal="true"
      aria-label={t('job.previewTab.lightboxLabel', { name: artifact.name })}
      onClick={(e) => {
        if (shouldCloseLightboxOnBackdropClick(e.target, e.currentTarget)) onClose();
      }}
    >
      <div class="preview-lightbox">
        <div class="preview-lightbox-bar">
          <span class="mono" title={artifact.name}>{artifact.name} · v{artifact.version}</span>
          <button
            ref={closeRef}
            type="button"
            class="icon-btn preview-lightbox-close"
            aria-label={t('job.previewTab.closeLightbox')}
            title={t('job.previewTab.closeLightbox')}
            onClick={onClose}
          >
            <Icon name="close" size={18} />
          </button>
        </div>
        <img class="preview-lightbox-img" src={artifactUrl(artifact.id)} alt={artifact.name} />
      </div>
    </div>
  );
}

function Lightbox({ artifact, onClose }: { artifact: Artifact | null; onClose: () => void }) {
  const closeRef = useRef<HTMLButtonElement>(null);
  const prevRef = useRef<Element | null>(null);
  const onCloseRef = useRef(onClose);
  onCloseRef.current = onClose;

  useEffect(() => {
    if (!artifact) return;
    prevRef.current = document.activeElement;
    closeRef.current?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (!isLightboxCloseKey(e)) return;
      e.preventDefault();
      e.stopPropagation();
      onCloseRef.current();
    };
    document.addEventListener('keydown', onKey, true);
    return () => {
      document.removeEventListener('keydown', onKey, true);
      (prevRef.current as HTMLElement | null)?.focus?.();
    };
  }, [artifact]);

  if (!artifact) return null;
  return <LightboxView artifact={artifact} onClose={onClose} closeRef={closeRef} />;
}

function Findings({ findings }: { findings: FrameFinding[] }) {
  return (
    <ol class="critic-list frame-list">
      {findings.map((f, i) => (
        <li key={i} class="critic-item">
          <span class={`critic-badge ${f.severity}`}>{i + 1}</span>
          <div>
            <code class="mono">{f.label}</code>
            <div>{f.message}</div>
            <div class="muted">{t(f.origin === 'check' ? 'job.previewTab.fromCheck' : 'job.previewTab.fromCritic')}</div>
          </div>
        </li>
      ))}
    </ol>
  );
}

export function sceneReference(a: Artifact) {
  const { scene, frame, seconds } = a.meta ?? {};
  if (!scene || !/^\d+$/.test(frame ?? '') || !/^\d+(?:\.\d+)?$/.test(seconds ?? '')) return null;
  return t('job.previewTab.sceneReference', { scene: JSON.stringify(scene), frame, seconds, version: String(a.version), id: a.id });
}

function Item({ pane, group, alone, findingsOf, onOpenImage }: {
  pane: string;
  group: ArtifactGroup;
  alone: boolean;
  findingsOf: (a: Artifact) => FrameFinding[];
  onOpenImage: (a: Artifact) => void;
}) {
  const [picked, setPicked] = useState('');
  const [open, setOpen] = useState(false);
  const [comparing, setComparing] = useState(false);
  const [comparePicked, setComparePicked] = useState('');
  const a = group.versions.find((v) => v.id === picked) ?? group.versions[0];
  const canCompare = canCompareVersions(group.versions);
  const pair = canCompare && comparing ? resolveComparePair(group.versions, a.id, comparePicked) : null;
  // Checks and critic look at the newest frames: an older version of the file has no findings.
  const findings = a === group.versions[0] ? findingsOf(a) : [];
  const shown = open && findings.length > 0;
  const counts = countBySeverity(findings);
  return (
    <figure class={shown || pair ? 'frame-item open' : 'frame-item'}>
      <div class="frame-view">
        {pair
          ? <CompareGrid pair={pair} findings={findings} shown={shown} onOpenImage={onOpenImage} />
          : shown
            ? <Marked a={a} findings={findings} onOpenImage={onOpenImage} />
            : <Media a={a} alone={alone} onOpenImage={onOpenImage} />}
        {shown && <Findings findings={findings} />}
      </div>
      {findings.length > 0 && (
        <button type="button" class="frame-seal" aria-expanded={shown} onClick={() => setOpen(!open)}>
          {SEVERITIES.filter((s) => counts[s] > 0).map((s) => (
            <span key={s} class={`critic-badge ${s}`}>{tn(`job.previewTab.${s}`, counts[s])}</span>
          ))}
        </button>
      )}
      <figcaption style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: '6px' }}>
        <span class="mono" title={a.name} style={{ overflow: 'hidden', textOverflow: 'ellipsis' }}>{a.name}</span>
        {a.meta?.scene && sceneReference(a) && <button type="button" class="act-btn"
          onClick={() => window.dispatchEvent(new CustomEvent('capataz:scene-reference', {
            detail: { pane, reference: sceneReference(a) },
          }))}>{t('job.previewTab.askScene', { scene: a.meta.scene })}</button>}
        {a.meta?.seconds && <span class="muted">{t('job.previewTab.at', { seconds: a.meta.seconds })}</span>}
        {canCompare && (
          <select class="doc-pick" aria-label={t('job.previewTab.version', { name: a.name })} value={a.id}
            onChange={(e) => setPicked(e.currentTarget.value)}>
            {group.versions.map((v) => <option key={v.id} value={v.id}>v{v.version}</option>)}
          </select>
        )}
        {canCompare && (
          <button
            type="button"
            class={`act-btn${pair ? ' active' : ''}`}
            aria-pressed={!!pair}
            aria-label={t('job.previewTab.compareVersions', { name: a.name })}
            onClick={() => setComparing((v) => !v)}
          >
            <Icon name="split" size={13} /> <span>{t(pair ? 'job.previewTab.stopCompare' : 'job.previewTab.compare')}</span>
          </button>
        )}
        {pair && (
          <select
            class="doc-pick"
            aria-label={t('job.previewTab.compareVersion', { name: a.name })}
            value={pair.secondary.id}
            onChange={(e) => setComparePicked(e.currentTarget.value)}
          >
            {group.versions.map((v) => (
              <option key={v.id} value={v.id} disabled={v.id === pair.primary.id}>v{v.version}</option>
            ))}
          </select>
        )}
        <a class="act-btn" href={artifactUrl(a.id)} download={a.name} aria-label={t('job.previewTab.downloadNamed', { name: a.name })}>
          <Icon name="arrowDown" size={13} /> <span>{t('job.previewTab.download')}</span>
        </a>
      </figcaption>
    </figure>
  );
}

export function PreviewTab({ k, thread, state }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  const jobId = state.jobId ?? thread?.jobs.at(-1)?.id;
  const list = (jobId ? artifacts.value[jobId] : undefined) ?? [];
  const job = jobId ? jobData.value[jobId]?.j : null;
  const [only, setOnly] = useState(false);
  const [lightbox, setLightbox] = useState<Artifact | null>(null);
  if (!list.length) return <p class="muted">{t('job.previewTab.empty')}</p>;
  const { finals, previews, intermediates } = groupArtifacts(list);
  const findingsOf = (a: Artifact) => (a.mime.startsWith('image/') ? findingsFor(a.meta, job?.checks, job?.visual) : []);
  const openImage = (a: Artifact) => { if (isImageArtifact(a)) setLightbox(a); };
  const items = (groups: ArtifactGroup[]) => groups.map((g) => (
    <Item pane={k} key={`${jobId}/${g.name}`} group={g} alone={groups.length === 1 && groups === finals} findingsOf={findingsOf} onOpenImage={openImage} />
  ));
  const flagged = previews.filter((g) => findingsOf(g.versions[0]).length > 0);
  return (
    <div class="preview-tab">
      {items(finals)}
      {previews.length > 0 && (
        <>
          <h3>{t('job.previewTab.previews')}</h3>
          {flagged.length > 0 && (
            <label class="frame-only">
              <input type="checkbox" checked={only} onChange={(e) => setOnly(e.currentTarget.checked)} />
              <span>{t('job.previewTab.onlyFindings')}</span>
            </label>
          )}
          <div class="frame-grid">{items(only && flagged.length > 0 ? flagged : previews)}</div>
        </>
      )}
      {intermediates.length > 0 && (
        <details>
          <summary>{t('job.previewTab.intermediates')}</summary>
          {items(intermediates)}
        </details>
      )}
      <Lightbox artifact={lightbox} onClose={() => setLightbox(null)} />
    </div>
  );
}
