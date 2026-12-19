import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { appendToDraft } from '../diffNotes';
import {
  docs, implementPrompt, isDirty, reloadDoc, saveDoc, saveDocAsNew, setDocText, type DocIo, type SaveResult,
} from '../docState';
import { t } from '../i18n';
import { CopyButton } from '../job/Answer';
import { enhanceMarkdown, markdownHtml } from '../markdown';
import type { PanelState } from '../panel';
import {
  announce, dialog, focused, getDraftText, getPaneMode, newSession, sessionFolder, setDraftText, setPaneMode, setPaneTurn,
} from '../store';
import type { Thread } from '../types';
import { Icon } from '../ui';
import { readWorkspaceFile, saveWorkspaceFile, uploadWorkspaceFile, workspaces } from '../workspaces';

const io: DocIo = {
  put: saveWorkspaceFile,
  upload: async (ws, name, content) => {
    const created = await uploadWorkspaceFile(ws, name, content);
    return created ? { id: created.id } : null;
  },
  read: async (ws, id) => {
    const f = await readWorkspaceFile(ws, id);
    return f ? { content: f.content, hash: f.hash } : null;
  },
};

const projectName = (id: string | null | undefined) =>
  (id ? workspaces.value.find((w) => w.workspace.id === id)?.workspace.name : undefined) ?? t('job.docTab.theProject');

function download(name: string, text: string) {
  const url = URL.createObjectURL(new Blob([text], { type: 'text/markdown;charset=utf-8' }));
  const a = document.createElement('a');
  a.href = url;
  a.download = name;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

function DocRead({ text }: { text: string }) {
  const ref = useRef<HTMLDivElement>(null);
  const html = useMemo(() => markdownHtml(text), [text]);
  useEffect(() => { if (ref.current) enhanceMarkdown(ref.current, () => announce(t('job.shared.codeCopied'))); }, [html]);
  return <div ref={ref} class="md doc-read" tabIndex={0} aria-label={t('job.docTab.document')} dangerouslySetInnerHTML={{ __html: html }} />;
}

export function DocTab({ k, workspaceId }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  const d = docs.value[k];
  const [mode, setMode] = useState<'read' | 'edit'>('read');
  const [busy, setBusy] = useState(false);
  const [msg, setMsg] = useState<{ text: string; bad?: boolean } | null>(null);
  const [picked, setPicked] = useState('');
  const dirty = isDirty(d);

  // Leaving the page with edits not saved asks first.
  useEffect(() => {
    if (!dirty) return;
    const onLeave = (e: BeforeUnloadEvent) => { e.preventDefault(); e.returnValue = ''; };
    window.addEventListener('beforeunload', onLeave);
    return () => window.removeEventListener('beforeunload', onLeave);
  }, [dirty]);

  if (!d) return <p class="muted">{t('job.docTab.empty')}</p>;

  const target = d.file?.workspaceId ?? workspaceId ?? (picked || null);
  const choices = workspaces.value.filter((w) => !w.workspace.archivedAt);

  const report = (res: SaveResult, where: string | null) => {
    if (res === 'saved') {
      const text = t('job.docTab.savedIn', { project: projectName(where), name: docs.value[k]?.name ?? d.name });
      setMsg({ text });
      announce(text);
    } else if (res === 'conflict') {
      setMsg(null);
      announce(t('job.docTab.conflictSpoken'));
    } else if (res === 'no-project') {
      setMsg({ text: t('job.docTab.pickToSave'), bad: true });
    } else {
      setMsg({ text: t('job.docTab.saveFailed'), bad: true });
    }
  };

  const run = async (work: () => Promise<SaveResult>, where: string | null) => {
    setBusy(true); setMsg(null);
    try { report(await work(), where); } finally { setBusy(false); }
  };

  const save = () => run(() => saveDoc(k, io, target), target);
  const saveAsNew = () => run(() => saveDocAsNew(k, io), d.file?.workspaceId ?? null);

  const reload = () => {
    const go = async () => {
      setBusy(true); setMsg(null);
      const ok = await reloadDoc(k, io);
      setBusy(false);
      if (ok) announce(t('job.docTab.reloaded'));
      else setMsg({ text: t('job.docTab.readFailed'), bad: true });
    };
    if (dirty) {
      dialog.value = { text: t('job.docTab.reloadConfirm'), okLabel: t('job.docTab.reload'), danger: true, onOk: () => { void go(); } };
    } else void go();
  };

  // Neither sends: the text goes to the composer and waits for the user.
  const implementHere = () => {
    setDraftText(k, appendToDraft(getDraftText(k), implementPrompt(d)));
    if (getPaneMode(k) === 'read') setPaneMode(k, 'auto');
    document.getElementById(`ta-${k}`)?.focus();
    announce(t('job.docTab.inComposer'));
  };

  const inNewSession = () => {
    const folder = sessionFolder(k);
    newSession(folder, { workspaceId: d.file?.workspaceId ?? workspaceId, initialPrompt: implementPrompt(d), noFolder: !folder });
    setPaneTurn(focused.value, 'plan-only');
    announce(t('job.docTab.newPlanSession'));
  };

  const saveLabel = d.file ? t('job.docTab.save') : t('job.docTab.saveIn', { project: projectName(target) });

  return (
    <div class="doc-tab">
      <div class="doc-head">
        <span class="doc-name mono" title={d.name}>{d.name}</span>
        {dirty && <span class="doc-dirty"><Icon name="pencil" size={11} /> {t('job.docTab.unsaved')}</span>}
        <span class="grow" />
        <div class="doc-modes" role="group" aria-label={t('job.docTab.mode')}>
          <button type="button" class="side-panel-tab" aria-pressed={mode === 'read'} onClick={() => setMode('read')}>{t('job.docTab.read')}</button>
          <button type="button" class="side-panel-tab" aria-pressed={mode === 'edit'} onClick={() => setMode('edit')}>{t('job.docTab.edit')}</button>
        </div>
      </div>

      {d.conflict && (
        <div class="warn-band doc-conflict" role="alert">
          <p><Icon name="alert" size={12} /> {t('job.docTab.conflict')}</p>
          <div class="doc-row">
            <button type="button" class="btn btn-sm" disabled={busy} onClick={reload}>{t('job.docTab.reloadFromProject')}</button>
            <button type="button" class="btn btn-sm" disabled={busy} onClick={() => void saveAsNew()}>{t('job.docTab.saveAsNew')}</button>
          </div>
        </div>
      )}

      {mode === 'read'
        ? <DocRead text={d.text} />
        : (
          <textarea class="doc-edit mono" aria-label={t('job.docTab.editName', { name: d.name })} value={d.text} spellcheck
            onInput={(e) => setDocText(k, e.currentTarget.value)} />
        )}

      {msg && <p class={`doc-msg ${msg.bad ? 't-bad' : 't-ok'}`} role={msg.bad ? 'alert' : 'status'}>{msg.text}</p>}

      <div class="doc-foot">
        <CopyButton text={d.text} spoken={t('job.docTab.copied')} />
        {!d.file && !workspaceId && (
          // A session without a project: download it, or pick a project to keep it in.
          <>
            <button type="button" class="act-btn" onClick={() => download(d.name, d.text)}>
              <Icon name="arrowDown" size={13} /> <span>{t('job.docTab.download')}</span>
            </button>
            {choices.length > 0 && (
              <select class="doc-pick" aria-label={t('job.docTab.pickLabel')} value={picked}
                onChange={(e) => setPicked(e.currentTarget.value)}>
                <option value="">{t('job.docTab.pick')}</option>
                {choices.map((w) => <option key={w.workspace.id} value={w.workspace.id}>{w.workspace.name}</option>)}
              </select>
            )}
          </>
        )}
        {target && (
          <button type="button" class="act-btn" disabled={busy || d.conflict || (!!d.file && !dirty)} onClick={() => void save()}>
            <Icon name="check" size={13} /> <span>{busy ? t('job.docTab.saving') : saveLabel}</span>
          </button>
        )}
        <span class="grow" />
        <button type="button" class="act-btn" onClick={inNewSession}
          title={t('job.docTab.newSessionTitle')}>{t('job.docTab.newSession')}</button>
        <button type="button" class="btn btn-sm btn-primary" onClick={implementHere}
          title={t('job.docTab.implementTitle')}>{t('job.docTab.implement')}</button>
      </div>
    </div>
  );
}
