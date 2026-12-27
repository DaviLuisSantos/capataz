import { postJson } from './api';

export async function tryLocalGit(repoPath: string, prompt: string): Promise<boolean> {
  type LocalGitResponse = {
    branch: string;
    files: string[];
    remote: string | null;
    commits: string[];
    confirmation: string | null;
    commit: string | null;
    pushed: boolean;
    partial: string | null;
  };

  const pattern = /^\s*(?:please |por favor,? )?(?:(?:faça|faz) (?:o )?|git )?co[m]{1,2}it[ae]?(?: e push| and push)? (?:de )?(?:tudo(?: que (?:só )?(?:está|tá) (?:só )?(?:no )?local)?|todos os arquivos|todas as alterações|all(?: local)?(?: changes)?|everything|my changes|local changes)[.!]?\s*$/i;
  if (!pattern.test(prompt)) return false;

  const initial = await postJson<LocalGitResponse>("/ui/local-git", { repoPath, prompt });

  if (initial.confirmation === null) {
    window.alert("Nada a fazer");
    return true;
  }

  const action = initial.files.length ? 'Criar commit com todas as alterações' : 'Enviar commits existentes';
  const confirmMessage = `Ação: ${action}\nCaminho: ${repoPath}\nBranch: ${initial.branch}\nArquivos: ${initial.files.join('\n')}\nCommits: ${initial.commits.join('\n')}\nRemote: ${initial.remote ?? 'sem push'}`;

  if (!window.confirm(confirmMessage)) {
    return true;
  }

  const confirmed = await postJson<LocalGitResponse>("/ui/local-git", {
    repoPath,
    prompt,
    confirmation: initial.confirmation,
  });

  const alertParts: string[] = [];
  if (confirmed.commit) alertParts.push(`Commit: ${confirmed.commit}`);
  if (confirmed.pushed) alertParts.push('Push confirmado em ' + initial.remote);
  if (confirmed.partial) alertParts.push(`Parcial: ${confirmed.partial} Confira o destino e repita o pedido para reenviar.`);

  window.alert(alertParts.join("\n"));
  return true;
}
