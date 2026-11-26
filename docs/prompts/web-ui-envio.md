# Prompt: ajuste da área de envio da Web UI

> Rodado em 24/11/2026; o arquivo fica guardado como histórico.
> Escrito em 24/11/2026. Colar no Claude Code, na raiz do repositório.
> Desenho de referência: `docs/ui-reference.html`.

```text
Ajuste na Web UI e no backend do Capataz: a área de envio está pedindo campos demais.
Ela deve ter SOMENTE três elementos: o texto do pedido, a caixa "Planejar antes" e o
botão da pasta. Os campos de comando de teste e de build não podem aparecer ali, nem
ser pedidos antes de enviar.

DETECÇÃO AUTOMÁTICA
- Nova peça no Core que, dada a pasta do projeto, deduz buildCommand e testCommand:
  - .NET (.sln, .slnx ou .csproj): `dotnet build` e `dotnet test`
  - Node (package.json): `npm run build` se existir o script, e `npm test` se existir
    um script de teste que não seja o padrão vazio
  - Python (pyproject.toml, pytest.ini ou pasta tests): `pytest`
  - Rust (Cargo.toml): `cargo build` e `cargo test`
  - Go (go.mod): `go build ./...` e `go test ./...`
- Ordem de precedência: `.capataz.json` do projeto, depois o que estiver salvo para
  aquele projeto, depois a detecção.
- A detecção roda quando a pasta é escolhida e o resultado fica salvo para o projeto.
- A CLI usa a mesma detecção quando --test e --build não forem informados.

TELA
- Remover os campos de comando da área de envio e qualquer bloqueio que exija
  preenchê-los.
- Mostrar o que está em uso como uma linha discreta de texto, como em
  docs/ui-reference.html ("dotnet build · dotnet test"). Clicar nela abre a edição
  dos dois comandos para aquele projeto; salvar fecha.
- Se nada for detectado, a linha mostra "sem testes detectados" e o envio continua
  liberado.

JOB SEM TESTE
- Sem testCommand, o job pula a verificação final e termina com um estado próprio,
  "concluído sem verificação", diferente de "aprovado". A tela e a CLI mostram um
  aviso claro de que nada foi testado. Sem reparo automático nesse caso.

TESTES
- Detecção para cada tipo de projeto, pasta sem nada reconhecível, e precedência.
- Job sem testCommand termina no estado novo, sem chamar verificação nem reparo.
- A tela não bloqueia o envio quando não há comandos.

CONFERÊNCIA
- Sem chamadas pagas.
- Se conseguir abrir um navegador, confira a área de envio e salve uma captura em
  docs/ui/. Se não conseguir, diga claramente.
- Atualize docs/M3-ui-acceptance.md, acrescente uma linha na seção da Web UI na nota
  do vault ("03 - Carreira & Tech/Projetos/Roteador de IAs.md") seguindo o CLAUDE.md
  de lá, e faça commit e push.
- No fim, me diga em 3 linhas o que mudou e o que ficou pendente.
```
