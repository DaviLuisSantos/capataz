import { postJson } from './api';
import { t, type Key } from './i18n';

interface LocalGitResponse {
  matched?: boolean;
  branch: string;
  files: string[];
  remote: string | null;
  commits: string[];
  confirmation?: string | null;
  commit: string | null;
  pushed: boolean;
  partial: string | null;
  staged?: boolean;
  chosen?: boolean;
  message?: string | null;
  suggested?: boolean;
  blocked?: { code: string; message: string; detail?: string | null } | null;
}

/** Why nothing was done. Thrown, so the message stays in the composer to be corrected. */
function refuseBlocked({ blocked }: LocalGitResponse): void {
  if (!blocked) return;
  const key = `session.localGit.blocked.${blocked.code}` as Key;
  const text = t(key, { detail: blocked.detail ?? '' });
  throw new Error(text === key ? blocked.message : text);
}

/** Commits or pushes the checkout when that is all the text asks for; false when it is a request for a job. */
export async function tryLocalGit(repoPath: string, prompt: string): Promise<boolean> {
  // The server decides whether the text is a local Git request, so every client reads it the same way.
  const initial = await postJson<LocalGitResponse>('/ui/local-git', { repoPath, prompt });

  if (initial.matched === false) return false;
  refuseBlocked(initial);

  if (!initial.confirmation) {
    window.alert(t('session.localGit.nothing'));
    return true;
  }

  const action = !initial.files.length ? t('session.localGit.push')
    : initial.staged ? t('session.localGit.commitStaged')
    : initial.chosen ? t('session.localGit.commitFiles') : t('session.localGit.commitAll');
  const parts = [t('session.localGit.preview', {
    action, path: repoPath, branch: initial.branch, remote: initial.remote ?? t('session.localGit.noPush'),
  })];
  if (initial.files.length) parts.push(t('session.localGit.files', { items: initial.files.join('\n') }));
  if (initial.message) {
    parts.push(t(initial.suggested ? 'session.localGit.suggested' : 'session.localGit.message', { message: initial.message }));
  }
  if (initial.commits.length) parts.push(t('session.localGit.commits', { items: initial.commits.join('\n') }));

  if (!window.confirm(parts.join('\n\n'))) return true;

  const done = await postJson<LocalGitResponse>('/ui/local-git', { repoPath, prompt, confirmation: initial.confirmation });
  refuseBlocked(done);

  const lines: string[] = [];
  if (done.commit) lines.push(t('session.localGit.committed', { commit: done.commit }));
  if (done.pushed) lines.push(t('session.localGit.pushed', { remote: initial.remote ?? '' }));
  if (done.partial) lines.push(t('session.localGit.partial', { message: done.partial }));
  window.alert(lines.join('\n'));
  return true;
}
