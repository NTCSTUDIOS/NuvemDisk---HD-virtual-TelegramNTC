# A Realidade Sobre o Armazenamento e o "1 PB" no NuvemDisk

Este documento detalha tecnicamente como o **NuvemDisk** (criado pela **ntcstudios**) gerencia espaço, fragmentos, metadados e por que a unidade exibe **1 PB** por padrão no Windows.

---

## 1. Por que aparece "1 PB" no Windows Explorer?

No código-fonte (`NuvemDisk.Core/Models/AppSettings.cs` e `NuvemDisk.VirtualDrive/NuvemDiskFileSystem.cs`):

- `OnePetabyteBytes = 1_125_899_906_842_624L` ($1024^5$ bytes = 1 PiB, exibido na interface como **1 PB**).
- Quando o Windows consulta o tamanho do disco `T:`, o método `NuvemDiskFileSystem.GetVolumeInfo` retorna:
  - `TotalSize = VirtualCapacityBytes` (padrão 1 PB, configurável entre `1 TB`, `10 TB`, `100 TB`, `500 TB` e `1 PB`).
  - `UsedBytesReal` = soma real da coluna `size` de todos os arquivos (`is_directory = 0`) no banco SQLite local.
  - `FreeSize = max(0, TotalSize - UsedBytesReal)`.

**Resumo honesto:** O "1 PB" é uma **capacidade virtual fictícia/configurável** necessária para que o Windows Explorer monte o sistema de arquivos e não bloqueie cópias acusando "disco cheio". **O Telegram não garante 1 PB de espaço reservado.**

---

## 2. Como os arquivos são armazenados no Telegram

1. **Canal Privado (`NuvemDisk Storage`):**
   - Criado automaticamente como supergrupo/canal privado sem username público.
2. **Fragmentação (`ChunkedStorageEngine`):**
   - Cada arquivo é dividido em blocos de **64 MB** por padrão (configurável até **1.950 MB** por parte).
   - Esse limite máximo de 1.950 MB mantém cada parte abaixo do teto de **2 GB** das contas gratuitas do Telegram (contas Premium suportam até 4 GB por arquivo).
   - Cada parte recebe um hash **SHA-256** individual, além do SHA-256 do arquivo completo.
   - Se um upload falhar no meio, os fragmentos já enviados com o mesmo hash podem ser reaproveitados na retomada.
3. **Leitura parcial sob demanda:**
   - No Windows, abrir ou fazer streaming de um arquivo grande não obriga o download completo imediato: o driver solicita apenas os bytes/chunks necessários (`DownloadFileAsync` com `offset` e `limit`), salvando no cache LRU local.

---

## 3. O papel crítico do índice (`#NUVEMDISK_INDEX_V1`)

Sem o banco de metadados, os documentos no canal do Telegram são apenas blocos binários sem hierarquia de pastas.

- **Localmente no Windows:** Tudo fica salvo em `%LocalAppData%\NuvemDisk\Metadata\nuvemdisk.db` (SQLite em modo WAL).
- **Backup em nuvem:** O NuvemDisk exporta um arquivo `nuvemdisk_index.json` contendo toda a árvore de pastas, arquivos e IDs de mensagens dos chunks, enviando-o para o canal privado com a tag `#NUVEMDISK_INDEX_V1`.
- **Uso no Android e recuperação em outro PC:** Tanto a função *"Restaurar Índice do Telegram"* no Windows quanto o **NuvemDisk Mobile (Android)** leem exatamente esse último snapshot `#NUVEMDISK_INDEX_V1` no canal privado.

---

## 4. Limitações reais que todo usuário deve saber

| Aspecto | Realidade Técnica |
|---|---|
| **Cota total** | O Telegram não impõe uma cota fixa por canal, mas está sujeito às políticas e infraestrutura do próprio Telegram. |
| **Tamanho máximo de arquivo** | Ilimitado na camada lógica do NuvemDisk via fragmentação, respeitando o limite de até 2 GB (ou 4 GB Premium) por fragmento no Telegram. |
| **Velocidade** | Limitada pela sua internet, pelos servidores do Telegram e por regras anti-abuso (`FloodWait` / 429). Não substitui um SSD local. |
| **Criptografia dos dados** | Credenciais e chave do banco TDLib são protegidas localmente com DPAPI, mas **os fragmentos enviados ao canal não são criptografados ponta-a-ponta antes do upload por padrão**. |
| **Confiabilidade de longo prazo** | Depende da conta Telegram ativa e do cumprimento dos Termos de Serviço. Não deve ser usado como único backup de dados críticos. |
