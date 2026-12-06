<#
.SYNOPSIS
  Desinstala PowerPC. Con -Purge también borra la configuración, el PIN y los certificados (%APPDATA%\PowerPC).
#>
param([switch]$Purge)

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    if ($Purge) { $argList += '-Purge' }
    Start-Process powershell -Verb RunAs -ArgumentList $argList
    exit
}

Stop-ScheduledTask -TaskName 'PowerPC Agent' -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName 'PowerPC Agent' -Confirm:$false -ErrorAction SilentlyContinue
Get-Process PowerPC -ErrorAction SilentlyContinue | Stop-Process -Force
Get-NetFirewallRule -DisplayName 'PowerPC' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
Start-Sleep -Milliseconds 500
Remove-Item (Join-Path $env:LOCALAPPDATA 'PowerPC') -Recurse -Force -ErrorAction SilentlyContinue
if ($Purge) { Remove-Item (Join-Path $env:APPDATA 'PowerPC') -Recurse -Force -ErrorAction SilentlyContinue }

Write-Host "PowerPC desinstalado." -ForegroundColor Green
Read-Host "Enter para cerrar"
