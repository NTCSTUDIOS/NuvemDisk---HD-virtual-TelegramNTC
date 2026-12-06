param(
    [string]$Configuration = "Release",
    [string]$DotnetExe = "dotnet",
    [string]$WixBinDir = $env:WIX
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$root = Split-Path -Parent $PSScriptRoot
$publishDir = Join-Path $PSScriptRoot "publish\win-x64"
$outDir = Join-Path $PSScriptRoot "output"
$objDir = Join-Path $PSScriptRoot "obj"

$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"

if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
New-Item -ItemType Directory -Force -Path $publishDir, $outDir, $objDir | Out-Null

Write-Host "==> Restaurando pacotes..."
& $DotnetExe restore (Join-Path $root "NuvemDisk.sln")
if ($LASTEXITCODE -ne 0) { throw "Falha no dotnet restore (sln)" }
& $DotnetExe restore (Join-Path $root "src\NuvemDisk.App\NuvemDisk.App.csproj") -r win-x64
if ($LASTEXITCODE -ne 0) { throw "Falha no dotnet restore (win-x64)" }

Write-Host "==> Publicando NuvemDisk.App (self-contained win-x64)..."
& $DotnetExe publish (Join-Path $root "src\NuvemDisk.App\NuvemDisk.App.csproj") `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:BuildInParallel=false `
    -m:1 `
    --disable-build-servers `
    --no-restore `
    -o $publishDir

if ($LASTEXITCODE -ne 0) { throw "Falha no dotnet publish" }

# Gerar pacote portátil ZIP
$portableZip = Join-Path $outDir "NuvemDisk-Portable-1.1.0-win-x64.zip"
if (Test-Path $portableZip) { Remove-Item $portableZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($publishDir, $portableZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "==> Versão portátil gerada: $portableZip"

# Construir MSI e Setup EXE se WiX v3 estiver disponível
$wixBin = if ($WixBinDir) {
    if (Test-Path (Join-Path $WixBinDir "bin\candle.exe")) { Join-Path $WixBinDir "bin" } else { $WixBinDir }
} else {
    $null
}

if ($wixBin -and (Test-Path (Join-Path $wixBin "heat.exe")) -and (Test-Path (Join-Path $wixBin "candle.exe")) -and (Test-Path (Join-Path $wixBin "light.exe"))) {
    $heat = Join-Path $wixBin "heat.exe"
    $candle = Join-Path $wixBin "candle.exe"
    $light = Join-Path $wixBin "light.exe"

    Write-Host "==> Gerando instalador MSI via WiX v3..."
    $harvestWxs = Join-Path $objDir "PublishedFiles.wxs"
    & $heat dir $publishDir -cg PublishedFiles -gg -scom -sreg -sfrag -srd -dr INSTALLFOLDER -var var.PublishDir -out $harvestWxs
    if ($LASTEXITCODE -ne 0) { throw "Falha no heat.exe" }

    & $candle -arch x64 -dPublishDir="$publishDir" -dRepoRoot="$root" -out "$objDir\\" (Join-Path $PSScriptRoot "Product.wxs") $harvestWxs
    if ($LASTEXITCODE -ne 0) { throw "Falha no candle.exe (MSI)" }

    $msiOut = Join-Path $outDir "NuvemDisk-x64.msi"
    & $light -sval -ext WixUIExtension -cultures:pt-br -out $msiOut (Join-Path $objDir "Product.wixobj") (Join-Path $objDir "PublishedFiles.wixobj")
    if ($LASTEXITCODE -ne 0) { throw "Falha no light.exe (MSI)" }
    Write-Host "==> MSI gerado: $msiOut"

    $winfspMsi = Join-Path $PSScriptRoot "redist\winfsp-setup.msi"
    if (Test-Path $winfspMsi) {
        Write-Host "==> Gerando Setup EXE com Bootstrapper WinFsp..."
        & $candle -ext WixBalExtension -ext WixUtilExtension -dRepoRoot="$root" -dInstallerDir="$PSScriptRoot" -out "$objDir\\" (Join-Path $PSScriptRoot "Bundle.wxs")
        if ($LASTEXITCODE -ne 0) { throw "Falha no candle.exe (Bundle)" }

        $exeOut = Join-Path $outDir "NuvemDisk-Setup-1.1.0-x64.exe"
        if (Test-Path $exeOut) { Remove-Item $exeOut -Force -ErrorAction SilentlyContinue }
        & $light -sval -ext WixBalExtension -ext WixUtilExtension -out $exeOut (Join-Path $objDir "Bundle.wixobj")
        if ($LASTEXITCODE -ne 0) { throw "Falha no light.exe (Bundle)" }
        Write-Host "==> Instalador Setup EXE gerado: $exeOut"
    }
} else {
    Write-Warning "WiX v3 não encontrado (defina -WixBinDir ou a variável WIX). Apenas a versão portátil foi gerada."
}
