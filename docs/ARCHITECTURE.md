# Arquitetura Técnica — NuvemDisk

## Visão Geral do Fluxo de Dados

```
Windows Explorer (T:\)
   │  IRP Read / Write / Create / Rename / Delete / ReadDirectory
   ▼
NuvemDisk.VirtualDrive (WinFsp FileSystemBase + FileSystemHost)
   ├── Escrita: staging local rápido -> Cleanup -> Commit assíncrono em background
   └── Leitura: consulta cache local -> se ausente, STATUS_PENDING -> baixa só o chunk necessário
   ▼
NuvemDisk.Storage (ChunkedStorageEngine)
   ├── Divide arquivos em blocos configuráveis (padrão 64 MB, sem limite artificial de 2/4 GB)
   ├── Calcula SHA-256 por chunk e do arquivo completo
   └── Verifica partes ausentes e reenvia apenas fragmentos pendentes/falhos
   ▼
NuvemDisk.Cache (LocalCacheManager)  ◄──►  NuvemDisk.Database (SQLite WAL)
   └── Cache em disco com política LRU            └── Árvore virtual, chunks, transferências, snapshot
   ▼
NuvemDisk.Telegram (TdLibTelegramService)
   ├── Autenticação oficial por QR Code + 2FA em memória
   ├── Canal privado dedicado ("NuvemDisk Storage") sem link público
   ├── DownloadFile com suporte a offset/limit e controle de FloodWait (429)
   └── NuvemDisk.Security: DPAPI (CurrentUser) para api_id/api_hash e chave do banco TDLib
```

## Capacidade Virtual de 1 PB (Configurável)

- `WinFsp.GetVolumeInfo` informa `TotalSize = VirtualCapacityBytes` (padrão `1.125.899.906.842.624` bytes = 1 PB) e `FreeSize = max(0, TotalSize - UsedBytesReal)`.
- O valor de `UsedBytesReal` é calculado exclusivamente pela soma real dos arquivos registrados no banco SQLite (`nodes` onde `is_directory = 0`).
- A interface exibe explicitamente que a capacidade é **virtual e configurável**, não representando espaço físico garantido pelo Telegram.

## Matriz de Testes Obrigatórios (14 Cenários)

| # | Cenário | Verificação Automatizada | Verificação E2E ao Vivo (Requer WinFsp + Conta Telegram) |
|---|---|---|---|
| 1 | Login por QR Code | — (TDLib interativo) | `LoginPage` + scan no app Telegram móvel |
| 2 | Conexão com Telegram | `TdLibTelegramService` compilado | Conexão real via `tdjson.dll` |
| 3 | Criação da unidade `T:` | `VirtualFileSystem_VolumeInfo1Pb...` | Montagem WinFsp no Windows Explorer |
| 4 | Criação de pastas | `DirectoryCrud_MoveRename...` + `VirtualFileSystem...` | `mkdir T:\Teste` no Explorer/CMD |
| 5 | Upload de arquivos | `Chunking_PartialRangeRead...` | Copiar/colar para `T:\` + aba Transferências |
| 6 | Download de arquivos | `Chunking_PartialRangeRead...` | Abrir/copiar de `T:\` |
| 7 | Divisão de arquivos grandes | `Chunking_PartialRangeRead...` (4 partes + SHA-256) | Arquivo > tamanho de chunk (ex: > 64 MB / > 2 GB) |
| 8 | Reconstrução dos arquivos | `Chunking_PartialRangeRead...` | Comparação byte-a-byte / SHA-256 |
| 9 | Renomeação | `DirectoryCrud_MoveRename...` + `VirtualFileSystem...` | Renomear pasta/arquivo em `T:\` |
| 10 | Exclusão | `DirectoryCrud_MoveRename...` | Excluir em `T:\` + revogação no canal |
| 11 | Cache | `LocalCache_EnforceLimit...` | Limite de cache, uso em disco e limpeza |
| 12 | Reconexão | `ReconnectMonitorLoopAsync` em `AppController` | Queda/retorno de rede com `AutoReconnect` |
| 13 | Recuperação após fechar | `DirectoryCrud_MoveRename...` (`ExportSnapshot` / `ImportSnapshot`) | Fechar app, reabrir e restaurar índice |
| 14 | Integridade dos arquivos | `SecurityTests` + `VerifyFileIntegrityAsync` | Verificação SHA-256 por fragmento e completo |
