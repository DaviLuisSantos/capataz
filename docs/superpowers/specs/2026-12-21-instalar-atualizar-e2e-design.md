# Instalação pelo setup.exe e teste de ponta a ponta da atualização

## Situação em 28/12/2026

- Feito: `CAPATAZ_RELEASE_FEED`, `scripts/Test-InstallUpdate.ps1`, job no `release.yml` antes de publicar, `ReleaseFeedTests.cs`;
- a release `v0.1.0-beta.4` já traz o `win-x64-setup.exe`.
- Falta (dono, uso real): objetivo 3, publicar a beta.5 e clicar em Atualizar. Resultado do job de ponta a ponta numa tag: não confirmado.

## Por quê

Soltar versões sem medo de quebrar quem já tem o Capataz instalado, e instalar por um `.exe` da release, não por script
PowerShell. O aviso de versão nova com botão "Atualizar" (rodapé da barra lateral na web, balão na bandeja do desktop) e a
troca sem PowerShell (`UpdateApplier`) já existem; o setup.exe (Inno, `scripts/Capataz.iss`) entrou no `release.yml` depois
da v0.1.0-beta.3 e nunca saiu numa release. Nada disso foi exercitado de ponta a ponta.

## Objetivos

1. **Teste de ponta a ponta a cada tag**, num job do `release.yml` em Windows limpo, antes de `Publicar release` (falhou, a
   release não sai). Também roda sob demanda (`workflow_dispatch`).
2. **setup.exe como caminho principal** no README (`README.md` e `README.pt-BR.md`) e no site; `install.ps1` vira alternativa
   no fim da seção.
3. Validação real pelo Davi: publicar beta.4 (primeira com setup.exe), instalar por ela, publicar beta.5 e clicar no botão.

## Não objetivos

- Mudar o visual do aviso de atualização (só se a validação real mostrar que fica escondido).
- Trocar o mecanismo de atualização (continua o zip verificado por sha256, sem PowerShell).
- Teste de clique na interface no CI: o botão chama o mesmo `POST /admin/update` que o teste chama.

## Como

- **Fonte de versões configurável.** Hoje `ReleaseFeed` lê só a API do GitHub. Acrescentar uma forma de apontar para um feed
  local (variável de ambiente, p. ex. `CAPATAZ_RELEASE_FEED`, com uma URL base que serve o mesmo formato JSON de `/releases`
  e os assets). Sem a variável, nada muda. Não vira opção de configuração visível.
- **Script de teste** (`scripts/Test-InstallUpdate.ps1`), usado pelo job:
  1. instala em silêncio o setup.exe "antigo" (`/VERYSILENT /DIR=<temp>`), com `LOCALAPPDATA` de dados isolado e porta
     própria;
  2. sobe o servidor e espera `/health`;
  3. sobe um feed local (servidor HTTP simples) com o pacote "novo" (zip, `release.json`, `SHA256SUMS`) e aponta a variável;
  4. confere que `GET /admin/update/available` mostra a versão nova; chama `POST /admin/update`;
  5. espera o `/health` responder com a versão nova; confere `DisplayVersion` em `HKCU\...\Uninstall\Capataz`, o atalho, o
     PATH e que os dados (banco) continuam lá;
  6. roda o setup.exe novo por cima da instalação em uso (caminho do `winget upgrade`) e confere de novo;
  7. `capataz uninstall --yes --keep-data` e confere que os dados ficaram.
  As duas versões vêm do próprio build da tag: o "antigo" é o setup.exe gerado com uma versão menor (p. ex. `<versão>-e2e.0`),
  o "novo" é o pacote da tag. Assim o job não depende de release anterior publicada.
- **Testes .NET**: 1 a 3 testes da fonte configurável em `ReleaseFeedTests`.

## Restrições

- Não rodar o teste de instalação neste PC: o setup grava PATH e registro do usuário na mesma pasta do Capataz em uso.
- Chaves de configuração, nomes de evento e formatos gravados não se renomeiam. Texto visível vai no catálogo, nos dois idiomas.

## Abordagens consideradas

- **Job de CI a cada tag (escolhida):** repetível, trava a release, não toca na máquina do Davi. Não cobre o clique.
- Execução manual única no Windows Sandbox: confirma uma vez, não protege as próximas releases.
- Script local nesta máquina: sujaria PATH e registro da instalação real.
