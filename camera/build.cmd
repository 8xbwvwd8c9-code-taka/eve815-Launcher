@echo off
setlocal
cd /d "%~dp0"

if /i not "%VSCMD_ARG_TGT_ARCH%"=="x86" (
    for /f "usebackq delims=" %%v in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do call "%%v\VC\Auxiliary\Build\vcvars32.bat" >nul
)
if /i not "%VSCMD_ARG_TGT_ARCH%"=="x86" (
    echo MSVC x86 build tools are required.
    exit /b 1
)

if not exist ..\bin\camera mkdir ..\bin\camera
set "options=/nologo /O2 /W4 /WX /MT /EHsc /utf-8"
cl %options% CameraTest.cpp /Fo:..\bin\camera\CameraTest.obj /Fe:..\bin\camera\CameraTest.exe || exit /b 1
..\bin\camera\CameraTest.exe || exit /b 1
cl %options% /LD MoveSmooth.cpp /Fo:..\bin\camera\MoveSmooth.obj /Fe:..\bin\camera\MoveSmooth.R4.dll /link /Brepro || exit /b 1
exit /b 0
