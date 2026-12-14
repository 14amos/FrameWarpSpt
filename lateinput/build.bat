@echo off
rem Builds out\LateInput.dll, out\lateinput_helper.exe and out\litest.exe (same toolchain pattern as ..\native\build.bat).
setlocal
set "PATH=%PATH%;%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
for /f "usebackq delims=" %%i in (`vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSDIR=%%i"
call "%VSDIR%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
cd /d "%~dp0"
if not exist out mkdir out
if not exist out\test mkdir out\test
set CF=/nologo /std:c++20 /EHsc /O2 /MD /W3 /DUNICODE /D_UNICODE /D_CRT_SECURE_NO_WARNINGS
cl %CF% /LD lateinput.cpp /Foout\ /Fe:out\LateInput.dll /link dinput8.lib dxguid.lib user32.lib || exit /b 1
cl %CF% lateinput_helper.cpp /Foout\ /Fe:out\lateinput_helper.exe /link /SUBSYSTEM:WINDOWS user32.lib || exit /b 1
cl %CF% /DLI_STATIC litest.cpp lateinput.cpp /Foout\test\ /Fe:out\litest.exe /link dinput8.lib dxguid.lib user32.lib || exit /b 1
rem Compile check of the configuration meant for FwNative.dll (no DirectInput):
cl %CF% /c /DLI_NO_DINPUT lateinput.cpp /Foout\test\lateinput_nodi.obj || exit /b 1
