// Machine diagnostics, configuration paths and maintenance actions.
import type { ComponentChildren } from 'preact';
import { useEffect, useState } from 'preact/hooks';
import { antigravityUsage, claudeUsage, codexUsage, refreshHeader } from '../store';
import type { ClaudeUsageStatus, ConfigField } from '../types';
import './base.css';
import { caps, load, prune, readOnly, view } from './state';

const KEY_OWNERS: Record<string, string> = { gemini: 'Gemini', dsh: 'DSH' };

function windowsOf(s: ClaudeUsageStatus | null): string {
  if (!s) return 'indisponível';
  if (s.error && s.windows.length === 0) return 'indisponível';
  if (s.windows.length === 0) return 'sem janelas';
  return s.windows.map((w) =>
    `${w.scope ? w.scope + ' ' : ''}${w.kind === 'session' ? '5h' : w.kind === 'week' ? 'semana' : w.resetsText || w.kind}: ${Math.round(w.usedPercent)}% usado`,
  ).join(' · ');
}

function Row({ label, detail, children }: { label: string; detail?: ComponentChildren; children?: ComponentChildren }) {
  return (
    <div class="set-row">
      <div class="set-row-text">
        <span>{label}</span>
        {detail && <p style={{ overflowWrap: 'anywhere' }}>{detail}</p>}
      </div>
      {children && <div class="set-row-control">{children}</div>}
    </div>
  );
}

function Status({ ok, yes = 'Encontrado', no = 'Não encontrado' }: { ok: boolean; yes?: string; no?: string }) {
  return <><span class={`set-dot ${ok ? 'ok' : 'warn'}`} aria-hidden="true" /><span>{ok ? yes : no}</span></>;
}

function CopyButton({ text, what }: { text: string; what: string }) {
  const [result, setResult] = useState<string | null>(null);
  useEffect(() => {
    if (!result) return;
    const t = setTimeout(() => setResult(null), 2000);
    return () => clearTimeout(t);
  }, [result]);
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text);
      setResult('Copiado');
    } catch {
      setResult('Não foi possível copiar');
    }
  };
  return (
    <button type="button" class="btn btn-sm" aria-label={`Copiar ${what}`} onClick={copy}>
      <span aria-live="polite">{result ?? 'Copiar'}</span>
    </button>
  );
}

function PathRow({ label, path, empty = 'Não informado' }: { label: string; path?: string | null; empty?: string }) {
  return (
    <Row label={label} detail={path || empty}>
      {path && <CopyButton text={path} what={label.toLowerCase()} />}
    </Row>
  );
}

const keyPresent = (f: ConfigField) => !/ausente/i.test(f.description ?? '') && !!f.effective;

export function SystemPage() {
  useEffect(() => { refreshHeader(); }, []);
  const c = caps.value;
  const v = view.value;
  // OpenRouter's key is already reported by the capabilities probe.
  const keys = (v?.fields ?? []).filter((f) => /ApiKeyVariable$/i.test(f.path) && !/^OpenRouter\./i.test(f.path));
  const ownerOf = (f: ConfigField) => {
    const head = f.path.split('.')[0];
    return KEY_OWNERS[head.toLowerCase()] ?? head;
  };

  return (
    <>
      <section class="set-card" aria-label="Capacidades desta máquina">
        <h3 class="set-card-title">Capacidades desta máquina</h3>
        <div>
          {c ? (
            <>
              <Row label="Ollama" detail={c.notes?.Ollama}>
                <Status ok={c.ollamaUp} yes="Respondendo" no="Sem resposta" />
              </Row>
              <Row label="OpenCode" detail={c.notes?.OpenCode}>
                <Status ok={c.openCodeFound} />
              </Row>
              <Row label="Antigravity (agy)" detail={c.agyPath || c.notes?.Antigravity}>
                <Status ok={!!c.agyPath} />
                {c.agyPath && <CopyButton text={c.agyPath} what="caminho do Antigravity" />}
              </Row>
              <Row label="DSH" detail={c.dshPath || c.notes?.Dsh}>
                <Status ok={!!c.dshPath} />
                {c.dshPath && <CopyButton text={c.dshPath} what="caminho do DSH" />}
              </Row>
              <Row label="Chave de API do OpenRouter" detail={c.notes?.OpenRouter}>
                <Status ok={c.openRouterKey} yes="Configurada" no="Ausente" />
              </Row>
              {Object.entries(c.notes ?? {})
                .filter(([k]) => !['Ollama', 'OpenCode', 'Antigravity', 'Dsh', 'OpenRouter'].includes(k))
                .map(([k, note]) => <Row key={k} label={k} detail={note} />)}
            </>
          ) : <Row label="Detecção indisponível no momento" />}
          {keys.map((f) => (
            <Row key={f.path} label={`Chave de API do ${ownerOf(f)}`}>
              <Status ok={keyPresent(f)} yes="Configurada" no="Ausente" />
            </Row>
          ))}
        </div>
      </section>

      <section class="set-card" aria-label="Cota dos agentes">
        <h3 class="set-card-title">Cota dos agentes</h3>
        <div>
          <Row label="Claude" detail={windowsOf(claudeUsage.value)} />
          <Row label="Codex" detail={windowsOf(codexUsage.value)} />
          <Row label="Antigravity" detail={windowsOf(antigravityUsage.value)} />
        </div>
      </section>

      <section class="set-card" aria-label="Arquivos de configuração">
        <h3 class="set-card-title">Arquivos de configuração</h3>
        <div>
          <PathRow label="Pasta de dados" path={v?.dataDirectory} />
          <PathRow label="Configuração desta máquina" path={v?.machinePath} />
          <PathRow label="Configuração base" path={v?.basePath}
            empty={v?.baseOrigin === 'embedded' ? 'Embutida no programa' : 'Não informado'} />
          <Row label="O que não se edita aqui"
            detail="Comandos de build e teste de cada repositório ficam no projeto. Infraestrutura (appsettings.json) e opções de linha de comando são definidas na inicialização." />
        </div>
      </section>

      <section class="set-card" aria-label="Manutenção">
        <h3 class="set-card-title">Manutenção</h3>
        <div>
          <Row label="Exceções repetidas" detail="Tira desta máquina o que já é igual ao que a base e a detecção dão.">
            <button type="button" class="btn btn-sm" disabled={readOnly.value || !v} onClick={() => prune()}>
              Remover exceções repetidas
            </button>
          </Row>
          <Row label="Configuração e diagnóstico" detail="Lê de novo a configuração e o que foi detectado nesta máquina.">
            <button type="button" class="btn btn-sm" onClick={() => { load(); refreshHeader(); }}>
              Recarregar
            </button>
          </Row>
        </div>
      </section>
    </>
  );
}
