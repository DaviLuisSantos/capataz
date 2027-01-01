# M-linux — Pacote Linux numa instalação limpa (issue #118)

Data: 2026-12-31. Código da `main` em `0d62f9ae`, com a correção descrita abaixo.

Pacote montado com os mesmos arquivos e modos do `tar.gz` da release (`capataz`, `install.sh`, `LICENSE`), publicado com
`-p:CapatazPackage=true`. Contêineres descartáveis de Debian 12 e Ubuntu 24.04, com um usuário comum, sem .NET e sem ICU:
partem das imagens `dotnet/sdk` 9.0 e 10.0, com o .NET e os `libicu*.so*` apagados antes do teste.

| Passo | Debian 12 | Ubuntu 24.04 |
|---|---|---|
| `install.sh --tarball`: modos 0755/0644 e link em `~/.local/bin` | passou | passou |
| `capataz version` e `doctor` | passou | passou |
| `serve`, `/health`, página web, `list`, `stop` | passou | passou |
| Sistema sem ICU | funciona | funciona |
| `install.sh` por cima, com o servidor no ar: para, troca e sobe de novo | passou | passou |
| `update --check` e `update --wait`, de `0.0.1-e2e.0` para `0.1.0-beta.4` (feed local, com sha256) | passou | passou |
| `update --rollback --wait` logo depois do `update` | falhou; corrigido, passou | falhou; corrigido, passou |
| `uninstall --yes` (apaga os dados) e `--keep-data` (mantém) | passou | passou |

## Defeito encontrado e corrigido

`capataz update --rollback --wait` logo depois de um `update` dizia que tinha terminado, ainda na versão nova. A espera
aceitava qualquer status gravado até 2 s antes do pedido, e lia o `done` da atualização anterior. Um comando rodado em
seguida pegava o executável no meio da troca e caía com `Bus error`. A espera agora ignora os status da execução anterior,
reconhecida por `startedAt` e `pid`. Teste: `CliRestartTests.Update_wait_ignores_the_end_of_the_update_that_ran_just_before`.

## No CI

O job `linux` monta o pacote, instala com `install.sh`, sobe o servidor instalado, consulta `/health` e desinstala.

## Não testado

- O download da release pelo `install.sh` e a conferência do `SHA256SUMS`: a instalação foi de um arquivo local.
- Um job completo com worker. O último em Linux foi em 10/12/2026, com o Codex, a partir do código (README, "Linux").
- Serviço em segundo plano com systemd e reinício da máquina: os contêineres não têm systemd.
