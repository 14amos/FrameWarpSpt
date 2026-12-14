@echo off
rem Builds ptest.exe and copies the runtime DLL next to it (from warp-lab\bin; not redistributed).
setlocal
set "FWLAB=%~dp0..\.."
if not exist "%FWLAB%\warp-lab\deps\Streamline\external\ngx-sdk\include" set "FWLAB=C:\framewarp-deps"
set "PATH=%PATH%;%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
for /f "usebackq delims=" %%i in (`vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSDIR=%%i"
call "%VSDIR%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
cd /d "%~dp0"
if not exist nvngx_latewarp.dll copy /y "%FWLAB%\warp-lab\bin\nvngx_latewarp.dll" . >nul
rem optional, for "ptest ... dlss": the DLSS runtime of the coexistence lab
if not exist nvngx_dlss.dll if exist "%FWLAB%\ngx-coexist\deps\nvngx_dlss.dll" copy /y "%FWLAB%\ngx-coexist\deps\nvngx_dlss.dll" . >nul
set "NGX=%FWLAB%\warp-lab\deps\Streamline\external\ngx-sdk"
cl /nologo /std:c++20 /EHsc /O2 /MD /DUNICODE /D_UNICODE /D_CRT_SECURE_NO_WARNINGS /DLI_STATIC /I..\lateinput /I"%NGX%\include" ptest.cpp /Fe:ptest.exe /link d3d11.lib dxgi.lib dxguid.lib d3dcompiler.lib user32.lib winmm.lib advapi32.lib "%NGX%\lib\Windows_x86_64\nvsdk_ngx_d.lib"
