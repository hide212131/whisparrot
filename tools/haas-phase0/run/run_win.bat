@echo off
rem Phase0 measurement runner (Windows). Usage: run_win.bat <rid> <base dir> [bootstrap python.exe]
rem Expects <base>\bootstrap (plain embeddable CPython), <base>\driver, <base>\in (asset, manifest, model, wavs, refs).
setlocal
set RID=%1
set BASE=%~2
set PY=%~3
if "%PY%"=="" set PY=%BASE%\bootstrap\python.exe
set OUT=%BASE%\out-%RID%
if not exist "%OUT%" mkdir "%OUT%"
set COMMON=--asset "%BASE%\in\haas-runtime-%RID%.zip" --manifest "%BASE%\in\haas-runtime-%RID%.manifest.json" --work "%BASE%\run-%RID%" --audio-dir "%BASE%\in" --refs-dir "%BASE%\in" --model "%BASE%\in\haas-ja-ternary.safetensors"
for %%N in (1 2 3) do (
  if exist "%BASE%\run-%RID%" rmdir /s /q "%BASE%\run-%RID%"
  "%PY%" "%BASE%\driver\driver.py" %COMMON% --threads 2 --ready-only --out "%OUT%\cold-%%N.json"
)
"%PY%" "%BASE%\driver\driver.py" %COMMON% --threads 2 --runs 6 --reuse --out "%OUT%\bench-t2.json"
"%PY%" "%BASE%\driver\driver.py" %COMMON% --threads 1 --runs 6 --reuse --out "%OUT%\bench-t1.json"
echo DONE > "%OUT%\done.txt"
