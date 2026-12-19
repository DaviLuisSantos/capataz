// O HTML traz o português; aqui fica o inglês. A chave é a do atributo data-t.
const EN = {
  title: 'Capataz, the foreman for your coding agents',
  pular: 'Skip to content', 'nav.equipe': 'Crew', 'nav.instalar': 'Install',
  figura: 'A foreman in a wide-brimmed hat, one eye showing',
  'h1.a': 'You ask.', 'h1.b': 'The crew builds.', 'h1.c': 'Capataz checks.',
  lede: '<i>Capataz</i> is Portuguese for foreman. It runs on your machine, hands out the work to the coding agents you already use, and tests what comes back before giving you a branch.',
  'cta.instalar': 'Install Capataz', 'cta.codigo': 'See the code',
  nota: 'Beta for Windows and Linux. Open source, MIT license.',
  'ped.h': 'Follow one request to delivery', 'ped.p': 'An example, with the same steps you see in the app.',
  'p1.h': 'You write what you want', 'p1.p': 'In plain language, in the app, the browser or the terminal. It decides whether this is a question or a change, and whether it needs a plan.',
  'p1.x': 'capataz run "Paginate the customer list" --test "npm test"',
  'p2.h': 'The work is split', 'p2.p': 'One agent reads the repository and makes the plan: who does what, in which files, and how to tell it is done.',
  'p2.a': 'Paginate the customers route', 'p2.b': 'Page controls on the screen',
  'p3.h': 'Each one works apart', 'p3.p': 'Every agent gets an isolated copy of the repository, a git worktree. Your folder does not change while they work.',
  'p3.a': '2 files changed', 'p3.b': '3 files changed',
  'p4.h': 'Capataz runs the tests', 'p4.p': 'In another copy, a clean one, with a time limit. The agent’s word is not enough. If it fails, the error goes back for repair and the tests run again.',
  'p4.x': 'npm test\n<span class="ruim">failed: the last page is empty</span>\nrepair: Claude, 1 file\nnpm test\n<span class="bom">passed: 48 tests</span>',
  'p5.h': 'You get a branch ready to review', 'p5.p': 'Read the diff and decide: merge it, ask for a fix or discard it.',
  'p5.b': 'Delivered', 'p5.t': 'Your branch was not touched. Merge brings this request into it.',
  'tela.h': 'Everything waiting for you, on one screen', 'tela.alt': 'Capataz with a delivered request: plan, subtasks, tests and the branch ready to merge',
  'l1.t': 'In the browser', 'l1.d': 'Sessions, diff, board and costs.', 'l2.t': 'On Windows', 'l2.d': 'An app with a tray icon.',
  'l3.t': 'In the terminal', 'l3.d': 'The <code>capataz</code> command.', 'l4.t': 'From another agent', 'l4.d': 'Through the MCP server.',
  'reg.h': 'Site rules',
  'r1.h': 'Whoever does the work does not approve it', 'r1.p': 'The agent edits. Capataz runs the tests and decides whether they passed.',
  'r2.h': 'Nobody touches your branch', 'r2.p': 'The result stays on a branch of its own. The merge happens only when you ask, or if you turn on automatic merge.',
  'r3.h': 'No tests, and it says so', 'r3.p': 'A request without a test command ends marked “unverified”, not approved.',
  'r4.h': 'What is yours stays on your machine', 'r4.p': 'Requests, logs and settings are local, and there is no telemetry by default. Code goes only to the providers you enable.',
  'eq.h': 'The crew is the one you already have', 'eq.p': 'Use a single agent or several together. One that works is enough to start.',
  'eq.gem': 'Gemini API', 'eq.dsh': 'dsh CLI', 'eq.oc': 'with OpenRouter models', 'eq.agy': 'agy CLI', 'eq.seu': 'And yours', 'eq.acp': 'any ACP agent or command',
  'ins.h': 'Put Capataz to work', 'ins.p': 'You need git and one provider: Claude Code or Codex, logged in, or a Gemini or OpenRouter key.',
  'ins.q': 'Rather download the package? It is on the <a href="https://github.com/DaviLuisSantos/capataz/releases">releases page</a>.', 'ins.sis': 'System',
  c1: 'Install', c2: 'Check the providers and git', c3: 'Make your first request, inside your repository', 'c3.x': 'capataz run "add a --version flag"',
  copiar: 'Copy', copiado: 'Copied', selecione: 'Press Ctrl+C',
  'duv.h': 'Before you hire',
  'd1.q': 'What does it cost?', 'd1.a': 'Capataz is free. You pay only for the agents you already use: the subscription or the key of each one. The app shows the month’s spending and takes a limit in dollars.',
  'd2.q': 'Does my code go to a Capataz server?', 'd2.a': 'There is no Capataz server. Requests and code excerpts go straight to the providers you enable. Beyond that, it only asks GitHub whether there is a new version, and you can turn that off.',
  'd3.q': 'What if the agents cannot do it?', 'd3.a': 'The request ends as failed, with the last test error, for you to continue or discard. Your own branch is intact.',
  'd4.q': 'Windows warned about an unknown publisher. Is that expected?', 'd4.a': 'Yes, for now. The beta versions are not signed yet. The one-line installer checks the SHA-256 of the package before installing it.',
  'd5.q': 'Does it work on macOS?', 'd5.a': 'There is no macOS package yet. Today it is Windows and Linux, x64 only, and the desktop app is Windows only.',
  pe: 'Capataz, open source under the MIT license.', 'pe.doc': 'Documentation', 'pe.priv': 'Privacy', 'pe.prob': 'Report a problem',
};
const $ = (s) => [...document.querySelectorAll(s)];
const PT = { title: document.title, copiado: 'Copiado', selecione: 'Tecle Ctrl+C' };
$('[data-t]').forEach((e) => { PT[e.dataset.t] = e.innerHTML; });
$('[data-t-label]').forEach((e) => { PT[e.dataset.tLabel] = e.getAttribute('aria-label'); });
$('[data-t-alt]').forEach((e) => { PT[e.dataset.tAlt] = e.alt; });

// O fio desce com a rolagem, da aba do chapéu até a entrega.
const fio = document.querySelector('.fio'), corda = document.querySelector('.corda'), peso = document.querySelector('.peso');
const fim = document.querySelector('.entrega'), figura = document.querySelector('.figura'), prumada = document.querySelector('.prumada');
function medir() {
  const topo = prumada.getBoundingClientRect().top;
  const f = figura.getBoundingClientRect();
  const inicio = f.top - topo + f.height * 0.372;
  fio.style.top = `${inicio}px`;
  const menor = f.height * 0.26;
  const maior = fim.getBoundingClientRect().top - topo - inicio;
  const alvo = innerHeight * 0.6 - topo - inicio - peso.clientHeight;
  corda.style.setProperty('--tam', `${Math.max(menor, Math.min(alvo, maior))}px`);
}
corda.classList.add('balanca');
addEventListener('scroll', () => {
  if (scrollY > 40) corda.classList.remove('balanca');
  requestAnimationFrame(medir);
}, { passive: true });
addEventListener('resize', medir);
document.fonts.ready.then(medir);

let textos = PT;
const idioma = document.querySelector('.idioma');
function falar(lang) {
  const en = lang === 'en';
  textos = en ? EN : PT;
  document.documentElement.lang = en ? 'en' : 'pt-BR';
  document.title = textos.title;
  $('[data-t]').forEach((e) => { e.innerHTML = textos[e.dataset.t]; });
  $('[data-t-label]').forEach((e) => e.setAttribute('aria-label', textos[e.dataset.tLabel]));
  $('[data-t-alt]').forEach((e) => { e.alt = textos[e.dataset.tAlt]; });
  document.querySelector('.tela img').src = `img/sessao-${en ? 'en' : 'pt'}.png`;
  idioma.textContent = en ? 'Português' : 'English';
  idioma.lang = en ? 'pt-BR' : 'en';
  idioma.setAttribute('aria-label', en ? 'Português: ler esta página em português' : 'English: read this page in English');
  medir();
}
idioma.addEventListener('click', () => {
  const lang = textos === EN ? 'pt' : 'en';
  history.replaceState(null, '', `?lang=${lang}${location.hash}`);
  falar(lang);
});

const abas = $('[role=tab]');
function escolher(aba) {
  abas.forEach((a) => { a.setAttribute('aria-selected', a === aba); a.tabIndex = a === aba ? 0 : -1; });
  document.getElementById('cmd').textContent = aba.dataset.cmd;
  document.getElementById('comandos').setAttribute('aria-labelledby', aba.id);
}
abas.forEach((a, i) => {
  a.addEventListener('click', () => escolher(a));
  a.addEventListener('keydown', (e) => {
    if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
    const outra = abas[(i + 1) % abas.length];
    escolher(outra);
    outra.focus();
  });
});
if (/Linux/.test(navigator.userAgent) && !/Android/.test(navigator.userAgent)) escolher(abas[1]);

$('.copiar').forEach((b) => b.addEventListener('click', async () => {
  const codigo = b.parentElement.querySelector('code');
  try {
    await navigator.clipboard.writeText(codigo.textContent);
    b.textContent = textos.copiado;
  } catch {
    getSelection().selectAllChildren(codigo);
    b.textContent = textos.selecione;
  }
  setTimeout(() => { b.textContent = textos.copiar; }, 2000);
}));

const escolhido = new URLSearchParams(location.search).get('lang') ?? navigator.language;
falar(escolhido.startsWith('pt') ? 'pt' : 'en');
