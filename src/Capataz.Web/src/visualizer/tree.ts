// Where each card of the tree goes: one line per level of who waits for whom, from top to bottom.
import { graphItems, type AgentRow } from '../agents';
import { chain, levels } from '../panel/teamGraph';

const CARD_MIN = 132;
const CARD_MAX = 216;
const CARD_H = 112;
const GROUP_H = 48;
/** Between two cards of a level, and between two levels. */
const GAP = 14;
const LEVEL_GAP = 44;
const PAD = 8;
/** From how many finished parts of a level on they share one card. */
const GROUP_FROM = 2;

interface Box {
  id: string;
  /** The top left corner. */
  x: number;
  y: number;
  w: number;
  h: number;
}

export interface TreeCard extends Box { kind: 'card'; row: AgentRow }
/** The finished parts of a level. Open, their cards come after it, in the same level. */
export interface TreeGroup extends Box { kind: 'group'; ids: string[]; open: boolean }
export type TreeNode = TreeCard | TreeGroup;

export interface TreeEdge {
  key: string;
  d: string;
  /** The agents it joins, as [who is waited for, who waits]; more than one when an end is a closed group. */
  pairs: [AgentRow, AgentRow][];
}

export interface TreeLayout {
  nodes: TreeNode[];
  edges: TreeEdge[];
  width: number;
  height: number;
  /** Whether it has room with every group closed, so opening one never changes it. Wider than that, it scrolls sideways. */
  fits: boolean;
}

const widthOf = (cards: number, w: number): number => cards * w + Math.max(0, cards - 1) * GAP + 2 * PAD;

export function treeLayout(rows: AgentRow[], width: number, open: ReadonlySet<string> = new Set()): TreeLayout {
  const level = levels(graphItems(rows));
  // A plan that waits for itself can leave a level empty, so only the used ones make a line.
  const lines = [...new Set(rows.map((r) => level[r.id]))].sort((a, b) => a - b).map((l) => {
    const members = rows.filter((r) => level[r.id] === l);
    const done = members.filter((r) => r.role === 'worker' && r.state === 'done');
    const id = `group:${l}`;
    return { members, id, done: done.length >= GROUP_FROM ? done : [], open: open.has(id) };
  });
  type Line = (typeof lines)[number];
  const closedCount = (l: Line) => l.members.length - l.done.length + (l.done.length > 0 ? 1 : 0);
  const count = (l: Line) => (l.open && l.done.length > 0 ? l.members.length + 1 : closedCount(l));

  const fits = widthOf(Math.max(0, ...lines.map(closedCount)), CARD_MIN) <= width;
  const widest = Math.max(1, ...lines.map(count));
  const w = Math.min(CARD_MAX, Math.max(CARD_MIN, Math.floor((width - 2 * PAD - (widest - 1) * GAP) / widest)));
  const total = Math.max(width, widthOf(widest, w));

  const nodes: TreeNode[] = [];
  /** The box that stands for each agent: its card, or the closed group it is in. */
  const boxOf = new Map<string, TreeNode>();
  let y = PAD;
  for (const line of lines) {
    let x = (total - widthOf(count(line), w)) / 2 + PAD;
    let lineH = 0;
    const place = (node: TreeNode, ids: string[]) => {
      nodes.push(node);
      for (const id of ids) boxOf.set(id, node);
      x += w + GAP;
      lineH = Math.max(lineH, node.h);
    };
    const finished = new Set(line.done.map((r) => r.id));
    let grouped = false;
    for (const r of line.members) {
      if (finished.has(r.id)) {
        if (!grouped) {
          grouped = true;
          const ids = [...finished];
          place({ kind: 'group', id: line.id, x, y, w, h: GROUP_H, ids, open: line.open }, line.open ? [] : ids);
        }
        if (!line.open) continue;
      }
      place({ kind: 'card', id: r.id, x, y, w, h: CARD_H, row: r }, [r.id]);
    }
    y += lineH + LEVEL_GAP;
  }

  const byId = new Map(rows.map((r) => [r.id, r]));
  const edges = new Map<string, TreeEdge>();
  for (const r of rows) {
    for (const id of r.dependsOn) {
      const dep = byId.get(id);
      const from = boxOf.get(id), to = boxOf.get(r.id);
      if (!dep || !from || !to || from === to) continue;
      const key = `${from.id}->${to.id}`;
      const known = edges.get(key);
      if (known) {
        known.pairs.push([dep, r]);
        continue;
      }
      const x1 = from.x + from.w / 2, y1 = from.y + from.h;
      const x2 = to.x + to.w / 2, y2 = to.y;
      const mid = (y1 + y2) / 2;
      edges.set(key, { key, d: `M ${x1} ${y1} C ${x1} ${mid}, ${x2} ${mid}, ${x2} ${y2}`, pairs: [[dep, r]] });
    }
  }
  return { nodes, edges: [...edges.values()], width: total, height: rows.length > 0 ? y - LEVEL_GAP + PAD : 0, fits };
}

/** The agent with all it waits for and all that wait for it, or null when there is no such agent. */
export function litChain(rows: AgentRow[], id: string | null): Set<string> | null {
  if (id === null || !rows.some((r) => r.id === id)) return null;
  const { up, down } = chain(graphItems(rows), id);
  return new Set([id, ...up, ...down]);
}
