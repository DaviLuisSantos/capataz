// Bridge with the desktop app (WebView2). In a plain browser `window.chrome.webview` does not exist and nothing is installed.
import { t } from './i18n';
import { notify } from './notice';
import { sideOpen } from './Sidebar';
import {
  acceptFolder, addFolder, dialog, folderAccepted, loadExtra, newSession, openSession, paletteOpen, picker, threadOfJob,
} from './store';
import { serverLine } from './serverText';

declare global {
  interface Window {
    chrome?: {
      webview?: {
        postMessage(message: unknown): void;
        postMessageWithAdditionalObjects(message: unknown, objects: ArrayLike<unknown>): void;
      };
    };
    /** What the desktop host calls. */
    capataz?: {
      openJob(id: string): Promise<void> | void;
      newTask(): void;
      openFolder(path: string): void;
    };
  }
}

const hasFiles = (e: DragEvent) => !!e.dataTransfer?.types.includes('Files');

/** An error the user has to see (`announce` only reaches screen readers). */
const showError = (text: string) => { dialog.value = { text, okLabel: t('shell.desktop.ok'), onOk: () => {} }; };

/** Closes what would cover the session about to be shown. */
function uncover() {
  sideOpen.value = false;
  paletteOpen.value = false;
}

/**
 * Exposes `window.capataz` and hands dropped files to the host, which answers a folder with `openFolder`.
 * `ready` is the startup of the app: calls made before it ends wait, so restoring the layout does not undo them.
 * Returns the function that removes everything.
 */
export function installDesktop(ready: Promise<unknown>): () => void {
  const webview = window.chrome?.webview;
  if (!webview) return () => {};
  const started = ready.catch(() => { /* the calls still work with what was loaded */ });

  window.capataz = {
    async openJob(id) {
      await started;
      if (!threadOfJob.value.has(id)) await loadExtra(id);
      const thread = threadOfJob.value.get(id);
      if (!thread) { notify(t('shell.shared.requestNotFound')); return; }
      uncover();
      openSession(thread.rootId);
    },
    newTask() {
      started.then(() => {
        uncover();
        newSession();
      });
    },
    openFolder(path) {
      started.then(async () => {
        try {
          const info = await addFolder(path);
          const open = () => {
            uncover();
            picker.value = null;
            newSession(info.path);
          };
          if (info.isRepo || (!info.refusal && folderAccepted(info.path))) { open(); return; }
          if (info.refusal) { showError(serverLine(info.refusal)); return; }
          dialog.value = {
            text: `${t('shell.shared.notRepo')} ${t('shell.shared.historyOutside')}`,
            okLabel: t('shell.shared.useAnyway'),
            onOk: () => { acceptFolder(info.path); open(); },
          };
        } catch (e) { showError((e as Error).message); }
      });
    },
  };

  // Only drags that carry files are taken over; text and the sidebar's own drag keep their behaviour.
  const onDragOver = (e: DragEvent) => { if (hasFiles(e)) e.preventDefault(); };
  const onDrop = (e: DragEvent) => {
    const files = e.dataTransfer?.files;
    if (!hasFiles(e) || !files?.length) return;
    e.preventDefault();
    webview.postMessageWithAdditionalObjects({ type: 'drop' }, files);
  };
  document.addEventListener('dragover', onDragOver);
  document.addEventListener('drop', onDrop);

  return () => {
    document.removeEventListener('dragover', onDragOver);
    document.removeEventListener('drop', onDrop);
    delete window.capataz;
  };
}
