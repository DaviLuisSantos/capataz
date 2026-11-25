# Teste: Claude planeja em passos pequenos, DSH executa

Data: 2026-11-25. Tarefa: "Implemente as issues #64, #65 e #66" no ControlId.Net, a partir de `origin/main` (`a75cd9f`).
Uma execução por braço: indício, não benchmark.

## Critério (definido antes de rodar)
O braço Capataz vale se, ao mesmo tempo:
1. entrega uma branch com `dotnet build` e `dotnet test` passando;
2. sem intervenção humana;
3. cobre o que as três issues pedem (revisão do diff contra o texto das issues);
4. gasta menos Claude que o braço Claude Code direto.

## Braços
- Capataz: `allowedWorkers=["dsh"]`, com plano; reparo no DSH e depois no Claude (padrão, até 2 chamadas).
- Claude Code: `claude -p` num clone sem remoto, mesmo texto e mesmas issues, `--max-budget-usd 5`.

## Linha de base
Clone limpo em `a75cd9f`: build com 0 avisos; todos os testes passam, nenhum pulado.

## Resultado
