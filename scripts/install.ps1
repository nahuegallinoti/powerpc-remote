<#
.SYNOPSIS
  Instala el agente PowerPC en esta PC: compila, copia a %LOCALAPPDATA%\PowerPC,
  lo inicia con Windows (tarea programada con privilegios elevados) y abre el firewall solo para la red local.

.PARAMETER DisableFastStartup
  Desactiva el "inicio rápido" de Windows, que en algunas placas impide Wake-on-LAN desde apagado.
#>
param([switch]$DisableFastStartup)

$ErrorActionPreference = 'Stop'

# --- Auto-elevación (la tarea programada y la regla de firewall requieren administrador)
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    if ($DisableFastStartup) { $argList += '-DisableFastStartup' }
    $shell = if (Get-Command pwsh -ErrorAction SilentlyContinue) { 'pwsh' } else { 'powershell' }
    Start-Process $shell -Verb RunAs -ArgumentList $argList
    exit
}

$root    = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'agent\PowerPC.Agent.csproj'
$dest    = Join-Path $env:LOCALAPPDATA 'PowerPC'
$exe     = Join-Path $dest 'PowerPC.exe'
$task    = 'PowerPC Agent'

Write-Host "==> Deteniendo instancia anterior" -ForegroundColor Cyan
Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
Get-Process PowerPC -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

Write-Host "==> Compilando" -ForegroundColor Cyan
dotnet publish $project -c Release -o $dest -p:PublishSingleFile=true --self-contained false -r win-x64 --nologo
if ($LASTEXITCODE -ne 0) { throw "Falló la compilación" }

Write-Host "==> Inicio automático (tarea programada al iniciar sesión)" -ForegroundColor Cyan
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$action    = New-ScheduledTaskAction -Execute $exe
$trigger   = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName $task -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null

Write-Host "==> Firewall: puertos 7700-7701 solo desde la red local" -ForegroundColor Cyan
Get-NetFirewallRule -DisplayName 'PowerPC' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName 'PowerPC' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 7700, 7701 `
    -RemoteAddress LocalSubnet -Profile Any -Program $exe | Out-Null

if ($DisableFastStartup) {
    Write-Host "==> Desactivando inicio rápido (mejora Wake-on-LAN)" -ForegroundColor Cyan
    Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Power' -Name HiberbootEnabled -Value 0
}

Write-Host "==> Iniciando PowerPC" -ForegroundColor Cyan
Start-ScheduledTask -TaskName $task

Write-Host ""
Write-Host "Listo. PowerPC queda en la bandeja del sistema (ícono de encendido verde)." -ForegroundColor Green
Write-Host "La primera vez se abre la ventana para vincular el iPhone; después: doble clic en el ícono."
Read-Host "Enter para cerrar"
