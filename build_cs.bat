@echo off
rem ============================================================================
rem  Build hulai.exe with the in-box .NET Framework 4.x compiler.
rem  No SDK, no NuGet, no MSBuild: one compiler invocation, one output file.
rem
rem  Two layouts:
rem    build_cs.bat            SINGLE FILE  -> dist_cs\hulai.exe  (engine embedded)
rem    build_cs.bat multi      legacy split -> dist_cs\hulai.exe  (engine/ folder)
rem
rem  Single-file is the default because that is what gets released: the whole
rem  point is one exe you can mail to someone. Pikafish 传统版 carries its NNUE
rem  inside its own exe, so "engine + weights" is one file - that is why this
rem  engine was chosen for the single-file build.
rem
rem  Usage:  build_cs.bat              build + show log + keep window open
rem          build_cs.bat clean        delete dist_cs first
rem          build_cs.bat multi        legacy layout (no embedded engine)
rem          build_cs.bat --no-pause   build only, log goes to caller
rem                                    (used by tools\verify_cs.bat)
rem
rem  Standalone runs write build_cs.log (UTF-8) next to this file.
rem ============================================================================
setlocal
cd /d "%~dp0"

set "QUIET="
set "DO_CLEAN="
set "LAYOUT=single"
for %%a in (%*) do (
  if /i "%%~a"=="--no-pause" set "QUIET=1"
  if /i "%%~a"=="clean" set "DO_CLEAN=1"
  if /i "%%~a"=="multi" set "LAYOUT=multi"
)

rem UTF-8 console + UTF-8 python so the log is readable by any tool
chcp 65001 >nul 2>&1
set "PYTHONIOENCODING=utf-8"
set "PYTHONUTF8=1"

set "LOG=%~dp0build_cs.log"

if defined QUIET goto :quiet

call :main > "%LOG%" 2>&1
set "RC=%ERRORLEVEL%"
type "%LOG%"
echo.
echo ------------------------------------------------------------
echo log    : %LOG%
if "%RC%"=="0" (echo RESULT : OK) else (echo RESULT : FAIL exit=%RC%)
echo.
echo Window will stay open. Press any key to exit.
pause >nul
endlocal & exit /b %RC%

:quiet
call :main
set "RC=%ERRORLEVEL%"
endlocal & exit /b %RC%


:main
if defined DO_CLEAN if exist dist_cs rmdir /s /q dist_cs

set "CSC="
if exist "%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" (
  set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
) else if exist "%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe" (
  set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
)

if not defined CSC (
  echo [ERROR] compiler not found. .NET Framework 4.x is required.
  echo         Looked in %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\
  exit /b 1
)

for %%i in ("%CSC%") do set "FWDIR=%%~dpi"
echo compiler: %CSC%
echo refdir  : %FWDIR%
echo layout  : %LAYOUT%

if not exist "data\book.bin" (
  echo [ERROR] data\book.bin is missing. Run: python tools\convert_book.py
  exit /b 1
)
if not exist "data\selftest.txt" (
  echo [ERROR] data\selftest.txt is missing. Run: python tools\convert_book.py
  exit /b 1
)

rem 单文件版要内嵌引擎；多文件版不需要（引擎放在 engine\ 目录里随包分发）
set "ENGINE_RES="
if /i "%LAYOUT%"=="single" (
  if not exist "引擎\Pikafish传统版\Pikafish传统版.exe" (
    echo [ERROR] 引擎\Pikafish传统版\Pikafish传统版.exe is missing.
    echo         单文件版必须内嵌引擎；没有它就只能编 multi 版。
    exit /b 1
  )
  set "ENGINE_RES=/resource:引擎\Pikafish传统版\Pikafish传统版.exe,pikafish.exe"
)

if not exist dist_cs mkdir dist_cs

echo.
echo [1/2] compiling ...
"%CSC%" /nologo /target:exe /platform:anycpu /optimize+ /warn:4 /codepage:65001 ^
  /out:dist_cs\hulai.exe ^
  /reference:"%FWDIR%System.dll" ^
  /reference:"%FWDIR%System.Core.dll" ^
  /resource:data\book.bin,book.bin.gz ^
  /resource:data\selftest.txt,selftest.txt ^
  %ENGINE_RES% ^
  cs\Board.cs cs\Engine.cs cs\Book.cs cs\Params.cs cs\Util.cs cs\Win.cs cs\Stdio.cs cs\Sampler.cs cs\Program.cs
if errorlevel 1 (
  echo.
  echo [ERROR] compile failed.
  exit /b 1
)

echo [2/2] done.
for %%f in ("dist_cs\hulai.exe") do echo       %%~ff  %%~zf bytes  (%LAYOUT%)
echo.
echo next:
echo   dist_cs\hulai.exe --version
echo   dist_cs\hulai.exe --selftest
echo   dist_cs\hulai.exe --diag
echo   python tools\test_engine.py --exe dist_cs\hulai.exe
exit /b 0
