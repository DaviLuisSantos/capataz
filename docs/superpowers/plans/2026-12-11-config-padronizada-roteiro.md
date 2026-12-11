# Roteiro: instalar e migrar para a configuração em camadas

Vale para casa e trabalho. Comandos em PowerShell, um por bloco. Não rode nada disto com job em andamento: um
reinício marca o job como `interrupted`.

## 1. Conferir que não há jobs rodando

```powershell
capataz list
```

Todos devem estar em estado final. Se houver job rodando, espere ou cancele (`capataz cancel <id>`).

## 2. Atualizar o código

```powershell
git pull
```

## 3. Verificação (opcional, recomendada)

```powershell
dotnet build Capataz.sln -c Release
```

```powershell
dotnet test tests/Capataz.Tests
```

```powershell
npm run build --prefix src/Capataz.Web
```

## 4. Publicar

```powershell
dotnet publish src/Capataz.Server -c Release -r win-x64
```

## 5. Parar o servidor

```powershell
capataz.exe stop
```

## 6. Trocar os binários

Copie o `capataz.exe` publicado (em `src\Capataz.Server\bin\Release\net10.0\win-x64\publish`, ajuste se o seu
publish gravar em outro lugar) para `%LOCALAPPDATA%\Capataz\bin`. O `capataz-desktop.exe` vai junto, se estiver em
uso.

```powershell
Copy-Item src\Capataz.Server\bin\Release\net10.0\win-x64\publish\capataz.exe "$env:LOCALAPPDATA\Capataz\bin\capataz.exe" -Force
```

Alternativa: `scripts\Update-Capataz.ps1` publica e reinicia sozinho na pasta `%LOCALAPPDATA%\Programs\Capataz`
(use `-RestartOnly` para só reiniciar).

## 7. Subir pela tarefa agendada

```powershell
schtasks /run /tn Capataz
```

## 8. Limpar redundâncias

Abra a tela Configurações (menu lateral ou paleta de comandos) e use "Limpar redundâncias": ela tira de
`%LOCALAPPDATA%\Capataz\config.json` o que já é igual à base ou à detecção. O arquivo anterior fica como
`config.json.bak-yyyyMMdd-HHmmss`. Depois, "Aplicar" se a tela pedir reinício.

Atenção: a limpeza não remove chaves legadas. Se o `config.json` tiver `Router.Provider`, `Router.Fallback`,
`Memory.UseOllama` ou `Memory.UseOpenRouter`, elas são ignoradas quando a base define `Router.Providers` /
`Memory.Providers`. Remova essas chaves à mão (o `capataz doctor` avisa uma linha por chave: "aviso: Router.Provider no
config.json é ignorado; a base define Router.Providers").

## 9. Exceções que ficam na máquina

Casa: só `Budget.MonthlyMoneyUsd: 25`.

```json
{ "Capataz": { "Budget": { "MonthlyMoneyUsd": 25 } } }
```

Trabalho: `Budget.MonthlyMoneyUsd: 10` e `Dsh.Executable` (caminho do `dsh` desta máquina).

```json
{ "Capataz": { "Budget": { "MonthlyMoneyUsd": 10 }, "Dsh": { "Executable": "<caminho do dsh>" } } }
```

## 10. Conferir

```powershell
capataz doctor
```

Esperado: linha `base:` com origem `repo` (ou `embedded` se o repo não for localizável) e `exceções:` com 1 chave na
casa e 2 no trabalho (o `doctor` conta as chaves folha do `config.json`). Na tela, o roteador deve
usar `gemini-3.8-flash` e a ordem de provedores `gemini, openrouter, ollama`.
