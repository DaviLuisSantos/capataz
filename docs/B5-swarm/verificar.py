"""Verifica uma tarefa da medicao B5 na worktree atual, com os testes do commit real que a resolveu.

Uso: python verificar.py <id da tarefa>

As pastas de teste sao trocadas pelas do commit de referencia, o comando da tarefa roda e as pastas voltam
ao que eram, para o worker nunca receber os testes nem perder os dele.
"""
import io
import json
import os
import shutil
import subprocess
import sys
import tarfile
import tempfile
from pathlib import Path


def git(*args: str) -> bytes:
    return subprocess.run(["git", *args], check=True, stdout=subprocess.PIPE).stdout


def files_of(folders: list[str]) -> list[str]:
    """Arquivos rastreados e novos, sem os ignorados (bin/obj ficam, para o build ser incremental)."""
    out = git("ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", *folders)
    return sorted({p for p in out.decode("utf-8").split("\0") if p and os.path.isfile(p)})


def main() -> int:
    task = json.loads((Path(__file__).parent / "tarefas" / f"{sys.argv[1]}.json").read_text(encoding="utf-8"))
    os.chdir(git("rev-parse", "--show-toplevel").decode("utf-8").strip())
    folders = task["testDirs"]
    # A referencia sai do repositorio de origem: a copia em que o worker trabalha termina no commit de partida.
    archive = git("-C", task["repo"], "archive", "--format=tar", task["reference"], "--", *folders)
    backup = Path(tempfile.mkdtemp(prefix="b5-"))
    own = files_of(folders)
    for path in own:
        (backup / path).parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(path, backup / path)
    reference: list[str] = []
    try:
        for path in own:
            os.remove(path)
        with tarfile.open(fileobj=io.BytesIO(archive)) as tar:
            reference = [m.name for m in tar.getmembers() if m.isfile()]
            tar.extractall(".", filter="data")
        # Mtime novo: o build incremental tem de ver a troca.
        for path in reference:
            os.utime(path)
        return subprocess.run(task["command"], shell=True).returncode
    finally:
        for path in reference:
            if os.path.isfile(path):
                os.remove(path)
        for path in own:
            Path(path).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy(backup / path, path)
        shutil.rmtree(backup, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
