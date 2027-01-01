Crie o vídeo de apresentação do Capataz neste projeto Remotion, com cenas 2D em motion design e cenas 3D em three.js. Entregue o
código das cenas, a trilha e a composição `Main` pronta para render em `out/video.mp4`.

## Formato

- 1920x1080, 30 fps, entre 40 e 45 segundos, textos em português do Brasil.
- Público: programadores que usam Claude Code, Codex e outros agentes de código e nunca ouviram falar do Capataz.
- Sem narração. Com trilha e efeitos sonoros gerados por código (um script Node que escreve WAV em `public/`), sem baixar nada.

## O que o vídeo conta

Seis momentos, nesta ordem. As cenas, os enquadramentos e as metáforas visuais são escolha sua.

1. **O problema.** Vários agentes abertos ao mesmo tempo, e tudo sobra para você: escolher, dividir, conferir, mandar refazer. A frase da
   cena é "Você virou o capataz dos seus agentes".
2. **A virada.** O ícone do Capataz entra com impacto e o nome aparece.
3. **O pedido e o plano.** Um pedido escrito em linguagem comum, `capataz run "Paginar a listagem de clientes"`, vira um plano dividido
   em partes.
4. **A equipe trabalha separada.** Codex, Claude e Gemini, cada um na sua cópia isolada do repositório, ao mesmo tempo.
5. **O Capataz confere.** O teste falha, volta para reparo e passa: "falhou: a última página vem vazia", depois "passou: 48 testes".
6. **A entrega.** As partes se juntam numa branch pronta para revisar. Fecha com o ícone, "Você pede. A equipe faz. O Capataz confere." e
   `capataz.daviluis.dev`.

Use só estes fatos. Não invente número, recurso, cliente nem depoimento. Não use logotipo de outras empresas: os agentes aparecem só
pelo nome.

## Direção

- **Edição:** corte no ritmo da trilha, com planos de duração variada e nenhum trecho parado. Use pelo menos quatro transições diferentes, cada
  uma com motivo: corte por movimento, corte por forma (um objeto vira outro), máscara, passagem pela câmera 3D, aceleração. Crossfade
  simples não conta.
- **3D:** pelo menos três momentos em three.js, com câmera em movimento, luz e material trabalhados e profundidade. O 3D faz parte da
  história, não é fundo decorativo. O ícone da marca aparece em volume pelo menos uma vez.
- **2D:** tipografia cinética, com letras e palavras animadas em sequência, curvas com peso (antecipação, passagem do ponto, assentamento) e
  detalhes que reagem ao movimento principal.
- **Composição:** enquadramentos variados entre as cenas, um único foco por vez e respiro em volta. Nem tudo no centro.
- **Unidade:** o fio de prumo da marca, uma linha vertical com um peso na ponta, liga as cenas do começo ao fim.

## Marca

- Cores: grafite `#15181b`, chapa `#1e2327`, linha `#363d43`, branco `#eceef0`, cinza `#a9b1b8`, âmbar `#f5b83d`. Verde `#63cc91` só para o
  que passou e vermelho `#ff8677` só para o que falhou.
- Fontes em `public/fonts`: Barlow Condensed 600 para títulos, IBM Plex Sans para textos, IBM Plex Mono para código.
- Ícone em `public/capataz-icone.svg`. O desenho não muda; pode ganhar volume e ser separado em partes.

## Regras técnicas

- Todo movimento sai de `useCurrentFrame()`. Nada de `useFrame`, relógio real, animação CSS nem `Math.random()` sem semente.
- 3D com `<ThreeCanvas>` de `@remotion/three`, um por cena, montado só enquanto a cena está na tela.
- Cenas em arquivos separados. Tempos num lugar só, em `timeline.json`, com cenas contíguas a partir de 0; cores, fontes e curvas em outro.
- Nenhum texto cortado, sobreposto ou menor que 28 px. Cada frase fica completa na tela tempo suficiente para ser lida.
- O projeto passa em `npx tsc --noEmit`.

## Pronto quando

- `npx remotion render Main out/video.mp4` termina sem erro, com áudio e a duração pedida.
- Os seis momentos são entendidos por quem vê o vídeo uma vez e sem som.
- Nenhum quadro vazio, nenhum trecho parado por mais de 1 segundo e nenhuma cena 3D escura demais para ser lida.
