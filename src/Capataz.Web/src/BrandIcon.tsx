import { BRAND_SMALL as G } from './brand';

let next = 0;

/** The small Capataz icon, drawn in the colors the theme sets on the root (--icon-ground, --icon-figure). */
export function BrandIcon({ size = 28, class: cls }: { size?: number; class?: string }) {
  const id = `brand-clip-${++next}`;
  return (
    <svg class={cls} aria-hidden="true" width={size} height={size} viewBox={`0 0 ${G.view} ${G.view}`}>
      <defs><clipPath id={id}><rect x={G.x} y={G.y} width={G.size} height={G.size} rx={G.rx} /></clipPath></defs>
      <rect x={G.x} y={G.y} width={G.size} height={G.size} rx={G.rx} fill="var(--icon-ground)" />
      <path clip-path={`url(#${id})`} fill="var(--icon-figure)" fill-rule="evenodd" d={G.d} />
    </svg>
  );
}
