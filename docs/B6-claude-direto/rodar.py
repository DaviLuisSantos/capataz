"""Braco "Claude Code sozinho" da issue #89, nas tarefas da medicao B5 que a aceitacao cobre por inteiro.

Uso: python rodar.py [--so a1] [--rodadas 2]

Cada execucao parte de um clone novo e sem remoto do repositorio isolado da tarefa. O Claude roda sem as
configuracoes, a memoria e os servidores MCP do usuario, que poderiam trazer a solucao. O resultado de cada uma vai
para resultados.jsonl; rodar de novo pula o que ja existe. Execucao que para no limite de uso do Claude nao conta: o
script espera a cota voltar e a repete.
"""
import argparse
import json
import os
import shutil
import subprocess
import time
import urllib.request
from datetime import datetime, timezone
from pathlib import Path

HERE = Path(__file__).resolve().parent
B5 = HERE.parent / "B5-swarm"
WORK = Path("D:/Projetos/_b6-claude")
RESULTS = HERE / "resultados.jsonl"
TASKS = ["a1", "s1", "a2", "s2", "a4", "e1", "e2", "s3"]
MODEL = "claude-sonnet-5-6"
TOOLS = ["Read", "Edit", "Write", "Glob", "Grep",
         *[f"Bash({c}:*)" for c in ("dotnet", "git", "npm", "npx", "node", "ls", "cat", "grep", "find", "python")]]


def week() -> float | None:
    try:
        with urllib.request.urlopen("http://127.0.0.1:5317/claude/usage", timeout=20) as r:
            windows = json.load(r)["windows"]
        return next(w["usedPercent"] for w in windows if w["kind"] == "week" and not w.get("scope"))
    except (OSError, StopIteration, KeyError, ValueError):
        return None


def git(repo: Path, *args: str) -> str:
    return subprocess.run(["git", "-C", str(repo), *args], check=True, capture_output=True, text=True,
                          encoding="utf-8").stdout.strip()


def run(task: dict, n: int) -> dict:
    repo = WORK / f"{task['id']}-r{n}"
    if repo.exists():
        # Sobra de uma execucao interrompida desta mesma medicao.
        subprocess.run(["cmd", "/c", "rmdir", "/s", "/q", str(repo)], check=True)
    subprocess.run(["git", "clone", "-q", "--no-hardlinks", task["repo"], str(repo)], check=True)
    git(repo, "remote", "remove", "origin")
    git(repo, "checkout", "-q", "-B", "main", task["baseRef"])
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith(("CLAUDE", "ANTHROPIC"))}
    before, start = week(), time.monotonic()
    out = {"task": task["id"], "run": n, "model": MODEL, "startedAt": datetime.now(timezone.utc).isoformat()}
    try:
        done = subprocess.run(
            [shutil.which("claude"), "-p", "--model", MODEL, "--output-format", "json", "--no-session-persistence",
             "--setting-sources", "project", "--strict-mcp-config", "--permission-mode", "acceptEdits",
             "--allowedTools", *TOOLS],
            input=task["prompt"], cwd=repo, env=env, capture_output=True, text=True, encoding="utf-8", timeout=3600)
        data = json.loads(done.stdout)
        data = data[-1] if isinstance(data, list) else data
        out |= {"error": data.get("is_error"), "turns": data.get("num_turns"), "costUsd": data.get("total_cost_usd"),
                "usage": data.get("usage"), "said": (data.get("result") or "")[-600:]}
    except subprocess.TimeoutExpired:
        out |= {"error": True, "said": "timeout de 60 min"}
    except ValueError:
        out |= {"error": True, "said": (done.stdout + done.stderr)[-600:]}
    out["seconds"] = round(time.monotonic() - start)
    git(repo, "add", "-A")
    out["files"] = len(git(repo, "diff", "--cached", "--name-only", task["baseRef"]).splitlines())
    log = WORK / f"{repo.name}.log"
    with log.open("w", encoding="utf-8") as f:
        out["accepted"] = subprocess.run(task["testCommand"], cwd=repo, shell=True, stdout=f, stderr=f, env=env,
                                         timeout=1800).returncode == 0
    return out | {"weekBefore": before, "weekAfter": week()}


def out_of_quota(result: dict) -> bool:
    said = (result.get("said") or "").lower()
    return bool(result.get("error")) and any(w in said for w in ("limit", "quota", "429", "credit"))


def main() -> None:
    args = argparse.ArgumentParser()
    args.add_argument("--so")
    args.add_argument("--rodadas", type=int, default=2)
    a = args.parse_args()
    WORK.mkdir(parents=True, exist_ok=True)
    tasks = {t["id"]: t for t in json.loads((B5 / "rodada-1.json").read_text(encoding="utf-8"))["tasks"]}
    done = set()
    if RESULTS.exists():
        done = {(r["task"], r["run"]) for r in map(json.loads, RESULTS.read_text(encoding="utf-8").splitlines())}
    for n in range(1, a.rodadas + 1):
        for name in [a.so] if a.so else TASKS:
            if (name, n) in done:
                continue
            while out_of_quota(result := run(tasks[name], n)):
                print(f"{name} r{n}: sem cota do Claude, espero 5 min e repito", flush=True)
                time.sleep(300)
            with RESULTS.open("a", encoding="utf-8") as f:
                f.write(json.dumps(result, ensure_ascii=False) + "\n")
            print({k: result.get(k) for k in ("task", "run", "accepted", "error", "turns", "costUsd", "seconds", "files",
                                              "weekBefore", "weekAfter")}, flush=True)
    print("fim", flush=True)


if __name__ == "__main__":
    main()
