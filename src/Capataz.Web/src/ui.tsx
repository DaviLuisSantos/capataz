import { render } from 'preact';
import { useEffect, useId, useLayoutEffect, useRef, useState } from 'preact/hooks';
import type { ComponentChildren } from 'preact';
import { dur } from './fmt';
import type { Tone } from './types';

export const Dot = ({ tone }: { tone: Tone }) => <span class={`dot t-${tone}`} aria-hidden="true" />;

export const Chip = ({ tone, children, title }: { tone?: Tone; children: ComponentChildren; title?: string }) => (
  <span class={`chip${tone ? ` t-${tone}` : ''}`} title={title}>{children}</span>
);

const PATHS = {
  folder: 'M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z',
  plus: 'M12 5v14M5 12h14',
  folderPlus: 'M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2zM12 10.5v6M9 13.5h6',
  move: 'M4 12h13M12 6l6 6-6 6',
  pencil: 'M4 20h4L19 9l-4-4L4 16zM13.5 6.5l4 4',
  close: 'M6 6l12 12M18 6L6 18',
  gear: 'M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6zM19.4 15a1.7 1.7 0 0 0 .3 1.8l.1.1a2 2 0 1 1-2.8 2.8l-.1-.1a1.7 1.7 0 0 0-1.8-.3 1.7 1.7 0 0 0-1 1.5V21a2 2 0 1 1-4 0v-.1a1.7 1.7 0 0 0-1.1-1.5 1.7 1.7 0 0 0-1.8.3l-.1.1a2 2 0 1 1-2.8-2.8l.1-.1a1.7 1.7 0 0 0 .3-1.8 1.7 1.7 0 0 0-1.5-1H3a2 2 0 1 1 0-4h.1a1.7 1.7 0 0 0 1.5-1.1 1.7 1.7 0 0 0-.3-1.8l-.1-.1a2 2 0 1 1 2.8-2.8l.1.1a1.7 1.7 0 0 0 1.8.3H9a1.7 1.7 0 0 0 1-1.5V3a2 2 0 1 1 4 0v.1a1.7 1.7 0 0 0 1 1.5 1.7 1.7 0 0 0 1.8-.3l.1-.1a2 2 0 1 1 2.8 2.8l-.1.1a1.7 1.7 0 0 0-.3 1.8V9a1.7 1.7 0 0 0 1.5 1H21a2 2 0 1 1 0 4h-.1a1.7 1.7 0 0 0-1.5 1z',
  split: 'M4 5h16v14H4zM12 5v14',
  layoutSingle: 'M4 5h16v14H4z',
  layoutSplit: 'M4 5h16v14H4zM12 5v14',
  layoutSpotlight: 'M4 5h16v14H4zM14 5v14M14 12h6',
  layoutGrid: 'M4 5h16v14H4zM12 5v14M4 12h16',
  expand: 'M15 3h6v6M9 21H3v-6M21 3l-7 7M3 21l7-7',
  compress: 'M4 14h6v6M20 10h-6V4M14 10l7-7M10 14l-7 7',
  panelLeft: 'M4 5h16v14H4zM9 5v14',
  star: 'M12 3l2.7 5.5 6.1.9-4.4 4.3 1 6.1L12 17l-5.4 2.8 1-6.1L3.2 9.4l6.1-.9z',
  send: 'M12 19V5M5 12l7-7 7 7',
  chevron: 'M9 6l6 6-6 6',
  chevronDown: 'M6 9l6 6 6-6',
  menu: 'M4 7h16M4 12h16M4 17h16',
  diff: 'M8 3v18M16 3v18M3 8h10M11 16h10',
  chart: 'M4 20h16M7 16v-5M12 16V5M17 16V9',
  board: 'M4 5h4v14H4zM10 5h4v10h-4zM16 5h4v12h-4z',
  search: 'M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14zM20 20l-4-4',
  bell: 'M18 8a6 6 0 0 0-12 0c0 7-3 9-3 9h18s-3-2-3-9M13.7 21a2 2 0 0 1-3.4 0',
  bellOff: 'M13.7 21a2 2 0 0 1-3.4 0M18.6 13A9 9 0 0 1 18 8a6 6 0 0 0-9.3-5M6.3 6.3A6 6 0 0 0 6 8c0 7-3 9-3 9h14M2 2l20 20',
  alert: 'M12 9v4M12 17h.01M10.3 3.8 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.8a2 2 0 0 0-3.4 0z',
  check: 'M20 6L9 17l-5-5',
  gitMerge: 'M18 20a2 2 0 1 0 0-4 2 2 0 0 0 0 4zM6 8a2 2 0 1 0 0-4 2 2 0 0 0 0 4zM6 20a2 2 0 1 0 0-4 2 2 0 0 0 0 4zM6 8v8M6 8a6 6 0 0 0 6 6h4',
  copy: 'M9 9h11v11H9zM5 15H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1h10a1 1 0 0 1 1 1v1',
  clock: 'M12 6v6l4 2M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20z',
  sun: 'M12 3v2M12 19v2M4.9 4.9l1.4 1.4M17.7 17.7l1.4 1.4M3 12h2M19 12h2M4.9 19.1l1.4-1.4M17.7 6.3l1.4-1.4M12 8a4 4 0 1 0 0 8 4 4 0 0 0 0-8z',
  moon: 'M21 12.8A9 9 0 1 1 11.2 3a7 7 0 0 0 9.8 9.8z',
  spark: 'M12 3l1.9 5.1L19 10l-5.1 1.9L12 17l-1.9-5.1L5 10l5.1-1.9z',
  eye: 'M2 12s3.6-6.5 10-6.5S22 12 22 12s-3.6 6.5-10 6.5S2 12 2 12zM12 9.2a2.8 2.8 0 1 0 0 5.6 2.8 2.8 0 0 0 0-5.6z',
  terminal: 'M4 5h16v14H4zM7.5 9.5l3 2.5-3 2.5M12.5 15H16',
  globe: 'M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18zM3 12h18M12 3c2.6 2.6 3.8 5.6 3.8 9s-1.2 6.4-3.8 9c-2.6-2.6-3.8-5.6-3.8-9S9.4 5.6 12 3z',
  wrench: 'M14.7 6.3a1 1 0 0 0 0 1.4l1.6 1.6a1 1 0 0 0 1.4 0l3.8-3.8a6 6 0 0 1-7.9 7.9l-6.9 6.9a2.1 2.1 0 0 1-3-3l6.9-6.9a6 6 0 0 1 7.9-7.9z',
  flask: 'M9 3h6M10 3v6l-5 9a2 2 0 0 0 1.8 3h10.4a2 2 0 0 0 1.8-3l-5-9V3M7.5 15h9',
  box: 'M12 3l8 4.5v9L12 21l-8-4.5v-9zM4 7.5l8 4.5 8-4.5M12 12v9',
  arrowDown: 'M12 5v14M5 12l7 7 7-7',
  external: 'M14 4h6v6M20 4l-9 9M18 14v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h5',
  trash: 'M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13M10 11v5M14 11v5',
  refresh: 'M20 11a8 8 0 0 0-14.3-4L4 9M4 4v5h5M4 13a8 8 0 0 0 14.3 4l1.7-2M20 20v-5h-5',
  pin: 'M9 4h6l-1 6 3 3v2H7v-2l3-3zM12 15v6',
  paperclip: 'M20 11.5l-8.200 8.200a5 5 0 0 1-7.100-7.100l8.500-8.500a3.300 3.300 0 0 1 4.700 4.700l-8.500 8.500a1.700 1.700 0 0 1-2.400-2.400l7.800-7.800',
  note: 'M6 3h8l5 5v13H6zM14 3v5h5M9 13h7M9 17h5',
  messageSquare: 'M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z',
} as const;

export function Icon({ name, size = 16 }: { name: keyof typeof PATHS; size?: number }) {
  return (
    <svg aria-hidden="true" width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor"
      stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><path d={PATHS[name]} /></svg>
  );
}

/** A running clock: re-renders every second while mounted. */
export function Elapsed({ since }: { since: string }) {
  const [, tick] = useState(0);
  useEffect(() => {
    const id = setInterval(() => tick((n) => n + 1), 1000);
    return () => clearInterval(id);
  }, []);
  return <>{dur(Date.now() - Date.parse(since))}</>;
}

/** Renders children into a dedicated container appended to document.body so fixed overlays escape overflow:hidden. */
function BodyPortal({ children }: { children: ComponentChildren }) {
  const hostRef = useRef<HTMLDivElement | null>(null);
  useLayoutEffect(() => {
    const host = document.createElement('div');
    hostRef.current = host;
    document.body.appendChild(host);
    return () => {
      render(null, host);
      host.remove();
      hostRef.current = null;
    };
  }, []);
  useLayoutEffect(() => {
    if (hostRef.current) render(<>{children}</>, hostRef.current);
  });
  return null;
}

export interface MenuOption<T = string> {
  value: T;
  label: string;
  hint?: string;
  disabled?: boolean;
}

export interface MenuPillProps<T = string> {
  value: T;
  options: readonly MenuOption<T>[];
  onChange: (value: T) => void;
  label?: string;
  title?: string;
  placeholder?: string;
  disabled?: boolean;
  className?: string;
}

interface MenuPosition {
  top: number;
  left: number;
  minWidth: number;
  maxWidth: number;
  maxHeight: number;
}

const VIEWPORT_MARGIN = 8;
const MENU_GAP = 4;
const MENU_MAX_HEIGHT = 320;
const MENU_MIN_WIDTH = 160;

function firstEnabled<T>(options: readonly MenuOption<T>[]): number {
  return options.findIndex((o) => !o.disabled);
}

function lastEnabled<T>(options: readonly MenuOption<T>[]): number {
  for (let i = options.length - 1; i >= 0; i--) {
    if (!options[i].disabled) return i;
  }
  return -1;
}

function stepEnabled<T>(options: readonly MenuOption<T>[], from: number, dir: 1 | -1): number {
  const n = options.length;
  if (n === 0) return -1;
  const start = from < 0 || from >= n ? (dir === 1 ? -1 : 0) : from;
  for (let step = 1; step <= n; step++) {
    const next = (start + dir * step + n) % n;
    if (!options[next].disabled) return next;
  }
  return -1;
}

function initialOptionIndex<T>(options: readonly MenuOption<T>[], value: T): number {
  const selected = options.findIndex((o) => o.value === value && !o.disabled);
  return selected >= 0 ? selected : firstEnabled(options);
}

/** Pill trigger with a fixed, viewport-clamped listbox portal and full keyboard navigation. */
export function MenuPill<T = string>({
  value, options, onChange, label, title, placeholder, disabled, className,
}: MenuPillProps<T>) {
  const [open, setOpen] = useState(false);
  const [idx, setIdx] = useState(0);
  const [pos, setPos] = useState<MenuPosition | null>(null);
  const btnRef = useRef<HTMLButtonElement>(null);
  const listRef = useRef<HTMLDivElement>(null);
  const listId = useId();

  const current = options.find((o) => o.value === value);
  const safeIdx = idx >= 0 && idx < options.length && !options[idx].disabled
    ? idx
    : initialOptionIndex(options, value);

  const stateRef = useRef({ safeIdx, options, onChange });
  stateRef.current = { safeIdx, options, onChange };

  const openMenu = () => {
    if (disabled || options.length === 0) return;
    setPos(null);
    setIdx(initialOptionIndex(options, value));
    setOpen(true);
  };

  const closeMenu = (restoreFocus: boolean) => {
    setOpen(false);
    setPos(null);
    if (restoreFocus) btnRef.current?.focus();
  };

  const pick = (v: T) => {
    setOpen(false);
    setPos(null);
    stateRef.current.onChange(v);
    btnRef.current?.focus();
  };

  useEffect(() => {
    if (disabled && open) closeMenu(false);
  }, [disabled, open]);

  useEffect(() => {
    if (!open) return;
    listRef.current?.querySelector<HTMLElement>('.sel')?.scrollIntoView?.({ block: 'nearest' });
  }, [open, safeIdx]);

  useLayoutEffect(() => {
    if (!open) return;
    const updatePosition = () => {
      const btn = btnRef.current;
      const list = listRef.current;
      if (!btn || !list) return;

      const vw = window.innerWidth;
      const vh = window.innerHeight;
      const btnRect = btn.getBoundingClientRect();
      const maxWidth = Math.max(80, vw - VIEWPORT_MARGIN * 2);
      const minWidth = Math.min(Math.max(btnRect.width, MENU_MIN_WIDTH), maxWidth);

      const listRect = list.getBoundingClientRect();
      const borderY = Math.max(0, list.offsetHeight - list.clientHeight);
      const naturalH = Math.max(listRect.height, list.scrollHeight + borderY);
      const width = Math.min(Math.max(listRect.width, minWidth), maxWidth);

      const usableH = Math.max(0, vh - VIEWPORT_MARGIN * 2);
      const spaceBelow = Math.max(0, vh - btnRect.bottom - MENU_GAP - VIEWPORT_MARGIN);
      const spaceAbove = Math.max(0, btnRect.top - MENU_GAP - VIEWPORT_MARGIN);
      const placeBelow = spaceBelow >= naturalH || spaceBelow >= spaceAbove;
      const availH = placeBelow ? spaceBelow : spaceAbove;

      const maxHeight = availH >= 80
        ? Math.min(MENU_MAX_HEIGHT, availH)
        : Math.min(MENU_MAX_HEIGHT, usableH);
      const usedH = Math.min(naturalH, maxHeight);
      const rawTop = placeBelow ? btnRect.bottom + MENU_GAP : btnRect.top - MENU_GAP - usedH;

      const top = Math.max(VIEWPORT_MARGIN, Math.min(rawTop, vh - VIEWPORT_MARGIN - usedH));
      const left = Math.max(VIEWPORT_MARGIN, Math.min(btnRect.left, vw - VIEWPORT_MARGIN - width));
      setPos({ top, left, minWidth, maxWidth, maxHeight });
    };

    updatePosition();
    const onScroll = (e: Event) => {
      if (e.target && listRef.current?.contains(e.target as Node)) return;
      updatePosition();
    };
    window.addEventListener('resize', updatePosition);
    window.addEventListener('scroll', onScroll, true);
    return () => {
      window.removeEventListener('resize', updatePosition);
      window.removeEventListener('scroll', onScroll, true);
    };
  }, [open, options.length]);

  useEffect(() => {
    if (!open) return;
    const onDocPointer = (e: Event) => {
      const target = e.target as Node | null;
      if (!target) return;
      if (btnRef.current?.contains(target) || listRef.current?.contains(target)) return;
      closeMenu(false);
    };
    const onDocKey = (e: KeyboardEvent) => {
      const { safeIdx: cur, options: opts } = stateRef.current;
      if (e.key === 'Escape') {
        e.preventDefault();
        e.stopPropagation();
        closeMenu(true);
      } else if (e.key === 'ArrowDown') {
        e.preventDefault();
        e.stopPropagation();
        const next = stepEnabled(opts, cur, 1);
        if (next >= 0) setIdx(next);
      } else if (e.key === 'ArrowUp') {
        e.preventDefault();
        e.stopPropagation();
        const next = stepEnabled(opts, cur, -1);
        if (next >= 0) setIdx(next);
      } else if (e.key === 'Home') {
        e.preventDefault();
        e.stopPropagation();
        const next = firstEnabled(opts);
        if (next >= 0) setIdx(next);
      } else if (e.key === 'End') {
        e.preventDefault();
        e.stopPropagation();
        const next = lastEnabled(opts);
        if (next >= 0) setIdx(next);
      } else if (e.key === 'Enter' || e.key === ' ') {
        if (e.isComposing) return;
        e.preventDefault();
        e.stopPropagation();
        const opt = cur >= 0 ? opts[cur] : undefined;
        if (opt && !opt.disabled) pick(opt.value);
      } else if (e.key === 'Tab') {
        closeMenu(false);
      }
    };
    document.addEventListener('pointerdown', onDocPointer, true);
    document.addEventListener('mousedown', onDocPointer, true);
    document.addEventListener('keydown', onDocKey, true);
    return () => {
      document.removeEventListener('pointerdown', onDocPointer, true);
      document.removeEventListener('mousedown', onDocPointer, true);
      document.removeEventListener('keydown', onDocKey, true);
    };
  }, [open]);

  const onButtonKey = (e: KeyboardEvent) => {
    if (!open && (e.key === 'ArrowDown' || e.key === 'ArrowUp')) {
      e.preventDefault();
      openMenu();
    }
  };

  return (
    <>
      <button
        type="button"
        ref={btnRef}
        class={`pill select menu-pill${open ? ' open' : ''}${className ? ` ${className}` : ''}`}
        disabled={disabled}
        aria-label={label}
        title={title}
        aria-haspopup="listbox"
        aria-expanded={open}
        aria-controls={open ? listId : undefined}
        aria-activedescendant={open && safeIdx >= 0 ? `${listId}-opt-${safeIdx}` : undefined}
        onClick={() => {
          btnRef.current?.focus();
          if (open) closeMenu(true);
          else openMenu();
        }}
        onKeyDown={onButtonKey}
      >
        <span class="menu-pill-label">{current ? current.label : (placeholder ?? String(value ?? ''))}</span>
        <Icon name="chevronDown" size={12} />
      </button>
      {open && (
        <BodyPortal>
          <div
            ref={listRef}
            id={listId}
            class="menu-pop"
            role="listbox"
            aria-label={label}
            style={{
              position: 'fixed',
              top: `${pos?.top ?? 0}px`,
              left: `${pos?.left ?? 0}px`,
              minWidth: pos ? `${pos.minWidth}px` : undefined,
              maxWidth: pos ? `${pos.maxWidth}px` : undefined,
              maxHeight: pos ? `${pos.maxHeight}px` : undefined,
              overflowY: 'auto',
              zIndex: 60,
              visibility: pos ? 'visible' : 'hidden',
            }}
          >
            {options.map((opt, i) => {
              const selected = opt.value === value;
              const highlighted = i === safeIdx;
              return (
                <div
                  key={String(opt.value)}
                  id={`${listId}-opt-${i}`}
                  role="option"
                  aria-selected={selected}
                  aria-disabled={opt.disabled || undefined}
                  class={`menu-opt${highlighted ? ' sel' : ''}${selected ? ' active' : ''}${opt.disabled ? ' disabled' : ''}`}
                  onMouseEnter={() => { if (!opt.disabled) setIdx(i); }}
                  onMouseDown={(e) => e.preventDefault()}
                  onClick={() => { if (!opt.disabled) pick(opt.value); }}
                >
                  <span class="menu-opt-check" aria-hidden="true">
                    {selected && <Icon name="check" size={13} />}
                  </span>
                  <span class="menu-opt-body">
                    <span class="menu-opt-label">{opt.label}</span>
                    {opt.hint && <span class="menu-opt-hint">{opt.hint}</span>}
                  </span>
                </div>
              );
            })}
          </div>
        </BodyPortal>
      )}
    </>
  );
}

export interface PointerResizeOptions {
  axis: 'x' | 'y';
  initial: number;
  min: number;
  max: number;
  /** When true, dragging in the negative axis direction increases the value (e.g. right drawer or top handle). */
  invert?: boolean;
  onMove: (next: number) => void;
  onEnd?: (next: number) => void;
  /** Called on double-click on the handle instead of starting a drag. */
  onReset?: () => void;
  /** Element that receives the `.resizing` class while dragging. */
  dragTarget?: Element | null;
  /** Raw threshold below which the panel collapses (calls `onCollapse`, or `onMove(0)` if omitted). */
  collapseBelow?: number;
  /** Called when the dragged raw value drops below `collapseBelow`. */
  onCollapse?: () => void;
}

const DBLCLICK_MS = 350;
const DBLCLICK_DIST = 6;
const lastResizeDown = new WeakMap<EventTarget, { time: number; x: number; y: number }>();

/** Starts a pointer-captured drag resize on x or y axis with min/max clamping, optional collapse threshold and double-click reset. */
export function startPointerResize(e: PointerEvent, opts: PointerResizeOptions): void {
  if (e.button !== 0) return;

  const target = e.currentTarget as HTMLElement | null;
  const now = Date.now();
  const prev = target ? lastResizeDown.get(target) : undefined;
  const isDoubleClick = e.detail >= 2 || (
    !!prev
    && now - prev.time <= DBLCLICK_MS
    && Math.hypot(e.clientX - prev.x, e.clientY - prev.y) <= DBLCLICK_DIST
  );
  if (isDoubleClick) {
    if (target) lastResizeDown.delete(target);
    if (opts.onReset) {
      e.preventDefault();
      opts.onReset();
      return;
    }
  }
  if (target) lastResizeDown.set(target, { time: now, x: e.clientX, y: e.clientY });

  e.preventDefault();
  try { target?.setPointerCapture?.(e.pointerId); } catch { /* synthetic or inactive pointer */ }
  opts.dragTarget?.classList.add('resizing');

  const startCoord = opts.axis === 'x' ? e.clientX : e.clientY;
  const sign = opts.invert ? -1 : 1;
  const clamp = (v: number) => Math.min(opts.max, Math.max(opts.min, v));
  let lastValue = clamp(opts.initial);
  let moved = false;
  let finished = false;

  const cleanup = () => {
    if (finished) return false;
    finished = true;
    document.removeEventListener('pointermove', onMove);
    document.removeEventListener('pointerup', onUp);
    document.removeEventListener('pointercancel', onUp);
    opts.dragTarget?.classList.remove('resizing');
    try {
      if (target?.hasPointerCapture?.(e.pointerId)) target.releasePointerCapture?.(e.pointerId);
    } catch { /* ignore */ }
    return true;
  };

  const onMove = (ev: PointerEvent) => {
    const coord = opts.axis === 'x' ? ev.clientX : ev.clientY;
    const delta = (coord - startCoord) * sign;
    if (Math.abs(delta) > DBLCLICK_DIST && target) lastResizeDown.delete(target);
    if (delta !== 0) moved = true;

    const raw = opts.initial + delta;
    if (opts.collapseBelow !== undefined && raw < opts.collapseBelow) {
      if (opts.onCollapse) {
        cleanup();
        opts.onCollapse();
        return;
      }
      lastValue = 0;
      opts.onMove(0);
      return;
    }
    const next = clamp(raw);
    lastValue = next;
    opts.onMove(next);
  };

  const onUp = () => {
    if (!cleanup()) return;
    if (moved) opts.onEnd?.(lastValue);
  };

  document.addEventListener('pointermove', onMove);
  document.addEventListener('pointerup', onUp);
  document.addEventListener('pointercancel', onUp);
}
