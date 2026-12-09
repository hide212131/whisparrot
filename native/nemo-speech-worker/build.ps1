<#
.SYNOPSIS
  Builds nemo-speech-worker.exe with clang-cl (ARM64 / x64). Input: the pinned NeMo-Speech.cpp ASR-only build
  (design doc section 4). Keep this file ASCII: Windows PowerShell 5.1 reads BOM-less UTF-8 as cp932.
.PARAMETER NemoBuildDir
  Output of upstream scripts\windows\build.ps1 -Backend cpu -AsrOnly (build-cpu-asr). Uses bin\*.dll and src\asr\nemo_speech_asr_c.lib.
.PARAMETER NemoSourceDir
  Upstream source tree (include\nemo_speech\asr.h, abb0523).
.PARAMETER OutDir
  Where nemo-speech-worker.exe and the runtime DLLs go.
.PARAMETER Arch
  arm64 | x64 (vcvars / clang target).
#>
param(
    [Parameter(Mandatory)] [string] $NemoBuildDir,
    [Parameter(Mandatory)] [string] $NemoSourceDir,
    [Parameter(Mandatory)] [string] $OutDir,
    [ValidateSet('arm64', 'x64')] [string] $Arch = 'arm64',
    [string] $VsDir = 'C:\BuildTools',
    [string] $LlvmBin = 'C:\Program Files\LLVM\bin'
)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
New-Item -ItemType Directory -Force $OutDir | Out-Null
$vcvars = if ($Arch -eq 'arm64') { "$VsDir\VC\Auxiliary\Build\vcvarsarm64.bat" } else { "$VsDir\VC\Auxiliary\Build\vcvars64.bat" }
$lib = Join-Path $NemoBuildDir 'src\asr\nemo_speech_asr_c.lib'
foreach ($p in @($vcvars, $lib, (Join-Path $NemoSourceDir 'include\nemo_speech\asr.h'), "$LlvmBin\clang-cl.exe")) {
    if (-not (Test-Path $p)) { throw "Not found: $p" }
}
$target = if ($Arch -eq 'arm64') { 'aarch64-pc-windows-msvc' } else { 'x86_64-pc-windows-msvc' }  # the LLVM default follows the host, not vcvars
$exe = Join-Path $OutDir 'nemo-speech-worker.exe'
$cmd = "`"$vcvars`" >nul && set `"PATH=$LlvmBin;%PATH%`" && clang-cl --target=$target /nologo /std:c++17 /O2 /EHsc /MD /W3 /I`"$NemoSourceDir\include`" `"$here\worker.cpp`" /Fe:`"$exe`" /Fo:`"$OutDir\worker.obj`" /link /nologo `"$lib`""
cmd.exe /c $cmd
if ($LASTEXITCODE -ne 0) { throw "clang-cl failed ($LASTEXITCODE)" }
Remove-Item -ErrorAction SilentlyContinue "$OutDir\worker.obj"
# Runtime DLLs from the upstream bin\. nemo-speech.exe is only for comparison runs, so it is not copied.
Get-ChildItem (Join-Path $NemoBuildDir 'bin') -Filter *.dll | Copy-Item -Destination $OutDir -Force
Get-FileHash $exe -Algorithm SHA256 | ForEach-Object { "$($_.Hash.ToLower())  nemo-speech-worker.exe" }
