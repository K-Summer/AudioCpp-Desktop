. (Join-Path $PSScriptRoot 'common.ps1')

Add-Type -AssemblyName System.IO.Compression.FileSystem

$state = Read-PipelineState
$buildId = $state.buildId
$runDir = Get-PipelineRunDir $buildId
$stagingDir = Join-Path $runDir 'payload'
$zipPath = Join-Path $runDir $state.artifactName
$recordPath = Join-Path $runDir "build-record-$buildId.json"
$summaryPath = Join-Path $runDir "build-summary-$buildId.md"
$checksumPath = Join-Path $runDir "SHA256SUMS-$buildId.txt"
$progress = 10

try {
    Update-PipelineStage -Stage package -Status running -Progress $progress -Detail '压缩构建产物'
    if (-not (Test-Path -LiteralPath $stagingDir)) { throw "Staging directory not found: $stagingDir" }
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stagingDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

    $progress = 45
    Update-PipelineStage -Stage package -Status running -Progress $progress -Detail '计算校验和并生成构建记录'
    $zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $zipSize = (Get-Item -LiteralPath $zipPath).Length
    $checksumLine = "$zipHash  $($state.artifactName)"
    Set-Content -LiteralPath $checksumPath -Value $checksumLine -Encoding UTF8

    $progress = 75
    Update-PipelineStage -Stage package -Status running -Progress $progress -Detail '写入 build-record / build-summary 记录'

    $state = Read-PipelineState
    $state.artifacts = @(
        [ordered]@{ name = $state.artifactName; sizeBytes = $zipSize; sha256 = $zipHash; role = 'artifact' }
        [ordered]@{ name = (Split-Path $recordPath -Leaf); sizeBytes = $null; sha256 = $null; role = 'record' }
        [ordered]@{ name = (Split-Path $summaryPath -Leaf); sizeBytes = $null; sha256 = $null; role = 'record' }
        [ordered]@{ name = (Split-Path $checksumPath -Leaf); sizeBytes = $null; sha256 = $null; role = 'record' }
    )
    Save-PipelineState $state

    $progress = 100
    Update-PipelineStage -Stage package -Status success -Progress $progress -Detail "产物: $($state.artifactName) ($('{0:N0}' -f $zipSize) B)"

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
        artifact           = [ordered]@{
            name      = $state.artifactName
            sizeBytes = $zipSize
            sha256    = $zipHash
        }
        stages             = @($state.stages)
        overallStatus      = $state.overallStatus
        generationRule     = '构建时间(UTC yyyyMMdd-HHmmss) + 任务哈希(sha256(run_id-run_attempt-commit)[0:12])'
    }
    $record | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $recordPath -Encoding UTF8

    $summary = Get-PipelineSummaryMarkdown $state
    Set-Content -LiteralPath $summaryPath -Value $summary -Encoding UTF8
}
catch {
    Update-PipelineStage -Stage package -Status failure -Progress $progress -Detail $_.Exception.Message
    throw
}
