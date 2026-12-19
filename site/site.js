const $ = (s) => [...document.querySelectorAll(s)];
// Cada idioma é uma página: / em português e /en/ em inglês (gerada por scripts/site-en.mjs).
const lingua = document.documentElement.lang === 'en' ? 'en' : 'pt', base = new URL('.', document.currentScript.src).href;
const textos = {
  pt: { copiar: 'Copiar', copiado: 'Copiado', selecione: 'Tecle Ctrl+C' },
  en: { copiar: 'Copy', copiado: 'Copied', selecione: 'Press Ctrl+C' },
}[lingua];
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

// Trocar de idioma mantém o ponto da leitura.
document.querySelector('.idioma').addEventListener('click', () => sessionStorage.setItem('leitura', scrollY / document.documentElement.scrollHeight));
const leitura = sessionStorage.getItem('leitura');
if (leitura) {
  sessionStorage.removeItem('leitura');
  document.fonts.ready.then(() => scrollTo({ top: leitura * document.documentElement.scrollHeight, behavior: 'instant' }));
}

function mostrar(aba) {
  const img = document.querySelector('.janela img');
  img.src = `${base}img/${aba.dataset.img}-${lingua}.png`;
  img.alt = ALT[lingua][aba.dataset.img];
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
