// O fundo vivo: uma retícula de duas cores (âmbar e grafite, as do ícone) calculada na placa de vídeo.
// Sem WebGL a página fica com o desenho em SVG; com movimento reduzido, cada tela é desenhada parada.
(() => {
  const parado = matchMedia('(prefers-reduced-motion: reduce)');
  const COMUM = `precision highp float;
    uniform vec2 R; uniform float t; uniform vec2 M;
    float b2(vec2 a) { a = floor(a); return fract(a.x / 2. + a.y * a.y * .75); }
    float b4(vec2 a) { return b2(.5 * a) * .25 + b2(a); }
    float b8(vec2 a) { return b4(.5 * a) * .25 + b2(a) + .008; }
    float h(vec2 p) { p = fract(p * vec2(123.34, 456.21)); p += dot(p, p + 45.32); return fract(p.x * p.y); }
    float ruido(vec2 p) { vec2 i = floor(p), f = fract(p); f = f * f * (3. - 2. * f);
      return mix(mix(h(i), h(i + vec2(1, 0)), f.x), mix(h(i + vec2(0, 1)), h(i + 1.), f.x), f.y); }
    float fbm(vec2 p) { float v = 0., a = .5; for (int i = 0; i < 4; i++) { v += a * ruido(p); p = p * 2.03 + 17.; a *= .5; } return v; }
    // Curvas de nível, como as da planta de um terreno.
    float curva(float f, float n) { float e = abs(fract(f * n) - .5) * 2.; return smoothstep(.80, 1., e); }
    // Luz que corre pelas linhas da malha.
    float sinal(vec2 s, float g) { vec2 c = floor(s / g), f = mod(s, g);
      float a = step(f.y, 3.) * step(.80, h(vec2(c.y, 3.))) * smoothstep(.94, 1., 1. - fract(t * (.05 + .07 * h(vec2(c.y, 7.))) + h(vec2(c.y, 1.)) - s.x / 1500.));
      float b = step(f.x, 3.) * step(.84, h(vec2(c.x, 5.))) * smoothstep(.94, 1., 1. - fract(t * (.05 + .07 * h(vec2(c.x, 9.))) + h(vec2(c.x, 2.)) - s.y / 1100.));
      return max(a, b); }
    // Caixas de texto à vista: ali a retícula quase some, para dar leitura.
    uniform vec4 Z[8];
    float calma(vec2 s) { float k = 1.; for (int i = 0; i < 8; i++) { vec2 d = max(max(Z[i].xy - s, s - Z[i].zw), 0.); k = min(k, mix(.06, 1., smoothstep(0., 90., length(d)))); } return k; }
    const vec3 CHAO = vec3(.082, .094, .106), AMBAR = vec3(.961, .722, .239), FUNDO = vec3(.56, .39, .10);`;

  const FIGURA = `${COMUM}
    uniform vec4 F; uniform sampler2D T; uniform float D, rev, estreito, mexe;
    void main() {
      vec2 s = vec2(gl_FragCoord.x, R.y * D - gl_FragCoord.y) / D, c = floor(s / 3.), q = (c + .5) * 3.;
      float th = b8(c), perto = length(q - M);
      // Perto do ponteiro a figura se desfaz em faixas, como sinal ruim.
      float falha = step(.62, h(vec2(floor(s.y / 9.), floor(t * 9.)))) * exp(-perto / 80.) * mexe;
      vec2 uv = (s + vec2((h(vec2(floor(s.y / 9.), 4.)) - .5) * 70. * falha, 0.) - F.xy) / F.zw, uq = (q - F.xy) / F.zw;
      float m = texture2D(T, .25 + .5 * uv).r, halo = texture2D(T, .25 + .5 * uq, 6.).r;
      float n = fbm(q * .0032 + vec2(t * .035, -t * .02)), lamp = exp(-perto / 230.);
      float livre = mix(smoothstep(.30, .72, s.x / R.x), smoothstep(.45, .62, s.y / R.y), estreito);
      float v = curva(n + t * .012, 7.) * (.10 + .34 * livre) + halo * (.30 + .5 * n) * livre + lamp * n * .55;
      float paz = calma(q); v *= paz;
      vec3 cor = mix(CHAO, FUNDO, step(th, v));
      vec2 g = mod(s, 72.);
      cor = mix(cor, vec3(.30, .33, .36), .28 * max(step(g.x, 1.), step(g.y, 1.)) * (.35 + .65 * livre));
      cor = mix(cor, AMBAR, sinal(s, 72.) * paz);
      // Montagem: a figura surge em blocos, de cima para baixo.
      float bloco = h(floor(s / 14.) + 3.);
      m *= step(bloco * .55 + uv.y * .55, rev * 1.25);
      float luz = .50 + .62 * exp(-perto / (F.z * .36)) + .42 * (fbm(q * .006 - t * .05) - .42) + .12 * (1. - uv.y);
      vec3 pele = mix(vec3(.64, .43, .09), AMBAR, step(th * .92, luz));
      float faixa = fract(t * .11) * 1.7 - .35;
      pele = mix(pele, vec3(1., .91, .68), step(th, .85 * exp(-abs(uv.y - faixa) * 34.)));
      gl_FragColor = vec4(mix(cor, pele, smoothstep(.35, .65, m)), 1.);
    }`;

  // P: força de curvas, piso em perspectiva, andaime (colunas) e malha. O desenho muda conforme a seção.
  const CAMPO = `${COMUM}
    uniform vec4 P; uniform float S, C;
    void main() {
      vec2 c = vec2(gl_FragCoord.x, R.y / C - gl_FragCoord.y), s = floor(c) * C, u = s / R;
      float th = b8(c), v = 0., lamp = exp(-length(s - M) / 210.);
      vec2 w = vec2(s.x, s.y + S * .35);
      float n = fbm(w * vec2(.0022, .0034) + vec2(t * .04, t * .015));
      float lado = .32 + .68 * smoothstep(.25, .85, u.x);
      v += P.x * lado * (curva(n + t * .01, 6.) * .42 + smoothstep(.46, .82, n) * .55);
      float y = u.y - .42;
      if (y > 0.) { float z = .22 / y; vec2 k = vec2((u.x - .5) * z * 9. * R.x / R.y, z * 5. + t * .35 - S * .0016);
        vec2 e = abs(fract(k) - .5) * 2.; float l = max(smoothstep(1. - .05 * z, 1., e.x), smoothstep(1. - .10 * z, 1., e.y));
        v += P.y * l * smoothstep(0., .5, y) * .85; }
      float col = floor(s.x / 30.), alt = .10 + .62 * ruido(vec2(col * .31, t * .16 + 5.)) * (.35 + .65 * u.x);
      v += P.z * step(1. - alt, u.y) * step(3., mod(s.x, 30.)) * (.10 + .42 * smoothstep(1. - alt, 1., u.y) + .5 * step(u.y, 1. - alt + .012));
      vec2 g = mod(w, 72.);
      vec3 cor = mix(CHAO, vec3(.27, .30, .33), .22 * P.w * max(step(g.x, C), step(g.y, C)));
      float paz = calma(s); v = (v + lamp * n * .5) * paz;
      cor = mix(cor, mix(CHAO, FUNDO, .62), step(th, v));
      cor = mix(cor, AMBAR, .9 * P.w * paz * sinal(w, 72.));
      gl_FragColor = vec4(cor, 1.);
    }`;

  function programa(canvas, frag, nomes) {
    const gl = canvas.getContext('webgl', { alpha: false, antialias: false, powerPreference: 'low-power' });
    if (!gl) return null;
    const p = gl.createProgram();
    for (const [tipo, texto] of [[gl.VERTEX_SHADER, 'attribute vec2 a; void main() { gl_Position = vec4(a, 0., 1.); }'], [gl.FRAGMENT_SHADER, frag]]) {
      const sh = gl.createShader(tipo);
      gl.shaderSource(sh, texto); gl.compileShader(sh);
      if (!gl.getShaderParameter(sh, gl.COMPILE_STATUS)) { console.warn(gl.getShaderInfoLog(sh)); return null; }
      gl.attachShader(p, sh);
    }
    gl.linkProgram(p);
    if (!gl.getProgramParameter(p, gl.LINK_STATUS)) return null;
    gl.useProgram(p);
    gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 3, -1, -1, 3]), gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0); gl.bindAttribLocation(p, 0, 'a');
    gl.vertexAttribPointer(gl.getAttribLocation(p, 'a'), 2, gl.FLOAT, false, 0, 0);
    const u = Object.fromEntries(nomes.map((n) => [n, gl.getUniformLocation(p, n)]));
    return { gl, u, canvas };
  }
  function tela(classe, pai) {
    const c = document.createElement('canvas');
    c.className = classe; c.setAttribute('aria-hidden', 'true');
    pai.prepend(c);
    return c;
  }
  function tamanho({ gl, canvas }, l, a) {
    if (canvas.width === l && canvas.height === a) return;
    canvas.width = l; canvas.height = a; gl.viewport(0, 0, l, a);
  }

  const raiz = document.documentElement, abertura = document.querySelector('.abertura'), figura = document.querySelector('.figura');
  const campo = programa(tela('campo', document.body), CAMPO, ['R', 't', 'M', 'P', 'S', 'C', 'Z']);
  const heroi = programa(tela('retrato', abertura), FIGURA, ['R', 't', 'M', 'F', 'T', 'D', 'rev', 'estreito', 'mexe', 'Z']);
  if (campo) raiz.classList.add('vivo'); else document.querySelector('.campo').remove();
  if (!heroi) document.querySelector('.retrato').remove();

  const CENAS = { problema: [.8, 0, 0, 1], motivos: [0, 0, .55, .7], camadas: [1, 0, 0, .6], porque: [.5, 0, 0, 1], pedido: [0, 0, 0, 1], central: [.9, 0, 0, 1], usar: [1, 0, 0, .5], imprevistos: [.5, 0, .5, .6], olhar: [1.15, 0, 0, 1], numeros: [0, 0, .8, .4], recursos: [0, 1, 0, 0], equipe: [.85, 0, 0, .6], instalar: [0, 1, 0, 0], duvidas: [.3, 0, 0, 1] };
  const secoes = Object.keys(CENAS).map((n) => [document.querySelector('.' + n), CENAS[n]]);
  const cena = [0, 0, 0, 1];
  let rato = null, ultimo = 0, inicio = 0, pronto = false, agendado = false;
  addEventListener('pointermove', (e) => { rato = { x: e.clientX, y: e.clientY }; if (parado.matches) return; olhar(); }, { passive: true });
  document.addEventListener('pointerleave', () => { rato = null; });

  // O olho da faixa acompanha o ponteiro.
  const pupila = document.querySelector('.pupila');
  function olhar() {
    const b = pupila.ownerSVGElement.getBoundingClientRect();
    if (b.bottom < 0 || b.top > innerHeight) return;
    const dx = (rato.x - (b.left + b.width * .43)) / innerWidth, dy = (rato.y - (b.top + b.height * .6)) / innerHeight;
    pupila.style.transform = `translate(${Math.max(-9, Math.min(20, dx * 34))}px, ${Math.max(-3, Math.min(7, dy * 12))}px)`;
  }

  const textos = [...document.querySelectorAll('.fala, .topo, .pedido > h2, .pedido > p, .problema > h2, .problema > p, .partilha h3, .passo .diz, .motivos > h2, .motivos > .intro, .razao, .camadas > h2, .camadas > .intro, .justo, .carta, .central > h2, .central > .intro, .usar > h2, .usar > .intro, .texto, .imprevistos > h2, .numeros > h2, .numeros > .intro, .rolagem, .limites, .recursos dl, .equipe > h2, .equipe > p, .nomes, .duvidas > *, footer')];
  function caixas(topo) {
    const z = new Float32Array(32).fill(-9999);
    let n = 0;
    for (const e of textos) {
      const b = e.getBoundingClientRect();
      if (n < 8 && b.bottom > -90 && b.top < innerHeight + 90) z.set([b.left, b.top - topo, b.right, b.bottom - topo], n++ * 4);
    }
    return z;
  }

  function desenhar(agora) {
    const t = parado.matches ? 12 : agora / 1000, y = scrollY;
    const r = abertura.getBoundingClientRect();
    if (heroi && pronto && r.bottom > 0) {
      const D = Math.min(devicePixelRatio || 1, 1.5), f = figura.getBoundingClientRect(), { gl, u } = heroi;
      tamanho(heroi, Math.round(r.width * D), Math.round(r.height * D));
      const giro = { x: f.left + f.width * (.48 + .34 * Math.cos(t * .5)), y: f.top + f.height * (.42 + .26 * Math.sin(t * .7)) }, m = rato || giro;
      gl.uniform2f(u.R, r.width, r.height); gl.uniform1f(u.t, t); gl.uniform1f(u.D, D);
      gl.uniform2f(u.M, m.x - r.left, m.y - r.top);
      gl.uniform4f(u.F, f.left - r.left, f.top - r.top, f.width, f.height);
      gl.uniform1f(u.rev, parado.matches ? 1 : Math.min(1, (agora - inicio) / 1500));
      gl.uniform1f(u.mexe, rato && !parado.matches ? 1 : 0);
      gl.uniform1f(u.estreito, innerWidth <= 820 ? 1 : 0); gl.uniform4fv(u.Z, caixas(r.top));
      gl.drawArrays(gl.TRIANGLES, 0, 3);
    }
    if (campo && r.bottom < innerHeight) {
      const C = 3, { gl, u } = campo, meio = innerHeight / 2;
      let alvo = cena;
      for (const [el, p] of secoes) { const b = el.getBoundingClientRect(); if (b.top <= meio && b.bottom > meio) alvo = p; }
      alvo.forEach((v, i) => { cena[i] += (v - cena[i]) * (parado.matches ? 1 : .06); });
      tamanho(campo, Math.ceil(innerWidth / C), Math.ceil(innerHeight / C));
      const m = rato || { x: -999, y: -999 };
      gl.uniform2f(u.R, innerWidth, innerHeight); gl.uniform1f(u.t, t); gl.uniform2f(u.M, m.x, m.y);
      gl.uniform4f(u.P, ...cena); gl.uniform1f(u.S, y); gl.uniform1f(u.C, C); gl.uniform4fv(u.Z, caixas(0));
      gl.drawArrays(gl.TRIANGLES, 0, 3);
    }
  }
  // 30 quadros por segundo bastam para a retícula, e poupam bateria.
  function quadro(agora) {
    agendado = false;
    if (agora - ultimo > 30) { ultimo = agora; desenhar(agora); }
    if (!parado.matches) pedir();
  }
  function pedir() { if (!agendado) { agendado = true; requestAnimationFrame(quadro); } }
  addEventListener('scroll', pedir, { passive: true });
  addEventListener('resize', pedir);
  parado.addEventListener('change', pedir);
  pedir();

  if (heroi) {
    const d = figura.querySelector('path').getAttribute('d'), img = new Image();
    img.onload = () => {
      const c = document.createElement('canvas'), { gl, u } = heroi;
      c.width = c.height = 2048;
      const x = c.getContext('2d');
      x.fillRect(0, 0, 2048, 2048); x.drawImage(img, 512, 512, 1024, 1024);
      gl.bindTexture(gl.TEXTURE_2D, gl.createTexture());
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGB, gl.RGB, gl.UNSIGNED_BYTE, c);
      gl.generateMipmap(gl.TEXTURE_2D);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
      for (const e of [gl.TEXTURE_WRAP_S, gl.TEXTURE_WRAP_T]) gl.texParameteri(gl.TEXTURE_2D, e, gl.CLAMP_TO_EDGE);
      gl.uniform1i(u.T, 0);
      pronto = true; inicio = performance.now();
      raiz.classList.add('aceso'); pedir();
    };
    img.src = 'data:image/svg+xml,' + encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" width="1024" height="1024" viewBox="0 0 627 627"><path fill="#fff" fill-rule="evenodd" d="${d}"/></svg>`);
  }

  // Ramais: de cada etapa sai um fio para cada agente, aceso quando o prumo chega nela.
  const peso = document.querySelector('.peso'), topo = document.querySelector('.topo');
  const passos = [...document.querySelectorAll('.passo')].map((el, i) => {
    const pontas = i === 1 || i === 2 ? [34, 78] : [34];
    el.insertAdjacentHTML('beforeend', `<svg class="ramal" viewBox="0 0 76 110" preserveAspectRatio="none" aria-hidden="true">${pontas.map((y) => `<path pathLength="100" d="M0 4 C 44 4, 30 ${y}, 76 ${y}"/><path class="luz" pathLength="100" d="M0 4 C 44 4, 30 ${y}, 76 ${y}"/>`).join('')}</svg>`);
    return el;
  });
  function acender() {
    topo.classList.toggle('solto', scrollY > 60);
    topo.style.setProperty('--lido', scrollY / (raiz.scrollHeight - innerHeight));
    const ponta = peso.getBoundingClientRect().bottom;
    for (const el of passos) el.classList.toggle('chegou', ponta > el.getBoundingClientRect().top - 4);
  }
  addEventListener('scroll', () => requestAnimationFrame(acender), { passive: true });
  acender();

  // O que conta uma sequência toca uma vez, quando entra na tela.
  if (!parado.matches) {
    const ver = new IntersectionObserver((es) => es.forEach((e) => { if (e.isIntersecting) { e.target.querySelector('.toca').classList.add('tocou'); ver.unobserve(e.target); } }), { threshold: .3 });
    document.querySelectorAll('.terminal, .conversa, .numeros table, .painel').forEach((el) => { el.classList.add('toca'); ver.observe(el.parentElement); });
  }
})();
