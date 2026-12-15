#requires -Version 5.1
<# Siua speech runtime installer. Keep this file ASCII for Windows PowerShell 5.1. #>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$InstallDirectory,
    [Parameter(Mandatory = $true)][string]$ScriptsDirectory,
    [ValidateRange(30, 1800)][int]$HttpTimeout = 180,
    [switch]$NoUserPath
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$PSNativeCommandUseErrorActionPreference = $false
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$script:LogPath = $null
$originalTls = [Net.ServicePointManager]::SecurityProtocol

function Write-Step([string]$Message) {
    $line = '[{0}] [Speech setup] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
    Write-Host $line
    if ($script:LogPath) { Add-Content -LiteralPath $script:LogPath -Value $line -Encoding UTF8 }
}

function Invoke-Native([string]$FilePath, [string[]]$Arguments) {
    $previous = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        & $FilePath @Arguments 2>&1 | ForEach-Object {
            $line = $_.ToString()
            Write-Host $line
            if ($script:LogPath) { Add-Content -LiteralPath $script:LogPath -Value $line -Encoding UTF8 }
        }
        $code = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $previous }
    if ($code -ne 0) { throw "Command failed (exit code $code): $FilePath" }
}

function Find-Uv([string]$LocalUv) {
    $candidates = @((Join-Path $LocalUv 'uv.exe'))
    $command = Get-Command uv.exe -CommandType Application -ErrorAction SilentlyContinue
    if ($command) { $candidates += $command.Source }
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
    return $null
}

try {
    [Net.ServicePointManager]::SecurityProtocol = $originalTls -bor [Net.SecurityProtocolType]::Tls12
    $InstallDirectory = [IO.Path]::GetFullPath($InstallDirectory)
    New-Item -ItemType Directory -Path (Join-Path $InstallDirectory 'Log') -Force | Out-Null
    $script:LogPath = Join-Path $InstallDirectory ('Log\Speech-install-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '.log')
    $tools = Join-Path $env:LOCALAPPDATA 'Siua\Tools'
    $localUv = Join-Path $tools 'uv'
    New-Item -ItemType Directory -Path $localUv -Force | Out-Null
    $uv = Find-Uv $localUv
    if (-not $uv) {
        Write-Step 'Downloading uv...'
        $installer = Join-Path ([IO.Path]::GetTempPath()) ('siua-uv-' + [Guid]::NewGuid().ToString('N') + '.ps1')
        $downloaded = $false
        foreach ($source in @('https://mirrors.ustc.edu.cn/github-release/astral-sh/uv/LatestRelease/uv-installer.ps1', 'https://astral.sh/uv/install.ps1')) {
            try {
                Invoke-WebRequest -Uri $source -OutFile $installer -UseBasicParsing -TimeoutSec $HttpTimeout
                $env:UV_UNMANAGED_INSTALL = $localUv
                $env:UV_NO_MODIFY_PATH = '1'
                if ($source.Contains('ustc')) { $env:UV_DOWNLOAD_URL = 'https://mirrors.ustc.edu.cn/github-release/astral-sh/uv/LatestRelease/' }
                Invoke-Native (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $installer)
                $uv = Join-Path $localUv 'uv.exe'
                $downloaded = Test-Path -LiteralPath $uv -PathType Leaf
                if ($downloaded) { break }
            }
            catch { Write-Step "uv source failed: $($_.Exception.Message)" }
            finally { if (Test-Path -LiteralPath $installer) { Remove-Item -LiteralPath $installer -Force -ErrorAction SilentlyContinue } }
        }
        if (-not $downloaded) { throw 'uv download failed.' }
    }

    $env:UV_CACHE_DIR = Join-Path $InstallDirectory '.uv-cache'
    $env:UV_PYTHON_INSTALL_DIR = Join-Path $tools 'python'
    $env:UV_MANAGED_PYTHON = '1'
    $env:UV_HTTP_TIMEOUT = [string]$HttpTimeout
    $env:UV_NO_CONFIG = '1'
    $env:UV_NO_PROGRESS = '1'
    foreach ($name in @('UV_INDEX', 'UV_INDEX_URL', 'UV_EXTRA_INDEX_URL', 'UV_DEFAULT_INDEX', 'UV_FIND_LINKS', 'UV_CONFIG_FILE')) {
        [Environment]::SetEnvironmentVariable($name, $null, 'Process')
    }

    $pythonHome = Join-Path $tools 'python'
    $sharedPython = Get-ChildItem -Path $pythonHome -Filter python.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '\\venv\\' } | Select-Object -First 1
    $existingRuntime = Join-Path $InstallDirectory 'Pix2TextRuntime\Scripts\python.exe'
    if (-not $sharedPython -and (Test-Path -LiteralPath $existingRuntime -PathType Leaf)) {
        $sharedPython = Get-Item -LiteralPath $existingRuntime
    }
    if (-not $sharedPython) {
        $ready = $false
        foreach ($mirror in @('https://mirrors.ustc.edu.cn/github-release/astral-sh/python-build-standalone/', 'https://github.com/astral-sh/python-build-standalone/releases/download/')) {
            try {
                $env:UV_PYTHON_INSTALL_MIRROR = $mirror
                Write-Step "Downloading Python 3.11: $mirror"
                Invoke-Native $uv @('python', 'install', '3.11')
                $ready = $true
                break
            }
            catch { Write-Step "Python source failed: $($_.Exception.Message)" }
        }
        if (-not $ready) { throw 'Python 3.11 download failed.' }
        $sharedPython = Get-ChildItem -Path $pythonHome -Filter python.exe -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch '\\venv\\' } | Select-Object -First 1
    }
    if (-not $sharedPython) { throw 'No usable Python executable found.' }

    $runtime = Join-Path $InstallDirectory 'SpeechRuntime'
    $python = Join-Path $runtime 'Scripts\python.exe'
    if (-not (Test-Path -LiteralPath $python -PathType Leaf)) {
        Write-Step 'Creating isolated speech environment...'
        Invoke-Native $uv @('venv', $runtime, '--python', $sharedPython.FullName)
    }
    $depsReady = $false
    if (Test-Path -LiteralPath $python -PathType Leaf) {
        & $python -I -c 'import faster_whisper, av, ctranslate2, huggingface_hub' 2>$null
        $depsReady = $LASTEXITCODE -eq 0
    }
    if (-not $depsReady) {
        foreach ($index in @('https://pypi.tuna.tsinghua.edu.cn/simple', 'https://mirrors.ustc.edu.cn/pypi/simple', 'https://pypi.org/simple')) {
            try {
                Write-Step "Installing faster-whisper: $index"
                Invoke-Native $uv @('pip', 'install', '--python', $python, '--index-url', $index, 'faster-whisper==1.2.1')
                $depsReady = $true
                break
            }
            catch { Write-Step "Package source failed: $($_.Exception.Message)" }
        }
        if (-not $depsReady) { throw 'faster-whisper installation failed.' }
    }

    $model = Join-Path $InstallDirectory 'Models\faster-whisper-large-v3-turbo'
    if (-not (Test-Path -LiteralPath (Join-Path $model 'model.bin') -PathType Leaf)) {
        Write-Step 'Downloading speech model (about 1.6GB, one-time)...'
        $modelId = 'mobiuslabsgmbh/faster-whisper-large-v3-turbo'
        $downloaded = $false
        foreach ($endpoint in @('https://hf-mirror.com', 'https://huggingface.co')) {
            try {
                $env:HF_ENDPOINT = $endpoint
                Write-Step "Model source: $endpoint"
                Invoke-Native $python @('-I', '-X', 'utf8', (Join-Path $ScriptsDirectory 'prepare_speech_model.py'), 'download', $model)
                $downloaded = $true
                break
            }
            catch { Write-Step "Model source failed: $($_.Exception.Message)" }
        }
        if (-not $downloaded) { throw 'Speech model download failed.' }
    }
    else { Write-Step 'Speech model already exists.' }

    Write-Step 'Verifying speech environment and model...'
    & $python -I -X utf8 (Join-Path $ScriptsDirectory 'prepare_speech_model.py') verify $model
    if ($LASTEXITCODE -ne 0) { throw 'Speech model verification failed.' }
    Write-Step 'Speech model verification passed.'
    Write-Step "Installation complete: $runtime; model: $model"
}
catch {
    Write-Step "Installation failed: $($_.Exception.Message)"
    if ($script:LogPath) { Write-Step "Log: $script:LogPath" }
    exit 1
}
finally {
    [Net.ServicePointManager]::SecurityProtocol = $originalTls
}
exit 0
