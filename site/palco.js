// O palco: um pedido entra, o Capataz divide e chama os agentes. Tudo é função do tempo t (em segundos),
// então dá para pausar, voltar e arrastar. São exemplos: nenhum agente é chamado de verdade.
(() => {
  const raiz = document.getElementById('palco');
  raiz.parentElement.hidden = false;
  const L = (pt, en) => ({ pt, en });
  const CENAS = [
    {
      pedido: L('Adicione exportação em CSV aos relatórios, com testes', 'Add CSV export to the reports, with tests'), T: 18, fases: [0, 2.6, 4.8, 9.6, 15],
      resumo: L('O Capataz divide o pedido entre Codex, Claude, DeepSeek e OpenRouter, junta as branches e roda os testes. Um teste falha, o Codex repara, e a branch é entregue.', 'Capataz splits the request among Codex, Claude, DeepSeek and OpenRouter, joins the branches and runs the tests. One test fails, Codex repairs it, and the branch is delivered.'),
      mestre: [[0, L('Lendo o pedido', 'Reading the request')], [2.6, L('É uma alteração. Divido em quatro.', 'It is a change. Splitting it in four.')], [4.8, L('Cada um na sua cópia do repositório', 'Each one in its own copy of the repository')], [9.6, L('Juntei as branches. Rodando npm test.', 'Branches joined. Running npm test.')], [11.2, L('1 teste falhou. Volta para o Codex.', '1 test failed. Back to Codex.'), 'ruim'], [13.6, L('Rodando npm test de novo', 'Running npm test again')], [15, L('62 testes passaram', '62 tests passed'), 'bom']],
      turma: {
        codex: [[5, 8.4, L('Gerar o arquivo CSV', 'Generate the CSV file'), L('editando ExportadorCsv.cs', 'editing CsvExporter.cs')], [11.5, 13.5, L('Reparo: vírgula dentro do campo', 'Repair: comma inside a field'), L('editando ExportadorCsv.cs', 'editing CsvExporter.cs')]],
        claude: [[5.3, 9, L('Botão Exportar na tela', 'Export button on the screen'), L('editando Relatorios.tsx', 'editing Reports.tsx')]],
        deepseek: [[5.6, 7.8, L('Testes da exportação', 'Export tests'), L('criando ExportadorCsvTests.cs', 'creating CsvExporterTests.cs')]],
        openrouter: [[5.9, 8.8, L('Documentar a exportação', 'Document the export'), L('OpenCode: editando README.md', 'OpenCode: editing README.md')]],
      },
      saida: [L('Entregue', 'Delivered'), L('7 arquivos, de 4 agentes. Sua branch não foi tocada.', '7 files, from 4 agents. Your branch was not touched.'), 'capataz/job-7f21c0de/integration'],
    },
    {
      pedido: L('Onde o desconto do carrinho é calculado?', 'Where is the cart discount calculated?'), T: 11, fases: [0, 2.2, 3.6, 7.6, 8.6],
      resumo: L('O Capataz entende que é uma pergunta, chama só o Gemini para ler o repositório e devolve a resposta, sem mudar arquivos.', 'Capataz sees that it is a question, calls only Gemini to read the repository and returns the answer, without changing files.'),
      mestre: [[0, L('Lendo o pedido', 'Reading the request')], [2.2, L('É uma pergunta. Um agente basta.', 'It is a question. One agent is enough.')], [3.6, L('Só leitura, sem plano', 'Read only, no plan')], [7.6, L('Nenhum arquivo mudou. Nada a testar.', 'No file changed. Nothing to test.')], [8.6, L('Respondido', 'Answered'), 'bom']],
      turma: { gemini: [[3.8, 7.2, L('Achar o cálculo do desconto', 'Find the discount calculation'), L('lendo Carrinho.cs', 'reading Cart.cs')]] },
      saida: [L('Resposta', 'Answer'), L('Em Carrinho.cs, no método AplicarDesconto. O cupom entra antes do frete.', 'In Cart.cs, in the ApplyDiscount method. The coupon comes in before shipping.'), ''],
    },
    {
      pedido: L('Corrija o login que trava. Ponha três para disputar.', 'Fix the login that hangs. Race three agents.'), T: 16, fases: [0, 2.4, 3.8, 8.8, 13],
      resumo: L('Claude, Codex e Gemini resolvem o mesmo pedido. O Capataz testa os três: dois passam, e fica a menor alteração, a do Codex.', 'Claude, Codex and Gemini solve the same request. Capataz tests all three: two pass, and the smallest change stays, the one from Codex.'),
      mestre: [[0, L('Lendo o pedido', 'Reading the request')], [2.4, L('Disputa: o mesmo pedido para três', 'Race: the same request for three')], [3.8, L('Três cópias, sem um ver o outro', 'Three copies, none sees the others')], [8.8, L('Testando um por um', 'Testing one by one')], [12, L('Dois passaram. Fica a menor alteração.', 'Two passed. The smallest change stays.')], [13, L('O Codex venceu', 'Codex won'), 'bom']],
      turma: {
        claude: [[4, 8, L('Corrigir o login', 'Fix the login'), L('editando Sessao.cs', 'editing Session.cs')]],
        codex: [[4.2, 7.4, L('Corrigir o login', 'Fix the login'), L('editando Login.cs', 'editing Login.cs')]],
        gemini: [[4.4, 8.4, L('Corrigir o login', 'Fix the login'), L('editando Login.cs', 'editing Login.cs')]],
      },
      marcas: { claude: [[9.8, 'bom', L('passou, 41 linhas', 'passed, 41 lines')]], codex: [[10.6, 'bom', L('passou, 14 linhas', 'passed, 14 lines')], [12.6, 'venceu', L('venceu, 14 linhas', 'won, 14 lines')]], gemini: [[11.4, 'ruim', L('falhou em 2 testes', 'failed 2 tests')]] },
      saida: [L('Entregue', 'Delivered'), L('A correção do Codex, com 14 linhas. As outras duas foram descartadas.', 'The fix from Codex, with 14 lines. The other two were discarded.'), 'capataz/job-3b90aa14/integration'],
    },
  ];
  const AGENTES = [['claude', 'Claude'], ['codex', 'Codex'], ['gemini', 'Gemini'], ['deepseek', 'DeepSeek'], ['openrouter', 'OpenRouter'], ['copilot', 'Copilot']];
  const FASES = [L('Pedir', 'Ask'), L('Planejar', 'Plan'), L('Executar', 'Work'), L('Conferir', 'Check'), L('Entregar', 'Deliver')];
  const PRONTO = L('entregou', 'done'), LIVRE = L('livre', 'free'), PAUSAR = L('Pausar', 'Pause'), TOCAR = L('Continuar', 'Play'), DENOVO = L('Ver de novo', 'Play again');

  const q = (s) => raiz.querySelector(s);
  const el = { digitado: q('.digitado'), mestre: q('.mestre'), fala: q('.mestre-fala'), saida: q('.saida'), turma: q('.turma'), fios: q('.fios'), entrada: q('.entrada'), tempo: q('.tempo'), botao: q('.tocar'), fases: q('.fases'), escolha: q('.escolha'), resumo: q('.resumo'), cena: q('.cena') };
  el.turma.innerHTML = AGENTES.map(([id, nome]) => `<li data-id="${id}"><b>${nome}</b><span class="tarefa"></span><span class="ato"></span><i></i></li>`).join('');
  const linhas = Object.fromEntries(AGENTES.map(([id]) => {
    const li = q(`[data-id=${id}]`);
    return [id, { li, tarefa: li.querySelector('.tarefa'), ato: li.querySelector('.ato'), barra: li.querySelector('i') }];
  }));
  const NS = 'http://www.w3.org/2000/svg';
  const fio = () => { const p = document.createElementNS(NS, 'path'), l = document.createElementNS(NS, 'path'), c = document.createElementNS(NS, 'circle'); l.setAttribute('class', 'corrente'); c.setAttribute('r', 6); el.fios.append(p, l, c); return { p, l, c, n: 0 }; };
  const fios = { pedido: fio(), volta: fio(), ...Object.fromEntries(AGENTES.map(([id]) => [id, fio()])) };

  const parado = matchMedia('(prefers-reduced-motion: reduce)');
  let cena = CENAS[0], t = 0, tocando = false, visivel = false, mexeu = false, antes = 0;
  const lingua = () => (document.documentElement.lang === 'en' ? 'en' : 'pt');
  const por = (n, v) => { if (n.textContent !== v) n.textContent = v; };

  // Os fios ligam as caixas onde elas estiverem, em coluna no celular ou lado a lado na tela larga.
  function ligar() {
    const b = el.cena.getBoundingClientRect(), caixa = (n) => { const r = n.getBoundingClientRect(); return { e: r.left - b.left, d: r.right - b.left, t: r.top - b.top, b: r.bottom - b.top, x: (r.left + r.right) / 2 - b.left, y: (r.top + r.bottom) / 2 - b.top }; };
    el.fios.setAttribute('viewBox', `0 0 ${b.width} ${b.height}`);
    const m = caixa(q('.emblema')), e = caixa(el.entrada), s = caixa(el.saida), fala = caixa(el.mestre), largo = m.e > e.d && m.t < e.b;
    const curva = (x1, y1, x2, y2) => `M${x1} ${y1} C${x1 + (x2 - x1) * .5} ${y1} ${x1 + (x2 - x1) * .5} ${y2} ${x2} ${y2}`;
    const d = largo
      ? { pedido: curva(e.d, e.y, m.e, m.y - 14), volta: curva(m.e, m.y + 14, s.d, s.y) }
      : { pedido: `M${m.x} ${e.b} L${m.x} ${m.t}`, volta: `M${fala.d} ${fala.y} Q${b.width - 8} ${fala.y} ${b.width - 8} ${fala.y + 12} L${b.width - 8} ${s.y - 12} Q${b.width - 8} ${s.y} ${s.d} ${s.y}` };
    for (const [id] of AGENTES) {
      const a = caixa(linhas[id].li);
      d[id] = largo ? curva(m.d, m.y, a.e, a.y) : `M${m.x} ${m.b} C${m.x} ${m.b + 20} 9 ${m.b} 9 ${m.b + 26} L9 ${a.y - 12} Q9 ${a.y} ${a.e} ${a.y}`;
    }
    for (const [id, f] of Object.entries(fios)) { f.p.setAttribute('d', d[id]); f.l.setAttribute('d', d[id]); f.n = f.p.getTotalLength(); }
  }
  // Bolinha de luz que leva o recado: k vai de 0 a 1 (ou de 1 a 0, na volta).
  function recado(f, k, ativo, usado) {
    const anda = k > 0 && k < 1;
    f.c.style.opacity = anda ? 1 : 0;
    if (anda) { const p = f.p.getPointAtLength(f.n * k); f.c.setAttribute('cx', p.x); f.c.setAttribute('cy', p.y); }
    f.l.classList.toggle('ativo', ativo); f.p.classList.toggle('usado', usado);
  }
  const suave = (k) => { k = Math.max(0, Math.min(1, k)); return k * k * (3 - 2 * k); };

  const marcos = () => [...cena.fases, cena.T];
  function posicao() { const m = marcos(), i = Math.min(4, cena.fases.filter((x) => x <= t).length - 1); return i + (t - m[i]) / (m[i + 1] - m[i]); }
  function instante(k) { const m = marcos(), i = Math.min(4, Math.floor(k)); return m[i] + (k - i) * (m[i + 1] - m[i]); }

  function desenhar() {
    const l = lingua(), c = cena, texto = c.pedido[l];
    const letras = Math.round(texto.length * Math.min(1, t / 1.6));
    por(el.digitado, texto.slice(0, letras)); el.entrada.classList.toggle('digitando', letras < texto.length);
    const m = c.mestre.filter((x) => x[0] <= t + .001).pop();
    if (el.fala.textContent !== m[1][l]) { el.fala.textContent = m[1][l]; el.fala.className = `mestre-fala ${m[2] || ''}`; }
    el.mestre.classList.toggle('acordado', t > 1.9);
    recado(fios.pedido, suave((t - 1.6) / .6), false, t > 1.6);
    const entrega = c.fases[4];
    recado(fios.volta, suave((t - entrega) / .7), false, t > entrega);
    fios.volta.p.style.opacity = t > entrega ? 1 : 0;
    el.saida.classList.toggle('chegou', t > entrega + .6);
    ['b', 'p', 'code'].forEach((n, i) => por(el.saida.querySelector(n), i < 2 ? c.saida[i][l] : c.saida[2]));
    for (const [id] of AGENTES) {
      const n = linhas[id], turnos = c.turma[id] || [], atual = turnos.find((x) => t >= x[0] && t < x[1]), feito = turnos.filter((x) => t >= x[1]).pop();
      const marca = ((c.marcas || {})[id] || []).filter((x) => t >= x[0]).pop(), vale = atual || feito;
      n.li.className = atual ? 'trabalhando' : marca ? marca[1] : feito ? 'pronto' : '';
      por(n.tarefa, vale ? vale[2][l] : ''); por(n.ato, atual ? atual[3][l] : marca ? marca[2][l] : feito ? PRONTO[l] : LIVRE[l]);
      n.barra.style.transform = `scaleX(${atual ? (t - atual[0]) / (atual[1] - atual[0]) : feito ? 1 : 0})`;
      let k = 0;
      for (const x of turnos) { if (t > x[0] - .6 && t < x[0]) k = suave((t - x[0] + .6) / .6); if (t >= x[1] && t < x[1] + .6) k = 1 - suave((t - x[1]) / .6); }
      recado(fios[id], k, !!atual, !!vale);
    }
    const fase = c.fases.filter((x) => x <= t).length - 1;
    [...el.fases.children].forEach((b, i) => { b.classList.toggle('agora', i === fase); b.classList.toggle('foi', i < fase); });
    const k = posicao();
    el.tempo.value = k; el.tempo.style.setProperty('--k', `${k * 20}%`); el.tempo.setAttribute('aria-valuetext', FASES[fase][l]);
    el.cena.classList.toggle('pausada', !tocando);
    por(el.botao, (tocando ? PAUSAR : t >= c.T ? DENOVO : TOCAR)[l]);
  }
  function quadro(agora) {
    if (!tocando || !visivel) return;
    t = Math.min(cena.T, t + Math.min(.1, (agora - antes) / 1000)); antes = agora;
    if (t >= cena.T) tocando = false;
    desenhar();
    if (tocando) requestAnimationFrame(quadro);
  }
  function tocar(sim) { tocando = sim; antes = performance.now(); desenhar(); if (sim) requestAnimationFrame(quadro); }
  function escolher(i, toca) {
    cena = CENAS[i];
    [...el.escolha.children].forEach((b, n) => b.setAttribute('aria-pressed', n === i));
    por(el.resumo, cena.resumo[lingua()]);
    t = parado.matches ? cena.T : 0;
    tocar(toca && !parado.matches);
  }
  function rotulos() {
    const l = lingua();
    el.escolha.innerHTML = CENAS.map((c) => `<button type="button" aria-pressed="${c === cena}">${c.pedido[l]}</button>`).join('');
    el.fases.innerHTML = FASES.map((f, i) => `<button type="button" style="--i:${i}">${f[l]}</button>`).join('');
    el.tempo.setAttribute('aria-label', l === 'en' ? 'Time of the example' : 'Tempo do exemplo');
    por(el.resumo, cena.resumo[l]);
    ligar(); desenhar();
  }
  el.escolha.addEventListener('click', (e) => { const i = [...el.escolha.children].indexOf(e.target); if (i >= 0) { mexeu = true; escolher(i, true); } });
  el.fases.addEventListener('click', (e) => { const i = [...el.fases.children].indexOf(e.target); if (i >= 0) { mexeu = true; t = cena.fases[i] + .01; tocar(!parado.matches); } });
  el.botao.addEventListener('click', () => { mexeu = true; if (!tocando && t >= cena.T) t = 0; tocar(!tocando); });
  el.tempo.addEventListener('input', () => { mexeu = true; t = instante(+el.tempo.value); tocar(false); });
  document.addEventListener('idioma', rotulos);
  new ResizeObserver(() => { ligar(); desenhar(); }).observe(el.cena);
  new IntersectionObserver(([e]) => {
    visivel = e.isIntersecting;
    if (!visivel) return;
    if (!mexeu && !parado.matches && t < cena.T) tocando = true;
    if (tocando) tocar(true);
  }, { threshold: .35 }).observe(el.cena);
  document.fonts.ready.then(ligar);
  escolher(0, false); rotulos();
})();
