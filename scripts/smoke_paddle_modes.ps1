<#
.SYNOPSIS
Paddle ORT 与可选 VL 区域模式的隔离候选实机冒烟。

.DESCRIPTION
只复制全新候选到新的隔离根（不删除/复用任何已有 state，不读取真实
桌面内容），用仓库 Python 生成合成 fixture，然后按阶段启动候选应用：
  device    —— 通过设置连接真实产品服务、选择目标设备，核对已保存值和同一服务实例。
  recognize —— 每模式一次独立进程：选择已验证设备、公共 UI 选模式、设置真实
               非默认选项并保存、纯截图（合成 fixture 选区器）+显式
               "识别当前图"、校验 job/设备/管线/选项归属、结构化预览、
               复制与 UI 保存导出。提交被拒 = blocked，真实 job 失败 =
               failed；两者都不是 passed，不盲重试。
隔离候选使用 ASCII 目录名，避免验收依赖卷的 8.3 短名称设置；生产非 ASCII 路径策略不变。
证据保留在隔离根；ORT 按所选 Provider 验证公开入口，真实 EP 节点另由原生 profile 证据确认。

.PARAMETER ProductRoot
候选目录（含 app 与 runtime/env 布局，且不含 state/）。

.PARAMETER WorkRoot
隔离工作根（不得与 ProductRoot 相互嵌套）。

.PARAMETER Modes
默认三种 Paddle ORT 模式。显式 -Modes paddle_region_vl 用 CPU 识别单张合成表格。
显式 -Modes paddle_vl_document 走合成单图、表格校对和结构导出。新增 -InputKinds batch,pdf 同时检查批量和两页 PDF；Provider 控制其布局模型，VL 使用 CPU。

.PARAMETER InputKinds
额外真实输入入口：file/batch 使用表格模式，pdf 按 Modes 中的表格/文档结构模式分别验证两页（包括 ORT）；无匹配模式时沿用文档结构默认。
pdf_text_layer 使用文字 OCR，点击添加文字层并验证 dirty/保存状态；
默认不运行；可与 Modes 空数组组合单独执行。
pdf_editing 使用一次普通文字 OCR，验证高清检查、取消/切页、中英文长句校正、保存重开和按钮可达。
UI phase 通过后由 scripts/verify_pdf_editing_export.py 对导出 PDF 做最终 export verification（完整长句/尾标记/旧文/未改块/取消草稿/扫描像素/空白页），失败计入总退出码。
pdf_workspace 使用 75 页混合 PDF 与不同目录同名 3 页 PDF，串联编辑/多文档/另存后继续编辑/真实退出取消/批量碰撞失败取消重试；成功和 Resume 均执行同一仓库全文/像素验证入口。
pdf_operations 验证自动文字朝向与插页/重排组合，仅使用已准备的本地模型。
新隔离环境应指定 Modes paddle_text，先通过普通 OCR 公共 UI 显式准备模型，
再执行 pdf_operations；自动方向不会自行下载缺失模型。

.PARAMETER ResumeRoot
恢复模式：复用本脚本已创建的隔离根继续未完成的模式；与 ProductRoot/
WorkRoot 互斥。已有 health 证据不覆盖（passed 保留跳过，failed/blocked
保留并计入退出码）；恢复前校验候选 markers、fixture manifest 生成器
与既有 paddle 证据。

.EXAMPLE
pwsh -File scripts/smoke_paddle_modes.ps1 -ProductRoot .release-build\publish -WorkRoot D:\goal103-smoke

.EXAMPLE
pwsh -File scripts/smoke_paddle_modes.ps1 -ResumeRoot D:\goal103-smoke\pm-abc123 -Modes paddle_table
#>
[CmdletBinding()]
param(
    [string]$ProductRoot,
    [string]$WorkRoot,
    # 恢复模式：复用本脚本已创建的隔离根（与 ProductRoot/WorkRoot 互斥）。
    # 已有 health 证据不覆盖：passed 保留跳过，failed/blocked 保留并计入退出码。
    [string]$ResumeRoot,
    # 显式新尝试保留旧 health/导出；仅复用已验证目标设备的合成候选。
    [ValidatePattern("^[a-zA-Z0-9][a-zA-Z0-9-]{0,31}$")]
    [string]$Attempt,
    [ValidateSet("paddle_text", "paddle_table", "paddle_structure", "paddle_region_vl", "paddle_vl_document")]
    [string[]]$Modes = @(
        'paddle_text', 'paddle_table', 'paddle_structure'
    ),
    [ValidateSet("file", "batch", "pdf", "pdf_text_layer", "pdf_operations", "pdf_editing", "pdf_workspace")]
    [string[]]$InputKinds = @(),
    [ValidateSet("cpu", "directml")]
    [string]$Provider = 'cpu',
    [ValidateSet("tiny", "small", "medium")]
    [string]$ModelPreset = 'small',
    [int]$ModeTimeoutMinutes = 40,
    [Alias('InstallTimeoutMinutes')][int]$DeviceTimeoutMinutes = 60,
    [switch]$IncludeWireless
)

$ErrorActionPreference = 'Stop'
if ($Attempt -and -not $ResumeRoot) { throw 'Attempt 只能与 ResumeRoot 一起使用' }
$attemptSuffix = if ($Attempt) { "-$Attempt" } else { '' }
if ($ModeTimeoutMinutes -le 0 -or $DeviceTimeoutMinutes -le 0) {
    throw 'All timeout parameters must be positive'
}
if ($ResumeRoot) {
    if ($ProductRoot -or $WorkRoot) {
        throw 'ResumeRoot 与 ProductRoot/WorkRoot 互斥，只能二选一'
    }
} elseif (-not $ProductRoot -or -not $WorkRoot) {
    throw '需要 ProductRoot + WorkRoot（全新隔离）或 ResumeRoot（恢复）'
}
$candidateMarkers = @(
    'app\VibeOCR.WinUI.exe',
    'app\metadata\product-layout.json',
    'runtime\backend\runtime-manifest.json',
    'runtime\env\runtime-env\python.exe'
)
$isResume = [bool]$ResumeRoot
if ($isResume) {
    # 恢复模式：严格校验这是本脚本创建的隔离根 —— 候选 markers、我们
    # 的 fixture manifest（生成器标识）、至少一份 paddle health 证据；
    # 不接受真实用户目录（真实产品目录不会有这些本脚本产物）。
    $smokeRoot = (Resolve-Path -LiteralPath $ResumeRoot).Path.TrimEnd('\')
    $candidate = Join-Path $smokeRoot 'candidate'
    $fixtures = Join-Path $smokeRoot 'fixtures'
    $exports = Join-Path $candidate 'state/output/paddle-smoke'
    $webViewData = Join-Path $smokeRoot 'webview2'
    foreach ($marker in $candidateMarkers) {
        if (-not (Test-Path -LiteralPath (Join-Path $candidate $marker) -PathType Leaf)) {
            throw "ResumeRoot 候选 marker 缺失: $marker"
        }
    }
    $manifestPath = Join-Path $fixtures 'manifest.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw 'ResumeRoot 缺少 fixtures\manifest.json（非本脚本创建的隔离根）'
    }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    if ($manifest.generator -ne 'scripts/paddle_smoke_fixtures.py') {
        throw "ResumeRoot manifest 生成器不匹配: $($manifest.generator)"
    }
    $knownHealth = Get-ChildItem -LiteralPath $smokeRoot -Filter 'paddle-*.json' -File `
        -ErrorAction SilentlyContinue
    if ($knownHealth.Count -eq 0) {
        throw 'ResumeRoot 内无任何 paddle-*.json 证据（无法证明为本脚本隔离根）'
    }
    # 恢复模式不重新生成 fixture（Python 入口只读）；所需文件存在性在
    # modeSpec 定义之后统一校验。
} else {
    $source = (Resolve-Path -LiteralPath $ProductRoot).Path.TrimEnd('\')
    $work = (Resolve-Path -LiteralPath $WorkRoot).Path.TrimEnd('\')
    if ($source.Equals($work, [StringComparison]::OrdinalIgnoreCase) -or
        $source.StartsWith($work + '\', [StringComparison]::OrdinalIgnoreCase) -or
        $work.StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'ProductRoot and WorkRoot must not nest'
    }
    foreach ($marker in $candidateMarkers) {
        if (-not (Test-Path -LiteralPath (Join-Path $source $marker) -PathType Leaf)) {
            throw "Candidate marker missing: $marker"
        }
    }
    if (Test-Path -LiteralPath (Join-Path $source 'state')) {
        throw 'Source candidate must not contain user or previous smoke state'
    }
    $smokeRoot = Join-Path $work "pm-$([guid]::NewGuid().ToString('N').Substring(0, 12))"
    $candidate = Join-Path $smokeRoot 'candidate'
    $fixtures = Join-Path $smokeRoot 'fixtures'
    $exports = Join-Path $candidate 'state/output/paddle-smoke'
    $webViewData = Join-Path $smokeRoot 'webview2'
    New-Item -ItemType Directory -Path $candidate | Out-Null
    Get-ChildItem -LiteralPath $source -Force |
        Copy-Item -Destination $candidate -Recurse -Force
}

# 模式 → fixture / 非默认选项 / 期望管线 / 结果 token / 公共 UI 导出按钮。
# 选项均为真实构造/预测参数默认值之外的有效取值（默认值见
# src/runtime/.../core/pipelines/*.py）。
$modeSpec = @{
    'paddle_text' = @{
        Fixture = 'text_zh_en.png'; Pipeline = 'OCR'
        Option = 'use_textline_orientation'; Value = 'true'; Kind = 'bool'
        Tokens = 'GOAL103|1120|2244'; Export = '导出 Markdown'
    }
    'paddle_region_vl' = @{
        Fixture = 'table_merged_zh_en.png'; Pipeline = 'PaddleOCR-VL-Region'
        Option = 'vl_task'; Value = 'table'; Kind = 'enum'
        Tokens = 'GOAL103|1120'; Export = '导出 Excel|导出 Markdown'
    }
    'paddle_vl_document' = @{
        Fixture = 'document_mixed.png'; Pipeline = 'PaddleOCR-VL-Document'
        Option = 'vl_device'; Value = 'cpu'; Kind = 'enum'
        Tokens = 'GOAL103|1120|2244'; Export = '导出 Markdown|导出 Excel'
    }
    'paddle_table' = @{
        Fixture = 'table_merged_zh_en.png'; Pipeline = 'TABLE_RECOGNITION'
        Option = 'use_table_orientation_classify'; Value = 'false'; Kind = 'bool'
        Tokens = 'GOAL103|1120'; Export = '导出 Excel|导出 Markdown'
    }
    'paddle_structure' = @{
        Fixture = 'document_mixed.png'; Pipeline = 'PP-StructureV3'
        Option = 'use_textline_orientation'; Value = 'true'; Kind = 'bool'
        Tokens = 'GOAL103|1120'; Export = '导出 Markdown|导出 Excel'
    }
}
foreach ($mode in $Modes) {
    if (-not $modeSpec.ContainsKey($mode)) { throw "Unknown smoke mode: $mode" }
}
if ($isResume) {
    foreach ($mode in $Modes) {
        $needed = @($modeSpec[$mode].Fixture)
        if ($mode -eq 'paddle_table' -and $IncludeWireless) {
            $needed += 'table_wireless.png'
        }
        foreach ($fixtureName in $needed) {
            if (-not (Test-Path -LiteralPath (Join-Path $fixtures $fixtureName) -PathType Leaf)) {
                throw "ResumeRoot fixture 缺失: $fixtureName"
            }
        }
    }
}
$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path

# fixture 生成统一走仓库锁定环境（uv run --frozen python），不接入任意
# 系统 Python，也不新增 runtime 依赖；恢复模式不重新生成，复用并按
# manifest 已验证的既有 fixtures。
if (-not $isResume) {
    Push-Location $repoRoot
    try {
        uv run --frozen python (Join-Path $repoRoot 'scripts\paddle_smoke_fixtures.py') --out $fixtures
        if ($LASTEXITCODE -ne 0) { throw 'Fixture generation failed' }
    } finally { Pop-Location }
    $manifest = Get-Content -LiteralPath (Join-Path $fixtures 'manifest.json') -Raw | ConvertFrom-Json
}

$previous = @{}
foreach ($name in @(
    'VIBEOCR_SELF_TEST_SMOKE', 'VIBEOCR_SELF_TEST_INSTANCE',
    'VIBEOCR_PADDLE_SMOKE_DEVICE', 'VIBEOCR_PADDLE_SMOKE_PRESET',
    'VIBEOCR_PADDLE_SMOKE_HEALTH', 'VIBEOCR_PADDLE_SMOKE_PHASE',
    'VIBEOCR_PADDLE_SMOKE_MODE', 'VIBEOCR_PADDLE_SMOKE_PIPELINE',
    'VIBEOCR_PADDLE_SMOKE_INPUT_KIND', 'VIBEOCR_PADDLE_SMOKE_SECOND_FIXTURE',
    'VIBEOCR_PADDLE_SMOKE_PDF_TEXT_LAYER', 'VIBEOCR_PADDLE_SMOKE_PDF_EDITING', 'VIBEOCR_PADDLE_SMOKE_PDF_WORKSPACE',
    'VIBEOCR_PADDLE_SMOKE_FIXTURE', 'VIBEOCR_PADDLE_SMOKE_OPTION_NAME',
    'VIBEOCR_PADDLE_SMOKE_OPTION_VALUE', 'VIBEOCR_PADDLE_SMOKE_OPTION_KIND',
    'VIBEOCR_PADDLE_SMOKE_TOKENS', 'VIBEOCR_PADDLE_SMOKE_EXPORT_BUTTONS',
    'VIBEOCR_PADDLE_SMOKE_EXPORT_DIR', 'VIBEOCR_PADDLE_SMOKE_TIMEOUT_MINUTES',
    'WEBVIEW2_USER_DATA_FOLDER'
)) { $previous[$name] = [Environment]::GetEnvironmentVariable($name) }

function Invoke-PaddlePhase([hashtable]$extra, [string]$phaseName, [int]$capMinutes) {
    $healthPath = Join-Path $smokeRoot "$phaseName.json"
    $env:VIBEOCR_SELF_TEST_SMOKE = 'paddle-modes-e2e'
    $env:VIBEOCR_SELF_TEST_INSTANCE = [guid]::NewGuid().ToString('N')
    $env:VIBEOCR_PADDLE_SMOKE_HEALTH = $healthPath
    $env:VIBEOCR_PADDLE_SMOKE_DEVICE = $Provider
    $env:VIBEOCR_PADDLE_SMOKE_PRESET = $ModelPreset
    $env:WEBVIEW2_USER_DATA_FOLDER = $webViewData
    foreach ($key in $extra.Keys) {
        Set-Item -Path ("Env:\" + $key) -Value $extra[$key]
    }
    $executable = Join-Path $candidate 'app\VibeOCR.WinUI.exe'
    $process = Start-Process -FilePath $executable `
        -ArgumentList "--profile production --install-root `"$candidate`"" `
        -WorkingDirectory (Split-Path -Parent $executable) `
        -WindowStyle Hidden -PassThru
    try {
        if (-not $process.WaitForExit($capMinutes * 60000)) {
            $process.Kill($true)
            if (-not $process.WaitForExit(5000)) {
                throw "$phaseName process tree did not exit after forced termination"
            }
            throw "$phaseName timed out after $capMinutes minutes（超时前证据见 $smokeRoot 与 health 文件）"
        }
    } finally {
        foreach ($key in $extra.Keys) { Remove-Item -Path ("Env:\" + $key) -ErrorAction SilentlyContinue }
    }
    if (-not (Test-Path -LiteralPath $healthPath -PathType Leaf)) {
        throw "$phaseName exited without health evidence (exit $($process.ExitCode))"
    }
    $health = Get-Content -LiteralPath $healthPath -Raw | ConvertFrom-Json
    # App 写完 passed health 后仍可能在退出时崩溃，不能仅凭 health 放行。
    if ($process.ExitCode -ne 0) {
        throw "$phaseName process exited with code $($process.ExitCode) despite health state '$($health.state)'（现场与 health 已保留: $smokeRoot）"
    }
    # 持久化 wrapper 观察到的完成证据（不改 App 原始 health）：仅 Wait 完成且
    # 退出码 0 才写 receipt；崩溃/超时/强杀均无 receipt，Resume 复用 fail closed。
    $receiptDir = Join-Path $smokeRoot 'receipts'
    New-Item -ItemType Directory -Path $receiptDir -Force | Out-Null
    $receipt = [pscustomobject]@{ phase = $phaseName; exit_code = $process.ExitCode }
    Set-Content -LiteralPath (Join-Path $receiptDir "$phaseName.json") `
        -Value (ConvertTo-Json $receipt) -Encoding utf8
    return $health
}

# 设备准备阶段缺退出证据须换新隔离根；-Attempt 仅能重验已具设备证据的模式/输入阶段。
function Test-PaddlePhaseReceipt([string]$phaseName) {
    $receiptPath = Join-Path (Join-Path $smokeRoot 'receipts') "$phaseName.json"
    if (-not (Test-Path -LiteralPath $receiptPath -PathType Leaf)) { return $false }
    $receipt = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json
    return ($receipt.phase -eq $phaseName -and $receipt.exit_code -eq 0)
}

function Assert-PaddleLayoutSnapshot($health, $mode, $spec, $phaseName) {
    if ($mode -in @('paddle_table', 'paddle_structure')) {
        $snapshots = @($health.evidence.job.events | Where-Object { $_.stage -eq 'paddle_onnx_snapshot' })
        $snapshot = $snapshots[0].detail
        $layout = $snapshot.models.'PP-DocLayoutV4_onnx'
        if ($snapshots.Count -ne 1 -or $snapshot.pipeline_id -ne $spec.Pipeline -or
            $snapshot.source -notin @('modelscope', 'huggingface') -or
            -not $layout.revision -or $snapshot.models.'PP-DocLayout_plus-L' -or
            [bool]$snapshot.models.'PP-DocBlockLayout' -ne ($mode -eq 'paddle_structure')) {
            throw "$phaseName 没有与任务匹配的 V4 布局模型快照"
        }
    }
}

$results = @()
$exitCode = 0
function Set-PaddleOutcome([string]$state) {
    # 退出码优先级：failed(1) 永远不被后续 blocked(3) 覆盖。
    if ($state -eq 'failed') { $script:exitCode = 1 }
    elseif ($state -eq 'blocked' -and $script:exitCode -eq 0) { $script:exitCode = 3 }
}
try {
    $deviceHealthPath = Join-Path $smokeRoot 'paddle-device.json'
    $deviceReused = $false
    if (Test-Path -LiteralPath $deviceHealthPath -PathType Leaf) {
        # 已有设备证据不覆盖：passed 直接复用；非 passed 拒绝恢复
        # （重跑需要覆盖 health，与固定输出不可覆盖规则冲突）。
        $kept = Get-Content -LiteralPath $deviceHealthPath -Raw | ConvertFrom-Json
        if ($kept.state -ne 'passed' -or -not (Test-PaddlePhaseReceipt 'paddle-device')) {
            throw "paddle-device 既有证据非 passed（$($kept.state)）或缺 exit0 receipt，不可覆盖拒绝复用（现场保留；设备准备阶段须新隔离根重验，-Attempt 不适用）"
        }
        if ($kept.evidence.device -ne $Provider) {
            throw "Retained device $($kept.evidence.device) differs from requested $Provider. Use a fresh isolated candidate."
        }
        $deviceReused = $true
        Write-Host "Device evidence reused (kept): $deviceHealthPath"
    }
    if (-not $deviceReused) {
        $devicePhase = Invoke-PaddlePhase @{
            'VIBEOCR_PADDLE_SMOKE_PHASE' = 'device'
        } 'paddle-device' ([Math]::Max($DeviceTimeoutMinutes + 15, 30))
        if ($devicePhase.state -ne 'passed') {
            throw "Paddle $Provider device preparation failed: $($devicePhase.error)"
        }
        Write-Host "Device preparation OK: device=$($devicePhase.evidence.device) Supervisor=$($devicePhase.evidence.InstanceId)"
    }

    foreach ($mode in $Modes) {
        $spec = $modeSpec[$mode]
        $runs = @(@{ Fixture = $spec.Fixture; Suffix = '' })
        if ($mode -eq 'paddle_table' -and $IncludeWireless) {
            $runs += @{ Fixture = 'table_wireless.png'; Suffix = '-wireless' }
        }
        foreach ($run in $runs) {
            $phaseName = "paddle-$mode$($run.Suffix)$attemptSuffix"
            $healthPath = Join-Path $smokeRoot "$phaseName.json"
            if (Test-Path -LiteralPath $healthPath -PathType Leaf) {
                # 已有证据不覆盖：passed 保留跳过；failed/blocked 保留并计入退出码。
                # 复用必须持有 wrapper exit0 receipt，崩溃残留/历史根 fail closed。
                if (-not (Test-PaddlePhaseReceipt $phaseName)) {
                    throw "$phaseName 既有 health 缺 exit0 receipt，fail closed 拒绝复用（现场保留；显式 -Attempt 或新隔离根重验）"
                }
                $kept = Get-Content -LiteralPath $healthPath -Raw | ConvertFrom-Json
                $results += [pscustomobject]@{
                    phase = $phaseName; mode = $mode; fixture = $run.Fixture
                    state = "kept:$($kept.state)"; stage = $kept.stage
                    error = $kept.error
                }
                Write-Host "KEPT    $phaseName state=$($kept.state)（证据已保留，不重跑不覆盖）"
                if ($kept.state -eq 'passed') { Assert-PaddleLayoutSnapshot $kept $mode $spec $phaseName }
                Set-PaddleOutcome $kept.state
                continue
            }
            $health = Invoke-PaddlePhase @{
                'VIBEOCR_PADDLE_SMOKE_PHASE' = 'recognize'
                'VIBEOCR_PADDLE_SMOKE_MODE' = $mode
                'VIBEOCR_PADDLE_SMOKE_PIPELINE' = $spec.Pipeline
                'VIBEOCR_PADDLE_SMOKE_FIXTURE' = (Join-Path $fixtures $run.Fixture)
                'VIBEOCR_PADDLE_SMOKE_OPTION_NAME' = $spec.Option
                'VIBEOCR_PADDLE_SMOKE_OPTION_VALUE' = $spec.Value
                'VIBEOCR_PADDLE_SMOKE_OPTION_KIND' = $spec.Kind
                'VIBEOCR_PADDLE_SMOKE_TOKENS' = $spec.Tokens
                'VIBEOCR_PADDLE_SMOKE_EXPORT_BUTTONS' = $spec.Export
                'VIBEOCR_PADDLE_SMOKE_EXPORT_DIR' = (Join-Path $exports $phaseName)
                'VIBEOCR_PADDLE_SMOKE_TIMEOUT_MINUTES' = "$ModeTimeoutMinutes"
            } $phaseName ($ModeTimeoutMinutes + 10)
            $results += [pscustomobject]@{
                phase = $phaseName; mode = $mode; fixture = $run.Fixture
                state = $health.state; stage = $health.stage
                error = $health.error
            }
            if ($health.state -eq 'passed') {
                Assert-PaddleLayoutSnapshot $health $mode $spec $phaseName
                Write-Host "PASSED $phaseName (task=$($health.evidence.job.task_id))"
            } elseif ($health.state -eq 'blocked') {
                Write-Host "BLOCKED $phaseName stage=$($health.stage)（提交被服务或输入目录拒绝，证据见 $smokeRoot）"
                Set-PaddleOutcome 'blocked'
            } else {
                Write-Host "FAILED  $phaseName stage=$($health.stage) $($health.error)"
                Set-PaddleOutcome 'failed'
            }
        }
    }
    foreach ($inputKind in $InputKinds) {
        $inputModes = if ($inputKind -eq 'pdf') {
            @($Modes | Where-Object { $_ -in @('paddle_table', 'paddle_structure', 'paddle_vl_document') })
        } elseif ($inputKind -in @('pdf_text_layer', 'pdf_operations', 'pdf_editing', 'pdf_workspace')) {
            @('paddle_text')
        } elseif ($Modes -contains 'paddle_vl_document') {
            @($Modes | Where-Object { $_ -in @('paddle_table', 'paddle_vl_document') })
        } else {
            @('paddle_table')
        }
        if ($inputKind -eq 'pdf' -and $inputModes.Count -eq 0) { $inputModes = @('paddle_structure') }
        foreach ($inputMode in $inputModes) {
            $spec = $modeSpec[$inputMode]
            $fixtureName = if ($inputKind -eq 'pdf_workspace') { 'workspace-a/same.pdf' } elseif ($inputKind -eq 'pdf_operations') { 'document_orientation.pdf' } elseif ($inputKind -in @('pdf_text_layer', 'pdf_editing', 'pdf_workspace')) { 'document_scan.pdf' } elseif ($inputKind -eq 'pdf') { if ($inputMode -eq 'paddle_table') { 'document_table_pages.pdf' } else { 'document_structure_pages.pdf' } } else { $spec.Fixture }
            $inputSuffix = if ($inputKind -eq 'pdf' -or $inputMode -eq 'paddle_vl_document') { "-$inputMode" } else { '' }
            $phaseName = "paddle-input-$inputKind$inputSuffix$attemptSuffix"
            $healthPath = Join-Path $smokeRoot "$phaseName.json"
            if (Test-Path -LiteralPath $healthPath -PathType Leaf) {
                if (-not (Test-PaddlePhaseReceipt $phaseName)) {
                    throw "$phaseName 既有 health 缺 exit0 receipt，fail closed 拒绝复用（现场保留；显式 -Attempt 或新隔离根重验）"
                }
                $health = Get-Content -LiteralPath $healthPath -Raw | ConvertFrom-Json
                Write-Host "KEPT $phaseName state=$($health.state)"
            } else {
                foreach ($needed in @($fixtureName, 'table_wireless.png')) {
                    if (-not (Test-Path -LiteralPath (Join-Path $fixtures $needed) -PathType Leaf)) {
                        throw "Input fixture missing: $needed"
                    }
                }
                $inputExports = Join-Path $exports "input-$inputKind$inputSuffix$attemptSuffix"
                $health = Invoke-PaddlePhase @{
                    'VIBEOCR_PADDLE_SMOKE_PHASE' = 'inputs'
                    'VIBEOCR_PADDLE_SMOKE_INPUT_KIND' = $(if ($inputKind -in @('pdf_text_layer', 'pdf_editing', 'pdf_workspace')) { 'pdf' } else { $inputKind })
                    'VIBEOCR_PADDLE_SMOKE_PDF_WORKSPACE' = $(if ($inputKind -eq 'pdf_workspace') { '1' } else { '0' })
                    'VIBEOCR_PADDLE_SMOKE_PDF_EDITING' = $(if ($inputKind -eq 'pdf_editing') { '1' } else { '0' })
                    'VIBEOCR_PADDLE_SMOKE_PDF_TEXT_LAYER' = $(if ($inputKind -in @('pdf_text_layer', 'pdf_editing', 'pdf_workspace')) { '1' } else { '0' })
                    'VIBEOCR_PADDLE_SMOKE_MODE' = $inputMode
                    'VIBEOCR_PADDLE_SMOKE_PIPELINE' = $spec.Pipeline
                    'VIBEOCR_PADDLE_SMOKE_FIXTURE' = (Join-Path $fixtures $fixtureName)
                    'VIBEOCR_PADDLE_SMOKE_SECOND_FIXTURE' = (Join-Path $fixtures 'table_wireless.png')
                    'VIBEOCR_PADDLE_SMOKE_OPTION_NAME' = $(if ($inputKind -eq 'pdf_workspace') { 'use_doc_orientation_classify' } else { $spec.Option })
                    'VIBEOCR_PADDLE_SMOKE_OPTION_VALUE' = $(if ($inputKind -eq 'pdf_workspace') { 'true' } else { $spec.Value })
                    'VIBEOCR_PADDLE_SMOKE_OPTION_KIND' = $spec.Kind
                    'VIBEOCR_PADDLE_SMOKE_TOKENS' = $spec.Tokens
                    'VIBEOCR_PADDLE_SMOKE_EXPORT_BUTTONS' = $spec.Export
                    'VIBEOCR_PADDLE_SMOKE_EXPORT_DIR' = $inputExports
                    'VIBEOCR_PADDLE_SMOKE_TIMEOUT_MINUTES' = "$ModeTimeoutMinutes"
                } $phaseName ($ModeTimeoutMinutes + 10)
            }
            $results += [pscustomobject]@{
                phase = $phaseName; mode = $inputMode; fixture = $fixtureName
                state = $health.state; stage = $health.stage; error = $health.error
            }
            # UI phase（health JSON）只证明应用内流程；导出 PDF 的最终校验
            # （完整长句/尾标记/旧文不重复/未改块/取消草稿/扫描像素/空白页）
            # 由仓库 helper 用锁定 pymupdf 执行，失败置总退出码非 0；报告写入
            # 隔离根新文件，不覆盖任何原始 health 证据（Resume 已 passed 同样校验）。
            if ($inputKind -in @('pdf_editing', 'pdf_workspace') -and $health.state -eq 'passed') {
                Push-Location $repoRoot
                try {
                    $verificationArgs = @('--root', $smokeRoot, '--health', $healthPath)
                    if ($Attempt) {
                        $verificationArgs += @('--output', (Join-Path $smokeRoot "$phaseName-export-verification.json"))
                    }
                    if ($inputKind -eq 'pdf_workspace') { $verificationArgs += '--workspace' }
                    uv run --frozen python (Join-Path $repoRoot 'scripts\verify_pdf_editing_export.py') @verificationArgs
                    if ($LASTEXITCODE -ne 0) { throw "pdf_editing export verification failed (exit $LASTEXITCODE)" }
                } finally { Pop-Location }
                Write-Host "VERIFIED paddle-input-$inputKind export (pymupdf final verification)"
            }
            if ($inputKind -eq 'pdf' -and $inputMode -ne 'paddle_vl_document' -and $health.state -eq 'passed') {
                Push-Location $repoRoot
                try {
                    uv run --frozen python (Join-Path $repoRoot 'scripts/verify_paddle_pdf_structure.py') --root $smokeRoot --health $healthPath
                    if ($LASTEXITCODE -ne 0) { throw "Structured PDF verification failed (exit $LASTEXITCODE)" }
                } finally { Pop-Location }
            }
            Write-Host "$($health.state) $phaseName stage=$($health.stage) $($health.error)"
            Set-PaddleOutcome $health.state
        }
    }
} finally {
    foreach ($entry in $previous.GetEnumerator()) {
        if ($null -ne $entry.Value) {
            Set-Item -Path ("Env:\" + $entry.Key) -Value $entry.Value
        } else {
            Remove-Item -Path ("Env:\" + $entry.Key) -ErrorAction SilentlyContinue
        }
    }
}

Write-Host ''
Write-Host '==== Paddle 模式冒烟汇总 ===='
$results | Format-Table phase, mode, state, stage -AutoSize | Out-String | Write-Host
Write-Host "隔离证据保留在: $smokeRoot （候选副本、fixtures、health JSON、UI 导出文件）"
Write-Host "已请求设备: $Provider；模型档位: $ModelPreset。实际 session/EP 节点沿对应原生 profile 证据核对。"
if ($exitCode -eq 0 -and $results.Count -gt 0) { Write-Host 'All requested modes PASSED.' }
exit $exitCode
