// Gera src/Capataz.Desktop/capataz.ico a partir dos SVGs de docs/brand.
//   16, 20, 24, 32, 40 px: capataz-icone-pequeno.svg; 48, 64, 128, 256 px: capataz-icone.svg.
//   Menos de 256 px: BMP/DIB de 32 bits (altura dobrada, linhas de baixo para cima, BGRA, mascara AND zerada).
//   256 px: PNG. O Inno Setup e codigo antigo do shell nao aceitam PNG nas entradas pequenas.
//
// Uso (resvg-js nao fica em nenhum package.json do repositorio):
//   mkdir <pasta-temporaria> && cd <pasta-temporaria> && npm i @resvg/resvg-js
//   node <repo>/scripts/make-brand-ico.mjs <raiz-do-repo> <saida.ico>
// Rode a partir da pasta temporaria (o modulo e procurado em ./node_modules e em NODE_PATH).
// Exemplo: node D:\Projetos\capataz\scripts\make-brand-ico.mjs D:\Projetos\capataz D:\Projetos\capataz\src\Capataz.Desktop\capataz.ico
import { createRequire } from 'node:module';
import { readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';

const [repoArg, outArg] = process.argv.slice(2);
if (!repoArg || !outArg) {
  console.error('Uso: node make-brand-ico.mjs <raiz-do-repo> <saida.ico>');
  process.exit(2);
}

let Resvg;
for (const base of [join(process.cwd(), 'noop.js'), import.meta.url]) {
  try { ({ Resvg } = createRequire(base)('@resvg/resvg-js')); break; } catch { /* tenta o proximo */ }
}
if (!Resvg) {
  console.error('Modulo @resvg/resvg-js nao encontrado. Rode "npm i @resvg/resvg-js" numa pasta temporaria e execute o script a partir dela (ou defina NODE_PATH).');
  process.exit(1);
}

const brand = join(resolve(repoArg), 'docs', 'brand');
const full = readFileSync(join(brand, 'capataz-icone.svg'));
const small = readFileSync(join(brand, 'capataz-icone-pequeno.svg'));
const sizes = [[16, small], [20, small], [24, small], [32, small], [40, small], [48, full], [64, full], [128, full], [256, full]];

function render(svg, size) {
  const img = new Resvg(svg, { fitTo: { mode: 'width', value: size } }).render();
  if (img.width !== size || img.height !== size) throw new Error(`SVG renderizou ${img.width}x${img.height}, esperado ${size}`);
  return img;
}

// resvg devolve RGBA pre-multiplicado; o DIB leva alfa reto (BGRA, de baixo para cima).
function toDib(img, size) {
  const px = img.pixels;
  const header = Buffer.alloc(40);
  header.writeUInt32LE(40, 0);
  header.writeInt32LE(size, 4);
  header.writeInt32LE(size * 2, 8);
  header.writeUInt16LE(1, 12);
  header.writeUInt16LE(32, 14);
  header.writeUInt32LE(0, 16); // BI_RGB
  const xor = Buffer.alloc(size * size * 4);
  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      const s = (y * size + x) * 4;
      const d = ((size - 1 - y) * size + x) * 4;
      const a = px[s + 3];
      const un = (v) => (a === 0 ? 0 : Math.min(255, Math.round((v * 255) / a)));
      xor[d] = un(px[s + 2]);
      xor[d + 1] = un(px[s + 1]);
      xor[d + 2] = un(px[s]);
      xor[d + 3] = a;
    }
  }
  const maskRow = Math.ceil(size / 32) * 4;
  return Buffer.concat([header, xor, Buffer.alloc(maskRow * size)]);
}

const images = sizes.map(([size, svg]) => {
  const img = render(svg, size);
  return { size, data: size >= 256 ? Buffer.from(img.asPng()) : toDib(img, size) };
});

const dir = Buffer.alloc(6 + 16 * images.length);
dir.writeUInt16LE(0, 0);
dir.writeUInt16LE(1, 2);
dir.writeUInt16LE(images.length, 4);
let offset = dir.length;
images.forEach((im, i) => {
  const e = 6 + 16 * i;
  dir[e] = im.size >= 256 ? 0 : im.size;
  dir[e + 1] = im.size >= 256 ? 0 : im.size;
  dir.writeUInt16LE(1, e + 4);
  dir.writeUInt16LE(32, e + 6);
  dir.writeUInt32LE(im.data.length, e + 8);
  dir.writeUInt32LE(offset, e + 12);
  offset += im.data.length;
});
writeFileSync(resolve(outArg), Buffer.concat([dir, ...images.map((i) => i.data)]));
console.log(`${resolve(outArg)}: ${images.length} imagens, ${offset} bytes`);
