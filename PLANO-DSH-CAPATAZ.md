# Capataz — confiabilidade do chat, Git local e disponibilidade de modelos

Use Agent Teams do DSH com modelos gratuitos. Esta instrução substitui a exigência anterior de DeepSeek direto. Líder e membros podem usar openrouter/free ou outra rota já configurada e confirmada como gratuita, inclusive Ollama local se disponível. Não use Codex, Capataz, rotas cobradas ou fallback de custo desconhecido. Não altere configurações globais. Se uma rota não puder ser confirmada, escolha uma gratuita disponível.

## Execução econômica

**Limite prioritário desta rodada:** execute somente a etapa 1 e seus testes focados. Pare antes da etapa 2, mesmo se sobrar cota. O líder lê apenas o início e a etapa 1. Envie ao executor somente a tarefa relevante. Use um único executor e nenhuma revisão por agente extra. Evite ler logs e arquivos inteiros. Se houver medição e limite por sessão, reserve pelo menos 80% da cota restante de cada recurso medido para depois. Sem medição, informe que a reserva não é verificável. Ao primeiro erro de cota ou interrupção por limite, salve o progresso na tarefa e pare sem retentativa ou troca automática de provedor. Esta regra prevalece sobre as orientações de continuidade abaixo. A validação completa fica para a rodada final.

Reaproveite a equipe existente. Consulte o estado uma vez e reutilize membros e tarefas válidos. Se estiver vazia, adicione primeiro um membro chamado executor e atribua a primeira tarefa com assignee igual a executor. Use as ferramentas disponíveis na sessão e seus esquemas atuais. Não misture profile e plan. Não crie outra equipe se já houver uma utilizável.

O líder coordena, revisa e integra. O executor implementa e testa uma etapa por vez. Reutilize o mesmo membro nas etapas seguintes para economizar contexto. Os títulos Membro 1, 2 e 3 abaixo identificam responsabilidades que o mesmo executor pode assumir em sequência. Use uma única worktree isolada para esse fluxo. Registre ao concluir cada etapa o hash, testes e próxima ação na tarefa. Evite consultas repetidas de status, logs extensos e reenvio do plano inteiro. Em limite temporário, respeite Retry-After. Se acabar a cota, registre o ponto de retomada e use outra rota gratuita independente se disponível. Não repita chamadas esgotadas.

Leia as regras do projeto e confira o Git. Há uma alteração preexistente observada em src/Capataz.Core/Orchestration/TaskOrchestrator.cs. Verifique se veio da tentativa anterior e preserve o trabalho existente. Não faça reset, stash ou limpeza automática. Use uma branch de integração própria e worktrees separadas por membro. Coordene arquivos compartilhados e integre apenas as mudanças da equipe. Não faça push real, reinstalação ou alterações em configurações pessoais, credenciais ou banco de produção.

## Evidências e casos de regressão

Em 26/12/2026, oito pedidos pela interface de commit ou commit e push ficaram sem entrega. Sufixos dos jobs:

- 1f9524, c8c369, d275a4 e e5a4e0 — nenhum dos cinco modelos respondeu. Dois sem cota gratuita, último sem saída por 30 segundos.
- 6c3e28 e 22fb58 — cota diária gratuita esgotada, sem alternativa disponível.
- bbbd7d — agente restrito à worktree, sem executar Git ou conferir o checkout principal.
- f4fdaf — task.completed com approved=true, verified=false e partial informando que o commit não foi feito, seguido de job.completed.

Use dados sintéticos. Revise o commit 215b537a e seus testes antes de ampliar a validação de pedidos locais.

## Membro 1 — resultado fiel ao pedido

Rastreie task.completed até a agregação do job, API, lista de conversas e chat. Localize onde partial se perde ou fica oculto. Reutilize os estados existentes. Mostre “Parcial” com motivo quando a ação principal ficou pendente, inclusive ao reabrir conversas antigas. Preserve a distinção entre entrega parcial e entrega sem verificação. Exponha a pendência aos clientes da API. Teste f4fdaf, sucesso completo e entrega sem verificação. Comunique ao membro 2 como representar sucesso parcial.

## Membro 2 — Git no checkout principal

Antes de chamar um modelo, reconheça “faça commit de tudo que só está no local” e “comit e push tudo que tá só no local”, com variações de grafia. Diferencie arquivos não commitados de commits não enviados. Preserve perguntas sobre Git e tarefas de programação que mencionam commit de passagem.

Use o checkout principal do projeto local autorizado. Reutilize funções Git e mecanismos de confirmação do app. Apresente pasta, branch, arquivos que entrarão no commit, commits a enviar e remoto conforme a operação. Exija confirmação explícita na interface antes da escrita. Revalide a prévia e peça nova confirmação se o estado relevante mudar. Chamadas remotas não podem herdar autorização local. Use operações Git predefinidas, sem executar texto livre como shell e sem force push.

Confirme o novo commit e os arquivos incluídos. Para push, confira a referência remota contra o hash esperado. Se apenas o push falhar, mostre “Parcial” e permita repetir só o push. Se a execução local estiver indisponível, explique antes do despacho, sem gastar cota.

Teste em repositórios temporários com remoto bare local. Cubra cancelamento, mudança após a prévia, ausência de mudanças, commits ainda não enviados, falha do push após commit, repetição sem duplicar commit e tentativa remota sem autorização.

## Membro 3 — disponibilidade dos provedores

Inspecione OpenRouterGateway, OpenRouterClient, seleção de workers, controle de cota e timeout do OpenCode. Identifique erros do provedor e estimativas locais. Diferencie limite diário, limite temporário, indisponibilidade e demora na primeira saída.

Suspenda apenas os modelos sujeitos à mesma cota diária da mesma conta até a renovação. Preserve alternativas independentes. Respeite Retry-After quando disponível. Limite retentativas com intervalos progressivos e variação aleatória. Evite tentativas simultâneas duplicadas. Não habilite modelos pagos ou Codex automaticamente no Capataz.

Registre motivo por modelo e tempo até a primeira saída sem expor segredos. Mostre o motivo e a próxima tentativa quando conhecida. Teste com relógio controlado e provedores simulados, incluindo dois sem cota e três indisponíveis. Não aumente o timeout global sem evidência.

## Líder — integração e aceite

Execute em sequência: resultado parcial, Git local e provedores. Delegue os testes de integração ao executor. Se uma frente travar, registre o bloqueio e avance nas independentes.

Reproduza os oito casos com fixtures sintéticas. Confira entrada pela interface, estado após reabrir o chat e resultado real do Git nos repositórios descartáveis. Rode build e testes conforme o projeto. Revise o diff e delegue correções de regressões. Mantenha commits separados por frente.

Entregue branch, hashes, causas confirmadas, testes executados e resultados, pendências e passos para validar a versão instalada. Indique quais verificações de interface foram realmente executadas e quais ficaram bloqueadas. Diferencie código integrado na branch de versão instalada.
