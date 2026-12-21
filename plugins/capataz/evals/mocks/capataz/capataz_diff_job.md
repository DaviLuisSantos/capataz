---
expect:
  jobId: job-eval-1
---

diff --git a/src/cadastro/validar.ts b/src/cadastro/validar.ts
--- a/src/cadastro/validar.ts
+++ b/src/cadastro/validar.ts
@@ -1,5 +1,8 @@
+const EMAIL = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;
+
 export function validarCadastro(dados: Cadastro): string[] {
   const erros: string[] = [];
   if (!dados.nome) erros.push("nome obrigatório");
+  if (!EMAIL.test(dados.email)) erros.push("e-mail inválido");
   return erros;
 }
diff --git a/src/cadastro/validar.test.ts b/src/cadastro/validar.test.ts
--- a/src/cadastro/validar.test.ts
+++ b/src/cadastro/validar.test.ts
@@ -8,4 +8,16 @@ describe("validarCadastro", () => {
     expect(validarCadastro({ nome: "", email: "ana@exemplo.com" })).toContain("nome obrigatório");
   });
+
+  it("recusa e-mail sem arroba", () => {
+    expect(validarCadastro({ nome: "Ana", email: "ana.exemplo.com" })).toContain("e-mail inválido");
+  });
+
+  it("recusa e-mail sem domínio", () => {
+    expect(validarCadastro({ nome: "Ana", email: "ana@" })).toContain("e-mail inválido");
+  });
+
+  it("aceita e-mail válido", () => {
+    expect(validarCadastro({ nome: "Ana", email: "ana@exemplo.com" })).toEqual([]);
+  });
 });
