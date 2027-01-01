import { it, expect, vi, beforeEach } from 'vitest';
import { tryLocalGit } from './localGit';
import { postJson } from './api';

vi.mock('./api', () => ({
  postJson: vi.fn(),
}));

const mockedPostJson = vi.mocked(postJson);

const repoPath = '/repo';
const prompt = 'comit e push tudo que tá só no local';

const previewResponse = {
  branch: 'main',
  files: ['a.txt'],
  remote: 'origin/main',
  commits: [],
  confirmation: 'token',
  commit: null,
  pushed: false,
  partial: null,
};

const confirmMock = vi.fn();
const alertMock = vi.fn();

beforeEach(() => {
  vi.mocked(postJson).mockReset();
  confirmMock.mockReset();
  alertMock.mockReset();
  vi.stubGlobal('window', { confirm: confirmMock, alert: alertMock });
});

it('should return true and call mockedPostJson once when confirmation is false', async () => {
  mockedPostJson.mockResolvedValueOnce(previewResponse);
  confirmMock.mockReturnValueOnce(false);
  expect(await tryLocalGit(repoPath, prompt)).toBe(true);
  expect(mockedPostJson).toHaveBeenCalledTimes(1);
});

it('should call mockedPostJson with correct parameters and alert when network failure occurs', async () => {
  confirmMock.mockReturnValueOnce(true);
  mockedPostJson.mockResolvedValueOnce(previewResponse).mockResolvedValueOnce({ ...previewResponse, commit: 'abc', partial: 'falha de rede' });
  await tryLocalGit(repoPath, prompt);
  expect(mockedPostJson).toHaveBeenLastCalledWith('/ui/local-git', { repoPath, prompt, confirmation: 'token' });
  expect(alertMock).toHaveBeenCalledWith(expect.stringContaining('falha de rede'));
});

it('keeps the message and says why when the server refuses it', async () => {
  mockedPostJson.mockResolvedValueOnce({ ...previewResponse, confirmation: null, blocked: { code: 'behind', message: 'x', detail: 'origin/main' } });
  await expect(tryLocalGit(repoPath, prompt)).rejects.toThrow(/^origin\/main tem commits/);
  expect(confirmMock).not.toHaveBeenCalled();
});

it('returns false without asking anything when the server says it is not a local Git request', async () => {
  mockedPostJson.mockResolvedValueOnce({ matched: false });
  const result = await tryLocalGit(repoPath, 'como faço commit de tudo?');
  expect(result).toBe(false);
  expect(confirmMock).not.toHaveBeenCalled();
  expect(alertMock).not.toHaveBeenCalled();
});

it.each([{}, { confirmation: null }])(
  "returns true without confirming when there is nothing to do",
  async (param) => {
    const { confirmation: _confirmation, ...rest } = previewResponse;
    const response = { ...rest, files: [], commits: [], ...param };
    mockedPostJson.mockResolvedValueOnce(response);
    await expect(tryLocalGit(repoPath, prompt)).resolves.toBe(true);
    expect(confirmMock).not.toHaveBeenCalled();
    expect(alertMock).toHaveBeenCalledWith("Nada a fazer.");
    expect(mockedPostJson).toHaveBeenCalledTimes(1);
  },
);

it('shows the message of the commit and says when it is a suggestion', async () => {
  mockedPostJson.mockResolvedValue({ ...previewResponse, chosen: true, message: 'Atualiza a.txt', suggested: true });
  confirmMock.mockReturnValue(false);
  await tryLocalGit(repoPath, 'commit do arquivo a.txt');
  expect(confirmMock).toHaveBeenCalledWith(expect.stringMatching(/arquivos escolhidos[^]*Mensagem sugerida[^]*Atualiza a\.txt/));
});
