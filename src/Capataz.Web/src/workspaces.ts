import { signal } from '@preact/signals';
import { api, ApiError, getJson, postJson, sendJson } from './api';
import { t as tr } from './i18n';
import { notify } from './notice';
import { statsOpen, boardOpen, settingsOpen } from './store';
import type {
  Thread,
  ThreadMetadata,
  ThreadMetadataPatch,
  ThreadSplitSeed,
  Workspace,
  InstructionsRefreshResult,
  McpServerCatalogItem,
  WorkspaceContextBudget,
  WorkspaceContextItem,
  WorkspaceContextItemCreate,
  WorkspaceContextItemPatch,
  WorkspaceDetail,
  WorkspaceFilePreview,
  WorkspaceSummary,
  WorkspaceUpsert,
} from './types';

// ---------------------------------------------------------------- Workspaces (Projetos) signals

export const workspaces = signal<WorkspaceSummary[]>([]);
export const workspaceDetails = signal<Record<string, WorkspaceDetail>>({});
export const threadMetaMap = signal<Record<string, ThreadMetadata>>({});
export const activeWorkspaceId = signal<string | null>(null);
export const WORKSPACE_HASH_PREFIX = '#/projeto/';
export const workspaceHubId = signal<string | null>(
  location.hash.startsWith(WORKSPACE_HASH_PREFIX)
    ? decodeURIComponent(location.hash.slice(WORKSPACE_HASH_PREFIX.length))
    : null
);

// ---------------------------------------------------------------- Create workspace modal signal

export const createWorkspaceModalOpen = signal<boolean>(false);

export function openCreateWorkspaceModal(): void {
  createWorkspaceModalOpen.value = true;
}

// ---------------------------------------------------------------- Helpers

function threadWorkspaceId(t: Thread): string | null {
  const meta = threadMetaMap.value[t.rootId];
  if (meta !== undefined) return meta.workspaceId ?? null;
  const firstJob = t.jobs[0];
  return firstJob?.workspaceId ?? null;
}

function threadDisplayTitle(t: Thread): string {
  const meta = threadMetaMap.value[t.rootId];
  if (meta?.title) return meta.title;
  return t.jobs[0]?.prompt ?? tr('boards.workspaces.untitled');
}

/** Pure filter: keeps workspaces whose name/description match any word, or filters their sessions by threadDisplayTitle and job prompts. */
export function filterWorkspacesAndSessions(
  workspaceList: WorkspaceSummary[],
  threadList: Thread[],
  metaMap: Record<string, ThreadMetadata>,
  words: string[]
): WorkspaceSummary[] {
  if (!words.length) return workspaceList;
  const lowerWords = words.map((w) => w.toLowerCase());
  const matchText = (text: string | null | undefined) =>
    text && lowerWords.some((w) => text.toLowerCase().includes(w));

  return workspaceList.filter((ws) => {
    const wsName = ws.workspace.name;
    const wsDesc = ws.workspace.description ?? '';
    if (matchText(wsName) || matchText(wsDesc)) return true;

    const wsThreads = threadList.filter((t) => {
      const meta = metaMap[t.rootId];
      if (meta?.workspaceId && meta.workspaceId !== ws.workspace.id) return false;
      const title = meta?.title ?? t.jobs[0]?.prompt ?? '';
      if (matchText(title)) return true;
      return t.jobs.some((j) => matchText(j.prompt));
    });
    return wsThreads.length > 0;
  });
}

// ---------------------------------------------------------------- HTTP actions

export async function loadWorkspaces(includeArchived = false): Promise<void> {
  try {
    const list = await getJson<WorkspaceSummary[]>(`/workspaces?includeArchived=${includeArchived}`);
    workspaces.value = list ?? [];
  } catch {
    workspaces.value = [];
  }
}

export async function loadWorkspaceDetail(id: string): Promise<WorkspaceDetail | null> {
  try {
    const detail = await getJson<WorkspaceDetail>(`/workspaces/${encodeURIComponent(id)}`);
    if (detail) {
      workspaceDetails.value = { ...workspaceDetails.value, [id]: detail };
      return detail;
    }
  } catch {
    // ignore
  }
  return null;
}

export async function loadWorkspaceDetailAsync(id: string): Promise<WorkspaceDetail | null> {
  return loadWorkspaceDetail(id);
}

/** The MCP servers configured on the server (names and types only — credentials stay server-side). */
export async function loadMcpServers(): Promise<McpServerCatalogItem[]> {
  try {
    const list = await getJson<McpServerCatalogItem[]>('/workspaces/mcp-servers');
    return list ?? [];
  } catch {
    return [];
  }
}

export async function createWorkspace(input: WorkspaceUpsert): Promise<WorkspaceDetail | null> {
  try {
    const detail = await postJson<WorkspaceDetail>('/workspaces', input);
    if (detail) {
      // Reload list to include the new workspace
      await loadWorkspaces();
      return detail;
    }
  } catch {
    // ignore
  }
  return null;
}

export async function updateWorkspace(id: string, input: WorkspaceUpsert): Promise<WorkspaceDetail | null> {
  try {
    const response = await sendJson('PUT', `/workspaces/${encodeURIComponent(id)}`, input);
    const detail = await response.json() as WorkspaceDetail;
    if (detail) {
      workspaceDetails.value = { ...workspaceDetails.value, [id]: detail };
      await loadWorkspaces(); // Refresh counts
      return detail;
    }
  } catch {
    // ignore
  }
  return null;
}

export async function deleteWorkspace(id: string): Promise<boolean> {
  try {
    await api(`/workspaces/${encodeURIComponent(id)}`, { method: 'DELETE' });
    // Remove from local state
    workspaces.value = workspaces.value.filter(w => w.workspace.id !== id);
    const { [id]: _, ...restDetails } = workspaceDetails.value;
    workspaceDetails.value = restDetails;
    // Threads will be updated via loadThreadMeta
    await loadThreadMeta();
    return true;
  } catch {
    return false;
  }
}

export async function addWorkspaceContext(workspaceId: string, item: WorkspaceContextItemCreate): Promise<WorkspaceContextItem | null> {
  try {
    const created = await postJson<WorkspaceContextItem>(`/workspaces/${encodeURIComponent(workspaceId)}/context`, item);
    if (created) {
      // Invalidate detail cache
      const detail = workspaceDetails.value[workspaceId];
      if (detail) {
        workspaceDetails.value = { ...workspaceDetails.value, [workspaceId]: { ...detail, contextItems: [...detail.contextItems, created] } };
      }
      return created;
    }
  } catch {
    // ignore
  }
  return null;
}

export async function removeWorkspaceContext(workspaceId: string, itemId: string): Promise<boolean> {
  try {
    await api(`/workspaces/${encodeURIComponent(workspaceId)}/context/${encodeURIComponent(itemId)}`, { method: 'DELETE' });
    // Invalidate detail cache
    const detail = workspaceDetails.value[workspaceId];
    if (detail) {
      workspaceDetails.value = { ...workspaceDetails.value, [workspaceId]: { ...detail, contextItems: detail.contextItems.filter(i => i.id !== itemId) } };
    }
    return true;
  } catch {
    return false;
  }
}

/** The context budget of a workspace: totals and the status of each item, without the raw content. */
export async function getWorkspaceContextBudget(workspaceId: string): Promise<WorkspaceContextBudget | null> {
  try {
    return await getJson<WorkspaceContextBudget>(`/workspaces/${encodeURIComponent(workspaceId)}/context-budget`);
  } catch {
    return null;
  }
}

/** Updates a context item (label, note value, pin, order) and keeps the cached detail in sync. */
export async function patchWorkspaceContextItem(
  workspaceId: string,
  itemId: string,
  patch: WorkspaceContextItemPatch
): Promise<WorkspaceContextItem | null> {
  try {
    const response = await sendJson('PATCH', `/workspaces/${encodeURIComponent(workspaceId)}/context/${encodeURIComponent(itemId)}`, patch);
    const updated = await response.json() as WorkspaceContextItem;
    if (updated) {
      const detail = workspaceDetails.value[workspaceId];
      if (detail) {
        workspaceDetails.value = {
          ...workspaceDetails.value,
          [workspaceId]: { ...detail, contextItems: detail.contextItems.map(i => (i.id === updated.id ? updated : i)) }
        };
      }
      return updated;
    }
  } catch {
    // ignore
  }
  return null;
}

/** The text of a stored context file or note, for the preview/edition of the drawer. */
export async function getWorkspaceFilePreview(workspaceId: string, itemId: string): Promise<WorkspaceFilePreview | null> {
  try {
    return await getJson<WorkspaceFilePreview>(`/workspaces/${encodeURIComponent(workspaceId)}/files/${encodeURIComponent(itemId)}`);
  } catch {
    return null;
  }
}

/** The text of a project file with the SHA-256 the server keeps for it (needed to save over it). */
export async function readWorkspaceFile(workspaceId: string, itemId: string): Promise<(WorkspaceFilePreview & { hash?: string }) | null> {
  try {
    return await getJson<WorkspaceFilePreview & { hash?: string }>(`/workspaces/${encodeURIComponent(workspaceId)}/files/${encodeURIComponent(itemId)}`);
  } catch {
    return null;
  }
}

/** Where the bytes of a binary attachment are. */
export const workspaceFileUrl = (workspaceId: string, itemId: string) =>
  `/workspaces/${encodeURIComponent(workspaceId)}/files/${encodeURIComponent(itemId)}/raw`;

const IMAGE = /\.(png|jpe?g|webp)$/i;
const BINARY = /\.(png|jpe?g|webp|gif|pdf|wav|mp3|m4a|ogg|mp4|webm|ttf|otf|woff2)$/i;

/** How a project file is shown: its text, a picture, or only a link to its bytes. */
export function attachmentView(storedName: string): 'text' | 'image' | 'download' {
  return IMAGE.test(storedName) ? 'image' : BINARY.test(storedName) ? 'download' : 'text';
}

export type FileSaveResult = { ok: true; hash: string } | { ok: false; conflict: boolean; error: string };

/** Writes a project file only if it still has `expectedHash`; a 409 means it changed and nothing was written. */
export async function saveWorkspaceFile(
  workspaceId: string,
  itemId: string,
  content: string,
  expectedHash: string
): Promise<FileSaveResult> {
  try {
    const response = await sendJson('PUT', `/workspaces/${encodeURIComponent(workspaceId)}/files/${encodeURIComponent(itemId)}`, { content, expectedHash });
    const saved = await response.json() as { id: string; label: string; hash: string };
    return { ok: true, hash: saved.hash };
  } catch (e) {
    const status = e instanceof ApiError ? e.status : 0;
    let error = (e as Error).message;
    if (e instanceof ApiError) {
      try { error = String((JSON.parse(e.body) as { error?: string }).error ?? error); } catch { /* not JSON */ }
    }
    return { ok: false, conflict: status === 409, error: error || tr('boards.workspaces.saveFailed') };
  }
}

function storeInstructionsResult(result: InstructionsRefreshResult): InstructionsRefreshResult {
  const id = result.workspace.workspace.id;
  workspaceDetails.value = { ...workspaceDetails.value, [id]: result.workspace };
  void loadWorkspaces();
  return result;
}

/** A pause whose time came no longer counts, even before the server clears it. */
export function isPaused(ws: Workspace, now = Date.now()): boolean {
  return !!ws.pause && (!ws.pause.until || new Date(ws.pause.until).getTime() > now);
}

/** Pauses a project, or takes it back with null. Throws with what the server said. */
export async function setWorkspacePause(
  workspaceId: string,
  pause: { reason?: string; until?: string; running: 'finish' | 'pause' } | null,
): Promise<WorkspaceDetail> {
  const detail = await postJson<WorkspaceDetail>(`/workspaces/${encodeURIComponent(workspaceId)}/${pause ? 'pause' : 'resume'}`, pause ?? undefined);
  workspaceDetails.value = { ...workspaceDetails.value, [workspaceId]: detail };
  await loadWorkspaces();
  return detail;
}

/** Asks the server to synthesize fresh instructions (manual/suggest/auto modes). */
export async function refreshWorkspaceInstructions(
  workspaceId: string,
  forceApply = false
): Promise<InstructionsRefreshResult | null> {
  try {
    const result = await postJson<InstructionsRefreshResult | null>(
      `/workspaces/${encodeURIComponent(workspaceId)}/instructions/refresh`,
      { forceApply }
    );
    return result ? storeInstructionsResult(result) : null;
  } catch {
    return null;
  }
}

async function instructionsAction(
  workspaceId: string,
  action: 'accept' | 'discard' | 'revert'
): Promise<WorkspaceDetail | null> {
  try {
    const detail = await postJson<WorkspaceDetail | null>(
      `/workspaces/${encodeURIComponent(workspaceId)}/instructions/${action}`
    );
    if (detail) {
      workspaceDetails.value = { ...workspaceDetails.value, [workspaceId]: detail };
      await loadWorkspaces();
    }
    return detail;
  } catch {
    return null;
  }
}

/** Applies the pending proposal, making it the active instructions. */
export async function acceptWorkspaceInstructions(workspaceId: string): Promise<WorkspaceDetail | null> {
  return instructionsAction(workspaceId, 'accept');
}

/** Throws away the pending proposal and keeps the current instructions. */
export async function discardWorkspaceInstructions(workspaceId: string): Promise<WorkspaceDetail | null> {
  return instructionsAction(workspaceId, 'discard');
}

/** Restores the previous instructions version, keeping it as the pending proposal. */
export async function revertWorkspaceInstructions(workspaceId: string): Promise<WorkspaceDetail | null> {
  return instructionsAction(workspaceId, 'revert');
}

/** Uploads an external reference file and attaches it as a `file` context item. */
export async function uploadWorkspaceFile(
  workspaceId: string,
  fileName: string,
  content: string | Blob
): Promise<WorkspaceContextItem | null> {
  try {
    const path = `/workspaces/${encodeURIComponent(workspaceId)}/files`;
    let created: WorkspaceContextItem | null;
    if (typeof content === 'string') {
      created = await postJson<WorkspaceContextItem | null>(path, { fileName, content });
    } else {
      // The bytes go as they are: reading an image as text would destroy it.
      const form = new FormData();
      form.append('file', content, fileName);
      created = await (await api(path, { method: 'POST', body: form })).json() as WorkspaceContextItem | null;
    }
    if (created) {
      const detail = workspaceDetails.value[workspaceId];
      if (detail) {
        workspaceDetails.value = {
          ...workspaceDetails.value,
          [workspaceId]: { ...detail, contextItems: [...detail.contextItems, created] }
        };
      }
    }
    return created;
  } catch {
    return null;
  }
}

export async function loadThreadMeta(workspaceId?: string, includeArchived = false): Promise<void> {
  try {
    const params = new URLSearchParams();
    if (workspaceId) params.set('workspaceId', workspaceId);
    if (includeArchived) params.set('includeArchived', 'true');
    const list = await getJson<ThreadMetadata[]>(`/threads?${params.toString()}`);
    if (list) {
      const map: Record<string, ThreadMetadata> = {};
      for (const t of list) map[t.rootJobId] = t;
      threadMetaMap.value = map;
    }
  } catch {
    threadMetaMap.value = {};
  }
}

export async function patchThreadMeta(rootId: string, patch: ThreadMetadataPatch): Promise<ThreadMetadata | null> {
  try {
    const response = await sendJson('PATCH', `/threads/${encodeURIComponent(rootId)}`, patch);
    const updated = await response.json() as ThreadMetadata;
    if (updated) {
      threadMetaMap.value = { ...threadMetaMap.value, [rootId]: updated };
      return updated;
    }
  } catch { /* said below */ }
  notify(tr('shell.notice.sessionNotSaved'));
  return null;
}

export async function patchThreadMetaAsync(rootId: string, patch: ThreadMetadataPatch): Promise<ThreadMetadata | null> {
  return patchThreadMeta(rootId, patch);
}

export async function splitThread(rootId: string): Promise<ThreadSplitSeed | null> {
  try {
    const seed = await postJson<ThreadSplitSeed>(`/threads/${encodeURIComponent(rootId)}/split`, {});
    return seed;
  } catch {
    return null;
  }
}

export function openWorkspaceHub(id: string | null) {
  if (id !== null) {
    statsOpen.value = false;
    boardOpen.value = false;
    settingsOpen.value = false;
  }
  workspaceHubId.value = id;
}

export { threadWorkspaceId, threadDisplayTitle };
