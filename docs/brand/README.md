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

## Página de apresentação

No ar em https://capataz.daviluis.dev/ (inglês em `/en/`). Um push na `main` que mexa em `site/` publica pelo workflow `pages.yml`.

- **Fonte:** `site/` (HTML, CSS e JS puros). O português está em `site/index.html`. O inglês fica no dicionário de `scripts/site-en.mjs`, que gera `site/en/index.html` (fora do git) e falha se faltar tradução.
- **Texto novo:** dê uma chave `data-t` única ao elemento e acrescente a mesma chave no dicionário. Textos da demonstração ficam em `site/palco.js`, nos dois idiomas.
- **Para ver os dois idiomas:** `node scripts/site-en.mjs` e depois um servidor local na pasta, como `python -m http.server 5396 --bind 127.0.0.1 --directory site`.
- **Imagem de prévia do link:** `scripts/site-previa.mjs` gera `previa.png` e `previa-en.png`. A `previa-en.png` é também o social preview do repositório no GitHub, trocado à mão em Settings.
- **Por que o projeto existe:** a página e os dois READMEs contam a mesma história e usam os mesmos números. Mudou um, confira os outros.

Se o ícone mudar, troque também o desenho dentro do `index.html`: lá o fio de prumo é separado da figura, porque desce com a rolagem.
