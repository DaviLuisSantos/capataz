import { useState } from 'preact/hooks';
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

function Media({ a, alone = false }: { a: Artifact; alone?: boolean }) {
  const text = textKind(a.name);
  if (text) return <TextFile a={a} kind={text} alone={alone} />;
  const src = artifactUrl(a.id);
  const style = { width: '100%', display: 'block' };
  if (a.mime.startsWith('video/')) return <video controls preload="metadata" src={src} style={style} />;
  if (a.mime.startsWith('audio/')) return <audio controls preload="metadata" src={src} style={style} />;
  if (a.mime.startsWith('image/')) return <img src={src} alt={a.name} loading="lazy" style={style} />;
  // No sandbox attribute: with it Edge and Chrome refuse to open their PDF reader. The server sends the file with CSP "sandbox".
  if (a.mime === 'application/pdf') return <iframe src={`${src}#toolbar=0&navpanes=0&view=FitH`} title={a.name} style={{ ...style, height: '60vh', border: 0 }} />;
  return null;
}

const SEVERITIES: Severity[] = ['blocking', 'warning', 'note'];

/** The frame with a numbered box on each finding that has one; the list carries the same numbers. */
function Marked({ a, findings }: { a: Artifact; findings: FrameFinding[] }) {
  const percent = (n: number) => `${n * 100}%`;
  return (
    <div class="frame-marked">
      <Media a={a} />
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

function Item({ group, alone, findingsOf }: { group: ArtifactGroup; alone: boolean; findingsOf: (a: Artifact) => FrameFinding[] }) {
  const [picked, setPicked] = useState('');
  const [open, setOpen] = useState(false);
  const a = group.versions.find((v) => v.id === picked) ?? group.versions[0];
  // Checks and critic look at the newest frames: an older version of the file has no findings.
  const findings = a === group.versions[0] ? findingsOf(a) : [];
  const shown = open && findings.length > 0;
  const counts = countBySeverity(findings);
  return (
    <figure class={shown ? 'frame-item open' : 'frame-item'}>
      <div class="frame-view">
        {shown ? <Marked a={a} findings={findings} /> : <Media a={a} alone={alone} />}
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
  const job = jobId ? jobData.value[jobId]?.j : null;
  const [only, setOnly] = useState(false);
  if (!list.length) return <p class="muted">{t('job.previewTab.empty')}</p>;
  const { finals, previews, intermediates } = groupArtifacts(list);
  const findingsOf = (a: Artifact) => (a.mime.startsWith('image/') ? findingsFor(a.meta, job?.checks, job?.visual) : []);
  const items = (groups: ArtifactGroup[]) => groups.map((g) => <Item key={`${jobId}/${g.name}`} group={g} alone={groups.length === 1 && groups === finals} findingsOf={findingsOf} />);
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
    </div>
  );
}
