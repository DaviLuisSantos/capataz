"""Prepara a pasta da medicao B7: um repositorio por tarefa, a aceitacao, a configuracao do servidor e as rodadas.

Uso: python montar.py

A pasta e D:/Projetos/_medicao-free, ou a da variavel MEDICAO_FREE. Nada aqui chama um modelo. Rodar de novo nao refaz
as copias que ja existem.
"""
import json
import os
import shutil
import subprocess
from pathlib import Path

here = Path(__file__).resolve().parent
root = Path(os.environ.get("MEDICAO_FREE", "D:/Projetos/_medicao-free"))
acceptance = root / "aceitacao"

tasks = [json.loads(p.read_text(encoding="utf-8")) for p in sorted((here / "tarefas").glob("*.json"))]


def copy_of(task: dict) -> Path:
    """Um repositorio com a historia so ate o commit de partida: no de origem, um `git log --all` mostraria a solucao."""
    target = root / "repos" / task["id"]
    if not target.exists():
        subprocess.run(["git", "init", "-q", "-b", "main", str(target)], check=True)
        run = lambda *args: subprocess.run(["git", "-C", str(target), *args], check=True)
        run("fetch", "-q", "--no-tags", task["repo"], task["base"])
        run("reset", "-q", "--hard", task["base"])
        (target / ".git" / "FETCH_HEAD").unlink(missing_ok=True)
    head = subprocess.run(["git", "-C", str(target), "rev-parse", "HEAD"], check=True, capture_output=True, text=True)
    if head.stdout.strip() != task["base"]:
        raise SystemExit(f"{target} nao esta no commit de partida de {task['id']}")
    return target


# A aceitacao mora na pasta da medicao: trocar o branch do capataz no meio nao pode tira-la do lugar.
(acceptance / "tarefas").mkdir(parents=True, exist_ok=True)
shutil.copy2(here / "verificar.py", acceptance)
for path in (here / "tarefas").glob("*.json"):
    shutil.copy2(path, acceptance / "tarefas")

(root / "dados").mkdir(exist_ok=True)
shutil.copy2(here / "config.json", root / "dados" / "config.json")

specs = {t["id"]: {"id": t["id"], "repo": copy_of(t).as_posix(), "baseRef": t["base"], "prompt": t["prompt"],
                   "testCommand": f"python {(acceptance / 'verificar.py').as_posix()} {t['id']}"} for t in tasks}
rounds = {
    "gemini-1": ("gemini", ["p1", "p2", "m1", "m2", "g1"]),
    "gemini-2": ("gemini", ["p1", "p2", "m1", "m2", "g1"]),
    # Uma tarefa por rodada: as 50 chamadas do dia sao da conta, e a segunda ja comecaria sem cota.
    "openrouter-1": ("opencode", ["p1"]),
    "openrouter-2": ("opencode", ["p2"]),
}
for name, (worker, ids) in rounds.items():
    data = {"name": f"b7-{name}", "arms": [{"name": worker, "worker": worker, "skipPlan": False, "swarm": "off"}],
            "tasks": [specs[i] for i in ids]}
    (root / f"{name}.json").write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
print(f"{root}: {len(specs)} tarefas, {sum(len(ids) for _, ids in rounds.values())} jobs em {len(rounds)} rodadas")
