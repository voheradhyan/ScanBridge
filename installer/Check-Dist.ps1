<#
.SYNOPSIS
    Checks that what ships is exactly the RemoteBridge Suite: two executables, each carrying what it must.

.DESCRIPTION
    build\dist must contain RemoteBridge-Server.exe and RemoteBridge-Client.exe and nothing else.
    RemoteBridge-Client.exe --extract must list all four plugin DLLs (both bitnesses of both
    products). RemoteBridge-Server.exe must be at least as large as the two engines it embeds, which
    cannot be true if either is missing. The server setup asks for administrator rights, so it is not
    run here; its --extract is a manual check.

    Run by installer\Build-All.ps1 and, as its own step, by the build workflow.
#>
[CmdletBinding()]
param(
    [string] $DistDir = (Join-Path (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) 'build\dist'),
    [string] $EnginesDir = (Join-Path (Split-Path -Parent $DistDir) 'engines')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$expected = @('RemoteBridge-Client.exe', 'RemoteBridge-Server.exe')

if (-not (Test-Path $DistDir)) { throw "$DistDir does not exist." }

$found = @(Get-ChildItem $DistDir -Force | ForEach-Object { $_.Name } | Sort-Object)
if (($found -join '|') -ne ($expected -join '|')) {
    throw "$DistDir must contain exactly $($expected -join ' and '); it contains: $($found -join ', ')."
}
Write-Host "    $DistDir holds exactly: $($found -join ', ')"

# The client carries four plugin DLLs.
$client = Join-Path $DistDir 'RemoteBridge-Client.exe'
$probe = Join-Path ([IO.Path]::GetTempPath()) "rb-dist-check-$([guid]::NewGuid().ToString('N').Substring(0,8))"
try {
    $listing = & $client --extract $probe | Out-String
    if ($LASTEXITCODE -ne 0) { throw "RemoteBridge-Client.exe carries no payload (exit $LASTEXITCODE)." }

    foreach ($arch in @('x64', 'x86')) {
        foreach ($plugin in @('ScanBridge.DvcPlugin.dll', 'PrintBridge.DvcPlugin.dll')) {
            if ($listing -notmatch [regex]::Escape("$arch/$plugin")) {
                throw "RemoteBridge-Client.exe --extract does not list $arch/$plugin."
            }
            if (-not (Test-Path (Join-Path $probe "$arch\$plugin"))) {
                throw "RemoteBridge-Client.exe --extract listed $arch/$plugin but did not write it."
            }
        }
    }
    Write-Host "    RemoteBridge-Client.exe carries all four plugin DLLs ($((Get-ChildItem $probe -Recurse -File).Count) files in all)"
} finally {
    Remove-Item $probe -Recurse -Force -ErrorAction SilentlyContinue
}

# The server setup carries both engines. Size, because running it needs administrator rights.
$engines = @('ScanBridge-Server.exe', 'PrintBridge-Server.exe') | ForEach-Object {
    $path = Join-Path $EnginesDir $_
    if (-not (Test-Path $path)) { throw "$path is missing; the server setup cannot have embedded it." }
    Get-Item $path
}
$engineBytes = ($engines | Measure-Object -Property Length -Sum).Sum
$setupBytes = (Get-Item (Join-Path $DistDir 'RemoteBridge-Server.exe')).Length
if ($setupBytes -lt $engineBytes) {
    throw "RemoteBridge-Server.exe ($setupBytes bytes) is smaller than the engines it must carry ($engineBytes bytes)."
}
Write-Host "    RemoteBridge-Server.exe is large enough to carry both engines ($([math]::Round($setupBytes / 1MB, 1)) MB)"
