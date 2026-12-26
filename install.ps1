# Run as administrator. Installs the built widget to Program Files, with a task that starts it
# with admin rights (needed for CPU temperature). Optionally installs the PawnIO driver first.
param([string]$PawnIoSetup, [string]$PawnIoSha256, [string]$Log = "$PSScriptRoot\install.log")
$ErrorActionPreference = 'Stop'
$dest = "$env:ProgramFiles\DeskGauge"
Start-Transcript $Log -Force | Out-Null
try {
    if ($PawnIoSetup) {
        if ((Get-FileHash $PawnIoSetup).Hash -ne $PawnIoSha256) { throw 'PawnIO installer hash mismatch' }
        $p = Start-Process $PawnIoSetup '-install -silent' -PassThru
        $null = $p.Handle
        if (-not $p.WaitForExit(60000)) { throw 'PawnIO installer did not finish within 60 s' }
        "PawnIO installer exit code: $($p.ExitCode)"
        if ($p.ExitCode -notin 0, 3010) { throw 'PawnIO install failed' }
    }
    Get-Process DeskGauge -ErrorAction SilentlyContinue | Stop-Process -Force -PassThru | Wait-Process -Timeout 10
    New-Item -ItemType Directory -Force $dest | Out-Null
    Copy-Item "$PSScriptRoot\app\*" $dest -Recurse -Force -Exclude settings.json
    if (-not (Test-Path "$dest\settings.json") -and (Test-Path "$PSScriptRoot\app\settings.json")) { Copy-Item "$PSScriptRoot\app\settings.json" $dest }
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    Register-ScheduledTask -TaskName DeskGauge -Force `
        -Action (New-ScheduledTaskAction -Execute "$dest\DeskGauge.exe" -Argument '--task') `
        -Principal (New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest) `
        -Settings (New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero)) | Out-Null
    Start-Process "$dest\DeskGauge.exe" "--dump `"$PSScriptRoot\sensors.txt`"" -Wait # what this PC's sensors report
    'DONE'
} catch { "FAILED: $_" } finally { Stop-Transcript | Out-Null }