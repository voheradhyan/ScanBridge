@echo off
setlocal enabledelayedexpansion
REM ============================================================================
REM  PrintBridge - self-test, WITHOUT a server and WITHOUT RDP.
REM
REM  RUN THIS ON THE PC THAT THE PRINTER IS CONNECTED TO.
REM  (Copy this whole folder over to that PC first.)
REM
REM  It prints one test page through the local RemoteBridge tray app to the printer
REM  PrintBridge would use for a real job: the one chosen in the tray, or else the
REM  Windows default printer. The page goes through the same code path as a real job,
REM  so a good page means real jobs will print. It shows the printer and the settings
REM  in effect.
REM
REM  Why this is worth running: when printing through RDP does not work, this says
REM  which half is broken. If this test passes, printing on this PC is fine and the
REM  problem is the server or the RDP connection. If it fails, ignore RDP entirely.
REM ============================================================================

title PrintBridge - Self Test
color 0B

set "HERE=%~dp0"
set "CLIENT=%HERE%RemoteBridge-Client.exe"

REM Checked first: no point walking the person through steps if the program is not here.
if not exist "!CLIENT!" (
    echo   RemoteBridge-Client.exe was not found next to this file:
    echo     !CLIENT!
    echo.
    echo   Run this from the folder that holds RemoteBridge-Client.exe.
    echo.
    pause
    exit /b 1
)


echo.
echo   ============================================
echo     PRINTBRIDGE - SELF TEST
echo   ============================================
echo.
echo   This prints one test page on THIS PC, through the PrintBridge
echo   print path, with no server involved.
echo.
pause

REM -------------------------------------------------- 1. is the tray app running
echo.
echo   [1/3] Checking the RemoteBridge tray app...

REM /fo csv is deliberate. The default table output truncates the Image Name column at 25
REM characters, so a longer name never matches and the check reports "not running" about a
REM process that is running perfectly well. CSV prints the whole name, quoted.
tasklist /fi "imagename eq RemoteBridge-Client.exe" /fo csv /nh 2>nul | find /i "RemoteBridge-Client" >nul
if errorlevel 1 (
    echo.
    echo   The RemoteBridge tray app is NOT running on this PC.
    echo.
    echo   It is the part that prints, so nothing can work without it.
    echo   Start it from the Start Menu ^(search for "RemoteBridge"^), wait for
    echo   the tray icon to appear, then run this test again.
    echo.
    pause
    exit /b 1
)
echo         running.

REM -------------------------------------------------- 2. which printer
echo.
echo   [2/3] Finding the printer that will be used...

REM The tray's chosen printer lives in config.json; empty means the Windows default printer.
REM Read it here only to tell the person what to expect on paper. The real choice is made by
REM the tray app itself.
set "PRINTER="
for /f "usebackq delims=" %%P in (`powershell -NoProfile -ExecutionPolicy Bypass -Command ^
    "$c = Join-Path $env:LOCALAPPDATA 'PrintBridge\config.json'; $t = ''; if (Test-Path $c) { try { $t = (Get-Content $c -Raw | ConvertFrom-Json).TargetPrinter } catch { } }; if (-not $t) { $t = (Get-CimInstance Win32_Printer | Where-Object { $_.Default }).Name }; $t"`) do set "PRINTER=%%P"

if not defined PRINTER (
    echo.
    echo   No printer is chosen in the tray and Windows has no default printer.
    echo.
    echo   Open the RemoteBridge tray app, go to the Print tab, and choose one
    echo   ^(or set a default printer in Windows Settings^), then run this again.
    echo.
    pause
    exit /b 1
)
echo         will print on: !PRINTER!

REM -------------------------------------------------- 3. print the test page
echo.
echo   [3/3] Printing the test page...
echo.

REM The client prints the page through the running tray app and returns when the printer
REM has accepted it. Exit code 0 means accepted by the printer's queue, not that paper is out.
"!CLIENT!" --print-test-page
set "RESULT=%errorlevel%"

echo.
echo   ============================================
if "%RESULT%"=="0" (
    echo     SENT
    echo   ============================================
    echo.
    echo   The test page was handed to:
    echo     !PRINTER!
    echo.
    echo   Check the printer. If the page comes out, printing on this PC is
    echo   working, and any remaining problem is the server or the RDP
    echo   connection.
    echo.
    echo   If nothing comes out, look at the printer's own queue in Windows
    echo   ^(Settings, Printers and scanners^) for an error.
) else (
    echo     FAILED
    echo   ============================================
    echo.
    echo   The test page was not printed. The logs have the detail:
    echo     %LocalAppData%\PrintBridge\logs\
    echo.
    echo   Common causes: the printer is offline, its driver is broken, or the
    echo   tray app is not the current version.
    echo.
    echo   Run PB-COLLECT-LOGS.bat to bundle the logs into one zip file.
)
echo.
pause
exit /b %RESULT%
