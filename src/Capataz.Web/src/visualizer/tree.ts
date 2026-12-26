// Top-down tree layout for agents, pure and without JSX.
import { graphItems, type AgentRow } from '../agents';
import { levels } from '../panel/teamGraph';

export interface TreeNode {
  id: string;
  row: AgentRow;
  level: number;
  x: number;
  y: number;
  w: number;
  h: number;
}

export interface TreeGroup {
  id: string;
  level: number;
  ids: string[];
  count: number;
  expanded: boolean;
  x: number;
  y: number;
  w: number;
  h: number;
}

export interface TreeEdge {
  from: string;
  to: string;
  fromIds: string[];
  toIds: string[];
  path: string;
}

export interface TreeLayout {
  nodes: TreeNode[];
  groups: TreeGroup[];
  edges: TreeEdge[];
  width: number;
  height: number;
  fits: boolean;
}

export const CARD_MIN_W = 148;
export const CARD_MAX_W = 220;
export const CARD_H = 96;
export const GAP_X = 12;
export const GAP_Y = 36;
export const GROUP_BAR_H = 24;

export function treeLayout(
  rows: AgentRow[],
  width: number,
  expanded: ReadonlySet<string> = new Set()
): TreeLayout {
  if (!rows || rows.length === 0) {
    return { nodes: [], groups: [], edges: [], width: Math.max(0, width), height: 0, fits: width > 0 };
  }

  const items = graphItems(rows);
  const lvlMap = levels(items);

  // Group rows by level
  const levelsMap = new Map<number, AgentRow[]>();
  for (const r of rows) {
    const l = lvlMap[r.id] ?? 0;
    let list = levelsMap.get(l);
    if (!list) {
      list = [];
      levelsMap.set(l, list);
    }
    list.push(r);
  }

  const levelNums = [...levelsMap.keys()].sort((a, b) => a - b);

  // Determine groups and widest level (with groups collapsed) to calculate card width and fits
  const levelGroups = new Map<number, { group: TreeGroup; doneRows: AgentRow[]; otherRows: AgentRow[] }>();

  for (const lNum of levelNums) {
    const rList = levelsMap.get(lNum) ?? [];
    const doneWorkers = rList.filter((r) => r.role === 'worker' && r.state === 'done');
    const otherRows = rList.filter((r) => !(r.role === 'worker' && r.state === 'done'));

    if (doneWorkers.length >= 2) {
      const gId = `done:${lNum}`;
      const isExpanded = expanded.has(gId);
      const group: TreeGroup = {
        id: gId,
        level: lNum,
        ids: doneWorkers.map((r) => r.id),
        count: doneWorkers.length,
        expanded: isExpanded,
        x: 0,
        y: 0,
        w: CARD_MIN_W,
        h: CARD_H,
      };
      levelGroups.set(lNum, { group, doneRows: doneWorkers, otherRows });
    }
  }

  let maxColsWithCollapsedGroups = 1;
  for (const lNum of levelNums) {
    const rList = levelsMap.get(lNum) ?? [];
    const lg = levelGroups.get(lNum);
    let effectiveCols = rList.length;
    if (lg && !lg.group.expanded) {
      effectiveCols = lg.otherRows.length + 1;
    }
    maxColsWithCollapsedGroups = Math.max(maxColsWithCollapsedGroups, effectiveCols);
  }

  // Card width calculation
  const totalGapForMax = (maxColsWithCollapsedGroups - 1) * GAP_X;
  const availableForCards = width - totalGapForMax;
  let cardW = CARD_MIN_W;
  if (width > 0) {
    const computedW = availableForCards / Math.max(1, maxColsWithCollapsedGroups);
    cardW = Math.max(CARD_MIN_W, Math.min(CARD_MAX_W, Math.floor(computedW)));
  }

  const fits = width > 0 && (maxColsWithCollapsedGroups * CARD_MIN_W + (maxColsWithCollapsedGroups - 1) * GAP_X <= width);

  // Now build actual layout for nodes, groups, and Y coordinates per level
  const nodes: TreeNode[] = [];
  const groups: TreeGroup[] = [];

  let currentY = 0;

  for (let i = 0; i < levelNums.length; i++) {
    const lNum = levelNums[i];
    const rList = levelsMap.get(lNum) ?? [];
    const lg = levelGroups.get(lNum);

    let effectiveColsCount = rList.length;
    if (lg && !lg.group.expanded) {
      effectiveColsCount = lg.otherRows.length + 1;
    }

    const levelWidth = effectiveColsCount * cardW + (effectiveColsCount - 1) * GAP_X;
    const startX = Math.max(0, (width - levelWidth) / 2);

    let colIdx = 0;
    if (lg && !lg.group.expanded) {
      const gX = startX + colIdx * (cardW + GAP_X);
      const gY = currentY;
      const gW = cardW;
      const gH = CARD_H;

      lg.group.x = gX;
      lg.group.y = gY;
      lg.group.w = gW;
      lg.group.h = gH;
      groups.push(lg.group);

      for (const r of lg.doneRows) {
        nodes.push({ id: r.id, row: r, level: lNum, x: gX, y: gY, w: gW, h: gH });
      }
      colIdx++;

      for (const r of lg.otherRows) {
        const x = startX + colIdx * (cardW + GAP_X);
        const y = currentY;
        nodes.push({ id: r.id, row: r, level: lNum, x, y, w: cardW, h: CARD_H });
        colIdx++;
      }
    } else if (lg && lg.group.expanded) {
      const gX = startX;
      const gY = currentY;
      const expandedLevelWidth = rList.length * cardW + (rList.length - 1) * GAP_X;
      const gW = Math.max(cardW, expandedLevelWidth);
      const gH = GROUP_BAR_H;

      lg.group.x = gX;
      lg.group.y = gY;
      lg.group.w = gW;
      lg.group.h = gH;
      groups.push(lg.group);

      const barAndGapY = currentY + GROUP_BAR_H + 8;
      for (let j = 0; j < rList.length; j++) {
        const r = rList[j];
        const x = startX + j * (cardW + GAP_X);
        const y = barAndGapY;
        nodes.push({ id: r.id, row: r, level: lNum, x, y, w: cardW, h: CARD_H });
      }
    } else {
      for (let j = 0; j < rList.length; j++) {
        const r = rList[j];
        const x = startX + j * (cardW + GAP_X);
        const y = currentY;
        nodes.push({ id: r.id, row: r, level: lNum, x, y, w: cardW, h: CARD_H });
      }
    }

    let levelH = CARD_H;
    if (lg && lg.group.expanded) {
      levelH = GROUP_BAR_H + 8 + CARD_H;
    }

    currentY += levelH + GAP_Y;
  }

  const totalHeight = Math.max(0, currentY - GAP_Y);

  // Build edges
  const rowMap = new Map<string, AgentRow>(rows.map((r) => [r.id, r]));
  const nodeCoordsMap = new Map<string, { x: number; y: number; w: number; h: number }>();
  for (const n of nodes) {
    nodeCoordsMap.set(n.id, { x: n.x, y: n.y, w: n.w, h: n.h });
  }
  for (const g of groups) {
    nodeCoordsMap.set(g.id, { x: g.x, y: g.y, w: g.w, h: g.h });
  }

  const getEndpointId = (agentId: string): string => {
    const lvl = lvlMap[agentId] ?? 0;
    const gId = `done:${lvl}`;
    const group = groups.find((g) => g.id === gId);
    if (group && !group.expanded && group.ids.includes(agentId)) {
      return gId;
    }
    return agentId;
  };

  const rawEdgesMap = new Map<string, { from: string; to: string; fromIds: Set<string>; toIds: Set<string> }>();

  for (const r of rows) {
    const toEnd = getEndpointId(r.id);
    for (const dep of r.dependsOn) {
      if (!rowMap.has(dep)) continue;
      const fromEnd = getEndpointId(dep);
      if (fromEnd === toEnd) continue;

      const edgeKey = `${fromEnd}->${toEnd}`;
      let edge = rawEdgesMap.get(edgeKey);
      if (!edge) {
        edge = { from: fromEnd, to: toEnd, fromIds: new Set(), toIds: new Set() };
        rawEdgesMap.set(edgeKey, edge);
      }
      edge.fromIds.add(dep);
      edge.toIds.add(r.id);
    }
  }

  const edges: TreeEdge[] = [];
  for (const [, raw] of rawEdgesMap) {
    const fromBox = nodeCoordsMap.get(raw.from);
    const toBox = nodeCoordsMap.get(raw.to);
    if (!fromBox || !toBox) continue;

    const fromX = fromBox.x + fromBox.w / 2;
    const fromY = fromBox.y + fromBox.h;
    const toX = toBox.x + toBox.w / 2;
    const toY = toBox.y;

    const dy = Math.abs(toY - fromY);
    const controlOffset = Math.max(20, dy * 0.5);
    const path = `M ${fromX} ${fromY} C ${fromX} ${fromY + controlOffset}, ${toX} ${toY - controlOffset}, ${toX} ${toY}`;

    edges.push({
      from: raw.from,
      to: raw.to,
      fromIds: [...raw.fromIds],
      toIds: [...raw.toIds],
      path,
    });
  }

  const maxContentX = Math.max(width, ...nodes.map((n) => n.x + n.w), ...groups.map((g) => g.x + g.w), 0);

  return {
    nodes,
    groups,
    edges,
    width: maxContentX,
    height: totalHeight,
    fits,
  };
}
