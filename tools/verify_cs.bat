@echo off
rem ============================================================================
rem  One-shot verification for the C# build.
rem    1) compile (single-file: engine embedded) with the in-box compiler
rem    2) golden-data self test (Zobrist / legal moves / prior table)
rem    3) full UCI-UCCI protocol suite (60 items)
rem    4) sampler fidelity: exe 的落子分布 vs 模型公式的预测分布
rem
rem  Usage:  tools\verify_cs.bat
rem  Exit code 0 means everything passed.
rem
rem  Full output goes to verify_cs.log (UTF-8) in the repo root.
rem  The window stays open at the end; the log is safe to read afterwards.
rem ============================================================================
setlocal
cd /d "%~dp0.."

chcp 65001 >nul 2>&1
set "PYTHONIOENCODING=utf-8"
set "PYTHONUTF8=1"

set "LOG=%CD%\verify_cs.log"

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


:main
echo === 0/4  build (single file) ===
call build_cs.bat --no-pause
if errorlevel 1 (
  echo.
  echo [FAIL] build
  exit /b 1
)

echo.
echo === 1/4  version ===
dist_cs\hulai.exe --version
if errorlevel 1 (
  echo.
  echo [FAIL] --version
  exit /b 1
)

echo.
echo === 2/4  selftest (golden data, no engine needed) ===
dist_cs\hulai.exe --selftest
if errorlevel 1 (
  echo.
  echo [FAIL] selftest - the C# port does not match the Python reference.
  exit /b 1
)

echo.
echo === 3/4  protocol suite ===
python -u tools\test_engine.py --exe dist_cs\hulai.exe
if errorlevel 1 (
  echo.
  echo [FAIL] protocol suite
  exit /b 1
)

echo.
echo === 4/4  sampler fidelity (distribution vs formula) ===
python -u tools\test_sampler_dist.py --exe dist_cs\hulai.exe
if errorlevel 1 (
  echo.
  echo [FAIL] sampler fidelity
  exit /b 1
)

echo.
echo [OK] all checks passed.
exit /b 0
