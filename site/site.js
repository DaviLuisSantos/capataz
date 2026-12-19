// O HTML traz o português; aqui fica o inglês. A chave é a do atributo data-t.
const EN = {
  title: 'Capataz, the foreman for your coding agents',
  pular: 'Skip to content', 'nav.instalar': 'Install',
  figura: 'A foreman in a wide-brimmed hat, one eye showing',
  'h1.a': 'You ask.', 'h1.b': 'The crew builds.', 'h1.c': 'Capataz checks.',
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
  "nav.usar": "How to use it",
  "nav.numeros": "Numbers",
  "lede": "<i>Capataz</i> is Portuguese for foreman. It hands out the work to the coding agents you already use and tests what comes back before giving you a branch. Use the app, the terminal, or ask your Claude Code to call it.",
  "us.h": "Three ways to call Capataz",
  "us.p": "Behind all three is the same server, on your machine. A request you open in the terminal shows up in the app, and so does one your agent opens.",
  "app.h": "In the desktop app",
  "app.p": "To follow several requests, read the diff and decide on the merge. On Linux, the same screen opens in the browser.",
  "app.1": "Opens from anywhere with <kbd>Ctrl</kbd> <kbd>Alt</kbd> <kbd>K</kbd>",
  "app.2": "Stays in the tray and tells you when it needs you",
  "app.3": "Shows progress on the taskbar",
  "app.4": "Opens a project when you drop its folder",
  "app.sessao": "Session",
  "app.quadro": "Board",
  "app.diff": "Diff",
  "cli.h": "In the terminal",
  "cli.p": "One command makes the request and shows every step up to delivery. With no arguments, <code>capataz</code> opens a conversation in the current repository, with <code>/diff</code>, <code>/merge</code> and <code>/pergunta</code> (question).",
  "cli.q": "It works for scripts too: there is an HTTP API, and notices by webhook, Discord and Slack.",
  "cli.x": "<b>capataz run \"Configurable greeting, with tests\" --test \"dotnet test\"</b>\nJob 01a28ddc created.\nlead: planning (attempt 1)\nplan created: 2 subtask(s)\n  s1 [dsh] Create the Greeter class\n  s2 [dsh] Write the Greeter tests\n[s1] done: approved\n[s2] done: approved\nintegrating 2 branch(es) into capataz/job-c05d665c/integration\nverifying integration: dotnet test\n<span class=\"bom\">integration tests passed</span>\n\n<b>capataz diff 01a28ddc</b>\n+public sealed class Greeter(string greeting = \"Hello\")",
  "ag.h": "Through the agent you already use",
  "ag.p": "Register Capataz once and ask in plain language. Claude Code, Codex, Antigravity or any MCP client opens the requests, waits, reads the diff and hands the decision back to you.",
  "cv.ex": "(example)",
  "cv.1": "Use Capataz to paginate the customer list and switch the report dates to ISO, in parallel. Test with npm test.",
  "cv.2": "paginate the list",
  "cv.3": "ISO dates",
  "cv.4": "both, tests passed",
  "cv.5": "4 files and 2 files",
  "cv.6": "Both came back with the tests passing, each on its own branch. I read the diffs and they match what you asked. Should I merge?",
  "cv.7": "Go ahead.",
  "cv.8": "2 branches",
  "app.telas": "App screens",
  "ag.qual": "Agent",
  "nu.h": "Half the cost of Claude Code alone. Twice the time.",
  "nu.p": "That is the result of four real tasks, in two .NET projects, in November 2026. Both got the same text and started from the same commit. In Capataz, Claude planned and DeepSeek did the work.",
  "nu.so": "Claude Code alone",
  "nu.c1": "Task",
  "nu.c2": "Cost",
  "nu.c3": "Time",
  "nu.c4": "Blind review",
  "n1": "Three issues in one request",
  "n1.c1": "US$ 1.54",
  "n1.c2": "US$ 2.56",
  "n1.t1": "33 min 11 s",
  "n1.t2": "12 min 49 s",
  "n1.r": "Preferred Claude Code. Neither was ready to merge.",
  "n2": "Routes over GET and POST",
  "n2.c1": "US$ 0.48",
  "n2.c2": "US$ 1.17",
  "n2.t1": "7 min 01 s",
  "n2.t2": "2 min 49 s",
  "n2.r": "Preferred Capataz",
  "n3": "Connection timeout",
  "n3.c1": "US$ 0.53",
  "n3.c2": "US$ 1.10",
  "n3.t1": "5 min 00 s",
  "n3.t2": "2 min 52 s",
  "n3.r": "Preferred Capataz",
  "n4": "Large interface change",
  "n4.c1": "US$ 1.27",
  "n4.c2": "US$ 3.53",
  "n4.t1": "14 min 21 s",
  "n4.t2": "9 min 40 s",
  "n4.r": "Preferred Capataz",
  "nu.tot": "Total",
  "nu.t1": "US$ 3.82 against US$ 8.36",
  "nu.t2": "60 min against 28 min",
  "nu.t3": "3 of 4 for Capataz",
  "li.h": "Where it still loses",
  "li.1": "In the three-issue request the tests passed, but the reviewer found sensitive data logged in plain text. Green tests do not replace your review.",
  "li.2": "In December, with free workers only, two large requests did not reach delivery.",
  "li.3": "It was one run per task, with an AI reviewer. Take it as a sign, not a benchmark. Cost is the equivalent at API prices. The interface change leaves out an optional final review of US$ 1.12, which found nothing to fix.",
  "li.f": "The full reports are in the repository, in Portuguese: <a href=\"https://github.com/DaviLuisSantos/capataz/blob/main/docs/M5-dsh/relatorio.md\">November</a> and <a href=\"https://github.com/DaviLuisSantos/capataz/blob/main/docs/B2-medicao/relatorio.md\">December</a>.",
  "re.h": "When the job gets tough",
  "re.1": "Race the agents",
  "re.1d": "Up to three solve the same request, and the best result that passed the tests stays.",
  "re.2": "Demand proof of the bug",
  "re.2d": "A fix only counts with a test that fails before it and passes after.",
  "re.3": "Correct it midway",
  "re.3d": "Send a note to the agent at work, without cancelling the request.",
  "re.4": "Get a second opinion",
  "re.4d": "Another model reviews the diff after the tests pass.",
  "re.5": "Wait for spare quota",
  "re.5d": "The request waits until a subscription has quota that would go to waste.",
  "re.6": "Hold the spending",
  "re.6d": "A monthly cap in dollars and limits on Claude calls.",
  "nu.tab": "Comparison by task",
  "ce.h": "You talk to one. It calls the crew.",
  "ce.p": "Pick a request and follow who gets to work. These are examples, and you can pause and go back.",
  "ce.voce": "You",
  "ce.ex": "Example requests",
  "im.h": "Something broke? Work goes on.",
  "im.1": "Out of quota",
  "im.1p": "An agent out of quota or credit leaves the roster, and another one takes over the subtask.",
  "im.2": "The test failed",
  "im.2p": "The error climbs one step at a time, and the test runs again after each repair.",
  "im.2a": "Whoever did it tries again",
  "im.2b": "Claude takes over the repair",
  "im.2c": "It comes back to you, with the error",
  "im.3": "Everyone edits at once",
  "im.3p": "Each agent has its own copy and its own branch. Capataz joins them on an integration branch, and yours goes straight on until you merge.",
  "im.sua": "your branch",
  "im.int": "integration",
  "im.svg": "Three agent branches leave yours, join on the integration branch and only come back on merge",
  "nav.ver": "See it work",
  pe: 'Capataz, open source under the MIT license.', 'pe.doc': 'Documentation', 'pe.priv': 'Privacy', 'pe.prob': 'Report a problem',
};
const $ = (s) => [...document.querySelectorAll(s)];
const PT = { title: document.title, copiado: 'Copiado', selecione: 'Tecle Ctrl+C' };
$('[data-t]').forEach((e) => { PT[e.dataset.t] = e.innerHTML; });
$('[data-t-label]').forEach((e) => { PT[e.dataset.tLabel] = e.getAttribute('aria-label'); });
const ALT = {
  pt: { sessao: 'Um pedido entregue, com plano, testes e a branch pronta para merge', quadro: 'Quadro com os pedidos que esperam você e os prontos para merge', diff: 'O diff de um pedido em tela cheia, com os arquivos alterados' },
  en: { sessao: 'A delivered request, with plan, tests and the branch ready to merge', quadro: 'Board with the requests waiting for you and the ones ready to merge', diff: 'The diff of a request in full screen, with the changed files' },
};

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
  mostrar(document.querySelector('.janela [aria-selected=true]'));
  idioma.textContent = en ? 'Português' : 'English';
  idioma.lang = en ? 'pt-BR' : 'en';
  idioma.setAttribute('aria-label', en ? 'Português: ler esta página em português' : 'English: read this page in English');
  medir();
  document.dispatchEvent(new Event('idioma'));
}
idioma.addEventListener('click', () => {
  const lang = textos === EN ? 'pt' : 'en';
  history.replaceState(null, '', `?lang=${lang}${location.hash}`);
  falar(lang);
});

function mostrar(aba) {
  const l = textos === EN ? 'en' : 'pt', img = document.querySelector('.janela img');
  img.src = `img/${aba.dataset.img}-${l}.png`;
  img.alt = ALT[l][aba.dataset.img];
}
// Cada grupo de abas troca uma coisa: o comando do painel ou a tela do app.
function escolher(aba) {
  aba.parentElement.querySelectorAll('[role=tab]').forEach((a) => { a.setAttribute('aria-selected', a === aba); a.tabIndex = a === aba ? 0 : -1; });
  const painel = document.getElementById(aba.getAttribute('aria-controls'));
  painel.setAttribute('aria-labelledby', aba.id);
  if (aba.dataset.img) return mostrar(aba);
  painel.querySelector('code').textContent = aba.dataset.cmd;
  if (painel.id === 'registro') document.getElementById('quem').textContent = aba.textContent;
}
$('[role=tab]').forEach((a) => {
  a.addEventListener('click', () => escolher(a));
  a.addEventListener('keydown', (e) => {
    const passo = { ArrowLeft: -1, ArrowRight: 1 }[e.key];
    if (!passo) return;
    const grupo = [...a.parentElement.children], outra = grupo[(grupo.indexOf(a) + passo + grupo.length) % grupo.length];
    escolher(outra);
    outra.focus();
  });
});
if (/Linux/.test(navigator.userAgent) && !/Android/.test(navigator.userAgent)) escolher(document.getElementById('aba-lin'));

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
