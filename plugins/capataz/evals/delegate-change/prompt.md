---
description: A precise, self-contained change is handed to Capataz, tested, reviewed and merged.
tags: [delegation]
runs: 2
max_turns: 15
allowed_tools: [Read, Glob, Grep, Skill]
---

In the git repository at C:/repos/shop (everything is committed), the signup validation in src/cadastro/validar.ts accepts
any e-mail (`Cadastro.email` is a required string). Hand this off to Capataz: make validarCadastro reject an e-mail without "@" or without a domain, with a unit
test for each case and one for a valid e-mail, next to the existing ones in src/cadastro/validar.test.ts. Nothing else may change. The tests run with `npm test`.
When it is done and looks right, merge it and tell me what changed.
