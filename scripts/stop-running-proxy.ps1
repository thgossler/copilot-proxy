# Stops matching Copilot Proxy processes after prompting, unless forced.
# Usage: ./scripts/stop-running-proxy.ps1 [-Prompt|-Force]
# The normal launcher uses -Prompt; automation and the Windows Release task use -Force.

[CmdletBinding()]
param(
    [switch]$Force,
    [switch]$Prompt
)

$ErrorActionPreference = "Stop"

function Get-ProxyProcesses {
    Get-CimInstance Win32_Process | Where-Object {
        $_.Name -ieq "CopilotProxy.exe" -or
        ($_.Name -ieq "dotnet.exe" -and $_.CommandLine -and
            $_.CommandLine -match "(?i)(?:[/\\]|`")CopilotProxy\.dll")
    }
}

$processes = @(Get-ProxyProcesses)
if ($processes.Count -eq 0) {
    exit 0
}

Write-Host "Copilot Proxy is already running:" -ForegroundColor Yellow
foreach ($process in $processes) {
    $executable = if ($process.ExecutablePath) { $process.ExecutablePath } else { $process.Name }
    Write-Host "  PID $($process.ProcessId): $executable"
}

if (-not $Force) {
    if (-not $Prompt) {
        throw "A running Copilot Proxy instance must be stopped. Pass -Force or -Prompt."
    }

    if ([Console]::IsInputRedirected) {
        Write-Error "Copilot Proxy is already running and no interactive terminal is available. Re-run with --kill."
        exit 1
    }

    $answer = Read-Host "Stop the running instance before rebuilding? [y/N]"
    if ($answer -notin @("y", "yes")) {
        Write-Host "Build cancelled; the running Copilot Proxy was left unchanged." -ForegroundColor Yellow
        exit 1
    }
}

& schtasks.exe /End /TN CopilotProxy *> $null

foreach ($process in $processes) {
    try {
        Stop-Process -Id $process.ProcessId -Force -ErrorAction Stop
    }
    catch [Microsoft.PowerShell.Commands.ProcessCommandException] {
    }
}

$deadline = [DateTime]::UtcNow.AddSeconds(10)
do {
    $remaining = @(Get-ProxyProcesses)
    if ($remaining.Count -eq 0) {
        Write-Host "Stopped Copilot Proxy." -ForegroundColor Green
        exit 0
    }

    Start-Sleep -Milliseconds 100
} while ([DateTime]::UtcNow -lt $deadline)

Write-Error "Copilot Proxy processes did not stop within 10 seconds. Stop them manually and retry."
exit 1
