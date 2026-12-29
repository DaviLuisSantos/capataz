# Glossary

[Português](glossario.md)

The words below are the ones the interface uses; the Portuguese term is in parentheses.

**Session** (Sessão)
The thread of work that appears in the sidebar, in the tabs and on the Board.
It groups one or more requests about the same subject, with their history.

**Request** (Pedido)
Each message you send inside a session.
It can only read the repository (a question) or change it.

**Plan** (Plano)
The split of a request into subtasks, with the dependencies between them.
Simple requests can skip the plan and go straight to a worker.

**Worker** (Executor)
The agent that does the work of a request or of a subtask (Claude, Codex, Gemini and others).
It only edits files; Capataz is the one that runs the tests.

**Planning** (Planejamento)
The role that reads the repository and builds the plan.
It has its own provider and model, separate from the workers.

**Worktree**
A separate working copy of the same git repository.
Each worker works in its own, without touching the files you have open.

**Integration branch** (Branch de integração)
The branch that joins the results of the subtasks, in the order of the plan.
It is what the request delivers; your branch does not change until the merge.
It is kept outside the list of branches: `git branch` does not show it.

**Merge**
Bringing the integration branch into your branch.
It happens when you ask, or on its own if automatic merge is on.

**Verification** (Verificação)
Running the request's test (or build) command in a clean worktree.
Without a test command, the delivery is marked as finished without verification.

**Repair** (Reparo)
The automatic fix of a build, test or conflict failure.
Capataz tries a cheap worker first and checks the result again.

**Escalation** (Escalonamento)
Handing the work to a stronger resource when the previous attempt fails.
It applies to repair, to the planning model and to requests that ran without a plan.

**Quota** (Cota)
The usage limit a provider gives in a time window (hours, week or month).
Capataz measures how much is left and takes it into account when choosing the worker.

**Subscription equivalent** (Equivalente de assinatura)
How much the use made through a subscription would cost if it were billed by the API, in US$.
It is an estimate: nothing is charged, but the use consumes the quota.
