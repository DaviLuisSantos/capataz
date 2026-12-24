"""Junta tarefas/*.json nos tres conjuntos pareados (rodada-1.json a rodada-3.json) que `capataz paired run` le.

Cada tarefa ganha um repositorio proprio em COPIES, com a historia so ate o commit de partida: no de origem, um
`git log --all` mostraria a solucao.
"""
import json
import subprocess
from pathlib import Path

here = Path(__file__).resolve().parent
COPIES = Path("D:/Projetos/_b5-swarm")
worker = "agy-gemini"


def copy_of(task: dict) -> tuple[str, str]:
    """O repositorio da tarefa e o commit de partida, ja sem os arquivos de `hide` (planos que trazem a divisao pronta)."""
    target = COPIES / task["id"]
    if not target.exists():
        subprocess.run(["git", "init", "-q", "-b", "main", str(target)], check=True)
        run = lambda *args: subprocess.run(["git", "-C", str(target), *args], check=True)
        run("fetch", "-q", "--no-tags", task["repo"], task["base"])
        run("reset", "-q", "--hard", task["base"])
        (target / ".git" / "FETCH_HEAD").unlink(missing_ok=True)
        if task.get("hide"):
            run("rm", "-q", "--", *task["hide"])
            run("commit", "-q", "-m", "docs: remove planos antigos")
    rev = lambda ref: subprocess.run(["git", "-C", str(target), "rev-parse", ref], check=True, capture_output=True,
                                     text=True).stdout.strip()
    if rev("HEAD~1" if task.get("hide") else "HEAD") != task["base"]:
        raise SystemExit(f"{target} nao esta no commit de partida de {task['id']}")
    return target.as_posix(), rev("HEAD")


arms = [
    {"name": "um-worker", "worker": worker, "skipPlan": True, "swarm": "off"},
    {"name": "hoje", "worker": worker, "skipPlan": False, "swarm": "off"},
    {"name": "swarm", "worker": worker, "skipPlan": False, "swarm": "auto"},
]
tasks = []
for path in sorted((here / "tarefas").glob("*.json")):
    t = json.loads(path.read_text(encoding="utf-8"))
    repo, base = copy_of(t)
    tasks.append({"id": t["id"], "repo": repo, "baseRef": base, "prompt": t["prompt"],
                  "testCommand": f"python {(here / 'verificar.py').as_posix()} {t['id']}"})
for n in (1, 2, 3):
    out = {"name": f"b5-swarm-r{n}", "arms": arms, "tasks": tasks}
    (here / f"rodada-{n}.json").write_text(json.dumps(out, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
print(len(tasks), "tarefas,", len(tasks) * len(arms) * 3, "jobs")
