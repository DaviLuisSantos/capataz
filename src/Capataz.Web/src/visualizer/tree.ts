// Top-down tree layout for agents and workers, with grouping of completed workers and vertical Bezier edges.
import { graphItems, type AgentRow } from '../agents';
import { levels, chain } from '../panel/teamGraph';

export interface TreeNodeAgent {
  kind: 'agent';
  id: string;
  row: AgentRow;
  root: boolean;
  level: number;
  x: number;
  y: number;
  w: number;
  h: number;
}

export interface TreeNodeGroup {
  kind: 'group';
  id: string;
  rows: AgentRow[];
  expanded: boolean;
  level: number;
  x: number;
  y: number;
  w: number;
  h: number;
}

export type TreeNode = TreeNodeAgent | TreeNodeGroup;

export interface TreeEdge {
  from: string;
  to: string;
  path: string;
}

export interface TreeLayout {
  nodes: TreeNode[];
  edges: TreeEdge[];
  width: number;
  height: number;
  fits: boolean;
}

/** Card dimensions and spacing */
const CARD_H_SMALL = 104;
const CARD_H_BIG = 120;
const CARD_W_MAX_SMALL = 220;
const CARD_W_MIN_SMALL = 148;
const CARD_W_MAX_BIG = 260;
const CARD_W_MIN_BIG = 180;
const GAP_X = 24;
const GAP_Y = 48;
const TOP_PAD = 32;
const BOTTOM_PAD = 32;

export function treeLayout(
  rows: AgentRow[],
  width: number,
  big = false,
  expanded: ReadonlySet<string> = new Set()
): TreeLayout {
  if (rows.length === 0) {
    return { nodes: [], edges: [], width: Math.max(width, 400), height: 200, fits: true };
  }

  const items = graphItems(rows);
  const lvlMap = levels(items);
  const byId = new Map(rows.map((r) => [r.id, r]));

  // Ensure every row has a level (fallback to 0 if missing)
  const rowLevels = new Map<string, number>();
  for (const r of rows) {
    rowLevels.set(r.id, lvlMap[r.id] ?? 0);
  }

  // Find max level
  let maxLevel = 0;
  for (const l of rowLevels.values()) {
    if (l > maxLevel) maxLevel = l;
  }

  // Group rows by level
  const levelRows: AgentRow[][] = Array.from({ length: maxLevel + 1 }, () => []);
  for (const r of rows) {
    const l = rowLevels.get(r.id) ?? 0;
    levelRows[l].push(r);
  }

  const cardH = big ? CARD_H_BIG : CARD_H_SMALL;
  const maxW = big ? CARD_W_MAX_BIG : CARD_W_MAX_SMALL;
  const minW = big ? CARD_W_MIN_BIG : CARD_W_MIN_SMALL;

  // Determine card width based on available width and max items per level
  const maxItemsInLevel = Math.max(1, ...levelRows.map((lvl) => {
    // Count workers that might be grouped or individual
    // Wait, let's first check grouping logic per level.
    const workersDone = lvl.filter((r) => r.role === 'worker' && r.state === 'done');
    const nonGroupCount = lvl.length - (workersDone.length >= 2 ? workersDone.length : 0);
    const groupCount = workersDone.length >= 2 ? 1 : 0;
    return nonGroupCount + groupCount;
  }));

  // Estimate card width: try maxW, shrink down to minW if necessary
  let cardW = maxW;
  const totalGapForMax = (maxItemsInLevel - 1) * GAP_X;
  const availableForCards = width - 64 - totalGapForMax;
  if (availableForCards > 0) {
    const computedW = Math.floor(availableForCards / maxItemsInLevel);
    cardW = Math.max(minW, Math.min(maxW, computedW));
  } else {
    cardW = minW;
  }

  // Check if widest level fits in width
  const widestLevelUnits = maxItemsInLevel;
  const widestLevelWidth = widestLevelUnits * cardW + (widestLevelUnits - 1) * GAP_X + 64;
  const fits = widestLevelWidth <= width;

  // Construct layout nodes and levels structure
  const nodes: TreeNode[] = [];
  const levelEntries: (TreeNode | TreeNode[])[][] = [];

  for (let l = 0; l <= maxLevel; l++) {
    const lvlRows = levelRows[l];
    if (lvlRows.length === 0) {
      levelEntries.push([]);
      continue;
    }

    const workersDone = lvlRows.filter((r) => r.role === 'worker' && r.state === 'done');
    const groupRowsList = workersDone.length >= 2 ? workersDone : [];
    const groupId = `done:${l}`;
    const isExpanded = expanded.has(groupId);

    const groupRowsSet = new Set(groupRowsList.map((r) => r.id));
    const otherRows = lvlRows.filter((r) => !groupRowsSet.has(r.id));

    const entries: (TreeNode | TreeNode[])[] = [];

    // Add group node or individual done worker nodes
    if (groupRowsList.length >= 2) {
      if (isExpanded) {
        // Expanded: keep toggle group node and all individual members
        const groupNode: TreeNodeGroup = {
          kind: 'group',
          id: groupId,
          rows: groupRowsList,
          expanded: true,
          level: l,
          x: 0,
          y: 0,
          w: cardW,
          h: cardH,
        };
        entries.push(groupNode);
        for (const r of groupRowsList) {
          const agentNode: TreeNodeAgent = {
            kind: 'agent',
            id: r.id,
            row: r,
            root: r.role === 'lead',
            level: l,
            x: 0,
            y: 0,
            w: cardW,
            h: cardH,
          };
          entries.push(agentNode);
        }
      } else {
        // Collapsed: single group node representing them
        const groupNode: TreeNodeGroup = {
          kind: 'group',
          id: groupId,
          rows: groupRowsList,
          expanded: false,
          level: l,
          x: 0,
          y: 0,
          w: cardW,
          h: cardH,
        };
        entries.push(groupNode);
      }
    } else {
      // Not enough done workers to group, treat them normally
      for (const r of groupRowsList) {
        const agentNode: TreeNodeAgent = {
          kind: 'agent',
          id: r.id,
          row: r,
          root: r.role === 'lead',
          level: l,
          x: 0,
          y: 0,
          w: cardW,
          h: cardH,
        };
        entries.push(agentNode);
      }
    }

    // Add other rows
    for (const r of otherRows) {
      const agentNode: TreeNodeAgent = {
        kind: 'agent',
        id: r.id,
        row: r,
        root: r.role === 'lead',
        level: l,
        x: 0,
        y: 0,
        w: cardW,
        h: cardH,
      };
      entries.push(agentNode);
    }

    levelEntries.push(entries);
  }

  // Calculate coordinates (centering each level horizontally)
  // Total layout width is max of width or widest level width
  const layoutWidth = Math.max(width, widestLevelWidth);
  let currentY = TOP_PAD;

  const nodeMap = new Map<string, TreeNode>();

  for (let l = 0; l <= maxLevel; l++) {
    const entries = levelEntries[l];
    if (entries.length === 0) continue;

    const levelWidth = entries.length * cardW + (entries.length - 1) * GAP_X;
    const startX = (layoutWidth - levelWidth) / 2;

    entries.forEach((entry, idx) => {
      const x = startX + idx * (cardW + GAP_X);
      const y = currentY;
      if (Array.isArray(entry)) {
        // Should not be nested array, but handle just in case
      } else {
        entry.x = x;
        entry.y = y;
        entry.w = cardW;
        entry.h = cardH;
        nodeMap.set(entry.id, entry);
        nodes.push(entry);
      }
    });

    currentY += cardH + GAP_Y;
  }

  const layoutHeight = currentY - GAP_Y + BOTTOM_PAD;

  // Build edges
  // Rule: TreeEdge = { from: string; to: string; path: string }, with path `M x1 y1 C x1 my, x2 my, x2 y2`
  // Where my is the vertical midpoint.
  // Group redirection logic:
  // "When collapsed, redirect edges of the members to the group and remove duplicates."
  // Also ignore dependsOn ids that are not in rows.
  // Let's map target id -> effective node id (if member of collapsed group, redirect to group id).

  const memberToGroupMap = new Map<string, string>();
  for (let l = 0; l <= maxLevel; l++) {
    const groupId = `done:${l}`;
    const groupNode = nodeMap.get(groupId);
    if (groupNode && groupNode.kind === 'group' && !groupNode.expanded) {
      for (const r of groupNode.rows) {
        memberToGroupMap.set(r.id, groupId);
      }
    }
  }

  const rawEdges: { from: string; to: string }[] = [];
  const edgeSet = new Set<string>();

  for (const r of rows) {
    const toIdRaw = r.id;
    const effectiveTo = memberToGroupMap.get(toIdRaw) ?? toIdRaw;
    if (!nodeMap.has(effectiveTo)) continue;

    for (const dep of r.dependsOn) {
      const fromIdRaw = dep;
      if (!byId.has(fromIdRaw) && !nodeMap.has(fromIdRaw)) continue;
      const effectiveFrom = memberToGroupMap.get(fromIdRaw) ?? fromIdRaw;
      if (!nodeMap.has(effectiveFrom)) continue;

      // Do not create self-loops if parent and child mapped to same group
      if (effectiveFrom === effectiveTo) continue;

      const edgeKey = `${effectiveFrom}->${effectiveTo}`;
      if (!edgeSet.has(edgeKey)) {
        edgeSet.add(edgeKey);
        rawEdges.push({ from: effectiveFrom, to: effectiveTo });
      }
    }
  }

  const edges: TreeEdge[] = [];
  for (const re of rawEdges) {
    const fromNode = nodeMap.get(re.from);
    const toNode = nodeMap.get(re.to);
    if (!fromNode || !toNode) continue;

    // From base of parent (bottom center) to top of child (top center)
    const x1 = fromNode.x + fromNode.w / 2;
    const y1 = fromNode.y + fromNode.h;
    const x2 = toNode.x + toNode.w / 2;
    const y2 = toNode.y;
    const my = (y1 + y2) / 2;

    const path = `M ${x1} ${y1} C ${x1} ${my}, ${x2} ${my}, ${x2} ${y2}`;
    edges.push({ from: re.from, to: re.to, path });
  }

  return {
    nodes,
    edges,
    width: layoutWidth,
    height: Math.max(layoutHeight, 200),
    fits,
  };
}
