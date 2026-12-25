// Where each agent of the graph goes: one column per level of who waits for whom, from left to right.
import { graphItems, type AgentRow } from '../agents';
import { levels } from '../panel/teamGraph';
import { tooMany } from './state';

/** The distance between two columns. */
const STEP_MIN = 112;
const STEP_MAX = 190;
/** The distance between two agents of a column, closer from four on. */
const ROW = 124;
const ROW_TIGHT = 100;
/** The height kept from the start, so the text below does not move at each new part. */
const MIN_ROWS = 3;
const MAX_IN_COLUMN = 5;
/** The circle sits above the middle of its row, to leave room for the words under it. */
const LIFT = 20;
const PAD = 6;
const LABEL_MAX = 136;
const LABEL_GAP = 8;

const DIAMETER: Partial<Record<AgentRow['role'], number>> = { lead: 60, scout: 36 };

export interface FlowLayout {
  /** `x` and `y` are the centre of the circle, `d` its diameter. */
  nodes: Record<string, { x: number; y: number; d: number }>;
  width: number;
  height: number;
  labelW: number;
  /** False when the graph asks for more room than there is; drawn anyway, it scrolls sideways. */
  fits: boolean;
}

export function flowLayout(rows: AgentRow[], width: number): FlowLayout {
  const level = levels(graphItems(rows));
  // A plan that waits for itself can leave a level empty, so only the used ones make a column.
  const columns = [...new Set(rows.map((r) => level[r.id]))]
    .sort((a, b) => a - b)
    .map((l) => rows.filter((r) => level[r.id] === l));
  const fits = columns.length * STEP_MIN <= width && columns.every((c) => c.length <= MAX_IN_COLUMN) && !tooMany(rows);

  const step = Math.min(STEP_MAX, Math.max(STEP_MIN, Math.floor(width / Math.max(1, columns.length))));
  const used = step * columns.length;
  const total = Math.max(width, used);
  const left = (total - used) / 2;

  const rowStep = (n: number) => (n > MIN_ROWS ? ROW_TIGHT : ROW);
  const body = Math.max(fits ? MIN_ROWS * ROW : 0, ...columns.map((c) => c.length * rowStep(c.length)));

  const nodes: FlowLayout['nodes'] = {};
  columns.forEach((column, i) => {
    column.forEach((r, j) => {
      nodes[r.id] = {
        x: left + i * step + step / 2,
        y: body / 2 + (j - (column.length - 1) / 2) * rowStep(column.length) - LIFT,
        d: DIAMETER[r.role] ?? 54,
      };
    });
  });
  return { nodes, width: total, height: body ? body + PAD : 0, labelW: Math.min(LABEL_MAX, step - LABEL_GAP), fits };
}
