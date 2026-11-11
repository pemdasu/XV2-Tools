@echo off
rem Builds iggyPreviewHost.dll (x64) with MinGW-w64 g++.
rem Set IGGY_SDK to the Iggy 1.2.30 SDK folder (include, gdraw and lib\iggy_w64.lib). If it is not set, the sdk folder next to this file is used.
rem Set MINGW_BIN to the folder with g++.exe.
rem The Iggy SDK, including iggy_w64.lib, is not part of this repository. Get it separately.
rem iggy_w64.dll is not part of the build output. The app loads it from the game's bin folder at run time.
setlocal
if not defined IGGY_SDK set "IGGY_SDK=%~dp0sdk"
if not exist "%IGGY_SDK%\lib\iggy_w64.lib" (
  echo Put the Iggy 1.2.30 SDK in %~dp0sdk or set IGGY_SDK to its folder. The SDK and iggy_w64.lib are not part of this repository.
  exit /b 1
)
if not exist "%MINGW_BIN%\g++.exe" (
  echo Set MINGW_BIN to the folder with g++.exe.
  exit /b 1
)
set "PATH=%MINGW_BIN%;%PATH%"
cd /d "%~dp0"

g++ -shared -O2 -std=c++17 -o iggyPreviewHost.dll iggyPreviewHost.cpp ^
  -I"%IGGY_SDK%\include" -I"%IGGY_SDK%\gdraw" ^
  "%IGGY_SDK%\lib\iggy_w64.lib" -ld3d11 -ldxguid ^
  -fno-aggressive-loop-optimizations -static -static-libgcc -static-libstdc++ -Wl,--kill-at
if errorlevel 1 exit /b 1
echo Built %~dp0iggyPreviewHost.dll
