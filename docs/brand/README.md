# Marca do Capataz

Arquivos desta pasta:

- `capataz-icone.svg`: ícone completo, para 48 px ou mais.
- `capataz-icone-pequeno.svg`: ícone simplificado, para 16 a 32 px.
- `previa.html`: mostra os dois ícones em todos os tamanhos.

Cores da marca: fundo `#15181b` e figura `#f5b83d`.

Os ícones desenhados em tempo de execução (janela, bandeja, favicon) seguem o tema atual. O ícone do `capataz.exe`, do `capataz-desktop.exe` e do instalador é um arquivo fixo, `src/Capataz.Desktop/capataz.ico`, com as cores da marca, porque o ícone de um `.exe` não muda com o tema.

O `capataz.ico` tem 9 imagens: 16, 20, 24, 32 e 40 px vêm do SVG pequeno; 48, 64, 128 e 256 px vêm do SVG completo. Para gerá-lo de novo, numa pasta temporária fora do repositório:

```
npm i @resvg/resvg-js
node <repo>/scripts/make-brand-ico.mjs <repo> <repo>/src/Capataz.Desktop/capataz.ico
```

A página de apresentação fica em `site/` (HTML, CSS e JS puros, sem build). Para ver, abra `site/index.html`. O português está no HTML e o inglês em `site/site.js`. Se o ícone mudar, troque também o desenho dentro do `index.html`: lá o fio de prumo é separado da figura, porque desce com a rolagem.
