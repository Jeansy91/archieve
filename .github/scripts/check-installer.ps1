# Installs the client and updates it the ways it updates itself (see client/src/renewal.rs):
# check-installer.ps1 <installer>. Only for the CI, it leaves the client installed.
param([Parameter(Mandatory)][string]$Setup)
$ErrorActionPreference = "Stop"
$app = Join-Path $env:LOCALAPPDATA "Archieve\archieve.exe"

function Get-Client { @(Get-CimInstance Win32_Process -Filter "Name = 'archieve.exe'") }

function Wait-For([string]$What, [scriptblock]$Check) {
    foreach ($i in 1..60) {
        if (& $Check) { Write-Host "ok: $What"; return }
        Start-Sleep -Milliseconds 500
    }
    Get-Client | Format-List ProcessId, CommandLine | Out-Host
    throw "Not seen: $What"
}

function Invoke-Setup([string]$Arguments) {
    # Not -Wait, which would also wait for the client it starts.
    $process = Start-Process $Setup $Arguments -PassThru
    if (-not $process.WaitForExit(120000)) { throw "The installer with $Arguments does not end." }
    if ($process.ExitCode -ne 0) { throw "The installer with $Arguments ended with $($process.ExitCode)." }
}

Invoke-Setup "/S"
if (-not (Test-Path $app)) { throw "$app is missing." }
Start-Process $app
Wait-For "the client runs" { (Get-Client).Count -eq 1 }
Start-Sleep 3

$old = (Get-Client)[0].ProcessId
Invoke-Setup "/S /R /UPDATE /ARGS --hidden"
Wait-For "updated in the background and started hidden" {
    $now = Get-Client
    $now.Count -eq 1 -and $now[0].ProcessId -ne $old -and $now[0].CommandLine -like "*--hidden*"
}

$old = (Get-Client)[0].ProcessId
Invoke-Setup "/P /R /UPDATE"
Wait-For "updated and started again" {
    $now = Get-Client
    $now.Count -eq 1 -and $now[0].ProcessId -ne $old -and $now[0].CommandLine -notlike "*--hidden*"
}

Invoke-Setup "/S /UPDATE"
Start-Sleep 3
if ((Get-Client).Count -ne 0) { throw "The client runs after an update while closing." }
Write-Host "ok: updated while closing, not started again"
