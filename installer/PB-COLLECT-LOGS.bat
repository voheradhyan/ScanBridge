@echo off
REM ============================================================================
REM  PrintBridge - collect all logs into one zip file on the Desktop.
REM
REM  Run this on whichever machine has the problem - the server, the PC, or both.
REM  Send the zip file it makes. Logs never contain document content - only sizes,
REM  page counts, job numbers and errors.
REM ============================================================================

title PrintBridge - Collect Logs
color 0B

echo.
echo   ============================================
echo     COLLECTING LOGS
echo   ============================================
echo.

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Collect-PrintLogs.ps1"

echo.
echo   Send that zip file from your Desktop.
echo.
pause
