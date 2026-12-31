import { describe, expect, it, vi } from 'vitest';
import { t } from '../i18n';
import { artifactUrl, type Artifact } from './previewState';
import {
  sceneReference,
  CompareGrid,
  LightboxView,
  Media,
  canCompareVersions,
  isImageArtifact,
  isLightboxCloseKey,
  resolveComparePair,
  shouldCloseLightboxOnBackdropClick,
} from './PreviewTab';
import previewTabSource from './PreviewTab.tsx?raw';

// PreviewTab imports markdown, and DOMPurify needs a DOM.
vi.mock('dompurify', () => ({
  default: { addHook: vi.fn(), sanitize: (html: string) => html },
}));

it('identifies the exact scene and artifact without inventing missing frame metadata', () => {
  const frame = { id: 'art-371', name: 'frame.jpg', role: 'preview', mime: 'image/jpeg', size: 10, version: 3,
    meta: { frame: '45', seconds: '1.5', scene: 'abertura' } };
  const ref = sceneReference(frame);
  for (const value of ['abertura', '45', '1.5', 'art-371', '3']) expect(ref).toContain(value);
  expect(sceneReference({ ...frame, meta: {} })).toBeNull();
});

interface NodeLike {
  type?: unknown;
  props?: Record<string, unknown>;
}

const isNode = (x: unknown): x is NodeLike => typeof x === 'object' && x !== null && 'type' in x && 'props' in x;

function walk(node: unknown, out: NodeLike[] = []): NodeLike[] {
  if (Array.isArray(node)) {
    for (const item of node) walk(item, out);
  } else if (isNode(node)) {
    out.push(node);
    if (node.props && 'children' in node.props) walk(node.props.children, out);
  }
  return out;
}

const art = (id: string, version: number, over: Partial<Artifact> = {}): Artifact => ({
  id,
  name: 'frame.png',
  role: 'preview',
  mime: 'image/png',
  size: 100,
  version,
  ...over,
});

describe('PreviewTab side-by-side comparison', () => {
  it('enables comparison only when there are multiple versions', () => {
    const v1 = art('a-1', 1);
    const v2 = art('a-2', 2);
    expect(canCompareVersions([])).toBe(false);
    expect(canCompareVersions([v1])).toBe(false);
    expect(canCompareVersions([v2, v1])).toBe(true);
    expect(resolveComparePair([v1], v1.id, '')).toBeNull();
  });

  it('pairs the selected version with another chosen version and avoids duplicating the same version', () => {
    const v3 = art('a-3', 3);
    const v2 = art('a-2', 2);
    const v1 = art('a-1', 1);
    const versions = [v3, v2, v1];

    expect(resolveComparePair(versions, '', '')).toEqual({ primary: v3, secondary: v2 });
    expect(resolveComparePair(versions, v3.id, v1.id)).toEqual({ primary: v3, secondary: v1 });
    // Switching primary to match secondary picks a different version for the second column.
    expect(resolveComparePair(versions, v2.id, v2.id)).toEqual({ primary: v2, secondary: v3 });
  });

  it('renders a 2-column compare grid with both versions and forwards image clicks to the lightbox', () => {
    const v2 = art('a-2', 2);
    const v1 = art('a-1', 1);
    const onOpenImage = vi.fn();
    const pair = resolveComparePair([v2, v1], v2.id, v1.id)!;
    const nodes = walk(CompareGrid({ pair, findings: [], shown: false, onOpenImage }));

    const grid = nodes.find((n) => n.type === 'div' && n.props?.class === 'preview-compare');
    const cols = nodes.filter((n) => n.type === 'div' && n.props?.class === 'preview-compare-col');
    const medias = nodes.filter((n) => n.type === Media);

    expect(grid).toBeDefined();
    expect(cols).toHaveLength(2);
    expect(medias.map((m) => (m.props?.a as Artifact).id)).toEqual([v2.id, v1.id]);
    expect(medias.every((m) => m.props?.onOpenImage === onOpenImage)).toBe(true);
  });

  it('wires compare toggle and second version select in PreviewTab', () => {
    expect(previewTabSource).toContain("t('job.previewTab.compareVersions'");
    expect(previewTabSource).toContain("t('job.previewTab.compareVersion'");
    expect(previewTabSource).toContain('<CompareGrid');
  });
});

describe('PreviewTab image lightbox', () => {
  it('identifies image artifacts and excludes videos, audio, pdf and text files', () => {
    expect(isImageArtifact(art('img', 1, { name: 'shot.png', mime: 'image/png' }))).toBe(true);
    expect(isImageArtifact(art('jpg', 1, { name: 'shot.jpg', mime: 'image/jpeg' }))).toBe(true);
    expect(isImageArtifact(art('vid', 1, { name: 'out.mp4', mime: 'video/mp4' }))).toBe(false);
    expect(isImageArtifact(art('aud', 1, { name: 'nar.mp3', mime: 'audio/mpeg' }))).toBe(false);
    expect(isImageArtifact(art('pdf', 1, { name: 'doc.pdf', mime: 'application/pdf' }))).toBe(false);
    expect(isImageArtifact(art('txt', 1, { name: 'notes.md', mime: 'image/png' }))).toBe(false);
  });

  it('wraps image frames in a clickable lightbox button with localized aria-label and skips non-images', () => {
    const imgArt = art('img-1', 2, { name: 'hero.png', mime: 'image/png' });
    const onOpenImage = vi.fn();
    const imgNodes = walk(Media({ a: imgArt, onOpenImage }));
    const trigger = imgNodes.find((n) => n.type === 'button' && n.props?.class === 'preview-img-btn');
    expect(trigger).toBeDefined();
    expect(trigger?.props?.['aria-label']).toBe(t('job.previewTab.openLightbox', { name: 'hero.png' }));
    (trigger?.props?.onClick as () => void)();
    expect(onOpenImage).toHaveBeenCalledWith(imgArt);

    const videoNodes = walk(Media({ a: art('vid-1', 1, { name: 'out.mp4', mime: 'video/mp4' }), onOpenImage }));
    expect(videoNodes.some((n) => n.type === 'button')).toBe(false);
  });

  it('closes the lightbox via close button, backdrop click (not inner clicks), and Escape key', () => {
    const imgArt = art('img-2', 3, { name: 'scene.png', mime: 'image/png' });
    const onClose = vi.fn();
    const nodes = walk(LightboxView({ artifact: imgArt, onClose }));

    const dialog = nodes.find((n) => n.props?.role === 'dialog');
    const closeBtn = nodes.find((n) => n.type === 'button' && n.props?.class === 'icon-btn preview-lightbox-close');
    const img = nodes.find((n) => n.type === 'img');

    expect(dialog?.props?.['aria-modal']).toBe('true');
    expect(dialog?.props?.['aria-label']).toBe(t('job.previewTab.lightboxLabel', { name: 'scene.png' }));
    expect(closeBtn?.props?.['aria-label']).toBe(t('job.previewTab.closeLightbox'));
    expect(img?.props?.src).toBe(artifactUrl(imgArt.id));

    // Clicking inside the dialog does not close it; clicking the backdrop does.
    const backdrop = {};
    const inner = {};
    const onBackdropClick = dialog?.props?.onClick as (e: { target: unknown; currentTarget: unknown }) => void;
    onBackdropClick({ target: inner, currentTarget: backdrop });
    expect(onClose).not.toHaveBeenCalled();
    onBackdropClick({ target: backdrop, currentTarget: backdrop });
    expect(onClose).toHaveBeenCalledTimes(1);

    // Close button closes the lightbox.
    (closeBtn?.props?.onClick as () => void)();
    expect(onClose).toHaveBeenCalledTimes(2);

    // Escape key helper matches only unconsumed, non-composing Escape events.
    expect(isLightboxCloseKey({ key: 'Escape', defaultPrevented: false, isComposing: false })).toBe(true);
    expect(isLightboxCloseKey({ key: 'Escape', defaultPrevented: true, isComposing: false })).toBe(false);
    expect(isLightboxCloseKey({ key: 'Escape', defaultPrevented: false, isComposing: true })).toBe(false);
    expect(isLightboxCloseKey({ key: 'Enter', defaultPrevented: false, isComposing: false })).toBe(false);
    expect(shouldCloseLightboxOnBackdropClick(backdrop, backdrop)).toBe(true);
    expect(shouldCloseLightboxOnBackdropClick(inner, backdrop)).toBe(false);
    expect(previewTabSource).toContain("document.addEventListener('keydown', onKey, true)");
  });
});
