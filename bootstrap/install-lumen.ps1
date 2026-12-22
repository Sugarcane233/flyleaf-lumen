#requires -Version 5.1
<#
Install and configure Lumen's local speech models.

The portable release already carries Python, Qt-free worker code, FFmpeg and
the Vulkan llama.cpp runtime. This script validates that payload, downloads
only the missing model files (resumable), selects the best safe backend and
writes the configuration consumed by FlyleafLib.Plugins.Lumen.

  GPU: AMD Radeon or NVIDIA -> Vulkan llama.cpp when its runtime is present.
  Fallback: CPU PyTorch (also the automatic choice on machines without Vulkan).

All weights are downloaded from the official model publishers through a
Hugging Face compatible endpoint. No video, audio or personal data is uploaded.
#>
param(
    [string]$AppDir = (Split-Path -Parent $PSScriptRoot),
    [ValidateSet('auto', 'amd', 'nvidia', 'cpu')]
    [string]$Backend = 'auto',
    [string]$Mirror = $env:LUMEN_MODEL_MIRROR,
    [string]$StatusPath = '',
    [switch]$CheckOnly,
    [switch]$ForceDependencyRefresh
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if (-not $Mirror) { $Mirror = 'https://hf-mirror.com' }
$AppDir = [IO.Path]::GetFullPath($AppDir)
$Runtime = Join-Path $AppDir 'LumenRuntime'
$Models = Join-Path $Runtime 'models'
$Data = Join-Path $AppDir 'data'
if (-not $StatusPath) { $StatusPath = Join-Path $Data 'lumen-install-status.json' }
New-Item -ItemType Directory -Force -Path $Data, $Models | Out-Null

function Write-Status([string]$State, [string]$Message, [double]$Percent, [hashtable]$Extra = @{}) {
    $payload = @{ state = $State; message = $Message; percent = [math]::Round($Percent, 1); pid = $PID; updated = (Get-Date).ToString('o') }
    foreach ($key in $Extra.Keys) { $payload[$key] = $Extra[$key] }
    $json = $payload | ConvertTo-Json -Compress
    $temp = "$StatusPath.$PID.tmp"
    [IO.File]::WriteAllText($temp, $json, (New-Object Text.UTF8Encoding($false)))
    Move-Item -LiteralPath $temp -Destination $StatusPath -Force
}
function Get-Gpus {
    try { return @(Get-CimInstance Win32_VideoController -ErrorAction Stop | ForEach-Object { [string]$_.Name }) }
    catch { return @() }
}
function Find-GpuVendor([string[]]$Names) {
    $joined = ($Names -join ' ')
    if ($joined -match 'NVIDIA') { return 'nvidia' }
    if ($joined -match 'AMD|Advanced Micro Devices|Radeon') { return 'amd' }
    return 'none'
}
function Test-File([string]$Path, [long]$Size = 1) {
    try { return ([IO.File]::Exists($Path) -and (New-Object IO.FileInfo($Path)).Length -ge $Size) }
    catch { return $false }
}
function Get-ItemLengthSafe([string]$Path) {
    try { if ([IO.File]::Exists($Path)) { return [long](New-Object IO.FileInfo($Path)).Length } } catch { }
    return 0L
}

try {
    $gpus = Get-Gpus
    $vendor = Find-GpuVendor $gpus
    $requested = $Backend
    if ($Backend -eq 'auto') { $Backend = if ($vendor -in @('amd', 'nvidia')) { $vendor } else { 'cpu' } }
    $llamaExe = Join-Path $Runtime 'mt\runtime\llama-server.exe'
    $gguf = Join-Path $Runtime 'mt\Hy-MT3-1.8B-Q4_K_M.gguf'
    $hasLlamaRuntime = Test-File $llamaExe 10000
    $mtMode = if ($Backend -in @('amd', 'nvidia') -and $hasLlamaRuntime) { 'vulkan' } else { 'cpu' }
    $vendorLabel = switch ($vendor) { 'amd' { 'AMD Radeon' } 'nvidia' { 'NVIDIA' } default { '未检测到独立显卡' } }
    $engineLabel = if ($mtMode -eq 'vulkan') { "GPU 加速（Vulkan，$vendorLabel + CPU 语音识别）" } else { 'CPU 模式（兼容所有显卡）' }
    $python = Join-Path $Runtime 'venv-asr\Scripts\python.exe'
    $aiDir = Join-Path $Runtime 'ai\lumen_ai'
    $missingRuntime = @()
    if (-not (Test-File $python 10000)) { $missingRuntime += 'Python 运行环境(LumenRuntime\venv-asr)' }
    if (-not (Test-File (Join-Path $aiDir 'window_server.py') 10000)) { $missingRuntime += '字幕后端(LumenRuntime\ai)' }
    if (-not (Test-File (Join-Path $AppDir 'Flyleaf.exe') 100000)) { $missingRuntime += 'Flyleaf.exe' }
    if ($missingRuntime.Count -gt 0 -and -not $CheckOnly -and $PSBoundParameters.ContainsKey('AppDir')) {
        # A source checkout can be turned into a portable runtime by invoking
        # bootstrap\prepare-runtime.ps1 first (or by extracting the release payload).
        throw ('安装包不完整，缺少：' + ($missingRuntime -join '、') + '。请使用 GitHub Releases 的完整便携包。')
    }

    # A portable release may be unzipped at any path. Repair the venv pointer
    # and remove interpreter-path assumptions baked into build-machine metadata.
    if (-not $ForceDependencyRefresh -and (Test-File $python 10000)) {
        $cfg = Join-Path $Runtime 'venv-asr\pyvenv.cfg'
        $base = Join-Path $Runtime 'python-base'
        if ((Test-File (Join-Path $base 'python.exe') 10000) -and (Test-Path $cfg)) {
            $text = [IO.File]::ReadAllText($cfg)
            $text = [regex]::Replace($text, '(?im)^home\s*=.*$', "home = $base")
            $text = [regex]::Replace($text, '(?im)^executable\s*=.*$', "executable = $(Join-Path $base 'python.exe')")
            [IO.File]::WriteAllText($cfg, $text, (New-Object Text.UTF8Encoding($false)))
        }
    }

    $wAsr = @{ Repo = 'Qwen/Qwen3-ASR-0.6B'; Name = 'Qwen3-ASR-0.6B'; Label = '语音识别模型 Qwen3-ASR-0.6B'; Files = @(
        @{ Path = 'config.json'; Size = 1000 }, @{ Path = 'generation_config.json'; Size = 20 }, @{ Path = 'preprocessor_config.json'; Size = 100 },
        @{ Path = 'tokenizer_config.json'; Size = 1000 }, @{ Path = 'vocab.json'; Size = 100000 }, @{ Path = 'merges.txt'; Size = 100000 },
        @{ Path = 'chat_template.json'; Size = 100 }, @{ Path = 'model.safetensors'; Size = 1876091704; Weight = $true }
    ) }
    $wAlign = @{ Repo = 'Qwen/Qwen3-ForcedAligner-0.6B'; Name = 'Qwen3-ForcedAligner-0.6B'; Label = '时间对齐模型 Qwen3-ForcedAligner-0.6B'; Files = @(
        @{ Path = 'config.json'; Size = 1000 }, @{ Path = 'generation_config.json'; Size = 20 }, @{ Path = 'preprocessor_config.json'; Size = 100 },
        @{ Path = 'tokenizer_config.json'; Size = 1000 }, @{ Path = 'vocab.json'; Size = 100000 }, @{ Path = 'merges.txt'; Size = 100000 },
        @{ Path = 'chat_template.json'; Size = 100 }, @{ Path = 'model.safetensors'; Size = 1835544544; Weight = $true }
    ) }
    $wMt = @{ Repo = 'tencent/HY-MT1.5-1.8B'; Name = 'HY-MT1.5-1.8B'; Label = '翻译模型 HY-MT1.5-1.8B'; Files = @(
        @{ Path = 'config.json'; Size = 500 }, @{ Path = 'generation_config.json'; Size = 20 }, @{ Path = 'special_tokens_map.json'; Size = 100 },
        @{ Path = 'tokenizer_config.json'; Size = 1000 }, @{ Path = 'tokenizer.json'; Size = 1000000 }, @{ Path = 'chat_template.jinja'; Size = 100 },
        @{ Path = 'model.safetensors'; Size = 4077072784; Weight = $true }
    ) }
    $wMtGguf = @{ Repo = 'tencent/Hy-MT3-1.8B-GGUF'; Name = 'mt'; Label = '翻译模型 Hy-MT3-1.8B（Q4_K_M）'; Files = @(
        @{ Path = 'Hy-MT3-1.8B-Q4_K_M.gguf'; Size = 1348432160; Weight = $true; Direct = $true }
    ) }
    $modelsNeeded = @($wAsr, $wAlign)
    if ($mtMode -eq 'vulkan') { $modelsNeeded += $wMtGguf } else { $modelsNeeded += $wMt }

    function Get-ModelTarget($model, $file) {
        if ($file.Direct) { return Join-Path (Join-Path $Runtime $model.Name) $file.Path }
        return Join-Path (Join-Path $Models $model.Name) $file.Path
    }

    $totalWeight = 0L
    $alreadyWeight = 0L
    foreach ($model in $modelsNeeded) {
        foreach ($file in $model.Files) {
            if (-not $file.Weight) { continue }
            $totalWeight += [long]$file.Size
            $target = Get-ModelTarget $model $file
            if (Test-File $target ([long]$file.Size)) { $alreadyWeight += [long]$file.Size }
        }
    }
    $extra = @{ backend = $mtMode; vendor = $vendor; gpu = (@($gpus) -join '; '); engine = $engineLabel }
    if ($CheckOnly) {
        $missing = @()
        foreach ($model in $modelsNeeded) { foreach ($file in $model.Files) { $target = Get-ModelTarget $model $file; if (-not (Test-File $target ([long]$file.Size))) { $missing += "$($model.Name)/$($file.Path)" } } }
        $state = if ($missing.Count -eq 0) { 'ready' } else { 'missing' }
        $message = if ($missing.Count -eq 0) { "运行环境与模型均完整，后端：$engineLabel" } else { "缺少 $($missing.Count) 个模型文件，预计下载 $([math]::Round(($totalWeight-$alreadyWeight)/1GB,2)) GB" }
        Write-Output $message
        Write-Status $state $message (100 * $alreadyWeight / [math]::Max([long]1,$totalWeight)) ($extra + @{ missing = $missing })
        if ($missing.Count -gt 0) { exit 1 } else { exit 0 }
    }

    Write-Status 'running' "正在检查运行环境（$engineLabel）…" (100 * $alreadyWeight / [math]::Max([long]1,$totalWeight)) $extra

    function Get-Curl { $c = Get-Command 'curl.exe' -ErrorAction SilentlyContinue; if ($c) { return $c.Source }; $c = Get-Command 'curl' -ErrorAction SilentlyContinue; if ($c -and $c.Source -notmatch 'curl\.ps1') { return $c.Source }; throw '缺少 curl.exe，无法下载模型。' }
    $curl = Get-Curl
    $completedWeight = 0L
    foreach ($model in $modelsNeeded) {
        $dir = if ($model.Files[0].Direct) { Join-Path $Runtime $model.Name } else { Join-Path $Models $model.Name }
        New-Item -ItemType Directory -Force -Path $dir | Out-Null
        foreach ($file in $model.Files) {
            $target = Get-ModelTarget $model $file
            $expected = [long]$file.Size
            if (Test-File $target $expected) {
                if ($file.Weight) { $completedWeight += $expected }
                continue
            }
            $encoded = ($model.Repo + '/resolve/main/' + $file.Path) -replace ' ', '%20'
            $base = $Mirror.TrimEnd('/')
            $urls = @("$base/$encoded")
            if ($env:LUMEN_MODEL_MIRROR_FALLBACK) { $urls += ($env:LUMEN_MODEL_MIRROR_FALLBACK.TrimEnd('/') + "/$encoded") }
            $downloaded = $false
            foreach ($url in $urls) {
                Write-Status 'running' "正在下载 $($model.Label) · $($file.Path)…" (100 * ($completedWeight + (Get-ItemLengthSafe $target)) / [math]::Max([long]1,$totalWeight)) ($extra + @{ file = "$($model.Name)/$($file.Path)"; source = $url })
                $argList = @('-L', '--fail', '--silent', '--show-error', '--retry', '5', '--retry-delay', '3', '--connect-timeout', '25', '--continue-at', '-', '-o', $target, $url)
                $argLine = ($argList | ForEach-Object { if ($_ -match '\s') { '"' + ($_ -replace '"','\"') + '"' } else { $_ } }) -join ' '
                $proc = Start-Process -FilePath $curl -ArgumentList $argLine -PassThru -WindowStyle Hidden
                $lastWrite = [DateTime]::MinValue
                while (-not $proc.HasExited) {
                    Start-Sleep -Milliseconds 300
                    if (([DateTime]::Now - $lastWrite).TotalMilliseconds -gt 250) {
                        $have = if (Test-Path $target) { [long](New-Object IO.FileInfo($target)).Length } else { 0L }
                        $pct = [math]::Min(99.9, 100.0 * ($completedWeight + $have) / [math]::Max([long]1,$totalWeight))
                        Write-Status 'running' "正在下载 $($model.Label) · $($file.Path)  $([math]::Round($have/1MB,1)) / $([math]::Round($expected/1MB,1)) MB" $pct ($extra + @{ file = "$($model.Name)/$($file.Path)"; source = $url })
                        $lastWrite = [DateTime]::Now
                    }
                }
                if ($proc.ExitCode -eq 0 -and (Test-File $target $expected)) { $downloaded = $true; break }
            }
            if (-not $downloaded) { throw "下载失败或文件大小不符：$($model.Repo)/$($file.Path)。已下载的部分保留，可重新点击继续。" }
            if ($file.Weight) { $completedWeight += $expected }
        }
    }

    Write-Status 'verifying' '下载完成，正在校验并写入配置…' 99 $extra
    foreach ($model in $modelsNeeded) { foreach ($file in $model.Files) { $target = Get-ModelTarget $model $file; if (-not (Test-File $target ([long]$file.Size))) { throw "校验失败：$target" } } }
    if ($mtMode -eq 'cpu' -and -not (Test-File (Join-Path $Models 'HY-MT1.5-1.8B\model.safetensors') 4000000000)) { throw '翻译模型不完整。' }
    if ($mtMode -eq 'vulkan' -and -not ((Test-File $llamaExe 10000) -and (Test-File $gguf 1300000000))) { throw 'Vulkan 推理文件不完整。' }
    [IO.File]::WriteAllText((Join-Path $Data 'lumen-backend.txt'), $mtMode, (New-Object Text.UTF8Encoding($false)))
    $manifest = [ordered]@{
        schema = 1; installedAt = (Get-Date).ToString('o'); appDir = $AppDir; gpu = @($gpus); vendor = $vendor
        backend = $mtMode; engine = $engineLabel; asr = 'Qwen/Qwen3-ASR-0.6B'; aligner = 'Qwen/Qwen3-ForcedAligner-0.6B'
        translator = if ($mtMode -eq 'vulkan') { 'tencent/Hy-MT3-1.8B-GGUF Q4_K_M (llama.cpp Vulkan)' } else { 'tencent/HY-MT1.5-1.8B (PyTorch CPU float32)' }
        models = @($modelsNeeded | ForEach-Object { @{ name = $_.Name; repo = $_.Repo } })
    }
    [IO.File]::WriteAllText((Join-Path $Data 'lumen-install.json'), ($manifest | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))
    $done = "安装完成：模型已就绪，后端为 $engineLabel。重新播放视频即可使用。"
    Write-Status 'done' $done 100 $extra
    Write-Output $done
    exit 0
}
catch {
    $message = $_.Exception.Message
    try { Write-Status 'error' $message 0 @{ error = $message } } catch { }
    Write-Error $message
    exit 1
}
