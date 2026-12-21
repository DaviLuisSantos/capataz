import { describe, expect, it } from 'vitest';
import type { ConfigField } from '../../types';
import raw from '../../test/config-fields.json?raw';
import type { PartialMeta } from '../types';
import { EN as enExecucao } from './en/execucao';
import { EN as enGeral } from './en/geral';
import { EN as enIntegracoes } from './en/integracoes';
import { EN as enMemoria } from './en/memoria';
import { EN as enOrcamento } from './en/orcamento';
import { EN as enOrquestracao } from './en/orquestracao';
import { EN as enProvedores } from './en/provedores';
import { EN as enReparo } from './en/reparo';
import { EN as enRoteamento } from './en/roteamento';
import { EN as enSistema } from './en/sistema';
import { META as execucao } from './execucao';
import { META as geral } from './geral';
import { isCurated, metaFor } from './index';
import { META as integracoes } from './integracoes';
import { META as memoria } from './memoria';
import { META as orcamento } from './orcamento';
import { META as orquestracao } from './orquestracao';
import { META as provedores } from './provedores';
import { META as reparo } from './reparo';
import { META as roteamento } from './roteamento';
import { META as sistema } from './sistema';

const FILES: Record<string, Record<string, PartialMeta>> = {
  geral, execucao, provedores, orquestracao, roteamento, orcamento, reparo, memoria, integracoes, sistema,
};

const fields = JSON.parse(raw) as ConfigField[];
const plain = fields.filter((f) => !metaFor(f).structuredEditor);
const entries = Object.values(FILES).flatMap((meta) => Object.entries(meta));

describe('settings metadata coverage', () => {
  it('reads the fixture', () => {
    expect(plain.length).toBeGreaterThan(0);
  });

  it('curates every field that has no structured editor', () => {
    expect(plain.filter((f) => !isCurated(f.path)).map((f) => f.path)).toEqual([]);
  });

  it('describes every field that has no structured editor', () => {
    // The curated text, not the schema description metaFor falls back to (that one is in English).
    const byPath = new Map(entries);
    expect(plain.filter((f) => !byPath.get(f.path)?.description?.trim()).map((f) => f.path)).toEqual([]);
  });

  it('has an English label and description for every curated path', () => {
    const english = new Map(Object.entries({
      ...enGeral, ...enExecucao, ...enProvedores, ...enOrquestracao, ...enRoteamento,
      ...enOrcamento, ...enReparo, ...enMemoria, ...enIntegracoes, ...enSistema,
    }));
    const missing = entries
      .map(([path]) => path)
      .filter((path) => !english.get(path)?.label?.trim() || !english.get(path)?.description?.trim());
    expect(missing).toEqual([]);
  });

  it('only depends on paths that exist', () => {
    const paths = new Set(fields.map((f) => f.path));
    const broken = entries
      .filter(([, meta]) => meta.dependsOn && !paths.has(meta.dependsOn.path))
      .map(([path, meta]) => `${path} -> ${meta.dependsOn?.path}`);
    expect(broken).toEqual([]);
  });

  it('declares every path in a single file', () => {
    const owners = new Map<string, string[]>();
    for (const [file, meta] of Object.entries(FILES)) {
      for (const path of Object.keys(meta)) owners.set(path, [...(owners.get(path) ?? []), file]);
    }
    expect([...owners].filter(([, files]) => files.length > 1)).toEqual([]);
  });
});
