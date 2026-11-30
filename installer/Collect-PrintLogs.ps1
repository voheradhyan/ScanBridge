<#
.SYNOPSIS
    Bundles every PrintBridge log on this machine into one zip on the Desktop.

.DESCRIPTION
    Each file is copied through a sharing-tolerant read before being zipped, and the running
    processes and the spooler's view of the PrintBridge printer are recorded alongside.

    Compress-Archive on its own quietly skips any file another process holds open, so the log
    being written at the moment of the fault would be the one missing, with nothing in the bundle
    to say it had been left out. A silently incomplete bundle is worse than none.

    Nothing from the job buffer folder is ever collected, and logs never hold document content.
#>
[CmdletBinding()]
param(
    [string] $Destination = [Environment]::GetFolderPath('Desktop')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Two locations, and both are needed. Components running as the signed-in user log into that
# user's own profile; only the machine-wide service logs to ProgramData.
$sources = @(
    (Join-Path $env:LOCALAPPDATA 'PrintBridge\logs'),
    (Join-Path $env:ProgramData 'PrintBridge\logs')
) | Where-Object { Test-Path $_ }

if (@($sources).Count -eq 0) {
    Write-Host "   No logs found. Has anything been run yet?" -ForegroundColor Yellow
    exit 1
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$stage = Join-Path $env:TEMP "pb-logs-$stamp"
New-Item -ItemType Directory -Force -Path $stage | Out-Null

$copied = 0
$failed = @()

foreach ($dir in $sources) {
    # Keep the two locations apart so a same-named file in each cannot overwrite the other.
    $label = if ($dir -like "$env:ProgramData*") { 'machine' } else { 'user' }
    $target = Join-Path $stage $label
    New-Item -ItemType Directory -Force -Path $target | Out-Null

    foreach ($file in (Get-ChildItem $dir -File)) {
        try {
            # FileShare.ReadWrite: the interesting file is usually one a live process is appending to.
            $in = [IO.File]::Open($file.FullName, 'Open', 'Read', 'ReadWrite')
            try {
                $out = [IO.File]::Create((Join-Path $target $file.Name))
                try { $in.CopyTo($out) } finally { $out.Close() }
            } finally {
                $in.Close()
            }
            $copied++
        } catch {
            $failed += "$($file.FullName): $($_.Exception.Message)"
        }
    }
}

# The state around the logs: what was running, and what the spooler thought.
$info = New-Object System.Collections.Generic.List[string]
$info.Add("Collected $(Get-Date -Format 'u') on $env:COMPUTERNAME as $env:USERNAME")
$info.Add((Get-CimInstance Win32_OperatingSystem | ForEach-Object { "$($_.Caption) build $($_.BuildNumber)" }))
$info.Add("")
$info.Add("Processes:")
Get-Process | Where-Object { $_.ProcessName -match 'PrintBridge|RemoteBridge|mstsc' } |
    ForEach-Object { $info.Add("  $($_.ProcessName)  pid $($_.Id)") }

$svc = Get-Service PrintBridge -ErrorAction SilentlyContinue
if ($svc) { $info.Add(""); $info.Add("Service PrintBridge: $($svc.Status)") }

$printer = Get-Printer -Name PrintBridge -ErrorAction SilentlyContinue
if ($printer) {
    $info.Add("")
    $info.Add("Printer: driver [$($printer.DriverName)] port [$($printer.PortName)] shared [$($printer.Shared)]")
    # Ids, owners and states only. Document names are left out on purpose.
    Get-PrintJob -PrinterName PrintBridge -ErrorAction SilentlyContinue |
        ForEach-Object { $info.Add("  job $($_.Id)  user $($_.UserName)  $($_.JobStatus)  $($_.TotalPages) pages") }
}

if ($failed.Count -gt 0) {
    $info.Add("")
    $info.Add("Files that could not be copied:")
    $failed | ForEach-Object { $info.Add("  $_") }
}
$info | Set-Content -Path (Join-Path $stage 'about.txt') -Encoding UTF8

# Recent event-log entries from our source.
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'PrintBridge' } -MaxEvents 100 -ErrorAction Stop |
        ForEach-Object { "$($_.TimeCreated.ToString('u'))  $($_.LevelDisplayName)  $($_.Message -replace '\r?\n', ' ')" } |
        Set-Content -Path (Join-Path $stage 'events.txt') -Encoding UTF8
} catch { }

$zip = Join-Path $Destination "PrintBridge-logs-$env:COMPUTERNAME-$stamp.zip"
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -Force
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ""
Write-Host "   Collected $copied log file(s) into:" -ForegroundColor Green
Write-Host "     $zip"
if ($failed.Count -gt 0) {
    Write-Host ""
    Write-Host "   $($failed.Count) file(s) could not be copied; they are listed in about.txt inside the zip." -ForegroundColor Yellow
}
