# API da Anthropic como provedor

**Intenção:** usar o Claude pago por uso, com chave própria, sem mexer no provedor `claude`, que continua só na assinatura.

- Provedor `anthropic`, desligado por padrão. Tela de provedores: interruptor, chave, limite por mês e limite por execução.
- Funções: planejar, revisar, rotear, títulos, memória e instruções (SDK oficial `Anthropic`); código, pela CLI do Claude Code,
  em que só aquele processo recebe a chave.
- Só trabalha onde foi escolhido. Como worker, entra na escolha automática apenas se estiver em `Router:Order`.
- Limite: cada chamada reserva o máximo que pode custar antes de sair e acerta pelo custo real. O que não cabe não sai. O total do
  mês (UTC) fica em `anthropic-spend.json`, na pasta de dados.

**Abordagens:** trocar o login do `claude` por chave (misturaria assinatura e cobrança); compatibilidade com OpenAI (perde
custo por tentativa e saída estruturada); provedor separado com o SDK oficial (escolhida).
