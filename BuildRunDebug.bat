@echo off
setlocal
set "RESHADE_DEBUG_SCRIPT=%~f0"
powershell.exe -NoProfile -Command "if (([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { exit 0 }; try { Start-Process -FilePath $env:ComSpec -ArgumentList ('/d /c ' + [char]34 + [char]34 + $env:RESHADE_DEBUG_SCRIPT + [char]34 + [char]34) -WorkingDirectory (Split-Path -LiteralPath $env:RESHADE_DEBUG_SCRIPT) -Verb RunAs -ErrorAction Stop; exit 10 } catch { Write-Host ('Could not start elevated Debug: ' + $_.Exception.Message); exit 1 }"
if errorlevel 10 exit /b 0
if errorlevel 1 exit /b 1

set "debugResult=1"
pushd "%~dp0" || goto failure

echo Building and starting Debug. Activity messages will appear below.
dotnet run --project "ReShade Centralized.csproj" --configuration Debug
set "debugResult=%errorlevel%"
popd
if "%debugResult%"=="0" exit /b 0

:failure
echo Debug stopped with exit code %debugResult%. Press any key to close this window.
pause >nul
exit /b %debugResult%
