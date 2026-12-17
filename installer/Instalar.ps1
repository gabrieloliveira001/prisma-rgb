# Instala o Prisma RGB para o usuário atual (não precisa de administrador).
param([string]$Source = (Join-Path $PSScriptRoot 'app'))
$ErrorActionPreference = 'Stop'

$dest = Join-Path $env:LOCALAPPDATA 'Programs\PrismaRGB'
Write-Host "Instalando Prisma RGB em $dest ..."

Get-Process PrismaRGB -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item -Path (Join-Path $Source '*') -Destination $dest -Recurse -Force

$exe = Join-Path $dest 'PrismaRGB.exe'
$shell = New-Object -ComObject WScript.Shell
foreach ($dir in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
    $lnk = $shell.CreateShortcut((Join-Path $dir 'Prisma RGB.lnk'))
    $lnk.TargetPath = $exe
    $lnk.WorkingDirectory = $dest
    $lnk.IconLocation = "$exe,0"
    $lnk.Description = 'Sincroniza as luzes RGB do PC'
    $lnk.Save()
}

# Entrada em "Aplicativos instalados" para poder desinstalar pelo Windows.
Copy-Item (Join-Path $PSScriptRoot 'Desinstalar.ps1') $dest -Force
$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\PrismaRGB'
New-Item -Path $key -Force | Out-Null
Set-ItemProperty $key DisplayName 'Prisma RGB'
Set-ItemProperty $key DisplayVersion ((Get-Item $exe).VersionInfo.ProductVersion -replace '\+.*$', '')
Set-ItemProperty $key Publisher 'Prisma RGB'
Set-ItemProperty $key DisplayIcon $exe
Set-ItemProperty $key InstallLocation $dest
Set-ItemProperty $key UninstallString "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$dest\Desinstalar.ps1`""
Set-ItemProperty $key NoModify 1 -Type DWord
Set-ItemProperty $key NoRepair 1 -Type DWord

Write-Host 'Pronto! Abrindo o Prisma RGB...'
Start-Process $exe
