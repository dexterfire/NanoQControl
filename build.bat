@echo off
setlocal
set DIR=%~dp0

echo === Building NanoQEngine.exe (D3D11 + HLSL) ===
call "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat" >nul 2>&1
if errorlevel 1 call "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat" >nul 2>&1
cl /nologo /O2 /EHsc /utf-8 "%DIR%NanoQEngine.cpp" /Fe:"%DIR%NanoQEngine.exe" /link /SUBSYSTEM:WINDOWS
if errorlevel 1 (echo ENGINE BUILD FAILED & exit /b 1)

echo === Building NanoQControl.exe (.NET Framework 4) ===
set CSC="C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
%csc% /nologo /target:winexe /out:"%DIR%NanoQControl.exe" /codepage:65001 ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll "%DIR%NanoQControl.cs"
if errorlevel 1 (echo UI BUILD FAILED & exit /b 1)

echo === BUILD OK ===
endlocal
