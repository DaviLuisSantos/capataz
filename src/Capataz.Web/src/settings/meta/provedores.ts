import type { PartialMeta } from '../types';

export const META: Record<string, PartialMeta> = {
  // Claude Code CLI
  'ClaudeWorker.Model': {
    group: 'Modelos', tier: 'essential', control: 'text',
    label: 'Modelo padrão',
    description: 'Modelo usado pelos workers do Claude Code.',
  },
  'ClaudeWorker.ChatModel': {
    group: 'Modelos', tier: 'essential', control: 'text',
    label: 'Modelo da conversa',
    description: 'Modelo do Claude usado numa conversa sem modelo pedido; vazio = o modelo padrão.',
  },
  'ClaudeWorker.ChatEffort': {
    group: 'Modelos', tier: 'advanced', control: 'text',
    label: 'Esforço da conversa',
    description: 'Esforço usado numa conversa sem esforço pedido (low, medium, high, xhigh ou max); vazio = o padrão do Claude Code.',
  },
  'ClaudeWorker.FallbackModel': {
    group: 'Modelos', tier: 'advanced', control: 'text',
    label: 'Modelo de fallback',
    description: 'Modelo alternativo passado ao Claude Code para quando o modelo padrão não puder atender.',
  },
  'ClaudeWorker.Executable': {
    group: 'Acesso', tier: 'advanced', control: 'text',
    label: 'Executável do Claude Code',
    description: 'Comando ou caminho do programa usado para iniciar o Claude Code.',
  },
  'ClaudeWorker.AllowWebSearch': {
    group: 'Acesso', tier: 'advanced', control: 'switch',
    label: 'Permitir pesquisa na web (conversa/pergunta)',
    description: 'Libera apenas a ferramenta WebSearch no Claude em modo conversa ou pergunta quando ativada na mensagem; WebFetch continua negado.',
  },
  'ClaudeWorker.MaxBudgetUsd': {
    group: 'Limites', tier: 'essential', control: 'currency',
    min: 0, step: 0.25,
    label: 'Teto de gasto por execução',
    description: 'Ao atingir o teto, a execução termina entregando o trabalho parcial para verificação; vazio = sem teto.',
  },
  'ClaudeWorker.MaxTurns': {
    group: 'Limites', tier: 'advanced', control: 'number',
    min: 1, step: 1, unit: 'turnos',
    label: 'Máximo de turnos por execução',
    description: 'Número máximo de turnos do Claude Code em uma execução; vazio = sem limite definido aqui.',
  },
  'ClaudeWorker.TimeoutSeconds': {
    group: 'Limites', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 30, step: 30,
    label: 'Tempo limite por execução',
    description: 'Tempo máximo de uma execução do Claude Code.',
  },
  'ClaudeWorker.Lean': {
    group: 'Desempenho', tier: 'advanced', control: 'switch',
    label: 'Modo enxuto',
    description: 'Inicia o Claude Code na configuração enxuta, com menos contexto adicional.',
  },
  'ClaudeWorker.StablePrefix': {
    group: 'Desempenho', tier: 'advanced', control: 'switch',
    label: 'Prefixo estável do prompt',
    description: 'Mantém o início do prompt igual entre execuções para reaproveitar o cache do provedor.',
  },
  'ClaudeWorker.ResumeSessions': {
    group: 'Desempenho', tier: 'advanced', control: 'switch',
    label: 'Retomar sessão do turno anterior',
    description: 'Quando ativado (padrão), o chat retoma a sessão do agente do turno anterior em vez de começar do zero.',
  },
  'ClaudeWorker.LiveSessions': {
    group: 'Desempenho', tier: 'advanced', control: 'switch',
    label: 'Manter a conversa aberta',
    description: 'Mantém o processo do Claude da conversa vivo entre as mensagens: a próxima resposta não espera o Claude e os MCPs subirem de novo. Precisa de "Retomar sessão do turno anterior".',
  },
  'ClaudeWorker.LiveIdleSeconds': {
    group: 'Desempenho', tier: 'expert', control: 'number',
    label: 'Fechar conversa parada após (s)',
    description: 'Tempo sem mensagem nova até o processo da conversa ser fechado. A próxima mensagem retoma a sessão num processo novo.',
  },
  // OpenAI Codex CLI
  'CodexExecutable': {
    group: 'Acesso', tier: 'advanced', control: 'text',
    label: 'Executável do Codex',
    description: 'Comando ou caminho do programa usado para iniciar o Codex.',
  },
  'CodexUseAppServer': {
    group: 'Desempenho', tier: 'essential', control: 'switch',
    label: 'Usar processo persistente',
    description: 'Roda os workers e a leitura de cota do Codex em um único processo mantido aquecido.',
  },
  'CodexAppServerReuseThreads': {
    group: 'Desempenho', tier: 'advanced', control: 'switch',
    dependsOn: { path: 'CodexUseAppServer' },
    label: 'Reusar conversas no mesmo job',
    description: 'Execuções seguidas do mesmo job, worktree e modelo continuam a mesma conversa e aproveitam o cache.',
  },
  'CodexAppServerIdleSeconds': {
    group: 'Desempenho', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 30, step: 30, dependsOn: { path: 'CodexUseAppServer' },
    label: 'Tempo ocioso do processo persistente',
    description: 'Por quanto tempo o processo do Codex fica vivo sem uso.',
  },
  'CodexPrice.InputPerMillion': {
    group: 'Preços', tier: 'expert', control: 'currency',
    min: 0, step: 0.01, unit: 'US$',
    label: 'Preço de entrada (1M de tokens)',
    description: 'Preço em dólar por milhão de tokens de entrada, usado para estimar o custo equivalente dos workers do Codex.',
  },
  'CodexPrice.CachedInputPerMillion': {
    group: 'Preços', tier: 'expert', control: 'currency',
    min: 0, step: 0.001, unit: 'US$',
    label: 'Preço de entrada em cache (1M de tokens)',
    description: 'Preço em dólar por milhão de tokens de entrada lidos do cache, usado para estimar o custo equivalente dos workers do Codex.',
  },
  'CodexPrice.OutputPerMillion': {
    group: 'Preços', tier: 'expert', control: 'currency',
    min: 0, step: 0.01, unit: 'US$',
    label: 'Preço de saída (1M de tokens)',
    description: 'Preço em dólar por milhão de tokens de saída, usado para estimar o custo equivalente dos workers do Codex.',
  },
  'CodexPrice.PeakMultiplier': {
    group: 'Preços', tier: 'expert', control: 'number',
    min: 0, step: 0.1, unit: 'x',
    label: 'Multiplicador no horário de pico',
    description: 'Fator aplicado aos preços dentro das janelas e dos dias de pico.',
  },
  'CodexPrice.PeakWindowsUtc': {
    group: 'Preços', tier: 'expert', control: 'ordered-list',
    label: 'Janelas de pico (UTC)',
    description: 'Faixas de horário em UTC, no formato HH:mm-HH:mm, em que o multiplicador de pico vale.',
  },
  'CodexPrice.PeakDays': {
    group: 'Preços', tier: 'expert', control: 'ordered-list',
    label: 'Dias de pico',
    description: 'Dias da semana em que as janelas de pico valem.',
  },
  // Google Gemini (REST API)
  // Anthropic (API paga por uso)
  'Anthropic.Enabled': {
    group: 'Acesso', tier: 'essential', control: 'switch',
    label: 'Ativar a API da Anthropic',
    description: 'Libera o Claude pago por uso, com uma chave própria, nas funções em que você o escolher. Não usa a assinatura.',
  },
  'Anthropic.ApiKeyVariable': {
    group: 'Acesso', tier: 'essential', control: 'env-var',
    label: 'Variável de ambiente da chave',
    description: 'Nome da variável de ambiente de onde a chave da API é lida.',
  },
  'Anthropic.MonthlyLimitUsd': {
    group: 'Limites', tier: 'essential', control: 'currency', min: 0, step: 5,
    label: 'Limite de gasto por mês (US$)',
    description: 'Ao chegar nele, nenhuma chamada nova começa até o mês virar (UTC). Vazio = sem limite.',
  },
  'Anthropic.MaxRunUsd': {
    group: 'Limites', tier: 'essential', control: 'currency', min: 0, step: 1,
    label: 'Limite por execução de código (US$)',
    description: 'A execução para ao chegar neste valor. Vazio = até o limite do mês.',
  },
  'Anthropic.AutoSelectModel': {
    group: 'Modelos', tier: 'essential', control: 'switch',
    label: 'Escolher o modelo pela tarefa',
    description: 'Usa o modelo rápido, o equilibrado ou o principal conforme a tarefa; desligado = sempre o principal.',
  },
  'Anthropic.FastModel': {
    group: 'Modelos', tier: 'essential', control: 'text',
    label: 'Modelo rápido',
    description: 'Modelo do nível rápido; vazio = o modelo principal. O modelo dos textos curtos, quando definido, toma o lugar dele.',
  },
  'Anthropic.BalancedModel': {
    group: 'Modelos', tier: 'essential', control: 'text',
    label: 'Modelo equilibrado',
    description: 'Modelo do nível equilibrado; vazio = o modelo principal.',
  },
  'Anthropic.Model': {
    group: 'Modelos', tier: 'essential', control: 'text',
    label: 'Modelo principal (forte)',
    description: 'Modelo do nível forte; é o único usado quando a escolha pela tarefa está desligada, salvo o dos textos curtos.',
  },
  'Anthropic.TextModel': {
    group: 'Modelos', tier: 'advanced', control: 'text',
    label: 'Modelo dos textos curtos',
    description: 'Modelo do roteador, dos títulos, da memória, das instruções e do nível rápido; vazio = o modelo rápido, ou o principal nos textos curtos quando a escolha pela tarefa está desligada.',
  },
  'Gemini.Enabled': {
    group: 'Acesso', tier: 'essential', control: 'switch',
    label: 'Ativar Google Gemini',
    description: 'Habilita o uso da API do Google Gemini.',
  },
  'Gemini.ApiKeyVariable': {
    group: 'Acesso', tier: 'essential', control: 'env-var',
    label: 'Variável de ambiente da chave',
    description: 'Nome da variável de ambiente de onde a chave da API do Gemini é lida.',
  },
  'Gemini.BaseUrl': {
    group: 'Acesso', tier: 'expert', control: 'url',
    label: 'Endereço da API',
    description: 'URL base das chamadas à API do Gemini.',
  },
  'Gemini.Model': {
    group: 'Modelos', tier: 'essential', control: 'text',
    label: 'Modelo principal',
    description: 'Modelo do Gemini usado por padrão.',
  },
  'Gemini.ChatModel': {
    group: 'Modelos', tier: 'essential', control: 'text',
    label: 'Modelo da conversa',
    description: 'Modelo do Gemini usado numa conversa sem modelo pedido; vazio = o modelo principal.',
  },
  'Gemini.ModelRotation': {
    group: 'Modelos', tier: 'advanced', control: 'switch',
    label: 'Alternar entre modelos',
    description: 'Quando um modelo falha por um motivo que não é da conta, tenta o próximo da lista.',
  },
  'Gemini.RotationModels': {
    group: 'Modelos', tier: 'advanced', control: 'ordered-list',
    label: 'Modelos da rotação',
    description: 'Modelos tentados, em ordem; vazio = os modelos do plano gratuito, menos os gemma.',
  },
  'Gemini.RouterModel': {
    group: 'Modelos', tier: 'essential', control: 'text',
    label: 'Modelo do roteador',
    description: 'Modelo do Gemini usado nas chamadas de roteamento.',
  },
  'Gemini.CriticModel': {
    group: 'Modelos', tier: 'advanced', control: 'text',
    label: 'Modelo do crítico',
    description: 'Modelo do Gemini usado nas revisões do crítico.',
  },
  'Gemini.ResearchModel': {
    group: 'Modelos', tier: 'advanced', control: 'text',
    label: 'Modelo de pesquisa web',
    description: 'Modelo do Gemini usado nas pesquisas com a Busca do Google.',
  },
  'Gemini.RouterEffort': {
    group: 'Modelos', tier: 'advanced', control: 'segmented',
    choiceLabels: { low: 'Baixo', medium: 'Médio', high: 'Alto' },
    label: 'Raciocínio do roteador',
    description: 'Nível de raciocínio nas chamadas de roteamento; vazio = padrão do modelo.',
  },
  'Gemini.CriticEffort': {
    group: 'Modelos', tier: 'advanced', control: 'segmented',
    choiceLabels: { low: 'Baixo', medium: 'Médio', high: 'Alto' },
    label: 'Raciocínio do crítico',
    description: 'Nível de raciocínio nas chamadas do crítico; vazio = padrão do modelo.',
  },
  'Gemini.FreeTierOnly': {
    group: 'Limites', tier: 'essential', control: 'switch',
    label: 'Somente modelos gratuitos',
    description: 'Só envia à API os modelos da lista gratuita, para evitar cobrança acidental no AI Studio.',
  },
  'Gemini.FreeModels': {
    group: 'Limites', tier: 'advanced', control: 'ordered-list',
    dependsOn: { path: 'Gemini.FreeTierOnly' },
    label: 'Modelos permitidos no modo gratuito',
    description: 'Modelos atendidos pelo plano gratuito, comparados pelo início do nome, sem diferenciar maiúsculas.',
  },
  'Gemini.FreeLimits.gemini-4-hydrogen.RequestsPerMinute': {
    group: 'Limites', tier: 'expert', control: 'number',
    min: 1, step: 1, unit: 'req/min',
    label: 'Gemini 4 Hydrogen: requisições por minuto',
    description: 'Limite de requisições por minuto deste modelo no plano gratuito.',
  },
  'Gemini.FreeLimits.gemini-4-hydrogen.TokensPerMinute': {
    group: 'Limites', tier: 'expert', control: 'number',
    min: 1, step: 1000, unit: 'tokens/min',
    label: 'Gemini 4 Hydrogen: tokens por minuto',
    description: 'Limite de tokens por minuto deste modelo no plano gratuito.',
  },
  'Gemini.FreeLimits.gemini-4-hydrogen.RequestsPerDay': {
    group: 'Limites', tier: 'expert', control: 'number',
    min: 1, step: 1, unit: 'req/dia',
    label: 'Gemini 4 Hydrogen: requisições por dia',
    description: 'Limite de requisições por dia deste modelo no plano gratuito.',
  },
  'Gemini.TimeoutSeconds': {
    group: 'Limites', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 30, step: 30,
    label: 'Tempo limite por chamada',
    description: 'Tempo máximo de espera por uma chamada ao Gemini.',
  },
  'Gemini.FirstAnswerSeconds': {
    group: 'Limites', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 0, step: 5,
    label: 'Espera pela primeira resposta',
    description: 'Quanto tempo uma chamada em streaming espera a primeira resposta quando há outro modelo para tentar; 0 = sem limite próprio.',
  },
  'Gemini.Price.InputPerMillion': {
    group: 'Preços', tier: 'expert', control: 'currency',
    min: 0, step: 0.01, unit: 'US$',
    label: 'Preço de entrada (1M de tokens)',
    description: 'Preço em dólar por milhão de tokens de entrada, usado para estimar o custo do Gemini.',
  },
  'Gemini.Price.CachedInputPerMillion': {
    group: 'Preços', tier: 'expert', control: 'currency',
    min: 0, step: 0.001, unit: 'US$',
    label: 'Preço de entrada em cache (1M de tokens)',
    description: 'Preço em dólar por milhão de tokens de entrada lidos do cache, usado para estimar o custo do Gemini.',
  },
  'Gemini.Price.OutputPerMillion': {
    group: 'Preços', tier: 'expert', control: 'currency',
    min: 0, step: 0.01, unit: 'US$',
    label: 'Preço de saída (1M de tokens)',
    description: 'Preço em dólar por milhão de tokens de saída, usado para estimar o custo do Gemini.',
  },
  'Gemini.Price.PeakMultiplier': {
    group: 'Preços', tier: 'expert', control: 'number',
    min: 0, step: 0.1, unit: 'x',
    label: 'Multiplicador no horário de pico',
    description: 'Fator aplicado aos preços dentro das janelas e dos dias de pico.',
  },
  'Gemini.Price.PeakWindowsUtc': {
    group: 'Preços', tier: 'expert', control: 'ordered-list',
    label: 'Janelas de pico (UTC)',
    description: 'Faixas de horário em UTC, no formato HH:mm-HH:mm, em que o multiplicador de pico vale.',
  },
  'Gemini.Price.PeakDays': {
    group: 'Preços', tier: 'expert', control: 'ordered-list',
    label: 'Dias de pico',
    description: 'Dias da semana em que as janelas de pico valem.',
  },
  // OpenRouter
  'OpenRouter.Enabled': {
    group: 'Acesso', tier: 'essential', control: 'switch',
    label: 'Ativar OpenRouter',
    description: 'Habilita o uso da API do OpenRouter.',
  },
  'OpenRouter.ApiKeyVariable': {
    group: 'Acesso', tier: 'essential', control: 'env-var',
    label: 'Variável de ambiente da chave',
    description: 'Nome da variável de ambiente de onde a chave do OpenRouter é lida.',
  },
  'OpenRouter.BaseUrl': {
    group: 'Acesso', tier: 'expert', control: 'url',
    label: 'Endereço da API',
    description: 'URL base das chamadas à API do OpenRouter.',
  },
  'OpenRouter.Models': {
    group: 'Modelos', tier: 'essential', control: 'ordered-list',
    label: 'Fila de modelos',
    description: 'Modelos tentados em ordem; o próximo entra quando um está indisponível ou com limite de taxa.',
  },
  'OpenRouter.RouterModel': {
    group: 'Modelos', tier: 'advanced', control: 'text',
    label: 'Modelo do roteador',
    description: 'Modelo do OpenRouter usado nas chamadas de roteamento.',
  },
  'OpenRouter.CriticModel': {
    group: 'Modelos', tier: 'advanced', control: 'text',
    label: 'Modelo do crítico',
    description: 'Modelo do OpenRouter usado nas revisões do crítico.',
  },
  'OpenRouter.VisionModels': {
    group: 'Modelos', tier: 'advanced', control: 'ordered-list',
    label: 'Modelos que aceitam imagem',
    description: 'Chamadas com imagem só vão a um destes modelos; vazio, o OpenRouter não recebe imagens.',
  },
  'OpenAiCompatible.groq.VisionModels': {
    tier: 'advanced', control: 'ordered-list',
    label: 'Modelos que aceitam imagem',
    description: 'Chamadas com imagem só vão a um destes modelos; vazio, o Groq não recebe imagens.',
  },
  'OpenAiCompatible.cerebras.VisionModels': {
    tier: 'advanced', control: 'ordered-list',
    label: 'Modelos que aceitam imagem',
    description: 'Chamadas com imagem só vão a um destes modelos; vazio, o Cerebras não recebe imagens.',
  },
  'OpenAiCompatible.nvidia.VisionModels': {
    tier: 'advanced', control: 'ordered-list',
    label: 'Modelos que aceitam imagem',
    description: 'Chamadas com imagem só vão a um destes modelos; vazio, o NVIDIA NIM não recebe imagens.',
  },
  'OpenRouter.DailyFreeLimit': {
    group: 'Limites', tier: 'advanced', control: 'number',
    min: 1, unit: 'req/dia',
    label: 'Limite diário gratuito',
    description: 'Quantidade de requisições gratuitas por dia considerada disponível na conta.',
  },
  'OpenRouter.MaxRequestsPerMinute': {
    group: 'Limites', tier: 'advanced', control: 'number',
    min: 1, unit: 'req/min',
    label: 'Limite por minuto',
    description: 'Máximo de requisições por minuto enviadas ao OpenRouter.',
  },
  'OpenRouter.SyncKeyEndpoint': {
    group: 'Limites', tier: 'advanced', control: 'switch',
    label: 'Ler a cota direto da conta',
    description: 'Sincroniza a cota usada e a restante com os dados da chave no OpenRouter.',
  },
  'OpenRouter.TimeoutSeconds': {
    group: 'Limites', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 30, step: 30,
    label: 'Tempo limite por chamada',
    description: 'Tempo máximo de espera por uma chamada ao OpenRouter.',
  },
  // Ollama
  'Ollama.Enabled': {
    group: 'Acesso', tier: 'essential', control: 'switch',
    label: 'Ativar Ollama local',
    description: 'Habilita o uso de um servidor Ollama para tarefas curtas e de baixo custo.',
  },
  'Ollama.BaseUrl': {
    group: 'Acesso', tier: 'essential', control: 'url',
    label: 'Endereço do servidor Ollama',
    description: 'URL onde o servidor Ollama responde.',
  },
  'Ollama.Model': {
    group: 'Modelos', tier: 'essential', control: 'text',
    label: 'Modelo padrão',
    description: 'Modelo do Ollama usado nas chamadas.',
  },
  'Ollama.Think': {
    group: 'Modelos', tier: 'advanced', control: 'switch',
    label: 'Modo de raciocínio',
    description: 'Liga o modo de raciocínio (think) nas chamadas ao Ollama.',
  },
  'Ollama.TimeoutSeconds': {
    group: 'Limites', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 5, step: 5,
    label: 'Tempo limite por chamada',
    description: 'Tempo máximo de espera por uma resposta do Ollama.',
  },
  'Ollama.KeepAlive': {
    group: 'Desempenho', tier: 'advanced', control: 'text',
    placeholder: '5m',
    label: 'Tempo do modelo em memória',
    description: 'Por quanto tempo o Ollama mantém o modelo carregado depois de uma chamada.',
  },
  'Ollama.NumCtx': {
    group: 'Desempenho', tier: 'advanced', control: 'number',
    min: 1024, step: 1024, unit: 'tokens',
    label: 'Janela de contexto',
    description: 'Tamanho da janela de contexto pedida ao Ollama.',
  },
  // OpenCode CLI
  'OpenCode.Enabled': {
    group: 'Acesso', tier: 'essential', control: 'switch',
    label: 'Ativar OpenCode',
    description: 'Habilita o worker que roda pelo OpenCode CLI.',
  },
  'OpenCode.Executable': {
    group: 'Acesso', tier: 'advanced', control: 'text',
    label: 'Executável do OpenCode',
    description: 'Comando ou caminho do programa usado para iniciar o OpenCode.',
  },
  'OpenCode.Arguments': {
    group: 'Acesso', tier: 'expert', control: 'ordered-list',
    label: 'Argumentos extras',
    description: 'Argumentos adicionais passados ao OpenCode.',
  },
  'OpenCode.Models': {
    group: 'Modelos', tier: 'essential', control: 'ordered-list',
    label: 'Modelos em ordem de tentativa',
    description: 'Modelos usados pelo OpenCode, tentados na ordem da lista.',
  },
  'OpenCode.TimeoutSeconds': {
    group: 'Limites', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 30, step: 30,
    label: 'Tempo limite por execução',
    description: 'Tempo máximo de uma execução do OpenCode.',
  },
  'OpenCode.IdleTimeoutSeconds': {
    group: 'Limites', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 0, step: 30,
    label: 'Tempo máximo sem resposta',
    description: 'Se um modelo fica esse tempo sem produzir saída, o próximo da lista assume; 0 = desligado.',
  },
  'OpenCode.FirstOutputTimeoutSeconds': {
    group: 'Limites', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 0, step: 10,
    label: 'Tempo máximo até a primeira resposta',
    description: 'Se um modelo não começa a responder nesse tempo, o próximo da lista assume; 0 = vale o tempo máximo sem resposta.',
  },
  'OpenCode.MaxContextTokens': {
    group: 'Limites', tier: 'expert', control: 'number',
    min: 1024, step: 1024, unit: 'tokens',
    label: 'Contexto máximo',
    description: 'Tamanho de contexto, em tokens, considerado para os modelos do OpenCode.',
  },
  // Free models over HTTP
  'FreeHttp.Enabled': {
    group: 'Worker HTTP', tier: 'essential', control: 'switch',
    label: 'Ativar o worker HTTP',
    description: 'Liga o worker free-http, que chama os modelos gratuitos direto pela API, sem CLI. É uma alternativa ao OpenCode.',
  },
  'FreeHttp.Models': {
    group: 'Worker HTTP', tier: 'essential', control: 'ordered-list',
    label: 'Modelos em ordem de tentativa',
    description: 'Cada um como provedor/modelo. O provedor é openrouter ou um dos compatíveis com a OpenAI, ligado e com chave. Do OpenRouter, só modelos gratuitos.',
  },
  'FreeHttp.TimeoutSeconds': {
    group: 'Worker HTTP', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 30, step: 30,
    label: 'Tempo limite por execução',
    description: 'Tempo máximo de uma execução do worker HTTP.',
  },
  'FreeHttp.MaxTurns': {
    group: 'Worker HTTP', tier: 'advanced', control: 'number',
    min: 1, step: 5,
    label: 'Máximo de respostas por execução',
    description: 'Quantas respostas uma execução pode pedir aos modelos. No limite, o que já mudou é mantido e vai para a verificação.',
  },
  'FreeHttp.FirstTokenTimeoutSeconds': {
    group: 'Worker HTTP', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 0, step: 5,
    label: 'Tempo máximo até o início da resposta',
    description: 'Se um modelo não começa a responder nesse tempo, o próximo da lista assume; 0 = vale o tempo máximo de silêncio.',
  },
  'FreeHttp.InterTokenTimeoutSeconds': {
    group: 'Worker HTTP', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 0, step: 5,
    label: 'Silêncio máximo no meio da resposta',
    description: 'Se um modelo para de responder por esse tempo, o próximo da lista assume; 0 = sem limite.',
  },
  'FreeHttp.MaxContextTokens': {
    group: 'Worker HTTP', tier: 'expert', control: 'number',
    min: 1024, step: 1024, unit: 'tokens',
    label: 'Contexto máximo',
    description: 'Tamanho de contexto, em tokens, considerado para os modelos do worker HTTP. Perto dele, os resultados antigos das ferramentas saem da conversa.',
  },
  'FreeHttp.HarnessProfile': {
    group: 'Worker HTTP', tier: 'advanced', control: 'select',
    label: 'Ajuda nas ferramentas',
    description: 'compact-anchored: edita por número de linha com conferência e compila depois de cada rodada de edições. frontier: edita por trecho exato e só compila quando o modelo pede.',
  },
  'FreeHttp.FrontierFamilies': {
    group: 'Worker HTTP', tier: 'expert', control: 'ordered-list',
    label: 'Famílias que usam sempre o frontier',
    description: 'Famílias de modelo (openai, google, qwen...) que recebem o perfil frontier, seja qual for a opção acima.',
  },
  // DeepSeek
  'Dsh.Model': {
    group: 'Modelos', tier: 'essential', control: 'text',
    label: 'Modelo padrão',
    description: 'Modelo usado pelos workers do DeepSeek.',
  },
  'Dsh.Executable': {
    group: 'Acesso', tier: 'advanced', control: 'text',
    label: 'Executável do DeepSeek',
    description: 'Comando ou caminho do programa usado para iniciar o worker do DeepSeek.',
  },
  'Dsh.ApiKeyVariable': {
    group: 'Acesso', tier: 'essential', control: 'env-var',
    label: 'Variável de ambiente da chave',
    description: 'Nome da variável de ambiente com a chave do DeepSeek; sem ela o saldo não é lido.',
  },
  'Dsh.BalanceUrl': {
    group: 'Acesso', tier: 'expert', control: 'url',
    dependsOn: { path: 'Dsh.CheckBalance' },
    label: 'Endereço de consulta do saldo',
    description: 'URL consultada para ler o saldo da conta DeepSeek.',
  },
  'Dsh.CheckBalance': {
    group: 'Limites', tier: 'essential', control: 'switch',
    label: 'Checar saldo antes de rodar',
    description: 'Lê o saldo antes de oferecer ou iniciar o DeepSeek; conta sem saldo fica de fora.',
  },
  'Dsh.MinBalance': {
    group: 'Limites', tier: 'advanced', control: 'currency',
    min: 0, step: 0.5, dependsOn: { path: 'Dsh.CheckBalance' },
    label: 'Saldo mínimo',
    description: 'Com saldo total igual ou abaixo deste valor, a conta é considerada vazia.',
  },
  'Dsh.BalanceCacheSeconds': {
    group: 'Limites', tier: 'expert', control: 'duration',
    durationUnit: 's', min: 30, step: 30, dependsOn: { path: 'Dsh.CheckBalance' },
    label: 'Validade do saldo lido',
    description: 'Por quanto tempo o saldo lido é reaproveitado antes de uma nova consulta.',
  },
  'Dsh.MaxSteps': {
    group: 'Limites', tier: 'advanced', control: 'number',
    min: 1, step: 5, unit: 'passos',
    label: 'Máximo de passos',
    description: 'Número máximo de passos de uma execução do DeepSeek.',
  },
  'Dsh.Price.InputPerMillion': {
    group: 'Preços', tier: 'expert', control: 'currency',
    min: 0, step: 0.01, unit: 'US$',
    label: 'Preço de entrada (1M de tokens)',
    description: 'Preço em dólar por milhão de tokens de entrada, usado para estimar o custo dos workers do DeepSeek.',
  },
  'Dsh.Price.CachedInputPerMillion': {
    group: 'Preços', tier: 'expert', control: 'currency',
    min: 0, step: 0.001, unit: 'US$',
    label: 'Preço de entrada em cache (1M de tokens)',
    description: 'Preço em dólar por milhão de tokens de entrada lidos do cache, usado para estimar o custo dos workers do DeepSeek.',
  },
  'Dsh.Price.OutputPerMillion': {
    group: 'Preços', tier: 'expert', control: 'currency',
    min: 0, step: 0.01, unit: 'US$',
    label: 'Preço de saída (1M de tokens)',
    description: 'Preço em dólar por milhão de tokens de saída, usado para estimar o custo dos workers do DeepSeek.',
  },
  'Dsh.Price.PeakMultiplier': {
    group: 'Preços', tier: 'expert', control: 'number',
    min: 0, step: 0.1, unit: 'x',
    label: 'Multiplicador no horário de pico',
    description: 'Fator aplicado aos preços dentro das janelas e dos dias de pico.',
  },
  'Dsh.Price.PeakWindowsUtc': {
    group: 'Preços', tier: 'expert', control: 'ordered-list',
    label: 'Janelas de pico (UTC)',
    description: 'Faixas de horário em UTC, no formato HH:mm-HH:mm, em que o multiplicador de pico vale.',
  },
  'Dsh.Price.PeakDays': {
    group: 'Preços', tier: 'expert', control: 'ordered-list',
    label: 'Dias de pico',
    description: 'Dias da semana em que as janelas de pico valem.',
  },
  // GitHub Copilot CLI
  'Copilot.Enabled': {
    group: 'Acesso', tier: 'essential', control: 'switch',
    label: 'Ativar GitHub Copilot',
    description: 'Habilita o worker que roda pelo GitHub Copilot CLI.',
  },
  'Copilot.Executable': {
    group: 'Acesso', tier: 'advanced', control: 'text',
    label: 'Executável do Copilot',
    description: 'Comando ou caminho do programa usado para iniciar o Copilot.',
  },
  'Copilot.Arguments': {
    group: 'Acesso', tier: 'expert', control: 'ordered-list',
    label: 'Argumentos extras',
    description: 'Argumentos adicionais passados ao Copilot ao iniciá-lo.',
  },
  'Copilot.Model': {
    group: 'Modelos', tier: 'essential', control: 'text',
    placeholder: 'auto',
    label: 'Modelo',
    description: 'Modelo pedido ao Copilot; vazio deixa a escolha com o próprio Copilot.',
  },
  'Copilot.MaxAiCredits': {
    group: 'Limites', tier: 'advanced', control: 'number',
    min: 30, step: 10, unit: 'créditos',
    label: 'Créditos de IA por execução',
    description: 'Teto de créditos de IA por execução (mínimo de 30); vazio = sem teto.',
  },
  'Copilot.TimeoutSeconds': {
    group: 'Limites', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 30, step: 30,
    label: 'Tempo limite por execução',
    description: 'Tempo máximo de uma execução do Copilot.',
  },
  // Antigravity
  'Antigravity.Executable': {
    group: 'Acesso', tier: 'advanced', control: 'text',
    label: 'Executável do Antigravity',
    description: 'Comando ou caminho do programa usado para iniciar o Antigravity.',
  },
  'Antigravity.TimeoutSeconds': {
    group: 'Limites', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 30, step: 30,
    label: 'Tempo limite por execução',
    description: 'Tempo máximo de uma execução do Antigravity.',
  },
  'Antigravity.Pooled': {
    group: 'Desempenho', tier: 'essential', control: 'switch',
    label: 'Manter processos aquecidos',
    description: 'Mantém um processo aberto por perfil entre execuções, para a resposta começar mais rápido.',
  },
  'Antigravity.IdleSeconds': {
    group: 'Desempenho', tier: 'advanced', control: 'duration',
    durationUnit: 's', min: 30, step: 30, dependsOn: { path: 'Antigravity.Pooled' },
    label: 'Tempo ocioso dos processos',
    description: 'Por quanto tempo um processo aquecido fica vivo sem uso.',
  },
  'Gemini.FirstTokenTimeoutSeconds': { group: 'Limites', tier: 'advanced', control: 'duration', label: 'Espera pelo primeiro token', description: 'Quanto tempo uma chamada espera o primeiro pedaço da resposta antes de tentar outra coisa; 0, sem limite próprio.', durationUnit: 's', min: 0, step: 5 },
  'OpenRouter.FirstTokenTimeoutSeconds': { group: 'Limites', tier: 'advanced', control: 'duration', label: 'Espera pelo primeiro token', description: 'Quanto tempo uma chamada espera o primeiro pedaço da resposta antes de tentar outra coisa; 0, sem limite próprio.', durationUnit: 's', min: 0, step: 5 },
  'OpenRouter.SseFirstTokenTimeoutSeconds': { group: 'Limites', tier: 'advanced', control: 'duration', label: 'Espera pelo primeiro token na CLI', description: 'Quanto tempo um modelo gratuito usado pelo OpenCode pode levar para começar a responder antes de outro ser tentado; 0, vale o limite abaixo.' },
  'OpenRouter.SseInterTokenTimeoutSeconds': { group: 'Limites', tier: 'advanced', control: 'duration', label: 'Silêncio no meio da resposta', description: 'Quanto tempo um modelo gratuito usado pelo OpenCode pode parar no meio da resposta antes de ser cortado e outro ser tentado; 0, sem limite.' },
  'OpenRouter.FallbackModels': { group: 'Modelos', tier: 'advanced', label: 'Modelos para o OpenRouter trocar', description: 'Modelos gratuitos que o próprio OpenRouter usa quando o pedido pelo OpenCode não responde. No máximo dois são enviados.' },
};
