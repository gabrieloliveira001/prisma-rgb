# Remove o Prisma RGB do usuário atual.
$dest = Join-Path $env:LOCALAPPDATA 'Programs\PrismaRGB'
Get-Process PrismaRGB -ErrorAction SilentlyContinue | Stop-Process -Force
Get-Process OpenRGB -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$dest*" } | Stop-Process -Force
Start-Sleep -Milliseconds 800
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'Prisma RGB.lnk') -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('Desktop')) 'Prisma RGB.lnk') -ErrorAction SilentlyContinue
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name PrismaRGB -ErrorAction SilentlyContinue
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\PrismaRGB' -Recurse -ErrorAction SilentlyContinue
Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $env:LOCALAPPDATA 'PrismaRGB') -Recurse -Force -ErrorAction SilentlyContinue
Write-Host 'Prisma RGB removido.'
