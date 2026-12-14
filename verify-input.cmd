@echo off
setlocal
pushd "%~dp0" || exit /b 1
call lateinput\build.bat
if errorlevel 1 exit /b 1
cd /d "%~dp0"
dotnet run --project lateinput\cstest\SimTest.csproj -c Release
set "RC=%errorlevel%"
popd
exit /b %RC%