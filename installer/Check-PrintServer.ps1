<#
.SYNOPSIS
    Checks that the PrintBridge server component is installed and able to work.

.DESCRIPTION
    Run this on the Windows Server after installing the Printing part of RemoteBridge-Server.exe.
    It reports on each thing that has to be true for a print job to leave the server, and says
    plainly what to do about anything that is wrong.

    Safe to run at any time. It changes nothing.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Continue'

$script:Problems = @()

function Write-Head($text) {
    Write-Host ""
    Write-Host "  $text" -ForegroundColor Cyan
    Write-Host "  $('-' * 58)" -ForegroundColor DarkGray
}

function Write-Ok($label, $detail) {
    Write-Host "  [ OK ]   " -ForegroundColor Green -NoNewline
    Write-Host "$label" -NoNewline
    if ($detail) { Write-Host "  $detail" -ForegroundColor DarkGray } else { Write-Host "" }
}

function Write-Bad($label, $detail, $fix) {
    Write-Host "  [FAIL]   " -ForegroundColor Red -NoNewline
    Write-Host "$label" -NoNewline
    if ($detail) { Write-Host "  $detail" -ForegroundColor DarkGray } else { Write-Host "" }
    Write-Host "           $fix" -ForegroundColor DarkYellow
    $script:Problems += "$label - $fix"
}

function Write-Note($label, $detail, $advice) {
    Write-Host "  [WARN]   " -ForegroundColor Yellow -NoNewline
    Write-Host "$label" -NoNewline
    if ($detail) { Write-Host "  $detail" -ForegroundColor DarkGray } else { Write-Host "" }
    if ($advice) { Write-Host "           $advice" -ForegroundColor DarkYellow }
}

Write-Host ""
Write-Host "  ==========================================================" -ForegroundColor White
Write-Host "    PRINTBRIDGE - SERVER CHECK" -ForegroundColor White
Write-Host "  ==========================================================" -ForegroundColor White

# ------------------------------------------------------------------ the machine

Write-Head "This server"

$os = Get-CimInstance Win32_OperatingSystem
Write-Ok "Windows" "$($os.Caption) build $($os.BuildNumber)"

# ---------------------------------------------------------------- RDP host

Write-Head "Remote Desktop"

$deny = (Get-ItemProperty 'HKLM:\System\CurrentControlSet\Control\Terminal Server' `
    -Name fDenyTSConnections -ErrorAction SilentlyContinue).fDenyTSConnections
if ($deny -eq 0) {
    Write-Ok "Remote Desktop" "enabled"
} else {
    Write-Bad "Remote Desktop" "disabled" "Enable Remote Desktop in System Properties, or nobody can connect at all."
}

$term = Get-Service TermService -ErrorAction SilentlyContinue
if ($term -and $term.Status -eq 'Running') {
    Write-Ok "Remote Desktop Services" "running"
} else {
    Write-Bad "Remote Desktop Services" "$($term.Status)" "Start the TermService service."
}

# ---------------------------------------------------------------- printing parts

Write-Head "Windows printing"

# The printer uses the in-box XPS driver, which ships with the XPS Services feature. If it is
# missing the printer cannot exist at all, so this is checked before the printer itself.
$feature = $null
try { $feature = Get-WindowsOptionalFeature -Online -FeatureName Printing-XPSServices-Features -ErrorAction Stop } catch { }
if ($feature -and $feature.State -eq 'Enabled') {
    Write-Ok "XPS Services feature" "enabled"
} elseif ($feature) {
    Write-Bad "XPS Services feature" "$($feature.State)" `
        "Enable-WindowsOptionalFeature -Online -FeatureName Printing-XPSServices-Features, then re-run the installer."
} else {
    Write-Note "XPS Services feature" "cannot check" "Run this script in an elevated window on the server itself."
}

$spooler = Get-Service Spooler -ErrorAction SilentlyContinue
if ($spooler -and $spooler.Status -eq 'Running') {
    Write-Ok "Print Spooler" "running"
} else {
    Write-Bad "Print Spooler" "$($spooler.Status)" "Start-Service Spooler. Every printer on this server is dead until it runs."
}

$driver = Get-PrinterDriver -Name 'Microsoft XPS Document Writer v4' -ErrorAction SilentlyContinue
if ($driver) {
    Write-Ok "XPS driver" "Microsoft XPS Document Writer v4"
} else {
    Write-Bad "XPS driver" "not found" "Enable the XPS Services feature (above) and re-run the installer."
}

# ---------------------------------------------------------------- the printer

Write-Head "The PrintBridge printer"

$printer = Get-Printer -Name 'PrintBridge' -ErrorAction SilentlyContinue
if (-not $printer) {
    Write-Bad "Printer" "missing" "Re-run the installer with Printing ticked, as administrator."
} else {
    Write-Ok "Printer" "PrintBridge"

    if ($printer.DriverName -eq 'Microsoft XPS Document Writer v4') {
        Write-Ok "Printer driver" $printer.DriverName
    } else {
        Write-Bad "Printer driver" "$($printer.DriverName)" "Must be Microsoft XPS Document Writer v4. Re-run the installer."
    }

    if ($printer.PortName -eq '\\.\pipe\PrintBridge.Spool') {
        Write-Ok "Printer port" $printer.PortName
    } else {
        Write-Bad "Printer port" "$($printer.PortName)" `
            "Must be the Local Port \\.\pipe\PrintBridge.Spool. Re-run the installer."
    }

    if ($printer.Shared) { Write-Bad "Shared" "yes" "PrintBridge's printer must not be shared: a share opens a network path to it. Re-run the installer (it recreates the printer unshared)." }
    else { Write-Ok "Shared" "no (correct: sessions see local printers without sharing)" }

    $stuck = @(Get-PrintJob -PrinterName 'PrintBridge' -ErrorAction SilentlyContinue)
    if ($stuck.Count -eq 0) {
        Write-Ok "Queue" "empty"
    } else {
        Write-Note "Queue" "$($stuck.Count) job(s)" `
            "Normal while printing. If they stay: see TROUBLESHOOTING.md, 'The job sits in the queue'."
        foreach ($j in $stuck | Select-Object -First 5) {
            Write-Host "           job $($j.Id)  $($j.UserName)  $($j.JobStatus)" -ForegroundColor DarkGray
        }
    }
}

# ---------------------------------------------------------------- our service

Write-Head "PrintBridge service"

$svc = Get-Service PrintBridge -ErrorAction SilentlyContinue
if (-not $svc) {
    Write-Bad "Service" "not installed" "Install the Printing part of RemoteBridge-Server.exe, as administrator."
} elseif ($svc.Status -ne 'Running') {
    Write-Bad "Service" "installed but $($svc.Status)" "Start it:  Start-Service PrintBridge   then check the logs below."
} else {
    Write-Ok "Service" "running"

    $wmi = Get-CimInstance Win32_Service -Filter "Name='PrintBridge'"
    if ($wmi.StartName -match 'LocalSystem') {
        Write-Ok "Service account" "LocalSystem"
    } else {
        Write-Bad "Service account" "$($wmi.StartName)" `
            "Must be LocalSystem. It needs to start agents inside user sessions and to read the spooler."
    }
    if ($wmi.StartMode -eq 'Auto') {
        Write-Ok "Start mode" "Automatic"
    } else {
        Write-Note "Start mode" "$($wmi.StartMode)" "Set it to Automatic so it survives a reboot."
    }
}

# The service serves the spool pipe. If it is not there, the spooler cannot open the port.
$pipePresent = [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\PrintBridge.Spool'
if ($pipePresent) {
    Write-Ok "Spool pipe" "\\.\pipe\PrintBridge.Spool is being served"
} elseif ($svc -and $svc.Status -eq 'Running') {
    Write-Bad "Spool pipe" "not present while the service runs" "Restart the service and check the service log."
} else {
    Write-Note "Spool pipe" "not present" "Expected while the service is not running."
}

# ----------------------------------------------------------------- buffer folder

Write-Head "Job buffer"

$spool = Join-Path $env:ProgramData 'PrintBridge\spool'
if (-not (Test-Path $spool)) {
    Write-Note "Buffer folder" "not created yet" "It appears the first time the service starts."
} else {
    Write-Ok "Buffer folder" $spool

    # The data folder must be a real folder owned by Administrators or SYSTEM, not a junction or a user's folder.
    foreach ($folder in @((Split-Path $spool -Parent), $spool)) {
        $item = Get-Item -LiteralPath $folder -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Write-Bad "Data folder" "$folder is a junction or link" "Delete it and re-run the installer as an administrator."
        } elseif ($item) {
            $owner = (Get-Acl -LiteralPath $folder).Owner
            if ($owner -notmatch '(Administrators|SYSTEM)$') {
                Write-Bad "Data folder owner" "$folder is owned by $owner" "Re-run the installer as an administrator; it recreates the folder."
            }
        }
    }

    $acl = Get-Acl $spool
    $broad = $acl.Access | Where-Object {
        $_.AccessControlType -eq 'Allow' -and
        $_.IdentityReference.Value -match '(Users|Everyone|Authenticated Users|INTERACTIVE)$'
    }
    if ($broad) {
        Write-Bad "Buffer folder access" "readable by $($broad[0].IdentityReference)" `
            "It holds other people's documents. Only SYSTEM and Administrators may have access. Re-run the installer."
    } else {
        Write-Ok "Buffer folder access" "SYSTEM and Administrators only"
    }

    $left = @(Get-ChildItem $spool -File -ErrorAction SilentlyContinue)
    if ($left.Count -eq 0) {
        Write-Ok "Buffered jobs" "none waiting"
    } else {
        Write-Note "Buffered jobs" "$($left.Count) file(s)" `
            "Normal while a job is in transit. Files that stay are swept when the service starts."
    }
}

# ---------------------------------------------------------------- live sessions

Write-Head "Active sessions"

$sessions = @()
try {
    $raw = & query.exe session 2>$null
    $sessions = $raw | Select-Object -Skip 1 | Where-Object { $_ -match '\S' }
} catch { }

if ($sessions) {
    foreach ($line in $sessions) { Write-Host "           $line" -ForegroundColor DarkGray }
} else {
    Write-Host "           (could not read session list)" -ForegroundColor DarkGray
}

# The session agent is a role of PrintBridge-Server.exe, started with --session-agent.
$agents = @(Get-CimInstance Win32_Process -Filter "Name='PrintBridge-Server.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -like '*--session-agent*' })
if ($agents.Count -gt 0) {
    Write-Ok "Session agents running" "$($agents.Count)"
} else {
    Write-Note "Session agents running" "0" "Expected when nobody is connected by Remote Desktop right now."
}

# ---------------------------------------------------------------------- logs

Write-Head "Recent log activity"

$logDir = Join-Path $env:ProgramData 'PrintBridge\logs'
if (-not (Test-Path $logDir)) {
    Write-Note "Log folder" "not created yet" "It appears the first time the service starts."
} else {
    Write-Ok "Log folder" $logDir

    $newest = Get-ChildItem (Join-Path $logDir '*.log') -ErrorAction SilentlyContinue |
              Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($newest) {
        Write-Host ""
        Write-Host "           $($newest.Name)" -ForegroundColor White
        Get-Content $newest.FullName -Tail 6 -ErrorAction SilentlyContinue | ForEach-Object {
            Write-Host "             $_" -ForegroundColor DarkGray
        }
    }
}

# Capture refusals and not-connected failures land in the Application event log.
$events = @()
try {
    $events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'PrintBridge' } `
        -MaxEvents 5 -ErrorAction Stop)
} catch { }
if ($events.Count -gt 0) {
    Write-Host ""
    Write-Host "           Latest event-log entries from PrintBridge:" -ForegroundColor White
    foreach ($e in $events) {
        $first = ($e.Message -split "`r?`n")[0]
        Write-Host "             $($e.TimeCreated.ToString('g'))  $first" -ForegroundColor DarkGray
    }
}

# ------------------------------------------------------------------ summary

Write-Host ""
Write-Host "  ==========================================================" -ForegroundColor White
if ($script:Problems.Count -eq 0) {
    Write-Host "    No problems found on this server." -ForegroundColor Green
} else {
    Write-Host "    $($script:Problems.Count) problem(s) found:" -ForegroundColor Red
    foreach ($p in $script:Problems) { Write-Host "      - $p" -ForegroundColor Red }
}
Write-Host "  ==========================================================" -ForegroundColor White
