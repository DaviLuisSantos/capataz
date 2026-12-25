// Where each agent goes in the orbit: the lead on top, the others around the hub at equal angles, the explorers in an arc
// above the lead. Pure geometry, in pixels.
import type { AgentRole, AgentRow } from '../agents';
import { tooMany } from './state';

export interface OrbitLabel {
  /** The left and the top of the box. */
  x: number;
  y: number;
  w: number;
  align: 'left' | 'center';
}

export interface OrbitNode {
  /** The centre and the diameter of the mark. */
  x: number;
  y: number;
  d: number;
  label: OrbitLabel;
}

export interface OrbitLayout {
  nodes: Record<string, OrbitNode>;
  hub: { x: number; y: number; r: number };
  width: number;
  height: number;
  /** False when there are too many agents, or some label would cover another label or a mark. */
  fits: boolean;
}

/** The height of one line of a label. */
const LINE_H = 15;

/** The big orbit says the model and the action too, save for the explorers. */
export const labelHeight = (role: AgentRole, big: boolean): number => (big && role !== 'scout' ? 3 : 2) * LINE_H;

const SMALL = {
  d: 42, grown: 50, scout: 26, scoutGrown: 30, hub: 50,
  labelW: 112, scoutW: 112, scoutStep: 120, scoutGap: 44, lift: 18, rx: 170, ry: 150, ryMax: 420,
};
const BIG: typeof SMALL = {
  d: 52, grown: 68, scout: 34, scoutGrown: 38, hub: 70,
  labelW: 170, scoutW: 150, scoutStep: 160, scoutGap: 52, lift: 24, rx: 250, ry: 190, ryMax: 480,
};

const PAD = 4;
/** Under these a label says nothing. */
const LABEL_MIN = 64;
const SCOUT_MIN = 56;

interface Circle { x: number; y: number; r: number }
interface Box { x: number; y: number; w: number; h: number }
/** An agent placed with the hub at the origin; `r` is its radius at its biggest, so it does not move as it grows. */
interface Place { row: AgentRow; x: number; y: number; r: number; label: OrbitLabel; h: number }

const boxesMeet = (a: Box, b: Box) => a.x < b.x + b.w + 2 && b.x < a.x + a.w + 2 && a.y < b.y + b.h + 2 && b.y < a.y + a.h + 2;

const circlesMeet = (a: Circle, b: Circle) => Math.hypot(a.x - b.x, a.y - b.y) < a.r + b.r + 4;

const covers = (b: Box, c: Circle) =>
  Math.hypot(c.x - Math.max(b.x, Math.min(c.x, b.x + b.w)), c.y - Math.max(b.y, Math.min(c.y, b.y + b.h))) < c.r + 2;

/** Every agent inside the width, and nothing over anything else. `places` are around a hub at the origin. */
function clear(places: Place[], hubR: number, width: number): boolean {
  const half = width / 2;
  const boxes = places.map((p) => ({ x: p.label.x, y: p.label.y, w: p.label.w, h: p.h }));
  const circles: Circle[] = places.map((p) => ({ x: p.x, y: p.y, r: p.r }));
  const hub = { x: 0, y: 0, r: hubR };
  for (let i = 0; i < places.length; i++) {
    const a = boxes[i];
    const c = circles[i];
    if (a.x < -half || a.x + a.w > half || c.x - c.r < -half || c.x + c.r > half) return false;
    if (covers(a, hub) || circlesMeet(c, hub)) return false;
    for (let j = 0; j < places.length; j++) {
      if (i === j) continue;
      if (covers(a, circles[j])) return false;
      if (j > i && (boxesMeet(a, boxes[j]) || circlesMeet(c, circles[j]))) return false;
    }
  }
  return true;
}

export function orbitLayout(rows: AgentRow[], width: number, big: boolean): OrbitLayout {
  const s = big ? BIG : SMALL;
  const lead = rows.find((r) => r.role === 'lead');
  const scouts = rows.filter((r) => r.role === 'scout');
  const others = rows.filter((r) => r.role !== 'lead' && r.role !== 'scout');
  const ring = lead ? [lead, ...others] : others;
  const angles = ring.map((_, i) => -Math.PI / 2 + (2 * Math.PI * i) / ring.length);
  // The widest agent of the ring sets how far the ellipse may go to the sides.
  const spread = Math.max(0.5, ...angles.map((a) => Math.abs(Math.cos(a))));
  const scoutW = Math.min(s.scoutW, Math.floor(width / Math.max(1, scouts.length)) - 4);

  const place = (labelW: number, ry: number): Place[] => {
    const rx = Math.max(0, Math.min(s.rx, (width / 2 - labelW / 2 - PAD) / spread));
    const places = ring.map((row, i): Place => {
      const x = rx * Math.cos(angles[i]);
      const y = ry * Math.sin(angles[i]);
      const r = s.grown / 2;
      const h = labelHeight(row.role, big);
      // The lead has the explorers above and its link to the hub below, so its name goes beside it.
      const label: OrbitLabel = row.role === 'lead'
        ? { x: x + r + 8, y: y - h / 2, w: Math.min(labelW, width / 2 - x - r - 8), align: 'left' }
        : { x: x - labelW / 2, y: y + r + 4, w: labelW, align: 'center' };
      return { row, x, y, r, label, h };
    });

    const step = scouts.length > 1 ? Math.min(s.scoutStep, (width - scoutW) / (scouts.length - 1)) : 0;
    const middle = (scouts.length - 1) / 2;
    const r = s.scoutGrown / 2;
    const base = -ry - s.grown / 2 - s.scoutGap - r;
    scouts.forEach((row, i) => {
      const x = (i - middle) * step;
      const off = middle ? (i - middle) / middle : 0;
      const y = base - s.lift * (1 - off * off);
      const h = labelHeight(row.role, big);
      places.push({ row, x, y, r, label: { x: x - scoutW / 2, y: y - r - 3 - h, w: scoutW, align: 'center' }, h });
    });
    return places;
  };

  const widest = Math.min(s.labelW, Math.max(LABEL_MIN, Math.round(width * 0.3)));
  // A narrow orbit starts round, not as tall as a wide one.
  const lowest = Math.min(s.ry, Math.round(width / 2.5));
  // The ellipse grows in height first; only then do the labels narrow.
  let places: Place[] | null = null;
  const enough = !tooMany(rows) && (scouts.length === 0 || scoutW >= SCOUT_MIN);
  for (let labelW = widest; enough && !places; labelW = Math.max(LABEL_MIN, labelW - 8)) {
    for (let ry = lowest; ry <= s.ryMax && !places; ry += 6) {
      const tried = place(labelW, ry);
      if (clear(tried, s.hub, width)) places = tried;
    }
    if (labelW === LABEL_MIN) break;
  }
  const fits = !!places;
  // With no way out it is drawn anyway, at its first size.
  places ??= place(widest, s.ry);

  const top = Math.min(-s.hub, ...places.map((p) => Math.min(p.y - p.r, p.label.y)));
  const bottom = Math.max(s.hub, ...places.map((p) => Math.max(p.y + p.r, p.label.y + p.h)));
  const cx = width / 2;
  const cy = PAD - top;
  const nodes: Record<string, OrbitNode> = {};
  for (const p of places) {
    const grown = p.row.active || p.row.state === 'verifying';
    nodes[p.row.id] = {
      x: cx + p.x,
      y: cy + p.y,
      d: p.row.role === 'scout' ? (grown ? s.scoutGrown : s.scout) : grown ? s.grown : s.d,
      label: { ...p.label, x: cx + p.label.x, y: cy + p.label.y },
    };
  }
  return { nodes, hub: { x: cx, y: cy, r: s.hub }, width, height: cy + bottom + PAD, fits };
}
