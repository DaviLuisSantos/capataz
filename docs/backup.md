# Backup e restauração dos dados

## Fazer uma cópia agora

1. Com o servidor em execução, rode `capataz backup`.
2. Confira o caminho do ZIP e os avisos de arquivos ignorados e segredos omitidos.
3. Use `capataz backup list` para ver as cópias regulares, da mais nova para a mais antiga.
   O caminho é o da máquina do servidor. Guarde também uma cópia em outro disco.

O nome segue `capataz-backup-20261229143000123.zip`, com data e hora UTC até os milissegundos.
O servidor cria uma cópia consistente do SQLite antes de ler as pastas, executa
`PRAGMA quick_check` e só publica o ZIP depois de fechá-lo. Se a verificação falhar, as
cópias anteriores ficam intactas. O arquivo `backup-status.json` registra a última tentativa.

## Agendar

1. Em Configurações, abra Integrações e procure Backup. Também é possível acrescentar o
   bloco `Backup` dentro de `Capataz` no `config.json` da pasta de dados, mantendo as outras opções.

   ```json
   {
     "Capataz": {
       "Backup": {
         "Enabled": true,
         "IntervalHours": 24,
         "Keep": 7,
         "Directory": "D:\\Backups\\Capataz"
       }
     }
   }
   ```

2. Use `""` em `Directory` para gravar em `backups` na pasta de dados. Um caminho relativo
   começa na pasta de dados. Escolha um destino fora das quatro pastas incluídas no ZIP.
3. Reinicie o servidor. Ele consulta a idade da cópia mais recente após um minuto e a cada
   15 minutos. Por padrão, o intervalo é de 24 horas e ficam as sete cópias mais recentes.
   O mínimo é uma hora e uma cópia. A limpeza ocorre após uma cópia bem-sucedida, inclusive manual.
4. Rode `capataz doctor` para conferir avisos de falha ou de atraso superior ao dobro do intervalo.
   Com `Enabled` em `false`, o agendamento fica desligado e o comando manual continua disponível.

## Restaurar

1. Escolha um ZIP de origem confiável. Reserve espaço para descompactá-lo e guardar o estado atual.
   Feche o aplicativo desktop e rode `capataz stop`. Aguarde o encerramento do servidor.
2. Na máquina de destino, use a mesma pasta de dados do servidor. Se ela for personalizada,
   defina `Capataz__DataDirectory` antes de executar o comando. No Windows, o padrão é
   `%LOCALAPPDATA%\Capataz`. No Linux, normalmente é `~/.local/share/capataz`.
3. Rode `capataz backup restore "D:\Backups\Capataz\capataz-backup-20261229143000123.zip"`.
   O comando exige acesso exclusivo, valida os caminhos, os tamanhos e os hashes SHA-256
   do manifesto, executa `PRAGMA integrity_check` e recusa migrações desconhecidas.
4. Confira a data, a versão, a pasta de destino e os campos omitidos. Responda `sim` para
   substituir os dados. A opção `--yes` dispensa apenas essa pergunta.
5. Antes da troca, a CLI grava `capataz-before-restore-<dataUTC>.zip` no destino configurado.
   Essa cópia fica fora da limpeza automática. Se o banco atual estiver corrompido, seus arquivos
   brutos ficam no ZIP para recuperação manual. Um banco corrompido continua sujeito à recusa na restauração.
6. Confira os segredos. A CLI reaproveita os valores locais dos campos omitidos quando disponíveis.
   Digite novamente as credenciais ausentes e configure os tokens necessários. Inicie o servidor
   com `capataz serve` e confira os jobs, as conversas e os artefatos.

## Conteúdo e limites

O ZIP inclui `capataz.db`, a configuração sem segredos, `ui-state.json`, `golden.json`,
`memory-eval.json`, `installation.json`, `fleet.db`, `anthropic-spend.json`, `lambda.json` e `hooks-cursor.json`
quando presentes. Inclui os arquivos de `workspace-files`, `artifacts`, `chat` e `folders`
(histórico Git das pastas adotadas). O código dos repositórios externos precisa de cópia própria.

O `manifest.json` registra versão do formato, versão do Capataz, data UTC e, para cada arquivo
de dados, caminho, tamanho e SHA-256. Consulte `skipped` para arquivos indisponíveis e
`omittedSecrets` para os caminhos dos campos secretos. Os arquivos podem mudar durante a cópia.

Ficam de fora tokens de acesso, arquivos de chave, logs do servidor, worktrees, verificações,
`qworktrees`, `opencode`, `desktop`, caches, bloqueios e backups anteriores. O ZIP não é
criptografado. Proteja-o como os dados originais, pois conversas, anexos e histórico Git podem
conter informações confidenciais. As cópias de banco anteriores às migrações têm retenção própria.
