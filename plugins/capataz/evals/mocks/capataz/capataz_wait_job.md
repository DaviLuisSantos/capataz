---
expect:
  jobId: job-eval-1
---

{"id":"job-eval-1","status":"Completed","isTerminal":true,"unverified":false,"nextStep":"Review it with capataz_diff_job, then capataz_merge_job or capataz_discard_job.","testCommand":"npm test","integrationBranch":"capataz/job-eval-1","subtasks":[{"id":"s1","title":"Validar e-mail no cadastro","worker":"codex","status":"Completed","files":["src/cadastro/validar.ts","src/cadastro/validar.test.ts"]}],"durationMs":184000}
