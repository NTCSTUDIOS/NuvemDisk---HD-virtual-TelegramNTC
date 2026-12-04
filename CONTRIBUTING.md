# Contribuindo com o NuvemDisk

Obrigado pelo interesse em contribuir com o **NuvemDisk**, projeto mantido pela **ntcstudios**!

## Como Contribuir

1. Faça um **fork** do repositório.
2. Crie uma branch para sua alteração (`git checkout -b feat/minha-melhoria` ou `fix/correcao`).
3. Mantenha o estilo de código existente:
   - **Windows (.NET 8 / C# 12):** respeite a separação modular (`Core`, `Security`, `Database`, `Telegram`, `Cache`, `Storage`, `VirtualDrive`, `App`).
   - **Android (Kotlin / Compose):** mantenha compatibilidade com o formato de snapshot `#NUVEMDISK_INDEX_V1`.
4. Rode os testes antes de abrir o Pull Request:
   ```powershell
   dotnet test tests\NuvemDisk.Tests\NuvemDisk.Tests.csproj -m:1 --disable-build-servers
   ```
5. Nunca inclua `api_id`, `api_hash`, sessões TDLib, arquivos `.db` ou binários compilados nos commits.
