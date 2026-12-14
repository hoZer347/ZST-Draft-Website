@echo off
setlocal
if "%~1"=="" (
	echo usage: BuildHost.cmd ^<snapshot dir^> 1>&2
	exit /b 1
)
set "Snapshot=%~f1"
set "Src=%Snapshot%\src"
if not exist "%Src%\Sim\Toolchain.cmd" (
	echo BuildHost: %Src%\Sim\Toolchain.cmd is missing; run snapshot.js first 1>&2
	exit /b 1
)
call "%Src%\Sim\Toolchain.cmd" || exit /b 1
set "PATH=%PATH%;%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
call "%VcVars%" >nul || exit /b 1
if not exist "%Snapshot%\Bin" mkdir "%Snapshot%\Bin" || exit /b 1
pushd "%Snapshot%\Bin" || exit /b 1
"%Nvcc%" -std=c++20 -O2 -arch=sm_89 -rdc=true -Xcompiler "/std:c++20 /EHsc /W3" -I "%Src%" -o "%Snapshot%\Bin\BuildHost.exe" "%~dp0BuildHost.cu"
if errorlevel 1 goto :Failed
"%Nvcc%" -std=c++20 -O2 -arch=sm_89 -rdc=true -Xcompiler "/std:c++20 /EHsc /W3" -o "%Snapshot%\Bin\Decide.exe" "%Src%\Sim\Host\Decide.cu"
if errorlevel 1 goto :Failed
"%Nvcc%" -std=c++20 -O2 -arch=sm_89 -rdc=true -Xcompiler "/std:c++20 /EHsc /W3" -o "%Snapshot%\Bin\DraftDecide.exe" "%Src%\Sim\Host\DraftDecide.cu"
if errorlevel 1 goto :Failed
popd
exit /b 0

:Failed
set "Code=%ERRORLEVEL%"
popd
exit /b %Code%
