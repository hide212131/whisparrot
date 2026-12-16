@echo off
rem フェーズ0 実測の一括実行（Windows）。ベースディレクトリ配下に次を置いて実行する:
rem   bootstrap\   素の組み込み CPython（lock の cpython-embeddable を展開しただけのもの。システム Python 不使用）
rem   driver\      driver.py / cer.py
rem   in\          haas-runtime-<rid>.zip / .manifest.json / haas-ja-ternary.safetensors / part1.wav / part2.wav / ref-part*.txt
rem 使い方: run_win.bat <rid> <ベースディレクトリ> [bootstrap の python.exe]
setlocal
set RID=%1
set BASE=%~2
set PY=%~3
if "%PY%"=="" set PY=%BASE%\bootstrap\python.exe
set OUT=%BASE%\out-%RID%
if not exist "%OUT%" mkdir "%OUT%"
set COMMON=--asset "%BASE%\in\haas-runtime-%RID%.zip" --manifest "%BASE%\in\haas-runtime-%RID%.manifest.json" --work "%BASE%\run-%RID%" --audio-dir "%BASE%\in" --refs-dir "%BASE%\in" --model "%BASE%\in\haas-ja-ternary.safetensors"
rem 1) cold ready: 都度、展開から（3 回）
for %%N in (1 2 3) do (
  if exist "%BASE%\run-%RID%" rmdir /s /q "%BASE%\run-%RID%"
  "%PY%" "%BASE%\driver\driver.py" %COMMON% --threads 2 --ready-only --out "%OUT%\cold-%%N.json"
)
rem 2) 暖機後 RTF・CER: 2 スレッド（初回 + 5 回）、1 スレッド（初回 + 5 回）
"%PY%" "%BASE%\driver\driver.py" %COMMON% --threads 2 --runs 6 --reuse --out "%OUT%\bench-t2.json"
"%PY%" "%BASE%\driver\driver.py" %COMMON% --threads 1 --runs 6 --reuse --out "%OUT%\bench-t1.json"
echo DONE > "%OUT%\done.txt"
