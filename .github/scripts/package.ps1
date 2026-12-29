. (Join-Path $PSScriptRoot 'common.ps1')

Add-Type -AssemblyName System.IO.Compression.FileSystem

$state = Read-PipelineState
$buildId = $state.buildId
$runDir = Get-PipelineRunDir $buildId
$scStagingDir = Join-Path $runDir 'payload-self-contained'
$fdStagingDir = Join-Path $runDir 'payload-framework-dependent'
$scZipPath = Join-Path $runDir $state.artifactSelfContained
$fdZipPath = Join-Path $runDir $state.artifactFrameworkDependent
$recordPath = Join-Path $runDir "build-record-$buildId.json"
$summaryPath = Join-Path $runDir "build-summary-$buildId.md"
$checksumPath = Join-Path $runDir "SHA256SUMS-$buildId.txt"
$progress = 10

function New-ArtifactZip {
    param([string]$SourceDir, [string]$ZipPath, [string]$Label)
    if (-not (Test-Path -LiteralPath $SourceDir)) { throw "$Label staging directory not found: $SourceDir" }
    if (Test-Path -LiteralPath $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force }
    [System.IO.Compression.ZipFile]::CreateFromDirectory($SourceDir, $ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    [pscustomobject]@{
        Name      = Split-Path $ZipPath -Leaf
        Path      = $ZipPath
        SizeBytes = (Get-Item -LiteralPath $ZipPath).Length
        Sha256    = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}

try {
    Update-PipelineStage -Stage package -Status running -Progress $progress -Detail '压缩自包含构建产物'
    $scZip = New-ArtifactZip -SourceDir $scStagingDir -ZipPath $scZipPath -Label 'Self-contained'

    $progress = 35
    Update-PipelineStage -Stage package -Status running -Progress $progress -Detail '压缩依赖 .NET 运行时构建产物'
    $fdZip = New-ArtifactZip -SourceDir $fdStagingDir -ZipPath $fdZipPath -Label 'Framework-dependent'

    $progress = 60
    Update-PipelineStage -Stage package -Status running -Progress $progress -Detail '计算校验和并生成构建记录'
    $checksumLines = @(
        "$($scZip.Sha256)  $($scZip.Name)"
        "$($fdZip.Sha256)  $($fdZip.Name)"
    )
    Set-Content -LiteralPath $checksumPath -Value $checksumLines -Encoding UTF8

    $progress = 80
    Update-PipelineStage -Stage package -Status running -Progress $progress -Detail '写入 build-record / build-summary 记录'

    $state = Read-PipelineState
    $state.artifacts = @(
        [ordered]@{ name = $scZip.Name; sizeBytes = $scZip.SizeBytes; sha256 = $scZip.Sha256; role = 'artifact'; kind = 'self-contained'; requiresDotNet = $false }
        [ordered]@{ name = $fdZip.Name; sizeBytes = $fdZip.SizeBytes; sha256 = $fdZip.Sha256; role = 'artifact'; kind = 'framework-dependent'; requiresDotNet = $true }
        [ordered]@{ name = (Split-Path $recordPath -Leaf); sizeBytes = $null; sha256 = $null; role = 'record' }
        [ordered]@{ name = (Split-Path $summaryPath -Leaf); sizeBytes = $null; sha256 = $null; role = 'record' }
        [ordered]@{ name = (Split-Path $checksumPath -Leaf); sizeBytes = $null; sha256 = $null; role = 'record' }
    )
    Save-PipelineState $state

    $progress = 100
    Update-PipelineStage -Stage package -Status success -Progress $progress -Detail "产物: 自包含 $($scZip.Name) ($('{0:N0}' -f $scZip.SizeBytes) B)；依赖 .NET $($fdZip.Name) ($('{0:N0}' -f $fdZip.SizeBytes) B)"

    $state = Read-PipelineState
    $record = [ordered]@{
        schemaVersion      = 1
        buildId            = $state.buildId
        buildVersion       = $state.buildVersion
        buildTimeUtc       = $state.buildTimeUtc
        jobHash            = $state.jobHash
        commit             = $state.commit
        branch             = $state.branch
        actor              = $state.actor
        runId              = $state.runId
        runAttempt         = $state.runAttempt
        runUrl             = $state.runUrl
        releaseEnvironment = $state.releaseEnvironment
        releaseTag         = $state.releaseTag
        artifacts          = @(
            [ordered]@{
                name             = $scZip.Name
                kind             = 'self-contained'
                requiresDotNet   = $false
                runtimeRequirement = '无（包内含 .NET 8 运行时与 WPF 组件）'
                format           = 'single-file win-x64'
                sizeBytes        = $scZip.SizeBytes
                sha256           = $scZip.Sha256
                purpose          = '无需安装 .NET 运行时的独立可执行产物，适合普通用户或未安装 .NET 8 桌面运行时的环境'
            }
            [ordered]@{
                name             = $fdZip.Name
                kind             = 'framework-dependent'
                requiresDotNet   = $true
                runtimeRequirement = '.NET 8 Desktop Runtime (Windows Desktop Runtime 8.x)'
                format           = 'framework-dependent win-x64'
                sizeBytes        = $fdZip.SizeBytes
                sha256           = $fdZip.Sha256
                purpose          = '依赖本机 .NET 8 桌面运行时的轻量产物，体积较小，适合已安装 .NET 8 运行时的开发机/服务器'
            }
        )
        stages             = @($state.stages)
        overallStatus      = $state.overallStatus
        generationRule     = '构建产物: AudioCpp-Desktop-v<版本号>(-self-contained|-framework-dependent)-win-x64.zip；记录: 构建时间(UTC yyyyMMdd-HHmmss) + 任务哈希(sha256(run_id-run_attempt-commit)[0:12])'
    }
    $record | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $recordPath -Encoding UTF8

    $summary = Get-PipelineSummaryMarkdown $state
    Set-Content -LiteralPath $summaryPath -Value $summary -Encoding UTF8
}
catch {
    Update-PipelineStage -Stage package -Status failure -Progress $progress -Detail $_.Exception.Message
    throw
}
