# Testes

Teste existe para provar que nada quebrou, rápido.

- Durante a feature, rode só o que ela toca: `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~NomeDaClasse"`.
- No fim, uma vez: `dotnet test tests/Capataz.Tests` (cerca de 1 min). Não rode `-p:AllTests=true`: é do release.
- Mudou `src/Capataz.Web`: `npm test` nessa pasta (segundos). Só web não precisa de `dotnet test`.
- Feature nova: 1 a 3 testes do comportamento, chamando a classe direto. Nada de subir servidor, git ou processo se dá para
  testar a lógica sem isso.
- Não crie um teste de ponta a ponta por variação, nem matriz de combinações. Um por fluxo novo, no máximo.
- Passou de 1 s: simplifique ou marque `[Trait("Category", "Slow")]`.
- Nada de `Sleep`/`Delay` fixo: espere a condição.
