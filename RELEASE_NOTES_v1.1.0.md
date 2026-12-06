# NuvemDisk v1.1.0 — Melhorias de Velocidade e Cache (`ntcstudios`)

Esta atualização do **NuvemDisk** traz otimizações focadas em acelerar o carregamento de imagens, leitura em cache e downloads tanto no **Windows (Desktop)** quanto no **Android (Mobile)**.

## 🚀 Novidades da v1.1.0

### 💻 NuvemDisk Desktop (Windows 10/11 x64)
- **Leitura em cache muito mais rápida (`ChunkedStorageEngine`):** validação em memória por tamanho e timestamp dos fragmentos já verificados, evitando recalcular SHA-256 do bloco inteiro a cada leitura do Windows Explorer.
- **Menos acessos ao SQLite e menos cópias em disco (`LocalCacheManager`):**
  - Atualização de `LastAccessedUtc` limitada a no máximo uma vez a cada 60 segundos por fragmento.
  - Novo método `StoreChunkByMoveAsync` que move arquivos de `staging` diretamente para o cache no mesmo volume em vez de copiá-los byte a byte.
- **Downloads paralelos e menos chamadas à API (`TdLibTelegramService`):**
  - Download de até 3 fragmentos em paralelo em arquivos grandes (`DownloadFileAsync`).
  - Cache em memória de arquivos resolvidos (`_resolvedFiles`) para reduzir consultas `GetMessage` repetidas.

### 📱 NuvemDisk Mobile (Android 7.0+)
- **Carregamento mais ágil na galeria e no visualizador (`NuvemTelegramManager`, `MainViewModel`, `PhotoViewerScreen`):**
  - Aumento da concorrência de miniaturas (`Semaphore(6)`) e download paralelo de até 3 fragmentos para arquivos divididos.
  - Priorização da foto aberta em tela cheia sobre a fila de miniaturas da grade.
  - Cancelamento automático de downloads de miniaturas pendentes ao trocar de pasta, canal, filtro ou busca.
  - Cache em memória de metadados de mensagens (`resolvedChunkFiles`) para evitar chamadas redundantes de `getMessage`.
  - Cálculo do tamanho do cache movido para `Dispatchers.IO` com throttle, removendo travamentos da thread principal de UI.

---

## 📦 Arquivos desta Release

**Windows (x64):**
- `NuvemDisk-Setup-1.1.0-x64.exe` — Instalador completo (inclui verificação/instalação do WinFsp)
- `NuvemDisk-x64.msi` — Pacote MSI (requer WinFsp instalado)
- `NuvemDisk-Portable-1.1.0-win-x64.zip` — Versão portátil self-contained (requer WinFsp instalado)

**Android (7.0+):**
- `NuvemDisk-Mobile-1.1.0.apk` — Aplicativo nativo Kotlin / Jetpack Compose

**Integridade:**
- Consulte `SHA256SUMS.txt` nos anexos da release para verificar os hashes de cada arquivo.
