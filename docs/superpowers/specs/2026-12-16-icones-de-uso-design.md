# Ícones de uso configuráveis

Data: 2026-12-16. Desenho aprovado na conversa ("Pode seguir").

## Por quê

Ver na barra lateral só o uso dos provedores que importam, e incluir outros (assinatura ou API) sem mexer no código.

## Como era

- Claude e Codex sempre visíveis, mesmo desligados; Antigravity só com leitura; APIs pagas em um único "$".
- O servidor já conta as cotas grátis de Gemini e OpenRouter e consulta a chave do OpenRouter e o saldo do DeepSeek, mas nada disso vira ícone.
- Um provedor novo exige leitor, rota, signal, anel e texto, cada um em um arquivo.

## Objetivos

- **Escolha:** lista "Ícones de uso" em Configurações, com ordem e modo por ícone: automático, sempre ou nunca. No automático, aparece se o provedor está ligado e tem leitura.
- **Alerta:** ícone oculto de um provedor ligado reaparece enquanto ele estiver pausado, bloqueado ou sem cota.
- **Leituras prontas:** Gemini grátis, OpenRouter e DeepSeek entram na lista. Saldo sem limite aparece em valor, nunca como porcentagem.
- **Medidores próprios:** "Adicionar medidor" com nome, sigla, cor e origem do dado: API (endereço, variável da chave e campos da resposta) ou comando (JSON em formato fixo). Botão "Testar" antes de salvar.
- Estatísticas continua mostrando tudo.

## Fora do escopo

- Medidor próprio não executa tarefas nem influencia o roteamento, o orçamento ou a fila.
- Histórico de cota e "acima do normal" (parte 2 da interface Prumo).
- O resumo de orçamento da barra de abas não muda.

## O que seria um fracasso

- Um ícone oculto esconder que um provedor parou.
- A chave de API aparecer na tela, no log, na configuração ou em uma mensagem de erro.
- A barra lateral esperar por uma leitura lenta.
- A leitura usada pelo roteador mudar por causa desta tela.

## Caminhos considerados

| Caminho | Troca |
| --- | --- |
| Só mostrar e ocultar | Simples, mas provedor novo continua exigindo código |
| **Lista única com medidores configuráveis (escolhido)** | Mais trabalho agora; depois, incluir um provedor é preencher um formulário |
| Plugins | Complexo demais para este uso |

## Decisões minhas (podem ser corrigidas)

- A ordem e o modo dos ícones ficam no navegador, como o tema: valem na hora, sem reiniciar. O app desktop e um navegador guardam escolhas separadas.
- Os medidores ficam na configuração da máquina (`Usage.Meters`) e valem após "Salvar e aplicar".
- As duas coisas ficam em "Limites e cotas", em cartões vizinhos.
- Só o nome da variável de ambiente da chave é guardado, nunca a chave.
- "Testar" só funciona a partir da própria máquina, pois pode executar um comando.
- Um medidor lê a cada 5 minutos por padrão, no mínimo a cada 1 minuto.
- As rotas `/claude/usage`, `/codex/usage` e `/antigravity/usage` continuam existindo.
- Sem novo provedor informado, os dois tipos de medidor são feitos e nenhum modelo pronto de terceiro é incluído.
