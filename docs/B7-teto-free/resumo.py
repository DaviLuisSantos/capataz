"""Tabelas do relatorio da medicao B7, lidas do servidor da medicao. So faz GET.

Uso: python resumo.py [conjunto ...]     padrao: as quatro rodadas

O servidor e http://127.0.0.1:5327, ou o da variavel CAPATAZ_URL.
"""
import json
import os
import sys
import urllib.request
from collections import defaultdict

BASE = os.environ.get("CAPATAZ_URL", "http://127.0.0.1:5327").rstrip("/")
ROLES = ["plan", "worker", "repair", "review", "unknown"]
# Limites por dia que o Capataz usa (base.json e opcoes). O do OpenRouter e da conta, com todos os modelos juntos.
GEMINI = {"gemini-4-hydrogen": 20, "gemini-3.8-flash": 250, "gemini-3.6-flash": 250, "gemini-3.5-flash-lite": 250}
OPENROUTER = 50
RESERVES = [80, 70, 60, 50, 40, 30, 20]


def get(path: str) -> dict:
    with urllib.request.urlopen(BASE + path, timeout=60) as response:
        return json.load(response)


def table(head: list[str], rows: list[list]) -> None:
    print("| " + " | ".join(head) + " |")
    print("|" + "---|" * len(head))
    for row in rows:
        print("| " + " | ".join(str(c) for c in row) + " |")
    print()


def fits(job: dict, reserve: int) -> bool:
    """Se as chamadas do job caberiam no teto de um dia inteiro. No Gemini soma os modelos, porque o job troca entre eles."""
    share = lambda limit: limit * (100 - reserve) // 100
    return (job["calls"]["gemini"] <= sum(share(limit) for limit in GEMINI.values())
            and job["calls"]["openrouter"] <= share(OPENROUTER))


def main() -> int:
    sets = sys.argv[1:] or ["b7-gemini-1", "b7-gemini-2", "b7-openrouter-1", "b7-openrouter-2"]
    jobs = []
    for name in sets:
        for cell in get(f"/paired/{name}")["cells"]:
            found = get(f"/stats/free-calls?from=2027-01-01&jobId={cell['jobId']}")["jobs"]
            job = {"set": name, "task": cell["task"], "id": cell["jobId"], "seconds": cell["seconds"],
                   "outcome": "pending", "pauses": 0, "partial": False, "calls": defaultdict(int),
                   "roles": defaultdict(int), "limited": 0, "rows": []}
            if found:
                job.update(outcome=found[0]["outcome"], pauses=found[0]["pauses"], partial=found[0]["partialCoverage"],
                           rows=found[0]["tasks"])
            if cell.get("void"):
                job["outcome"] = f"nula ({cell['void']})"
            for row in job["rows"]:
                job["calls"][row["provider"]] += row["calls"]["requests"]
                job["roles"][row.get("role") or "unknown"] += row["calls"]["requests"]
                job["limited"] += row["calls"]["rateLimited"]
            jobs.append(job)
    if not jobs:
        print("Nenhum job nesses conjuntos ainda.")
        return 1

    print("### Por execucao\n")
    table(["Conjunto", "Tarefa", "Resultado", "Min", "Chamadas", *ROLES, "429", "Pausas", "Parcial"],
          [[j["set"], j["task"], j["outcome"], f"{j['seconds'] / 60:.0f}", sum(j["calls"].values()),
            *(j["roles"][r] for r in ROLES), j["limited"], j["pauses"], "sim" if j["partial"] else ""] for j in jobs])

    print("### Por papel e provider\n")
    total = defaultdict(lambda: [0, 0])
    for job in jobs:
        for row in job["rows"]:
            cell = total[row.get("role") or "unknown", row["provider"], row["model"]]
            cell[0] += row["calls"]["requests"]
            cell[1] += row["calls"]["rateLimited"]
    table(["Papel", "Provider", "Modelo", "Chamadas", "429"], [[*key, *value] for key, value in sorted(total.items())])

    print("### Quantas execucoes aprovadas caberiam no teto\n")
    approved = [j for j in jobs if j["outcome"] == "approved"]
    if not approved:
        print("Nenhuma execucao aprovada: nao da para calibrar com esta amostra.")
        return 0
    groups = {name: [j for j in approved if j["set"].startswith(prefix)]
              for name, prefix in (("gemini", "b7-gemini"), ("openrouter", "b7-openrouter"))}
    table(["ReservePercent", "Gemini por modelo (20 / 250)", "OpenRouter", *(f"Aprovadas, {g}" for g in groups)],
          [[r, f"{20 * (100 - r) // 100} / {250 * (100 - r) // 100}", OPENROUTER * (100 - r) // 100,
            *(f"{sum(fits(j, r) for j in group)} de {len(group)}" for group in groups.values())] for r in RESERVES])
    return 0


if __name__ == "__main__":
    sys.exit(main())
