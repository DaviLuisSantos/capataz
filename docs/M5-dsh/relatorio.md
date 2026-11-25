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

### Braço Capataz (parcial, antes do fim da verificação)
- Job `01a2146cd71e7126a6f42bbecd633cf8`, branch `capataz/job-cd633cf8/integration` (`ce119dd`).
- 14 de 14 subtarefas no DSH concluídas sem reparo. Concorrência 2.
- Até aqui: US$ 1,54 (lead US$ 1,12; DSH US$ 0,42), cerca de 33 min.
- Teste do job sobre a integração: em andamento. Braço Claude Code: não rodado.
