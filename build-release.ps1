# Builds the release files into .\dist (or -Out):
#   PrismaRGB-Setup.zip           full install: app + OpenRGB + installer scripts
#   PrismaRGB-update.zip (+.sha256) just the app files, used by the auto-updater
param(
    [Parameter(Mandatory)] [string]$OpenRgbDir,
    [string]$Out = (Join-Path $PSScriptRoot 'dist')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$stage = Join-Path $Out 'stage'
if (Test-Path $Out) { Remove-Item $Out -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

# The project copies .\openrgb into the output; make sure it is there.
$projOpenRgb = Join-Path $PSScriptRoot 'openrgb'
if (-not (Test-Path (Join-Path $projOpenRgb 'OpenRGB.exe'))) { Copy-Item $OpenRgbDir $projOpenRgb -Recurse }

$app = Join-Path $stage 'app'
dotnet publish (Join-Path $PSScriptRoot 'PrismaRGB.csproj') -c Release -o $app | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish falhou' }
Set-Content (Join-Path $app 'openrgb\LEIA-ME-OpenRGB.txt') @"
OpenRGB (https://openrgb.org) e licenciado sob a GPL-2.0.
Codigo-fonte: https://codeberg.org/OpenRGB/OpenRGB
"@ -Encoding utf8

# Update package: everything except the OpenRGB folder, which rarely changes.
$upd = Join-Path $stage 'update'
New-Item -ItemType Directory -Force $upd | Out-Null
Get-ChildItem $app | Where-Object Name -ne 'openrgb' | Copy-Item -Destination $upd -Recurse
$updZip = Join-Path $Out 'PrismaRGB-update.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($upd, $updZip, 'Optimal', $false)
$hash = (Get-FileHash $updZip -Algorithm SHA256).Hash.ToLower()
Set-Content "$updZip.sha256" "$hash  PrismaRGB-update.zip" -NoNewline -Encoding ascii

# Full setup package.
$setup = Join-Path $stage 'setup'
New-Item -ItemType Directory -Force $setup | Out-Null
Copy-Item $app (Join-Path $setup 'app') -Recurse
Copy-Item (Join-Path $PSScriptRoot 'installer\*') $setup
[IO.Compression.ZipFile]::CreateFromDirectory($setup, (Join-Path $Out 'PrismaRGB-Setup.zip'), 'Optimal', $false)

Remove-Item $stage -Recurse -Force
Get-ChildItem $Out | Select-Object Name, @{n='MB'; e={[math]::Round($_.Length / 1MB, 2)}}
