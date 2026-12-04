# NuvemDisk v1.0.0 — Lançamento Inicial (`ntcstudios`)

Apresentamos a versão **1.0.0** do ecossistema **NuvemDisk**, desenvolvido pela **ntcstudios**, conectando **Windows** e **Android** usando a infraestrutura em nuvem privada do Telegram via **TDLib**.

## 📦 O que está incluído nesta versão

### 💻 NuvemDisk Desktop (Windows 10/11 x64)
- Unidade virtual nativa no Explorador de Arquivos (**`NuvemDisk (T:)`**) via **WinFsp**.
- Interface Fluent UI (temas Claro, Escuro e Sistema), bandeja do sistema, Painel, Transferências e Configurações.
- Login oficial via **QR Code** + suporte a **2FA**.
- Fragmentação automática (64 MB por padrão, até 1,95 GB por parte) sem limite artificial de 2 GB / 4 GB por arquivo.
- Verificação **SHA-256** por fragmento e arquivo completo, com reparo de partes ausentes.
- Cache local em disco com política **LRU** configurável (1 GB a 200 GB).
- Backup e restauração da árvore de arquivos no canal privado (`#NUVEMDISK_INDEX_V1`).
- Credenciais protegidas via **Windows DPAPI** e logs sanitizados.

**Arquivos para Windows:**
- `NuvemDisk-Setup-1.0.0-x64.exe` — Instalador completo (inclui verificação/instalação do WinFsp)
- `NuvemDisk-x64.msi` — Pacote MSI (requer WinFsp instalado)
- `NuvemDisk-Portable-1.0.0-win-x64.zip` — Versão portátil (requer WinFsp instalado)

### 📱 NuvemDisk Mobile (Android 7.0+)
- App nativo em **Kotlin + Jetpack Compose (Material 3)** via `tdl-coroutines` (TDLib).
- Acesso direto ao canal privado `NuvemDisk Storage` e ao índice `#NUVEMDISK_INDEX_V1`.
- Navegação por pastas com *breadcrumbs*, busca e filtros (**Tudo**, **Fotos**, **Vídeos**, **Outros**).
- Miniaturas com cache local e visualizador de fotos em tela cheia com zoom e deslize.
- Reconstrução e download de arquivos fragmentados direto para a galeria/downloads do celular.

**Arquivo para Android:**
- `NuvemDisk-Mobile-1.0.0.apk`

---

## ⚠️ Nota Importante Sobre o "1 PB"
A capacidade padrão de **1 PB** exibida na unidade `T:` é uma **capacidade virtual configurável** (1 TB a 1 PB) necessária para o Windows montar o volume via WinFsp. Ela **não representa espaço físico garantido pelo Telegram**, estando sujeita aos limites de taxa (`FloodWait`), políticas de conta e infraestrutura do Telegram. Leia [`docs/ARMAZENAMENTO_1PB.md`](docs/ARMAZENAMENTO_1PB.md) para os detalhes completos.
