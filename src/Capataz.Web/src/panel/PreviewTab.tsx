import { useState } from 'preact/hooks';
import { t } from '../i18n';
import type { PanelState } from '../panel';
import type { Thread } from '../types';
import { Icon } from '../ui';
import { artifacts, artifactUrl, groupArtifacts, type Artifact, type ArtifactGroup } from './previewState';

function Media({ a }: { a: Artifact }) {
  const src = artifactUrl(a.id);
  const style = { width: '100%', display: 'block' };
  if (a.mime.startsWith('video/')) return <video controls preload="metadata" src={src} style={style} />;
  if (a.mime.startsWith('audio/')) return <audio controls preload="metadata" src={src} style={style} />;
  if (a.mime.startsWith('image/')) return <img src={src} alt={a.name} loading="lazy" style={style} />;
  if (a.mime === 'application/pdf') return <iframe sandbox="" src={src} title={a.name} style={{ ...style, height: '60vh', border: 0 }} />;
  return null;
}

function Item({ group }: { group: ArtifactGroup }) {
  const [picked, setPicked] = useState('');
  const a = group.versions.find((v) => v.id === picked) ?? group.versions[0];
  return (
    <figure style={{ margin: '0 0 12px', minWidth: 0 }}>
      <Media a={a} />
      <figcaption style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: '6px' }}>
        <span class="mono" title={a.name} style={{ overflow: 'hidden', textOverflow: 'ellipsis' }}>{a.name}</span>
        {a.meta?.seconds && <span class="muted">{t('job.previewTab.at', { seconds: a.meta.seconds })}</span>}
        {group.versions.length > 1 && (
          <select class="doc-pick" aria-label={t('job.previewTab.version', { name: a.name })} value={a.id}
            onChange={(e) => setPicked(e.currentTarget.value)}>
            {group.versions.map((v) => <option key={v.id} value={v.id}>v{v.version}</option>)}
          </select>
        )}
        <a class="act-btn" href={artifactUrl(a.id)} download={a.name} aria-label={t('job.previewTab.downloadNamed', { name: a.name })}>
          <Icon name="arrowDown" size={13} /> <span>{t('job.previewTab.download')}</span>
        </a>
      </figcaption>
    </figure>
  );
}

export function PreviewTab({ thread, state }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  const jobId = state.jobId ?? thread?.jobs.at(-1)?.id;
  const list = (jobId ? artifacts.value[jobId] : undefined) ?? [];
  if (!list.length) return <p class="muted">{t('job.previewTab.empty')}</p>;
  const { finals, previews, intermediates } = groupArtifacts(list);
  const items = (groups: ArtifactGroup[]) => groups.map((g) => <Item key={`${jobId}/${g.name}`} group={g} />);
  return (
    <div class="preview-tab">
      {items(finals)}
      {previews.length > 0 && (
        <>
          <h3>{t('job.previewTab.previews')}</h3>
          <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(130px, 1fr))', gap: '8px' }}>{items(previews)}</div>
        </>
      )}
      {intermediates.length > 0 && (
        <details>
          <summary>{t('job.previewTab.intermediates')}</summary>
          {items(intermediates)}
        </details>
      )}
    </div>
  );
}
