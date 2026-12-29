Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

$script:RepoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$script:DistRoot = Join-Path $script:RepoRoot 'publish-dist'
$script:PipelineDir = Join-Path $script:DistRoot '_pipeline'
$script:StateFile = Join-Path $script:PipelineDir 'state.json'

function Initialize-PipelineDirs {
    New-Item -ItemType Directory -Force -Path $script:PipelineDir | Out-Null
}

function Read-PipelineState {
    if (-not (Test-Path -LiteralPath $script:StateFile)) {
        throw "Pipeline state file not found: $($script:StateFile)"
    }
    return Get-Content -LiteralPath $script:StateFile -Raw -Encoding UTF8 | ConvertFrom-Json
}

function Save-PipelineState {
    param([Parameter(Mandatory)] $State)
    Initialize-PipelineDirs
    $State | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $script:StateFile -Encoding UTF8
}

function Get-PipelineSummaryPath {
    $state = Read-PipelineState
    return (Join-Path (Get-PipelineRunDir $state.buildId) "build-summary-$($state.buildId).md")
}

function Get-PipelineRunDir {
    param([string]$BuildId)
    return (Join-Path $script:DistRoot "runs\$BuildId")
}

function Get-StageStatusText {
    param([string]$Status)
    switch ($Status) {
        'success' { return '✅ 成功' }
        'failure' { return '❌ 失败' }
        'running' { return '⏳ 运行中' }
        'skipped' { return '⏭️ 已跳过' }
        default { return '⏸️ 等待中' }
    }
}

function Get-StageStatusIcon {
    param([string]$Status)
    switch ($Status) {
        'success' { return '✅' }
        'failure' { return '❌' }
        'running' { return '⏳' }
        'skipped' { return '⏭️' }
        default { return '⏸️' }
    }
}

function Update-PipelineStage {
    param(
        [Parameter(Mandatory)][string]$Stage,
        [Parameter(Mandatory)][ValidateSet('pending', 'running', 'success', 'failure', 'skipped')][string]$Status,
        [Parameter(Mandatory)][int]$Progress,
        [string]$Detail = ''
    )
    $state = Read-PipelineState
    $stageObj = @($state.stages | Where-Object { $_.id -eq $Stage } | Select-Object -First 1)
    if ($stageObj.Count -eq 0) { throw "Unknown pipeline stage: $Stage" }
    $stageObj = $stageObj[0]

    $now = (Get-Date).ToUniversalTime()
    if ($Status -eq 'running' -and -not $stageObj.startedAt) {
        $stageObj.startedAt = $now.ToString('o')
    }
    if ($Status -in @('success', 'failure', 'skipped')) {
        $stageObj.finishedAt = $now.ToString('o')
        if ($stageObj.startedAt) {
            $started = [DateTime]::Parse([string]$stageObj.startedAt, $null, [System.Globalization.DateTimeStyles]::RoundtripKind)
            $stageObj.durationSeconds = [Math]::Round(($now - $started).TotalSeconds, 1)
        }
    }
    $stageObj.status = $Status
    $stageObj.progress = [Math]::Max(0, [Math]::Min(100, $Progress))
    $stageObj.detail = $Detail

    $allDone = @($state.stages | Where-Object { $_.status -notin @('success', 'skipped') }).Count -eq 0
    $hasFailure = @($state.stages | Where-Object { $_.status -eq 'failure' }).Count -gt 0
    $state.overallStatus = if ($hasFailure) { 'failure' } elseif ($allDone) { 'success' } else { 'running' }
    Save-PipelineState $state

    $icon = Get-StageStatusIcon $Status
    Write-Host "[stage:$Stage] $icon $Progress% $Detail"
    if ($env:GITHUB_STEP_SUMMARY) {
        $suffix = if ($Detail) { " — $Detail" } else { '' }
        $line = "- $icon **$($stageObj.name)** — $Progress% — $(Get-StageStatusText $Status)$suffix"
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $line -Encoding UTF8
    }
}

function Get-PipelineSummaryMarkdown {
    param([Parameter(Mandatory)] $State)
    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.AppendLine("# Experimental CI/CD 状态报告")
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('| 项目 | 值 |')
    [void]$sb.AppendLine('| --- | --- |')
    [void]$sb.AppendLine("| 构建 ID | ``$($State.buildId)`` |")
    if ($State.PSObject.Properties['buildVersion'] -and $State.buildVersion) {
        [void]$sb.AppendLine("| 版本号 | ``$($State.buildVersion)`` |")
    }
    $timeText = if ($State.PSObject.Properties['buildTimeDisplay'] -and $State.buildTimeDisplay) { [string]$State.buildTimeDisplay } else { [string]$State.buildTimeUtc }
    [void]$sb.AppendLine("| 构建时间 (UTC) | ``$timeText`` |")
    [void]$sb.AppendLine("| 任务哈希 | ``$($State.jobHash)`` |")
    [void]$sb.AppendLine("| 提交 | ``$($State.commit)`` |")
    [void]$sb.AppendLine("| 分支 | ``$($State.branch)`` |")
    [void]$sb.AppendLine("| 触发者 | ``$($State.actor)`` |")
    [void]$sb.AppendLine("| 部署环境 | ``$($State.releaseEnvironment)`` |")
    [void]$sb.AppendLine("| 总状态 | $(Get-StageStatusText ([string]$State.overallStatus)) |")
    [void]$sb.AppendLine("| 运行记录 | [Actions Run]($($State.runUrl)) |")
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('## 阶段状态')
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('| 阶段 | 当前进度 | 状态 | 耗时 | 说明 |')
    [void]$sb.AppendLine('| --- | --- | --- | --- | --- |')
    foreach ($stage in @($State.stages)) {
        $duration = if ($null -ne $stage.durationSeconds) { "$($stage.durationSeconds) s" } else { '-' }
        $detail = ([string]$stage.detail) -replace '\|', '\|'
        [void]$sb.AppendLine("| $($stage.name) | $($stage.progress)% | $(Get-StageStatusText ([string]$stage.status)) | $duration | $detail |")
    }
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('## 构建产物与记录')
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('| 文件 | 大小 | SHA-256 |')
    [void]$sb.AppendLine('| --- | --- | --- |')
    $artifacts = @($State.artifacts)
    if ($artifacts.Count -eq 0) {
        [void]$sb.AppendLine('| - | - | - |')
    } else {
        foreach ($artifact in $artifacts) {
            $sizeText = if ($null -ne $artifact.sizeBytes) { "{0:N0} B" -f [long]$artifact.sizeBytes } else { '-' }
            $hashText = if ($artifact.sha256) { "``$($artifact.sha256)``" } else { '-' }
            [void]$sb.AppendLine("| $($artifact.name) | $sizeText | $hashText |")
        }
    }
    [void]$sb.AppendLine()
    $scName = if ($State.PSObject.Properties['artifactSelfContained'] -and $State.artifactSelfContained) { [string]$State.artifactSelfContained } else { '（未生成）' }
    $fdName = if ($State.PSObject.Properties['artifactFrameworkDependent'] -and $State.artifactFrameworkDependent) { [string]$State.artifactFrameworkDependent } else { '（未生成）' }
    [void]$sb.AppendLine('## 产物用途、适用场景与选择依据')
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('| 产物类型 | 文件名 | 运行环境要求 | 用途与适用场景 |')
    [void]$sb.AppendLine('| --- | --- | --- | --- |')
    [void]$sb.AppendLine("| 自包含版 (self-contained) | ``$scName`` | 无需安装 .NET 运行时 | 压缩包内含 .NET 8 运行时与 WPF 组件，单文件 EXE 解压即用；适合普通用户、未安装 .NET 8 桌面运行时的电脑、离线环境或希望拷贝即用的分发场景，体积较大 |")
    [void]$sb.AppendLine("| 依赖 .NET 运行时版 (framework-dependent) | ``$fdName`` | 需预装 .NET 8 Desktop Runtime（Windows Desktop Runtime 8.x） | 仅包含应用本体、依赖清单与运行配置，需要目标电脑已安装 .NET 8 桌面运行时；适合开发机、已统一安装运行时的服务器/办公环境或希望减小下载体积的分发场景 |")
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('### 如何选择')
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('- 目标电脑未安装 .NET 8 桌面运行时，或希望解压后直接运行：选择 **自包含版**。')
    [void]$sb.AppendLine('- 目标电脑已安装 .NET 8 桌面运行时，或希望减小下载体积：选择 **依赖 .NET 运行时版**。')
    [void]$sb.AppendLine('- 两个压缩包的应用功能完全一致，只是运行时依赖与打包方式不同；解压后均运行 `AudioCpp-Desktop.exe`。若选择依赖 .NET 运行时版而目标机缺少运行时，程序会提示需要安装 .NET 8 Desktop Runtime。')
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('## 构建输出信息说明')
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('| 字段 | 含义 |')
    [void]$sb.AppendLine('| --- | --- |')
    [void]$sb.AppendLine('| 构建 ID | 由 `UTC 构建时间(yyyyMMdd-HHmmss)` + `任务哈希(12 位)` 组成，用于唯一标识一次流水线运行及定位日志、记录与部署 |')
    [void]$sb.AppendLine('| 版本号 | 由 `yyyy.MMdd`（UTC+8 日期）加 `构建提交的 7 位短哈希` 组成，写入程序集信息并显示在应用标题栏/版本徽标 |')
    [void]$sb.AppendLine('| 任务哈希 | `sha256(run_id-run_attempt-完整提交SHA)` 的前 12 位；同一秒内重跑或不同工作流运行也能得到唯一值 |')
    [void]$sb.AppendLine('| 构建时间 (UTC) | 流水线开始构建时的协调世界时时间戳，用于排查与审计 |')
    [void]$sb.AppendLine('| 提交 / 分支 / 触发者 | 触发本次构建的 Git 提交 SHA、分支名（固定为 experimental）与 GitHub 用户 |')
    [void]$sb.AppendLine('| 阶段状态 | 构建（restore、compile、两种 publish）→ 打包与记录（压缩、校验、记录）→ 部署（Deployment、Release 资产上传）；进度百分比表示当前阶段完成度 |')
    [void]$sb.AppendLine('| 状态 / 耗时 | ✅ 成功、⏳ 运行中、❌ 失败、⏭️ 跳过、⏸️ 等待中；耗时为该阶段实际执行秒数 |')
    [void]$sb.AppendLine('| SHA-256 | 产物压缩包的完整性校验值，可用 `SHA256SUMS-<构建ID>.txt` 对照校验下载文件 |')
    [void]$sb.AppendLine('| Release Tag / 部署 ID | `exp-<构建ID>` 对应 GitHub 预发布 Release；部署 ID 对应 GitHub Deployments 记录 |')
    [void]$sb.AppendLine('| build-record / build-summary | `build-record-<构建ID>.json` 为机器可读的构建元数据与产物清单；`build-summary-<构建ID>.md` 为本次报告 |')
    [void]$sb.AppendLine('| deployment-record / deployment-summary | `deployment-record-<构建ID>.json` 与 `deployment-summary-<构建ID>.md` 记录部署环境、Release 地址、部署状态与最终报告 |')
    [void]$sb.AppendLine('| SHA256SUMS 文件 | `SHA256SUMS-<构建ID>.txt` 列出两个产物压缩包的 SHA-256 与文件名 |')
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('## 部署信息')
    [void]$sb.AppendLine()
    [void]$sb.AppendLine("- 环境：``$($State.releaseEnvironment)``")
    $depIdText = if ($State.deployment.id) { "``$($State.deployment.id)``" } else { '-' }
    [void]$sb.AppendLine("- 部署 ID：$depIdText")
    [void]$sb.AppendLine("- 部署状态：$(Get-StageStatusText ([string]$State.deployment.status))")
    [void]$sb.AppendLine("- Release Tag：``$($State.releaseTag)``")
    if ($State.deployment.environmentUrl) {
        [void]$sb.AppendLine("- Release 地址：[$($State.releaseTag)]($($State.deployment.environmentUrl))")
    }
    return $sb.ToString()
}

function New-GitHubHeaders {
    param([Parameter(Mandatory)][string]$Token)
    return @{
        Authorization          = "Bearer $Token"
        Accept                 = 'application/vnd.github+json'
        'X-GitHub-Api-Version' = '2022-11-28'
        'User-Agent'           = 'AudioCpp-Experimental-CI'
    }
}

function Invoke-GitHubJson {
    param(
        [Parameter(Mandatory)][string]$Method,
        [Parameter(Mandatory)][string]$Uri,
        [Parameter(Mandatory)][hashtable]$Headers,
        $Body = $null
    )
    $params = @{ Method = $Method; Uri = $Uri; Headers = $Headers }
    if ($null -ne $Body) {
        $json = if ($Body -is [string]) { $Body } else { $Body | ConvertTo-Json -Depth 12 -Compress }
        $params.Body = [System.Text.Encoding]::UTF8.GetBytes($json)
        $params.ContentType = 'application/json; charset=utf-8'
    }
    return Invoke-RestMethod @params
}

function Add-StepSummary {
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Markdown)
    if ($env:GITHUB_STEP_SUMMARY) {
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $Markdown -Encoding UTF8
    }
}
