<div align="center">

# ☁️ NuvemDisk

**Ecossistema de Armazenamento em Nuvem Privada via Telegram (Windows + Android)**

Desenvolvido por **ntcstudios**

![Plataforma](https://img.shields.io/badge/Plataforma-Windows%2010%2F11%20x64%20%7C%20Android%207%2B-0078D4)
![.NET](https://img.shields.io/badge/.NET-8.0-512BD4)
![Kotlin](https://img.shields.io/badge/Android-Kotlin%20%2B%20Compose-7F52FF)
![Telegram](https://img.shields.io/badge/Backend-TDLib%20Oficial-26A5E4)
![Licença](https://img.shields.io/badge/Licen%C3%A7a-MIT-green)

</div>

---

## Visão Geral

O **NuvemDisk** é um ecossistema criado pela **ntcstudios** composto por dois aplicativos nativos — **NuvemDisk Desktop (Windows)** e **NuvemDisk Mobile (Android)** — que utilizam um canal privado da sua própria conta do Telegram (`NuvemDisk Storage`) para armazenar, organizar, fragmentar e acessar arquivos entre computador e celular.

No Windows, o sistema monta uma unidade virtual nativa no Explorador de Arquivos (**`NuvemDisk (T:)`** por padrão) usando **WinFsp**. No Android, o app móvel se conecta ao mesmo canal e lê o mesmo índice de metadados (`#NUVEMDISK_INDEX_V1`) para navegar pelas pastas, visualizar fotos e baixar arquivos completos — inclusive arquivos grandes divididos em múltiplas partes.

---

## ⬇️ Download (Versão Pronta)

Baixe os instaladores e o aplicativo Android diretamente na página de **Releases**:

👉 **[Acessar Última Release (v1.1.0)](https://github.com/NTCSTUDIOS/NuvemDisk---HD-virtual-TelegramNTC/releases/latest)**

| Plataforma | Arquivo | Observação |
|---|---|---|
| **Windows (Recomendado)** | `NuvemDisk-Setup-1.1.0-x64.exe` | Instalador completo (inclui verificação/instalação do WinFsp) |
| **Windows (MSI)** | `NuvemDisk-x64.msi` | Requer WinFsp instalado |
| **Windows (Portátil)** | `NuvemDisk-Portable-1.1.0-win-x64.zip` | Sem instalação (requer WinFsp instalado) |
| **Android 7.0+** | `NuvemDisk-Mobile-1.1.0.apk` | App nativo Kotlin / Jetpack Compose |

> Antes de usar, você precisará de um **API ID** e **API Hash** gratuitos da sua conta Telegram em [my.telegram.org](https://my.telegram.org).

---

## 📱 Os Aplicativos

### 1. 💻 NuvemDisk Desktop (`src/`) — Windows 10 / 11 (x64)
Aplicativo nativo em **.NET 8** com interface **WPF-UI (Windows 11 Fluent Design)** e arquitetura modular:

| Módulo | Responsabilidade |
|---|---|
| `NuvemDisk.Core` | Modelos de domínio (`VirtualNode`, `AppSettings`, `TransferItem`), interfaces e gerenciador da fila de transferências (`TransferManager`). |
| `NuvemDisk.Security` | Proteção **Windows DPAPI** (`CurrentUser`) para `api_id`, `api_hash` e chave de 256 bits do banco TDLib, cálculo **SHA-256** e sanitização de logs (`LogSanitizer`). |
| `NuvemDisk.Database` | Persistência **SQLite (modo WAL)** para árvore virtual de pastas/arquivos, mapa de fragmentos, índice de cache, histórico de transferências e exportação/importação de snapshots JSON. |
| `NuvemDisk.Telegram` | Integração oficial via **TDLib** (`tdjson.dll`), login por **QR Code** com **2FA em memória**, criação/busca automática do canal privado `NuvemDisk Storage`, upload/download com suporte a `offset/limit` e tratamento automático de `FloodWait` (429). |
| `NuvemDisk.Cache` | Cache local inteligente em disco com política **LRU** (padrão de **10 GB**, ajustável de **1 GB a 200 GB**), área de *staging* e medição exata de uso. |
| `NuvemDisk.Storage` | Motor de fragmentação (`ChunkedStorageEngine`) sem limite artificial de 2 GB / 4 GB, verificação SHA-256 por parte e por arquivo completo, reparo/reenvio de partes ausentes, leitura por faixa de bytes e backup do índice no canal. |
| `NuvemDisk.VirtualDrive` | Sistema de arquivos em modo usuário sobre **WinFsp**, montando `NuvemDisk (T:)` (letra configurável), com leitura assíncrona (`STATUS_PENDING`), escrita via *staging* com *commit* em background e capacidade virtual configurável até **1 PB**. |
| `NuvemDisk.App` | Interface Fluent UI com temas **Claro / Escuro / Sistema**, ícone na bandeja do sistema, Painel Principal, Transferências (pausar, retomar, cancelar, tentar novamente), Login QR e Configurações. |

---

### 2. 📱 NuvemDisk Mobile (`android/`) — Android 7.0+ (API 24+)
Aplicativo nativo em **Kotlin + Jetpack Compose (Material 3)** utilizando **TDLib** (`dev.g000sha256:tdl-coroutines`), compilado para `arm64-v8a` e `armeabi-v7a`:

- **Mesmo cofre do PC:** Conecta à mesma conta Telegram (telefone, código SMS/Telegram e 2FA), detecta canais privados (`NuvemDisk Storage` ou outros canais privados da conta) e carrega o snapshot mais recente `#NUVEMDISK_INDEX_V1`.
- **Navegação e filtros:** *Breadcrumbs* de pastas, busca instantânea por nome, estatísticas por pasta (itens, fotos recursivas e tamanho total), filtros (**Tudo**, **Fotos**, **Vídeos**, **Outros**) e alternância entre grade e lista.
- **Galeria e pré-visualização:** Geração automática de miniaturas com cache local em disco e visualizador de fotos em tela cheia (`PhotoViewerScreen`) com gesto de pinça/zoom, deslize horizontal e pré-carregamento das imagens vizinhas.
- **Reconstrução e download para o aparelho:** Remonta arquivos grandes divididos em múltiplos fragmentos pelo Windows, salva em `Pictures/NuvemDisk`, `Movies/NuvemDisk` ou `Downloads/NuvemDisk` via `MediaStore` e permite compartilhar ou abrir em aplicativos externos via `FileProvider`.

> **Papel de cada app atualmente:** O **Desktop (Windows)** é o cliente completo de montagem de disco, upload, fragmentação e sincronização de índice; o **Mobile (Android)** é o cliente móvel de navegação, visualização, cache e download/exportação para o celular.

---

## ⚠️ A Realidade Sobre o Armazenamento e o "1 PB"

Transparência total é parte fundamental deste projeto. Antes de usar o NuvemDisk, entenda exatamente como o armazenamento funciona e o que o **"1 PB"** realmente representa — veja também a explicação completa em [`docs/ARMAZENAMENTO_1PB.md`](docs/ARMAZENAMENTO_1PB.md).

### 1. O "1 PB" é uma capacidade **virtual configurável**, NÃO espaço físico garantido
- Para montar uma unidade no Windows Explorer, o driver **WinFsp** exige informar um `TotalSize` e um `FreeSize` em `GetVolumeInfo`.
- Por padrão, o NuvemDisk informa `1.125.899.906.842.624` bytes (**1 PiB / "1 PB" virtual**), mas você pode alterar nas Configurações para **1 TB, 10 TB, 100 TB, 500 TB ou 1 PB**.
- O campo **Espaço utilizado** é a soma real dos arquivos registrados no banco SQLite local (`nodes` onde `is_directory = 0`), e o **Disponível estimado** é apenas `Capacidade Virtual - Espaço Utilizado`.
- **O Telegram NÃO reserva, NÃO promete e NÃO garante 1 PB de disco para a sua conta.**

### 2. Como o armazenamento funciona na prática (e seus limites reais)
O Telegram não aplica uma cota fixa por canal privado (como 15 GB do Google Drive gratuito), o que permite acumular grandes volumes de dados em canais privados. Porém, existem **limites técnicos e operacionais reais**:

1. **Limite por arquivo do Telegram (2 GB / 4 GB):** Contas gratuitas aceitam no máximo **2 GB** por documento enviado (Premium até **4 GB**). O NuvemDisk contorna essa barreira dividindo arquivos em blocos de **64 MB** por padrão (configurável até **1.950 MB / ~1,95 GB** por parte para ficar seguro abaixo dos 2 GB), permitindo arquivos de qualquer tamanho total, retomada por fragmento e leitura parcial sob demanda.
2. **Controle de taxa (`FloodWait` / HTTP 429) e velocidade:** O Telegram limita a frequência de requisições e uploads/downloads. Transferências em massa acionam `FloodWait`, exigindo pausas automáticas. O desempenho depende da sua conexão e dos servidores do Telegram — não equivale a um SSD local nem a um storage corporativo (S3/OneDrive).
3. **Dependência do índice de metadados (`#NUVEMDISK_INDEX_V1`):** Arquivos grandes ficam no canal como fragmentos numerados (`.part0001of0010`, etc.). Sem o banco SQLite local (`%LocalAppData%\NuvemDisk\Metadata\nuvemdisk.db`) ou sem o backup do índice (`nuvemdisk_index.json`) salvo no canal, a estrutura de pastas e o mapeamento dos fragmentos não se reconstroem sozinhos. **Mantenha o backup do índice sempre sincronizado.**
4. **Privacidade real:** Os dados vão apenas para um canal privado sem link público, e as credenciais locais no Windows são cifradas via DPAPI (`CurrentUser`), mas **os fragmentos em si são armazenados como documentos normais no servidor do Telegram** (não há criptografia ponta-a-ponta antes do upload por padrão). Para arquivos altamente sigilosos, criptografe-os antes de enviar (ex.: 7-Zip AES-256, Cryptomator ou VeraCrypt).
5. **Risco de conta e Termos de Serviço:** Todo armazenamento depende da sua conta Telegram permanecer ativa e em conformidade com os Termos de Serviço do Telegram. **Nunca utilize este projeto como única cópia de arquivos insubstituíveis.**

---

## 🔒 Segurança e Privacidade

- **Credenciais protegidas:** `api_id`, `api_hash` e a `DatabaseEncryptionKey` (256 bits) da TDLib são cifradas no Windows via **DPAPI (`DataProtectionScope.CurrentUser`)**.
- **Sem senhas em disco:** A senha 2FA é processada apenas em memória durante a autenticação.
- **Sanitização de logs:** Os logs locais em `%LocalAppData%\NuvemDisk\Logs` passam pelo `LogSanitizer`, removendo tokens, hashes, segredos e telefones.
- **Canal privado isolado:** Nenhum link público é gerado e o canal `NuvemDisk Storage` permanece privado na sua conta.

---

## 🛠️ Como Compilar e Executar

### Requisitos — Windows (Desktop)
1. **Windows 10 ou Windows 11 (x64)**
2. **.NET 8 SDK**
3. **WinFsp** (`installer/redist/winfsp-setup.msi` ou [winfsp.dev](https://winfsp.dev)) — obrigatório para montar a unidade `T:`
4. **API ID** e **API Hash** da sua conta Telegram obtidos em [my.telegram.org](https://my.telegram.org)
5. *(Opcional para gerar `.msi` e `.exe`)* **WiX Toolset v3**

```powershell
# Restaurar dependências
dotnet restore NuvemDisk.sln

# Compilar solução em Release
dotnet build NuvemDisk.sln -c Release -m:1 --disable-build-servers

# Executar testes automatizados
dotnet test tests\NuvemDisk.Tests\NuvemDisk.Tests.csproj -m:1 --disable-build-servers

# Gerar pacote portátil (.zip) e, se WiX v3 estiver instalado, MSI e Setup (.exe)
powershell -ExecutionPolicy Bypass -File .\installer\build-release.ps1
```

Os artefatos são gerados em `installer/output/`:
- `NuvemDisk-Setup-1.1.0-x64.exe` (instalador completo com verificação/instalação do WinFsp)
- `NuvemDisk-x64.msi`
- `NuvemDisk-Portable-1.1.0-win-x64.zip`

### Requisitos — Android (Mobile)
1. **Android Studio** (ou Gradle + Android SDK API 36/37 e JDK 17)
2. Crie `android/local.properties` apontando para o seu Android SDK (`sdk.dir=...`) ou abra a pasta `android/` diretamente no Android Studio.

```powershell
cd android
gradle assembleRelease
```

---

## 📚 Documentação Adicional

- [Arquitetura Técnica (`docs/ARCHITECTURE.md`)](docs/ARCHITECTURE.md)
- [A Realidade sobre o Armazenamento e 1 PB (`docs/ARMAZENAMENTO_1PB.md`)](docs/ARMAZENAMENTO_1PB.md)
- [Notas de Release v1.1.0 (`RELEASE_NOTES_v1.1.0.md`)](RELEASE_NOTES_v1.1.0.md)
- [Notas de Release v1.0.0 (`RELEASE_NOTES_v1.0.0.md`)](RELEASE_NOTES_v1.0.0.md)
- [Segurança (`SECURITY.md`)](SECURITY.md)
- [Avisos de Terceiros e WinFsp (`THIRD_PARTY_NOTICES.md`)](THIRD_PARTY_NOTICES.md)

---

## 📄 Licença

Distribuído sob a licença **MIT** — veja [`LICENSE`](LICENSE) para detalhes.

Inclui integração com **WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos** ([github.com/winfsp/winfsp](https://github.com/winfsp/winfsp)). Veja [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).

---

<div align="center">
Desenvolvido por <strong>ntcstudios</strong>
</div>
