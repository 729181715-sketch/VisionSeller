@echo off
setlocal
pushd "%~dp0" || exit /b 1
dotnet run --project ".\Source\PddP014Capture.csproj" -c Release -- --demo
set "rc=%ERRORLEVEL%"
popd
pause
exit /b %rc%
