"""Segunda conferencia de uma entrega, sem o que o pedido nao diz.

Uso: python reconferir.py <id da tarefa> <repositorio> [ref]

Sem ref, vale o que esta no indice do repositorio. Trabalha num clone temporario; o repositorio da entrega nao muda.
Dois testes de aceitacao cobram um detalhe que o pedido deixou em aberto:
- s2: que o metadado do endpoint seja a propria `ControlIdTokenOptions`. Aqui ele e criado por `RequireControlIdToken`.
- s3: que `CheckFindings.Format` devolva uma lista. Aqui vale tambem um texto so.
As demais tarefas rodam com os testes originais. O resultado sai a parte do aceite original, para todos os bracos.
"""
import io
import json
import shutil
import subprocess
import sys
import tarfile
import tempfile
from pathlib import Path

CHANGES = {
    "s2": ("tests/ControlId.Net.Tests/ControlIdTokenValidatorTests.cs", [
        ('context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(options), "teste"));',
         "var builder = new FakeBuilder();\n"
         "            builder.RequireControlIdToken(o => { o.Token = options.Token; o.DeviceToken = options.DeviceToken; });\n"
         "            context.SetEndpoint(builder.Build());"),
        ("var all = endpoint.Metadata.GetOrderedMetadata<ControlIdTokenOptions>();", "var all = endpoint.Metadata;"),
        ('        Assert.Equal("abc", all[0].Token);\n', ""),
        ("        Assert.NotNull(all[1].DeviceToken);\n", ""),
        # O proprio ASP.NET poe metadado no endpoint: conta so o que as duas chamadas somaram.
        ("Assert.Equal(2, all.Count);", "Assert.Equal(2, all.Count - new FakeBuilder().Build().Metadata.Count);"),
    ]),
    "s3": ("tests/Capataz.Tests/CheckFindingsTests.cs", [("Assert.Single(lines)", 'string.Join("\\n", lines).Trim()')]),
}


def git(repo: str | Path, *args: str) -> bytes:
    return subprocess.run(["git", "-C", str(repo), *args], check=True, stdout=subprocess.PIPE).stdout


def main() -> int:
    name, repo = sys.argv[1], sys.argv[2]
    task = json.loads((Path(__file__).parent / "tarefas" / f"{name}.json").read_text(encoding="utf-8"))
    ref = sys.argv[3] if len(sys.argv) > 3 else git(repo, "write-tree").decode().strip()
    work = Path(tempfile.mkdtemp(prefix=f"b5-{name}-"))
    try:
        subprocess.run(["git", "clone", "-q", "--shared", "--no-checkout", repo, str(work)], check=True)
        git(work, "read-tree", "-u", "--reset", ref)
        for folder in task["testDirs"]:
            shutil.rmtree(work / folder, ignore_errors=True)
        archive = git(task["repo"], "archive", "--format=tar", task["reference"], "--", *task["testDirs"])
        with tarfile.open(fileobj=io.BytesIO(archive)) as tar:
            tar.extractall(work, filter="data")
        if name in CHANGES:
            path, changes = CHANGES[name]
            text = (work / path).read_text(encoding="utf-8")
            for old, new in changes:
                if text.count(old) != 1:
                    raise SystemExit(f"{path}: esperava uma ocorrencia de {old!r}")
                text = text.replace(old, new)
            (work / path).write_text(text, encoding="utf-8")
        return subprocess.run(task["command"], shell=True, cwd=work).returncode
    finally:
        shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
