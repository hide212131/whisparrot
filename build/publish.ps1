<#
.SYNOPSIS
  Publish whisparrot as a single exe (run on Windows; needs .NET SDK 10 and the VC++ redist folder).
.PARAMETER Arch
  arm64 | x64 | all
.PARAMETER Backend
  cpu (default) | vulkan (x64 only). CUDA is out of scope for v1.
.PARAMETER Version
  Release version (e.g. 0.4.0). Passed as /p:Version and /p:InformationalVersion; default is the project's Version
  (Directory.Build.props, kept at the current release version so an unversioned publish still registers a usable version).
.PARAMETER NemoWorkerRoot
  Folder holding the Nemotron worker build outputs per RID: <root>\win-arm64\ and <root>\win-x64\, each the OutDir of
  native\nemo-speech-worker\build.ps1 (nemo-speech-worker.exe + the runtime DLLs). The matching folder is staged with the
  VC++ runtime and native\nemo-speech-worker\licenses\ and embedded into the exe (design: Nemotron section 4).
  Omitted: a warning is printed and the exe is published WITHOUT the worker (development build).
.PARAMETER Out
  Output root (outside the repository is recommended). Default: out\<rid>\ under the repo.
#>
param(
    [ValidateSet('arm64', 'x64', 'all')][string]$Arch = 'all',
    [ValidateSet('cpu', 'vulkan')][string]$Backend = 'cpu',
    [string]$NemoWorkerRoot = '',
    [string]$Out = '',
    [string]$Version = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

# Locate <VS>\VC\Redist\MSVC\<version> (contains x64\ and arm64\ with Microsoft.VC*.CRT).
function Find-VcRedist {
    if ($env:VCToolsRedistDir) { return $env:VCToolsRedistDir.TrimEnd('\') }
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $inst = & $vswhere -latest -products * -property installationPath
        if ($inst) {
            $redist = Get-ChildItem (Join-Path $inst 'VC\Redist\MSVC') -Directory -ErrorAction SilentlyContinue |
                Where-Object { Test-Path (Join-Path $_.FullName 'x64') } | Sort-Object Name -Descending | Select-Object -First 1
            if ($redist) { return $redist.FullName }
        }
    }
    return $null
}

$vc = Find-VcRedist
if (-not $vc) { Write-Warning 'VC++ redist folder not found: the VC++ runtime will NOT be bundled.' }

# Stage <rid>: worker build output + app-local VC++ runtime + license documents + SHA256SUMS.txt. Returns the stage dir or $null.
function New-NemoStage([string]$rid, [string]$stageRoot) {
    if (-not $NemoWorkerRoot) { return $null }
    $src = Join-Path $NemoWorkerRoot $rid
    if (-not (Test-Path (Join-Path $src 'nemo-speech-worker.exe'))) { throw "Nemotron worker not found for ${rid}: $src\nemo-speech-worker.exe" }
    $stage = Join-Path $stageRoot "nemo-$rid"
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Force $stage | Out-Null
    Get-ChildItem $src -File | Where-Object { $_.Name -ne 'nemo-speech.exe' } | Copy-Item -Destination $stage
    if ($vc) {
        $a = $rid -replace '^win-', ''
        foreach ($p in @("Microsoft.VC*.CRT\msvcp140.dll", "Microsoft.VC*.CRT\vcruntime140.dll", "Microsoft.VC*.CRT\vcruntime140_1.dll")) {
            Get-ChildItem (Join-Path $vc "$a\$p") -ErrorAction SilentlyContinue | Select-Object -First 1 | Copy-Item -Destination $stage
        }
    } else { Write-Warning "VC++ redist not found: the worker will rely on the machine's VC++ runtime ($rid)." }
    Copy-Item (Join-Path $root 'native\nemo-speech-worker\licenses') (Join-Path $stage 'licenses') -Recurse
    @(Get-ChildItem $stage -File -Recurse | Sort-Object FullName) | ForEach-Object {
        "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($stage.Length + 1)
    } | Set-Content (Join-Path $stage 'licenses\SHA256SUMS.txt') -Encoding ascii
    Write-Host "nemo worker staged: $stage"
    return $stage
}
if (-not $NemoWorkerRoot) { Write-Warning 'NemoWorkerRoot not given: the Nemotron worker will NOT be bundled.' }

$rids = if ($Arch -eq 'all') { @('win-arm64', 'win-x64') } else { @("win-$Arch") }
foreach ($rid in $rids) {
    if ($Backend -eq 'vulkan' -and $rid -ne 'win-x64') { Write-Host "skip $rid (vulkan is x64 only)"; continue }
    $dest = if ($Out) { Join-Path $Out $rid } else { Join-Path $root "out\$rid" }
    $publishArgs = @('publish', (Join-Path $root 'src\Whisparrot.App'), '-c', 'Release', '-r', $rid, "-p:Backend=$Backend", '-o', $dest)
    if ($Version) { $publishArgs += "-p:Version=$Version"; $publishArgs += "-p:InformationalVersion=$Version" }
    if ($vc) { $publishArgs += "-p:VcRedistDir=$vc" }
    $nemoStage = New-NemoStage $rid (Join-Path $root 'out\_nemo-stage')
    if ($nemoStage) { $publishArgs += "-p:NemoWorkerDir=$nemoStage" }
    dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "publish failed: $rid" }
    $exe = Join-Path $dest 'whisparrot.exe'
    $len = (Get-Item $exe).Length
    Write-Host ("{0}: {1:N0} bytes ({2:N1} MiB) sha256={3}" -f $rid, $len, ($len / 1MB), (Get-FileHash $exe -Algorithm SHA256).Hash.ToLower())
}
