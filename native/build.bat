@echo off
rem Builds FwNative.dll. NGX SDK headers/lib come from ..\..\warp-lab\deps (NVIDIA's public Streamline repo).
setlocal
set "FWLAB=%~dp0..\.."
if not exist "%FWLAB%\warp-lab\deps\Streamline\external\ngx-sdk\include" set "FWLAB=C:\framewarp-deps"
set "PATH=%PATH%;%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
for /f "usebackq delims=" %%i in (`vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSDIR=%%i"
call "%VSDIR%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
set "NGX=%FWLAB%\warp-lab\deps\Streamline\external\ngx-sdk"
cd /d "%~dp0"
if not exist out mkdir out
cl /nologo /std:c++20 /EHsc /O2 /MD /LD /DUNICODE /D_UNICODE /D_CRT_SECURE_NO_WARNINGS /I"%NGX%\include" fwnative.cpp presenter.cpp ownwarp.cpp ..\lateinput\lateinput.cpp /I..\lateinput /DLI_NO_DINPUT /Foout\ /Fe:out\FwNative.dll /link d3d11.lib dxgi.lib dxguid.lib advapi32.lib user32.lib pdh.lib "%NGX%\lib\Windows_x86_64\nvsdk_ngx_d.lib"
