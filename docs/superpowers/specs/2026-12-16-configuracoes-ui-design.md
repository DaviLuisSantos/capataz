# Redesenho da tela de Configurações

Aprovado em 2026-12-16. Plano de execução: `PLAN.md` (raiz).

## Por quê

Ajustar o Capataz deve ser rápido e não exigir conhecer as chaves internas. Hoje:

- 416 opções, 152 sem nome em português e 140 das curadas sem descrição própria.
- A lista "Provedores de Modelos" grava `Providers.*`, que nenhum código de execução lê.
- "Avançadas" é uma lista única por categoria (65 itens em Provedores).
- Toda linha mostra chave interna e selo de origem, mesmo sem alteração.
- Salvar e aplicar são dois passos em lugares diferentes.

## Objetivos

1. Configurações em tela própria: menu dela no lugar da barra lateral, com "← Voltar", busca e link por seção (`#/config/<seção>`).
2. Provedores: uma linha por provedor (estado real, modelo, liga/desliga) e detalhe ao clicar, sempre sobre as chaves que o servidor usa.
3. Linha limpa: nome e uma frase à esquerda, controle à direita. Chave, origem, "Voltar pra base" e "Promover pra base" no menu "⋯". Só o alterado ganha marca.
4. "Mostrar mais" por grupo, no lugar da lista única de avançadas.
5. Opções dependentes recolhidas quando a principal está desligada.
6. "Salvar e aplicar": salva e reinicia quando não houver job rodando. "Só salvar" continua disponível.
7. Tema e notificações do navegador em Geral.
8. Todas as opções com nome e descrição em português.

## Fora do escopo

- Mudar formato, chaves ou precedência da configuração.
- Fazer o servidor usar `Providers.*`, ou remover esse modelo do backend.
- Configuração por projeto (`.capataz.json`, Hub do Projeto).

## O que seria um fracasso

- Uma opção que existe hoje ficar inalcançável.
- Um controle que grava algo sem efeito.
- Valor secreto exibido, ou alteração pendente perdida ao sair da tela.

## Caminhos considerados

1. Só polir o visual: rápido, mas mantém o excesso e a lista sem efeito.
2. **Reorganizar a tela sobre as chaves atuais (escolhido).**
3. Fazer o servidor usar a lista unificada: mexe em roteamento e exige migração; projeto à parte.

## Decisões minhas (podem ser corrigidas)

- A gravação continua explícita, sem salvar a cada clique: quase toda opção exige reiniciar o servidor.
- Antigravity não tem liga/desliga geral, porque não existe chave para isso: a linha mostra "N de M perfis ativos" e cada perfil tem o seu.
- Opções antigas (legado) só aparecem na busca, ou na seção quando têm valor próprio.
- `Providers.*` gravado por engano aparece na busca como "sem efeito", para poder ser removido.
- `ContextRouting.CharsPerToken` é tratado como segredo só porque o nome termina em "Token"; será corrigido.
