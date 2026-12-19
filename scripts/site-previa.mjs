// Gera site/img/previa.png e site/img/previa-en.png (1200x630), a imagem que aparece quando alguém compartilha o link.
// Fotografa a abertura da página no Edge, com a frase e a linha de apoio abaixo no lugar dos textos dela.
//
// Uso (playwright-core não fica em nenhum package.json do repositório):
//   mkdir <pasta-temporaria> && cd <pasta-temporaria> && npm i playwright-core
//   node <repo>/scripts/site-previa.mjs <raiz-do-repo>
// Rode a partir da pasta temporária (o módulo é procurado em ./node_modules). Mudou a frase? Ajuste também o
// og:image:alt em site/index.html e em scripts/site-en.mjs. O social preview do GitHub usa a previa-en.png e só
// troca à mão, em Settings > General > Social preview.
import { createRequire } from 'node:module';
import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { extname, join, resolve, sep } from 'node:path';

const repo = process.argv[2];
if (!repo) { console.error('Uso: node site-previa.mjs <raiz-do-repo>'); process.exit(2); }
const { chromium } = createRequire(join(process.cwd(), 'x.js'))('playwright-core');
const site = resolve(repo, 'site');

const PREVIAS = [
  { arquivo: 'previa.png', frase: 'O capataz dos<br>seus agentes<br>de código.', apoio: 'Diga o que quer pronto. Ele distribui o serviço, testa o que volta e entrega uma branch.' },
  { arquivo: 'previa-en.png', frase: 'The foreman<br>for your<br>coding agents.', apoio: 'Say what you want done. It hands out the work, tests it and delivers a branch.' },
];
const CSS = `:root { --fig: 640px !important; } .topo nav, .topo::after, .acoes, .nota { display: none !important; }
.topo { padding: 44px 60px !important; } .marca { font-size: 38px !important; display: flex; align-items: center; gap: 14px; }
.abertura { min-height: 630px !important; height: 630px; } .fala { width: 660px !important; padding: 74px 0 0 60px !important; }
.fala h1 { font-size: 86px !important; } .fala p { font-size: 27px !important; line-height: 1.42 !important; max-width: 21em !important; margin-top: 26px !important; color: #c9cfd4 !important; }`;
const TIPOS = { '.html': 'text/html', '.css': 'text/css', '.js': 'text/javascript', '.svg': 'image/svg+xml', '.png': 'image/png', '.woff2': 'font/woff2' };

const servidor = createServer(async (req, res) => {
  const caminho = decodeURIComponent(new URL(req.url, 'http://x').pathname);
  // A prévia em inglês usa a mesma página: só a frase e a linha de apoio aparecem, e elas são trocadas abaixo.
  const alvo = resolve(site, '.' + (caminho.endsWith('/') ? '/index.html' : caminho));
  try {
    if (!alvo.startsWith(site + sep)) throw new Error('fora de site/');
    const corpo = await readFile(alvo);
    res.writeHead(200, { 'content-type': TIPOS[extname(alvo)] ?? 'application/octet-stream' }).end(corpo);
  } catch { res.writeHead(404).end(); }
});
await new Promise((ok) => servidor.listen(0, '127.0.0.1', ok));

const navegador = await chromium.launch({ channel: 'msedge', args: ['--enable-gpu', '--ignore-gpu-blocklist'] });
try {
  for (const { arquivo, frase, apoio } of PREVIAS) {
    const pagina = await navegador.newPage({ viewport: { width: 1200, height: 630 } });
    await pagina.goto(`http://127.0.0.1:${servidor.address().port}/?lang=pt`);
    await pagina.addStyleTag({ content: CSS });
    await pagina.evaluate(([frase, apoio]) => {
      document.querySelector('.fala h1').innerHTML = frase;
      document.querySelector('.fala > p').textContent = apoio;
      document.querySelector('.marca').insertAdjacentHTML('afterbegin', '<img src="img/icone.svg" width="52" height="52">');
      dispatchEvent(new Event('resize'));
    }, [frase, apoio]);
    await pagina.waitForTimeout(3600); // a figura da abertura termina de se montar
    await pagina.screenshot({ path: join(site, 'img', arquivo) });
    await pagina.close();
    console.log(`site/img/${arquivo} gerado.`);
  }
} finally { await navegador.close(); servidor.close(); }
