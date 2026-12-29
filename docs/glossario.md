# Glossário

[English](glossary.md)

**Sessão**
O fio de trabalho que aparece na lista lateral, nas abas e no Quadro.
Reúne um ou mais pedidos sobre o mesmo assunto, com o histórico deles.

**Pedido**
Cada envio que você faz dentro de uma sessão.
Pode só ler o repositório (uma pergunta) ou alterá-lo.

**Plano**
A divisão de um pedido em subtarefas, com as dependências entre elas.
Pedidos simples podem dispensar o plano e ir direto para um executor.

**Executor**
O agente que faz o trabalho do pedido ou de uma subtarefa (Claude, Codex, Gemini e outros).
Ele só edita os arquivos; quem roda os testes é o Capataz.

**Planejamento**
O papel que lê o repositório e monta o plano.
Usa um provedor e um modelo próprios, separados dos executores.

**Worktree**
Uma cópia de trabalho separada do mesmo repositório git.
Cada executor trabalha na sua, sem tocar nos arquivos que você tem abertos.

**Branch de integração**
A branch que junta o resultado das subtarefas, na ordem do plano.
É a entrega do pedido; a sua branch não muda até o merge.
Fica guardada fora da lista de branches: `git branch` não a mostra.

**Merge**
Trazer a branch de integração para a sua branch.
Acontece quando você pede, ou sozinho se o merge automático estiver ligado.

**Verificação**
Rodar o comando de teste (ou de build) do pedido em uma worktree limpa.
Sem comando de teste, a entrega sai marcada como concluída sem verificação.

**Reparo**
A correção automática de uma falha de build, de teste ou de conflito.
O Capataz tenta primeiro um executor barato e confere o resultado de novo.

**Escalonamento**
Passar o trabalho para um recurso mais forte quando a tentativa anterior falha.
Vale para o reparo, para o modelo de planejamento e para pedidos que rodaram sem plano.

**Cota**
O limite de uso que o provedor dá em uma janela de tempo (horas, semana ou mês).
O Capataz mede quanto resta e leva isso em conta ao escolher o executor.

**Equivalente de assinatura**
Quanto o uso feito por assinatura custaria se fosse cobrado pela API, em US$.
É uma estimativa: não é cobrado, mas o uso consome a cota.
