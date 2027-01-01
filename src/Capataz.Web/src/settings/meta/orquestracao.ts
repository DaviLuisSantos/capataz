import type { PartialMeta } from '../types';

const PLAN = 'Planejamento';
const EXPLORE = 'Exploração e pesquisa';
const REUSE = 'Reuso de planos';
const CRITIC = 'Crítico';
const ADVISOR = 'Advisor';
const QUESTIONS = 'Perguntas do worker';
const SCOUT = 'Scout';
const REPRO = 'Teste de reprodução';
const STRENGTH = 'Força dos testes';
const RACE = 'Corrida';
const COSTS = 'Custos e limites';
const VISUAL = 'Crítico visual';
const TEXT = 'Crítico de texto';
const KINDS = 'Ferramentas por tipo de entrega';

const primer = { path: 'Lead.Primer' };
const reuse = { path: 'Lead.ReusePlans' };
const web = { path: 'Lead.WebResearch' };
const repoMap = { path: 'Lead.RepoMap' };
const critic = { path: 'Critic.Enabled' };
const advisor = { path: 'Advisor.Enabled' };
const questions = { path: 'WorkerQuestions.Enabled' };
const scout = { path: 'Scout.Enabled' };
const strength = { path: 'TestStrength.Enabled' };
const wave = { path: 'WaveReview.Enabled' };
const visual = { path: 'VisualCritic.Enabled' };
const text = { path: 'TextCritic.Enabled' };

const EFFORT_LABELS = {
  none: 'Nenhum', minimal: 'Mínimo', low: 'Baixo', medium: 'Médio', high: 'Alto', xhigh: 'Muito alto', max: 'Máximo',
};

export const META: Record<string, PartialMeta> = {
  'Team.Profiles': { group: PLAN, tier: 'advanced', control: 'json', label: 'Perfis de equipe', description: 'Equipes nomeadas com modo seed ou captain, membros, papéis e tarefas iniciais. O repositório pode sobrescrever os perfis em .capataz.json.' },
  'Team.ToolPolicies': { group: PLAN, tier: 'advanced', control: 'json', label: 'Ferramentas por papel', description: 'Listas de ferramentas permitidas e negadas por papel na equipe. As negações têm prioridade.' },
  // Planejamento
  'Lead.Provider': { group: PLAN, tier: 'essential', control: 'segmented', label: 'Quem planeja (Lead)', description: 'O Lead é o agente que divide o pedido em etapas antes da execução; aqui se escolhe o provedor dele.' },
  'Lead.Fallback': { group: PLAN, tier: 'essential', control: 'select', label: 'Planejador reserva', description: 'Provedor que planeja quando o orçamento recusa a chamada ao Claude; vazio, não há reserva.' },
  'Lead.EscalationProvider': { group: PLAN, tier: 'essential', control: 'select', label: 'Planejador na segunda tentativa', description: 'Provedor usado a partir da segunda tentativa de planejar, se a primeira não serviu.' },
  'Lead.Model': { group: PLAN, tier: 'essential', control: 'text', label: 'Modelo do planejador', description: 'Modelo que o Lead usa para escrever o plano.' },
  'Lead.Effort': { group: PLAN, tier: 'essential', control: 'select', label: 'Esforço do planejador', description: 'Quanto o modelo do Lead raciocina antes de entregar o plano.', choiceLabels: EFFORT_LABELS },
  'Lead.EscalationModel': { group: PLAN, tier: 'advanced', control: 'text', label: 'Modelo na segunda tentativa', description: 'Modelo usado da segunda tentativa de planejamento em diante.' },
  'Lead.EscalatePriorFailure': { group: PLAN, tier: 'advanced', control: 'switch', label: 'Escalar logo após falha sem plano', description: 'Ao planejar um job que já falhou rodando direto, começa pelo planejador da segunda tentativa.' },
  'Lead.EscalateSkipPlanFailures': { group: PLAN, tier: 'advanced', control: 'switch', label: 'Escalar se a execução direta falhar', description: 'Permite escalar um job de mudança que pulou o planejamento e falhou.' },
  'Lead.AutoSkipPlan': { group: PLAN, tier: 'advanced', control: 'switch', label: 'Pular plano em mudanças triviais', description: 'Um classificador decide se o job vai direto, sem planejamento, quando o pedido não diz.' },
  'Lead.PlanSkipSignals': { group: PLAN, tier: 'advanced', control: 'switch', label: 'Exigir sinais extras para pular o plano', description: 'Uma mudança curta só pula o plano se o repositório já for conhecido e o pedido não trouxer dependência nova.' },
  'Lead.KnownProjectMinJobs': { group: PLAN, tier: 'expert', control: 'number', label: 'Jobs para o repositório ser conhecido', description: 'Quantos jobs de mudança aprovados um repositório precisa para contar como conhecido.', min: 0, step: 1, unit: 'jobs' },
  'Lead.KnownProjectDays': { group: PLAN, tier: 'expert', control: 'duration', durationUnit: 'd', label: 'Janela do repositório conhecido', description: 'Até quantos dias atrás os jobs aprovados contam para o repositório ser conhecido.', min: 0, step: 1 },
  'Lead.CodexModel': { group: PLAN, tier: 'advanced', control: 'text', label: 'Modelo do planejador no Codex', description: 'Modelo usado quando quem planeja é o Codex.' },
  'Lead.GeminiModel': { group: PLAN, tier: 'advanced', control: 'text', label: 'Modelo do planejador no Gemini', description: 'Modelo usado quando quem planeja é o Gemini; vazio, vale o modelo padrão do Gemini.' },
  'Lead.DshModel': { group: PLAN, tier: 'advanced', control: 'text', label: 'Modelo do planejador no Dsh', description: 'Modelo DeepSeek usado quando quem planeja é o Dsh.' },
  'Lead.FallbackModel': { group: PLAN, tier: 'advanced', control: 'text', label: 'Modelo reserva do Claude', description: 'Modelo passado ao Claude como alternativa ao modelo escolhido.' },
  'Lead.Executable': { group: PLAN, tier: 'expert', control: 'text', label: 'Executável do planejador', description: 'Comando usado para chamar o Claude como planejador.' },
  'Lead.Lean': { group: PLAN, tier: 'expert', control: 'switch', label: 'Planejar em modo seguro', description: 'Roda o Claude planejador com a opção --safe-mode.' },
  'Lead.ExcludeDynamicSections': { group: PLAN, tier: 'expert', control: 'switch', label: 'Omitir seções dinâmicas do prompt', description: 'Roda o planejador com --exclude-dynamic-system-prompt-sections.' },
  'Lead.GeminiGoogleSearch': { group: PLAN, tier: 'advanced', control: 'switch', label: 'Gemini pode usar a busca Google', description: 'Permite ao planejador Gemini consultar a busca do Google quando precisar.' },

  // Exploração e pesquisa
  'Lead.Explorer': { group: EXPLORE, tier: 'essential', control: 'select', label: 'Explorar o código antes de planejar', description: 'Worker que lê o projeto e aponta arquivos, testes e riscos ao Lead antes do plano; vazio, desligado.' },
  'Lead.WebResearch': { group: EXPLORE, tier: 'essential', control: 'switch', label: 'Pesquisar na web antes de planejar', description: 'Quando o pedido cita APIs, SDKs ou versões externas, pesquisa com o Gemini antes de planejar.' },
  'Lead.WebResearchMaxChars': { group: EXPLORE, tier: 'advanced', control: 'number', label: 'Tamanho máximo da pesquisa web', description: 'Quantos caracteres da pesquisa web entram no prompt do planejador.', min: 0, step: 500, unit: 'caracteres', dependsOn: web },
  'Lead.ExplorerTrialRate': { group: EXPLORE, tier: 'advanced', control: 'ratio', label: 'Fração dos jobs com exploração', description: 'Parcela sorteada dos jobs planejados que passa pela exploração, para comparar com e sem ela.', min: 0, max: 1, step: 0.05 },
  'Lead.ExplorerSingleShot': { group: EXPLORE, tier: 'advanced', control: 'switch', label: 'Planejar só com o relato da exploração', description: 'A primeira tentativa de plano roda sem ferramentas, com o relato da exploração; se falhar, volta a tê-las.' },
  'Lead.ExplorerMaxHandoffChars': { group: EXPLORE, tier: 'expert', control: 'number', label: 'Tamanho máximo do relato', description: 'Quantos caracteres do relato da exploração entram no prompt do planejador.', min: 0, step: 500, unit: 'caracteres' },
  'Lead.ExplorerMaxContextChars': { group: EXPLORE, tier: 'expert', control: 'number', label: 'Máximo de trechos de arquivos', description: 'Quantos caracteres de trechos dos arquivos apontados são lidos para planejar sem ferramentas.', min: 0, step: 1000, unit: 'caracteres' },
  'Lead.RepoMap': { group: EXPLORE, tier: 'advanced', control: 'switch', label: 'Enviar mapa do repositório', description: 'Inclui um mapa dos arquivos do repositório no prompt do planejador.' },
  'Lead.RepoMapSymbols': { group: EXPLORE, tier: 'expert', control: 'switch', label: 'Incluir símbolos no mapa', description: 'Acrescenta ao mapa um resumo dos símbolos públicos, quando a lista de arquivos cabe no limite.', dependsOn: repoMap },
  'Lead.RepoMapMaxChars': { group: EXPLORE, tier: 'expert', control: 'number', label: 'Tamanho máximo do mapa', description: 'Limite de caracteres do mapa do repositório enviado ao planejador.', min: 0, step: 1000, unit: 'caracteres', dependsOn: repoMap },

  // Reuso de planos
  'Lead.ReusePlans': { group: REUSE, tier: 'essential', control: 'switch', label: 'Reusar planos de jobs idênticos', description: 'Aproveita o plano de um job com o mesmo pedido, commit, workers e modelo, sem chamar o Lead de novo.' },
  'Lead.ReusePlanDays': { group: REUSE, tier: 'advanced', control: 'duration', durationUnit: 'd', label: 'Validade de um plano reusável', description: 'Até quantos dias atrás um plano pode ser reaproveitado.', min: 0, step: 1, dependsOn: reuse },
  'Lead.Primer': { group: REUSE, tier: 'essential', control: 'switch', label: 'Sessão base em cache (Claude)', description: 'Envia a parte fixa do prompt uma vez por commit e cada planejamento parte dela, lendo do cache.' },
  'Lead.PrimerTtlMinutes': { group: REUSE, tier: 'advanced', control: 'duration', durationUnit: 'm', label: 'Validade da sessão base', description: 'Por quantos minutos a sessão base é reusada; mantenha abaixo da duração do cache de prompt.', min: 0, step: 5, dependsOn: primer },
  'Lead.StablePrefix': { group: REUSE, tier: 'expert', control: 'switch', label: 'Manter o início do prompt estável', description: 'Mantém o começo do prompt igual entre execuções para o cache do provedor ser reaproveitado.' },
  'Lead.StreamPlan': { group: REUSE, tier: 'expert', control: 'switch', label: 'Começar antes de o plano terminar', description: 'Lê o plano enquanto o Claude o escreve e já inicia as subtarefas independentes que ficarem prontas.' },

  // Crítico
  'Critic.Enabled': { group: CRITIC, tier: 'essential', control: 'switch', label: 'Revisar o resultado com o Crítico', description: 'O Crítico é um segundo agente que confere o diff contra o pedido, para achar requisito faltando.' },
  'Critic.Provider': { group: CRITIC, tier: 'essential', control: 'select', label: 'Quem faz a revisão', description: 'Provedor usado pelo Crítico.', dependsOn: critic },
  'Critic.FallbackProvider': { group: CRITIC, tier: 'essential', control: 'select', label: 'Revisor reserva', description: 'Provedor alternativo do Crítico, para quando o principal não atende.', dependsOn: critic },
  'Critic.AutoRepairBlocking': { group: CRITIC, tier: 'essential', control: 'switch', label: 'Corrigir achados graves sozinho', description: 'Quando o Crítico aponta um problema bloqueante, o reparo automático tenta corrigir.', dependsOn: critic },
  'Critic.Model': { group: CRITIC, tier: 'advanced', control: 'text', label: 'Modelo do Crítico', description: 'Modelo usado na revisão do diff.', dependsOn: critic },
  'Critic.MaxDiffChars': { group: CRITIC, tier: 'advanced', control: 'number', label: 'Tamanho de cada parte revisada', description: 'Quantos caracteres do diff vão em cada chamada ao Crítico. Um diff maior é revisado em até 8 partes.', min: 2000, step: 2000, unit: 'caracteres', dependsOn: critic },
  'Critic.Executable': { group: CRITIC, tier: 'expert', control: 'text', label: 'Executável do Crítico', description: 'Comando usado para chamar o provedor do Crítico.', dependsOn: critic },
  'WaveReview.Enabled': { group: CRITIC, tier: 'advanced', control: 'switch', label: 'Revisar entre ondas de subtarefas', description: 'Faz uma revisão intermediária por onda de subtarefas, sem esperar o job inteiro terminar.' },
  'WaveReview.MinSubtasks': { group: CRITIC, tier: 'expert', control: 'number', label: 'Mínimo de subtarefas para revisar', description: 'A revisão entre ondas só roda em jobs com pelo menos esse número de subtarefas.', min: 0, step: 1, unit: 'subtarefas', dependsOn: wave },

  // Crítico visual
  'VisualCritic.Enabled': { group: VISUAL, tier: 'essential', control: 'switch', label: 'Revisar o visual da entrega', description: 'Em trabalhos que geram imagem ou vídeo, um modelo olha os quadros e aponta problemas visuais.' },
  'VisualCritic.Provider': { group: VISUAL, tier: 'essential', control: 'select', label: 'Quem olha as imagens', description: 'Provedor usado pelo Crítico visual; precisa aceitar imagem.', dependsOn: visual },
  'VisualCritic.FallbackProvider': { group: VISUAL, tier: 'essential', control: 'select', label: 'Revisor visual reserva', description: 'Provedor alternativo do Crítico visual, para quando o principal não atende.', dependsOn: visual },
  'VisualCritic.Model': { group: VISUAL, tier: 'advanced', control: 'text', label: 'Modelo do Crítico visual', description: 'Modelo usado na revisão visual; vazio, vale o padrão do provedor.', dependsOn: visual },
  'VisualCritic.MaxImagePx': { group: VISUAL, tier: 'expert', control: 'number', label: 'Tamanho máximo da imagem', description: 'Maior lado, em pixels, da imagem enviada ao modelo.', min: 256, step: 64, unit: 'px', dependsOn: visual },
  'VisualCritic.TimeoutSeconds': { group: VISUAL, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo máximo do Crítico visual', description: 'Quanto tempo uma revisão visual pode levar.', min: 15, step: 15, dependsOn: visual },

  // Crítico de texto
  'TextCritic.Enabled': { group: TEXT, tier: 'essential', control: 'switch', label: 'Revisar o texto da entrega', description: 'Em trabalhos que entregam texto ou dados, um modelo lê os arquivos e confere se atendem ao pedido. Sem isso, a entrega fica sem verificação.' },
  'TextCritic.Provider': { group: TEXT, tier: 'essential', control: 'select', label: 'Quem lê o texto', description: 'Provedor usado pelo Crítico de texto.', dependsOn: text },
  'TextCritic.FallbackProvider': { group: TEXT, tier: 'essential', control: 'select', label: 'Revisor de texto reserva', description: 'Provedor alternativo do Crítico de texto, para quando o principal não atende.', dependsOn: text },
  'TextCritic.Model': { group: TEXT, tier: 'advanced', control: 'text', label: 'Modelo do Crítico de texto', description: 'Modelo usado na revisão do texto; vazio, vale o padrão do provedor.', dependsOn: text },
  'TextCritic.MaxInputChars': { group: TEXT, tier: 'expert', control: 'number', label: 'Tamanho máximo da leitura', description: 'Caracteres do pedido, dos arquivos e dos anexos enviados ao modelo; acima disso, os maiores são cortados.', min: 5000, step: 5000, unit: 'caracteres', dependsOn: text },
  'TextCritic.TimeoutSeconds': { group: TEXT, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo máximo do Crítico de texto', description: 'Quanto tempo uma revisão de texto pode levar.', min: 15, step: 15, dependsOn: text },

  // Ferramentas por tipo de entrega
  'Kinds.Motion.CommandPolicy': { group: KINDS, tier: 'advanced', control: 'segmented', label: 'Comandos do worker em vídeo', description: 'Se o worker roda só os comandos da lista ou qualquer um.', choiceLabels: { allowlist: 'Só os da lista', open: 'Qualquer um' } },
  'Kinds.Motion.Commands': { group: KINDS, tier: 'advanced', control: 'ordered-list', label: 'Comandos permitidos em vídeo', description: 'Começo dos comandos que o worker pode rodar, como ffprobe; vazia, ele não roda nenhum.', dependsOn: { path: 'Kinds.Motion.CommandPolicy', equals: 'allowlist' } },
  'Kinds.Motion.McpServers': { group: KINDS, tier: 'advanced', control: 'ordered-list', label: 'Servidores MCP em vídeo', description: 'Servidores que o worker pode usar, entre os que o projeto já usa; vazia, nenhum.' },
  'Kinds.Document.CommandPolicy': { group: KINDS, tier: 'advanced', control: 'segmented', label: 'Comandos do worker em documento', description: 'Se o worker roda só os comandos da lista ou qualquer um.', choiceLabels: { allowlist: 'Só os da lista', open: 'Qualquer um' } },
  'Kinds.Document.Commands': { group: KINDS, tier: 'advanced', control: 'ordered-list', label: 'Comandos permitidos em documento', description: 'Começo dos comandos que o worker pode rodar, como ffprobe; vazia, ele não roda nenhum.', dependsOn: { path: 'Kinds.Document.CommandPolicy', equals: 'allowlist' } },
  'Kinds.Document.McpServers': { group: KINDS, tier: 'advanced', control: 'ordered-list', label: 'Servidores MCP em documento', description: 'Servidores que o worker pode usar, entre os que o projeto já usa; vazia, nenhum.' },
  'Kinds.General.CommandPolicy': { group: KINDS, tier: 'advanced', control: 'segmented', label: 'Comandos do worker em tarefa geral', description: 'Se o worker roda só os comandos da lista ou qualquer um.', choiceLabels: { allowlist: 'Só os da lista', open: 'Qualquer um' } },
  'Kinds.General.Commands': { group: KINDS, tier: 'advanced', control: 'ordered-list', label: 'Comandos permitidos em tarefa geral', description: 'Começo dos comandos que o worker pode rodar, como ffprobe; vazia, ele não roda nenhum.', dependsOn: { path: 'Kinds.General.CommandPolicy', equals: 'allowlist' } },
  'Kinds.General.McpServers': { group: KINDS, tier: 'advanced', control: 'ordered-list', label: 'Servidores MCP em tarefa geral', description: 'Servidores que o worker pode usar, entre os que o projeto já usa; vazia, nenhum.' },

  // Advisor
  'WorkerQuestions.Enabled': { group: QUESTIONS, tier: 'essential', control: 'switch', label: 'Permitir perguntas do worker', description: 'O worker pode perguntar a quem criou o job enquanto trabalha.' },
  'WorkerQuestions.TimeoutSeconds': { group: QUESTIONS, tier: 'advanced', control: 'number', label: 'Prazo para responder', description: 'Sem resposta nesse prazo, o worker segue sozinho.', min: 1, step: 1, unit: 's', dependsOn: questions },
  'WorkerQuestions.InjectCapatazMcp': { group: QUESTIONS, tier: 'advanced', control: 'switch', label: 'Entregar o MCP do Capataz ao worker', description: 'Dá ao worker o servidor MCP do Capataz, por onde ele pergunta.', dependsOn: questions },
  'Advisor.Enabled': { group: ADVISOR, tier: 'essential', control: 'switch', label: 'Permitir consulta ao Advisor', description: 'O Advisor é um modelo mais forte que o worker pode consultar, sob demanda, quando fica em dúvida.' },
  'Advisor.Model': { group: ADVISOR, tier: 'advanced', control: 'text', label: 'Modelo do Advisor', description: 'Modelo que responde às consultas dos workers.', dependsOn: advisor },
  'Advisor.Executable': { group: ADVISOR, tier: 'expert', control: 'text', label: 'Executável do Advisor', description: 'Comando usado para chamar o Claude nas consultas ao Advisor.', dependsOn: advisor },

  // Scout
  'Scout.Enabled': { group: SCOUT, tier: 'essential', control: 'switch', label: 'Ativar o Scout', description: 'O Scout é uma passada de leitura pelo projeto antes de tarefas diretas, para o worker já partir situado.' },
  'Scout.Worker': { group: SCOUT, tier: 'advanced', control: 'select', label: 'Worker do Scout', description: 'Quem faz a leitura; vazio, usa o worker de leitura mais barato da política.', dependsOn: scout },
  'Scout.MaxHandoffChars': { group: SCOUT, tier: 'expert', control: 'number', label: 'Tamanho máximo do relato do Scout', description: 'Quantos caracteres do relato do Scout são repassados ao worker.', min: 0, step: 500, unit: 'caracteres', dependsOn: scout },

  // Teste de reprodução
  'Repro.Mode': {
    group: REPRO, tier: 'essential', control: 'segmented',
    label: 'Teste de reprodução (Repro)',
    description: 'O Repro confere se os testes novos falham sem a correção, ou seja, se reproduzem o problema.',
    choiceLabels: { auto: 'Automático', off: 'Desligado' },
  },
  'Repro.HoldOnCompileError': { group: REPRO, tier: 'advanced', control: 'switch', label: 'Segurar o job se o teste não compilar', description: 'Retém o job quando os testes novos nem compilam sem a correção.', dependsOn: { path: 'Repro.Mode', equals: 'auto' } },

  // Força dos testes
  'TestStrength.Enabled': { group: STRENGTH, tier: 'essential', control: 'switch', label: 'Conferir se os testes pegam defeito', description: 'Quando o pedido é criar testes, o código coberto é quebrado de propósito e os testes rodam em cada quebra. Só informa: não reprova o job.' },
  'TestStrength.MaxMutants': { group: STRENGTH, tier: 'advanced', control: 'number', label: 'Máximo de quebras', description: 'Quantas quebras são tentadas, com uma execução dos testes para cada.', min: 1, step: 1, unit: 'quebras', dependsOn: strength },
  'TestStrength.TimeoutSeconds': { group: STRENGTH, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo máximo da conferência', description: 'Ao estourar, vale o que já foi medido; 0, sem limite.', min: 0, step: 30, dependsOn: strength },

  // Corrida
  'Race.MaxContestants': { group: RACE, tier: 'essential', control: 'number', label: 'Máximo de workers numa corrida', description: 'Numa corrida (Race) vários workers fazem a mesma tarefa e fica o melhor resultado; aqui, quantos no máximo.', min: 2, max: 6, step: 1, unit: 'workers' },
  'Race.UseCritic': { group: RACE, tier: 'advanced', control: 'switch', label: 'Crítico escolhe o vencedor', description: 'Usa o Crítico como árbitro entre os resultados da corrida.' },
  'Race.ReproPerCandidate': { group: RACE, tier: 'advanced', control: 'switch', label: 'Teste de reprodução por concorrente', description: 'Se mais de um resultado passar, o teste de reprodução roda por concorrente para ajudar a escolher.' },
  'Race.TieTolerance': { group: RACE, tier: 'expert', control: 'ratio', label: 'Tolerância de empate', description: 'Diffs cujo tamanho difere até essa fração contam como empate.', min: 0, max: 1, step: 0.05 },

  // Custos e limites
  'Lead.MaxBudgetUsd': { group: COSTS, tier: 'essential', control: 'currency', label: 'Teto de custo por planejamento', description: 'Gasto máximo de uma chamada ao planejador; 0 ou vazio, sem teto.', min: 0, step: 0.25, unit: 'US$' },
  'Lead.MaxTurns': { group: COSTS, tier: 'advanced', control: 'number', label: 'Máximo de turnos do planejador', description: 'Quantos turnos o Lead pode usar para chegar ao plano; 0, sem limite.', min: 0, step: 1, unit: 'turnos' },
  'Lead.ReplanOnMaxTurns': { group: COSTS, tier: 'advanced', control: 'switch', label: 'Pedir o plano ao esgotar os turnos', description: 'Se o Lead esgota os turnos, é chamado mais uma vez para responder com o que já leu.' },
  'Lead.TimeoutSeconds': { group: COSTS, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo máximo de planejamento', description: 'Quanto tempo uma chamada ao planejador pode levar.', min: 0, step: 15 },
  'Lead.GeminiFreeTimeoutSeconds': { group: COSTS, tier: 'expert', control: 'duration', durationUnit: 's', label: 'Espera pelo Gemini gratuito', description: 'Espera máxima por um plano do Gemini gratuito quando há planejador reserva; 0, usa o tempo normal.', min: 0, step: 15 },
  'Lead.ExplorerTimeoutSeconds': { group: COSTS, tier: 'expert', control: 'duration', durationUnit: 's', label: 'Tempo máximo da exploração', description: 'Quanto tempo a exploração antes do plano pode levar.', min: 0, step: 15 },
  'Critic.TimeoutSeconds': { group: COSTS, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo máximo do Crítico', description: 'Quanto tempo uma revisão do Crítico pode levar.', min: 15, step: 15, dependsOn: critic },
  'Advisor.MaxBudgetUsd': { group: COSTS, tier: 'essential', control: 'currency', label: 'Teto por consulta ao Advisor', description: 'Gasto máximo de uma consulta ao Advisor; 0 ou vazio, sem teto.', min: 0, step: 0.1, unit: 'US$', dependsOn: advisor },
  'Advisor.MaxTurns': { group: COSTS, tier: 'expert', control: 'number', label: 'Máximo de turnos do Advisor', description: 'Quantos turnos o Advisor pode usar para responder a uma consulta.', min: 0, step: 1, unit: 'turnos', dependsOn: advisor },
  'Advisor.TimeoutSeconds': { group: COSTS, tier: 'expert', control: 'duration', durationUnit: 's', label: 'Tempo máximo do Advisor', description: 'Quanto tempo uma consulta ao Advisor pode levar.', min: 0, step: 15, dependsOn: advisor },
  'Scout.TimeoutSeconds': { group: COSTS, tier: 'expert', control: 'duration', durationUnit: 's', label: 'Tempo máximo do Scout', description: 'Quanto tempo a leitura do Scout pode levar.', min: 0, step: 15, dependsOn: scout },
  'Lead.DshPrice.InputPerMillion': { group: COSTS, tier: 'expert', control: 'currency', label: 'Dsh: preço de entrada por milhão', description: 'Preço por milhão de tokens de entrada do planejador Dsh, usado para calcular o custo.', min: 0, step: 0.01, unit: 'US$' },
  'Lead.DshPrice.CachedInputPerMillion': { group: COSTS, tier: 'expert', control: 'currency', label: 'Dsh: preço de entrada em cache', description: 'Preço por milhão de tokens de entrada lidos do cache no planejador Dsh.', min: 0, step: 0.001, unit: 'US$' },
  'Lead.DshPrice.OutputPerMillion': { group: COSTS, tier: 'expert', control: 'currency', label: 'Dsh: preço de saída por milhão', description: 'Preço por milhão de tokens de saída do planejador Dsh.', min: 0, step: 0.01, unit: 'US$' },
  'Lead.DshPrice.PeakMultiplier': { group: COSTS, tier: 'expert', control: 'number', label: 'Dsh: multiplicador de pico', description: 'Fator aplicado ao preço do planejador Dsh nos horários de pico.', min: 0, step: 0.1 },
  'Lead.DshPrice.PeakWindowsUtc': { group: COSTS, tier: 'expert', control: 'ordered-list', label: 'Dsh: horários de pico (UTC)', description: 'Faixas de horário de pico do planejador Dsh, no formato HH:mm-HH:mm em UTC.' },
  'Lead.DshPrice.PeakDays': { group: COSTS, tier: 'expert', control: 'ordered-list', label: 'Dsh: dias de pico', description: 'Dias em que os horários de pico do planejador Dsh valem.' },
  'Critic.MaxParallelParts': { group: CRITIC, tier: 'advanced', control: 'number', label: 'Partes revisadas em paralelo', description: 'Quantas partes de um diff grande o Crítico revisa ao mesmo tempo.', min: 1, step: 1, dependsOn: critic },
  'SpeculativeReview': { group: CRITIC, tier: 'advanced', control: 'switch', label: 'Revisar durante a verificação', description: 'Roda o Crítico e a checagem de reprodução em paralelo com a verificação da integração, em vez de depois.' },
  'Lead.LexicalSingleShot': { group: EXPLORE, tier: 'advanced', control: 'switch', label: 'Planejar com busca por palavras', description: 'O plano sai numa chamada sem ferramentas, com os arquivos que uma busca pelas palavras do pedido aponta.' },
  'ContextPacket.Enabled': { group: EXPLORE, tier: 'advanced', control: 'switch', label: 'Enviar os arquivos à subtarefa', description: 'Coloca no prompt do worker o conteúdo dos arquivos que a subtarefa vai mexer.' },
  'ContextPacket.MaxChars': { group: EXPLORE, tier: 'expert', control: 'number', label: 'Tamanho máximo do pacote de arquivos', description: 'Quantos caracteres de arquivos, no total, entram no prompt de uma subtarefa.', min: 0, step: 1000, unit: 'caracteres', dependsOn: { path: 'ContextPacket.Enabled' } },
  'ContextPacket.MaxFileChars': { group: EXPLORE, tier: 'expert', control: 'number', label: 'Máximo de caracteres por arquivo', description: 'Quantos caracteres de cada arquivo entram no pacote.', min: 0, step: 1000, unit: 'caracteres', dependsOn: { path: 'ContextPacket.Enabled' } },
  'Hedge.Enabled': { group: COSTS, tier: 'advanced', control: 'switch', label: 'Segunda chamada quando demora', description: 'Quando uma chamada ao modelo demora, dispara outra e fica com a primeira resposta boa.' },
  'Hedge.AfterSeconds': { group: COSTS, tier: 'expert', control: 'duration', label: 'Espera antes da segunda chamada', description: 'Segundos sem resposta até disparar a segunda chamada.', durationUnit: 's', min: 0, step: 1, dependsOn: { path: 'Hedge.Enabled' } },
  'Swarm.Mode': {
    group: PLAN, tier: 'advanced', control: 'segmented',
    label: 'Dividir o trabalho em paralelo',
    description: 'Automático: usa o histórico do repositório para não separar arquivos que mudam juntos e só roda em paralelo quando o ganho compensa; senão, uma subtarefa por vez. Ligado: sempre em paralelo, com a mesma conferência. Desligado: segue o plano como o Lead escreveu.',
    choiceLabels: { off: 'Desligado', auto: 'Automático', on: 'Ligado' },
  },
  'Swarm.MaxImplementers': { group: PLAN, tier: 'advanced', control: 'number', label: 'Máximo de subtarefas ao mesmo tempo', description: 'Quantas subtarefas de um mesmo job podem rodar juntas quando a divisão em paralelo não está desligada.', min: 1, step: 1 },
  'Swarm.Approval': { group: PLAN, tier: 'advanced', control: 'segmented', label: 'Aprovação do plano da equipe', description: 'automatic executa o plano imediatamente; staged aguarda revisão e aprovação.' },
  'Swarm.MaxMembers': { group: PLAN, tier: 'advanced', control: 'number', label: 'Máximo de membros da equipe', description: 'Limite de membros por equipe.', min: 1, step: 1 },
  'Swarm.MemberMaxDepth': { group: PLAN, tier: 'expert', control: 'number', label: 'Profundidade de delegação dos membros', description: 'Quantos níveis de delegação um membro pode criar. Zero desliga.', min: 0, step: 1 },
  'Swarm.SlashCommand': { group: PLAN, tier: 'advanced', control: 'switch', label: 'Comando /team', description: 'Permite iniciar equipes com /team nas sessões interativas.' },
  'Swarm.MailboxEnabled': { group: PLAN, tier: 'advanced', control: 'switch', label: 'Mensagens entre membros', description: 'Habilita mensagens diretas entre membros da equipe.' },
  'Swarm.MaxReviewRounds': { group: PLAN, tier: 'advanced', control: 'number', label: 'Máximo de rodadas de revisão', description: 'Quantas rodadas de revisão podem ocorrer antes de solicitar intervenção humana.', min: 0, step: 1 },
  'Swarm.Explorers': { group: EXPLORE, tier: 'advanced', control: 'number', label: 'Exploradores antes do plano', description: 'Com a divisão em paralelo ligada ou automática, quantos workers leem o projeto ao mesmo tempo antes do plano, cada um procurando uma coisa. Usa primeiro os gratuitos. Zero desliga.', min: 0, max: 8, step: 1 },
  'Swarm.MinSpeedup': { group: PLAN, tier: 'expert', control: 'number', label: 'Ganho mínimo para dividir', description: 'No modo automático, quantas vezes mais rápido o plano precisa poder ficar para rodar em paralelo.', min: 1, step: 0.1, dependsOn: { path: 'Swarm.Mode', equals: 'auto' } },
  'Swarm.MaxAmendments': { group: PLAN, tier: 'advanced', control: 'number', label: 'Mudanças no plano durante o job', description: 'Com a divisão em paralelo ligada ou automática, quantas vezes o plano pode mudar com o job rodando: dar mais arquivos a uma subtarefa ou criar outras para o que faltou. Zero desliga.', min: 0, step: 1 },
  'Swarm.MaxAddedSubtasks': { group: PLAN, tier: 'expert', control: 'number', label: 'Subtarefas criadas durante o job', description: 'O máximo de subtarefas que essas mudanças somam a um job.', min: 0, step: 1 },
  'Swarm.OutOfScope': { group: PLAN, tier: 'advanced', control: 'segmented', label: 'Mudança fora do escopo', description: 'O que fazer quando uma subtarefa muda arquivos que não declarou: só avisar, ou fazer esperar por ela as que ainda não começaram e usam os mesmos arquivos.', choiceLabels: { warn: 'Só avisa', replan: 'Reordena' } },
  'Swarm.PartialDelivery': { group: PLAN, tier: 'advanced', control: 'switch', label: 'Entregar o que passou', description: 'Quando parte das subtarefas falha, entrega as que passaram, marcado como parcial e sem merge automático; dá para rodar depois só o que faltou.' },
};
