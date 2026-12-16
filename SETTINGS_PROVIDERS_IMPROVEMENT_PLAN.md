> **Substituído** pelo desenho de 2026-12-16 (`docs/superpowers/specs/2026-12-16-configuracoes-ui-design.md`).
> A lista unificada `Providers.*` descrita aqui não é usada na execução: o servidor lê as chaves de cada provedor.

# Plano de Melhoria: Seção "Provedores & Modelos" - Lista Unificada

## Análise Atual

A seção "Provedores & Modelos" atualmente tem **9 grupos separados**, cada um com suas próprias configurações:
1. **Google Gemini (REST API)** - 10 campos
2. **OpenRouter (Modelos Gratuitos)** - 6 campos
3. **Ollama (Local)** - 5 campos
4. **OpenCode CLI** - 3 campos
5. **Claude Code CLI** - 6 campos
6. **OpenAI Codex CLI** - 4 campos
7. **DeepSeek (dsh)** - 6 campos
8. **GitHub Copilot CLI** - 3 campos
9. **Antigravity (agy acp)** - 4 campos

**Total: ~53 campos individuais** espalhados em grupos fixos.

## Problemas da Abordagem Atual

1. **Interface verbosa** - Usuário vê todos os provedores mesmo se usa apenas 1-2
2. **Difícil de adicionar provedores customizados** - Requer edição de código
3. **Inconsistência** - Cada provedor tem campos diferentes sem padrão unificado
4. **Manutenção difícil** - Adicionar novo provedor = novo grupo + novos campos no settingsMeta.ts

## Solução Proposta: Lista Unificada de Provedores

Inspirada no **DeepSeek Harness** e no editor **MCP Servers** do próprio Capataz:

### Conceito
- **Uma única lista** de provedores configurados pelo usuário
- **Botão "+ Adicionar provedor"** para adicionar novos
- **Cada provedor** tem tipo (Gemini, OpenRouter, Ollama, etc.) + configurações específicas
- **Remover provedor** com botão por item

### Estrutura de Dados (Configuração)

```json
{
  "Providers": {
    "meu-gemini": {
      "type": "gemini",
      "enabled": true,
      "model": "gemini-2.0-flash",
      "routerModel": "gemini-2.0-flash",
      "criticModel": "gemini-2.5-pro",
      "apiKeyVariable": "GEMINI_API_KEY",
      "freeTierOnly": false,
      "freeModels": ["gemini-2.0-flash", "gemini-1.5-flash"]
    },
    "meu-openrouter": {
      "type": "openrouter",
      "enabled": true,
      "models": ["deepseek/deepseek-chat", "google/gemini-2.0-flash-exp"],
      "apiKeyVariable": "OPENROUTER_API_KEY",
      "dailyFreeLimit": 50,
      "maxRequestsPerMinute": 20
    },
    "meu-ollama": {
      "type": "ollama",
      "enabled": true,
      "baseUrl": "http://localhost:11434",
      "model": "llama3.2",
      "keepAlive": "5m",
      "numCtx": 8192,
      "think": false
    }
    // ... outros provedores
  }
}
```

### Tipos de Provedor Suportados

| Tipo | Label | Campos Principais |
|------|-------|-------------------|
| `gemini` | Google Gemini (REST API) | model, routerModel, criticModel, researchModel, apiKeyVariable, freeTierOnly, freeModels |
| `openrouter` | OpenRouter | models (lista), apiKeyVariable, dailyFreeLimit, maxRpm, syncKeyEndpoint |
| `ollama` | Ollama (Local) | baseUrl, model, keepAlive, numCtx, think |
| `opencode` | OpenCode CLI | models (lista), executable |
| `claude` | Claude Code CLI | model, fallbackModel, maxBudgetUsd, maxTurns, lean, stablePrefix |
| `codex` | OpenAI Codex CLI | executable, useAppServer, reuseThreads, idleSeconds |
| `dsh` | DeepSeek (dsh) | executable, model, maxSteps, checkBalance, apiKeyVariable, minBalance |
| `copilot` | GitHub Copilot CLI | model, maxAiCredits |
| `antigravity` | Antigravity (agy acp) | executable, pooled, idleSeconds, timeoutSeconds |
| `custom` | Provedor Customizado | Campos genéricos key-value |

## Implementação Técnica

### 1. Novo Editor: `ProvidersListEditor` (em SettingsControls.tsx)

Baseado no padrão `McpServersEditor`:

```typescript
export function ProvidersListEditor({ ctx }: { ctx: EditorContext }) {
  const [newProviderId, setNewProviderId] = useState('');
  const [newProviderType, setNewProviderType] = useState('gemini');
  
  const providerNames = collectGroupKeys(ctx, 'Providers');
  
  // Campos por tipo de provedor
  const PROVIDER_FIELDS: Record<string, ProviderFieldConfig[]> = {
    gemini: [
      { key: 'Enabled', control: 'switch', label: 'Ativado' },
      { key: 'Model', control: 'text', label: 'Modelo principal' },
      { key: 'RouterModel', control: 'text', label: 'Modelo do roteador' },
      { key: 'CriticModel', control: 'text', label: 'Modelo do crítico' },
      { key: 'ResearchModel', control: 'text', label: 'Modelo de pesquisa' },
      { key: 'ApiKeyVariable', control: 'env-var', label: 'Variável da API Key' },
      { key: 'FreeTierOnly', control: 'switch', label: 'Somente modelos gratuitos' },
      { key: 'FreeModels', control: 'ordered-list', label: 'Modelos gratuitos permitidos' },
    ],
    // ... outros tipos
  };
  
  // Renderização similar a McpServersEditor
}
```

### 2. Atualizar `settingsMeta.ts`

**Remover** todas as entradas individuais de provedores (linhas 227-283) e **substituir** por:

```typescript
// Substituir linhas 227-283 por:
'Providers': { 
  category: 'provedores', 
  group: 'Provedores Configurados', 
  tier: 'essential', 
  control: 'json', 
  label: 'Lista de provedores de modelos', 
  structuredEditor: 'providers-list' 
},
```

Adicionar `'providers-list'` ao tipo `StructuredEditorId`.

### 3. Atualizar `Settings.tsx`

Adicionar case para o novo editor:

```typescript
case 'providers-list': 
  return <ProvidersListEditor ctx={ctx} />;
```

### 4. Migração de Dados (Compatibilidade)

O servidor deve aceitar **ambos os formatos** durante a transição:
- Formato antigo: `Gemini.Enabled`, `Gemini.Model`, etc.
- Formato novo: `Providers.meu-gemini.type`, `Providers.meu-gemini.model`, etc.

No backend, ao carregar configurações:
1. Se `Providers` existe → usa novo formato
2. Senão → converte automaticamente do formato antigo para o novo

## Benefícios

1. **Interface limpa** - Só vê o que configurou
2. **Extensível** - Adicionar novo tipo de provedor = adicionar entrada no `PROVIDER_FIELDS`
3. **Múltiplas instâncias** - Pode ter 2 configs Gemini (ex: "gemini-main", "gemini-backup")
4. **Consistente** - Mesmo padrão dos MCP Servers e ACP Workers
5. **Descobrível** - Dropdown com todos os tipos suportados ao adicionar

## Passos de Implementação

1. ✅ **Análise completa** - Feita
2. 📝 **Criar `ProvidersListEditor`** em SettingsControls.tsx
3. 📝 **Atualizar `settingsMeta.ts`** - Remover campos antigos, adicionar `Providers` + `providers-list`
4. 📝 **Atualizar `Settings.tsx`** - Importar e registrar novo editor
5. 🧪 **Testar** - Verificar CRUD de provedores, persistência, validação
6. 🔄 **Migração backend** - Suportar ambos formatos (opcional, pode ser feito depois)

## Estimativa de Esforço

| Tarefa | Esforço |
|--------|---------|
| ProvidersListEditor (~250 linhas) | Médio |
| Atualizações settingsMeta.ts + Settings.tsx | Baixo |
| Testes manuais | Baixo |
| **Total** | **~3-4 horas** |

## Mockup da Nova Interface

```
┌─────────────────────────────────────────────────────────────┐
│ Provedores & Modelos                                        │
│ ────────────────────────────────────────────────────────── │
│ Gerencie seus provedores de modelos de IA.                  │
│                                                             │
│ ┌─────────────────────────────────────────────────────────┐ │
│ │ ☑ meu-g                                    [Remover]    │ │
│ │ Tipo: Google Gemini (REST API)                          │ │
│ │ Modelo principal:      [gemini-2.0-flash          ▼]    │ │
│ │ Modelo do roteador:    [gemini-2.0-flash          ▼]    │ │
│ │ Modelo do crítico:     [gemini-2.5-pro            ▼]    │ │
│ │ Variável da API Key:   [GEMINI_API_KEY             ▼]   │ │
│ │ ☐ Somente modelos gratuitos                             │ │
│ │ Modelos gratuitos:     [gemini-2.0-flash, ...      ▼]   │ │
│ └─────────────────────────────────────────────────────────┘ │
│                                                             │
│ ┌─────────────────────────────────────────────────────────┐ │
│ │ ☑ meu-openrouter                  [Remover]             │ │
│ │ Tipo: OpenRouter                                        │ │
│ │ Modelos (ordem):       [deepseek/..., google/...    ▼]  │ │
│ │ Variável da API Key:   [OPENROUTER_API_KEY          ▼]  │ │
│ │ Limite diário gratuito: [50                   req/dia]  │ │
│ └─────────────────────────────────────────────────────────┘ │
│                                                             │
│ ┌─────────────────────────────────────────────────────────┐ │
│ │ + Adicionar provedor  [Google Gemini ▼]  [Adicionar]    │ │
│ └─────────────────────────────────────────────────────────┘ │
└─────────────────────────────────────────────────────────────┘
```

---

**Próximo passo**: Implementar o `ProvidersListEditor` em `SettingsControls.tsx`.