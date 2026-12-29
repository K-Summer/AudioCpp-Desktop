. (Join-Path $PSScriptRoot 'common.ps1')

$token = if ($env:GH_TOKEN) { $env:GH_TOKEN } else { $env:GITHUB_TOKEN }
if (-not $token) { throw 'GH_TOKEN / GITHUB_TOKEN is not available.' }
$repository = if ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { throw 'GITHUB_REPOSITORY is not set.' }
$apiBase = if ($env:GITHUB_API_URL) { $env:GITHUB_API_URL } else { 'https://api.github.com' }
$uploadBase = 'https://uploads.github.com'

$state = Read-PipelineState
$buildId = $state.buildId
$releaseEnv = $state.releaseEnvironment
$releaseTag = $state.releaseTag
$runDir = Get-PipelineRunDir $buildId
$headers = New-GitHubHeaders -Token $token
$logUrl = $state.runUrl
$progress = 5
$deploymentId = $null
$releaseId = $null
$releaseUrl = $null

function Set-DeploymentStatus {
    param([string]$DeployState, [string]$Description, [string]$EnvironmentUrl = '')
    if (-not $deploymentId) { return }
    $body = @{ state = $DeployState; description = $Description; log_url = $logUrl }
    if ($EnvironmentUrl) { $body.environment_url = $EnvironmentUrl }
    Invoke-GitHubJson -Method Post -Uri "$apiBase/repos/$repository/deployments/$deploymentId/statuses" -Headers $headers -Body $body | Out-Null
}

try {
    $progress = 10
    Update-PipelineStage -Stage deploy -Status running -Progress $progress -Detail "创建部署记录 (environment=$releaseEnv)"

    $deploymentBody = @{
        ref                    = $state.commit
        environment            = $releaseEnv
        auto_merge             = $false
        required_contexts      = @()
        description            = "Experimental CI/CD build $buildId"
        transient_environment  = $false
        production_environment = $false
        payload                = @{
            build_id                    = $buildId
            job_hash                    = $state.jobHash
            artifact_self_contained     = $state.artifactSelfContained
            artifact_framework_dependent = $state.artifactFrameworkDependent
            run_url                     = $state.runUrl
        }
    }
    $deployment = Invoke-GitHubJson -Method Post -Uri "$apiBase/repos/$repository/deployments" -Headers $headers -Body $deploymentBody
    $deploymentId = $deployment.id

    $state = Read-PipelineState
    $state.deployment.id = $deploymentId
    $state.deployment.status = 'in_progress'
    Save-PipelineState $state
    Set-DeploymentStatus -DeployState 'in_progress' -Description "Deploying $buildId 20% - creating release $releaseTag"

    $progress = 35
    Update-PipelineStage -Stage deploy -Status running -Progress $progress -Detail "创建预发布 Release: $releaseTag"
    $summaryPath = Join-Path $runDir "build-summary-$buildId.md"
    $summaryText = if (Test-Path -LiteralPath $summaryPath) { Get-Content -LiteralPath $summaryPath -Raw -Encoding UTF8 } else { '' }
    $releaseBody = @"
Experimental CI/CD 自动部署产物。

$summaryText
"@
    $release = Invoke-GitHubJson -Method Post -Uri "$apiBase/repos/$repository/releases" -Headers $headers -Body @{
        tag_name         = $releaseTag
        target_commitish = $state.commit
        name             = "Experimental v$($state.buildVersion) ($buildId)"
        body             = $releaseBody
        draft            = $false
        prerelease       = $true
        generate_release_notes = $false
    }
    $releaseId = $release.id
    $releaseUrl = $release.html_url

    $assetFiles = @(
        (Join-Path $runDir $state.artifactSelfContained),
        (Join-Path $runDir $state.artifactFrameworkDependent),
        (Join-Path $runDir "build-record-$buildId.json"),
        (Join-Path $runDir "build-summary-$buildId.md"),
        (Join-Path $runDir "SHA256SUMS-$buildId.txt")
    )
    $uploaded = @()
    $index = 0
    foreach ($file in $assetFiles) {
        if (-not (Test-Path -LiteralPath $file)) { throw "Release asset file not found: $file" }
        $index++
        $progress = [Math]::Min(80, 40 + [int]([Math]::Floor(30 * $index / $assetFiles.Count)))
        $name = Split-Path $file -Leaf
        Update-PipelineStage -Stage deploy -Status running -Progress $progress -Detail "上传 Release 资产 ($index/$($assetFiles.Count)): $name"
        Set-DeploymentStatus -DeployState 'in_progress' -Description "Uploading $buildId ($index/$($assetFiles.Count)) - $name"
        $uploadUri = "$uploadBase/repos/$repository/releases/$releaseId/assets?name=$([Uri]::EscapeDataString($name))"
        $asset = Invoke-RestMethod -Method Post -Uri $uploadUri -Headers $headers -ContentType 'application/octet-stream' -InFile $file
        $uploaded += $asset.name
    }

    $progress = 85
    Update-PipelineStage -Stage deploy -Status running -Progress $progress -Detail '写入部署记录'

    $state = Read-PipelineState
    $state.deployment.status = 'success'
    $state.deployment.releaseUrl = $releaseUrl
    $state.deployment.environmentUrl = $releaseUrl
    Save-PipelineState $state
    Update-PipelineStage -Stage deploy -Status success -Progress 100 -Detail "部署成功: $releaseEnv -> $releaseTag"

    $state = Read-PipelineState
    $finalSummary = Get-PipelineSummaryMarkdown $state
    $deploymentSummaryPath = Join-Path $runDir "deployment-summary-$buildId.md"
    Set-Content -LiteralPath $deploymentSummaryPath -Value $finalSummary -Encoding UTF8
    $deploymentRecordPath = Join-Path $runDir "deployment-record-$buildId.json"
    $deploymentRecord = [ordered]@{
        schemaVersion      = 1
        buildId            = $buildId
        buildVersion       = $state.buildVersion
        buildTimeUtc       = $state.buildTimeUtc
        jobHash            = $state.jobHash
        commit             = $state.commit
        environment        = $releaseEnv
        deploymentId       = $deploymentId
        releaseTag         = $releaseTag
        releaseUrl         = $releaseUrl
        deployedAt         = (Get-Date).ToUniversalTime().ToString('o')
        deployedBy         = $state.actor
        runUrl             = $state.runUrl
        status             = 'success'
        uploadedAssets     = @($uploaded + "deployment-record-$buildId.json" + "deployment-summary-$buildId.md")
    }
    $deploymentRecord | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $deploymentRecordPath -Encoding UTF8

    foreach ($extra in @($deploymentSummaryPath, $deploymentRecordPath)) {
        $name = Split-Path $extra -Leaf
        $uploadUri = "$uploadBase/repos/$repository/releases/$releaseId/assets?name=$([Uri]::EscapeDataString($name))"
        Invoke-RestMethod -Method Post -Uri $uploadUri -Headers $headers -ContentType 'application/octet-stream' -InFile $extra | Out-Null
    }

    Invoke-GitHubJson -Method Patch -Uri "$apiBase/repos/$repository/releases/$releaseId" -Headers $headers -Body @{
        body = "Experimental CI/CD 自动部署产物。`n`n$finalSummary"
    } | Out-Null

    $state = Read-PipelineState
    $state.artifacts = @($state.artifacts) + @(
        [ordered]@{ name = "deployment-record-$buildId.json"; sizeBytes = (Get-Item -LiteralPath $deploymentRecordPath).Length; sha256 = $null; role = 'deploy-record' }
        [ordered]@{ name = "deployment-summary-$buildId.md"; sizeBytes = (Get-Item -LiteralPath $deploymentSummaryPath).Length; sha256 = $null; role = 'deploy-record' }
    )
    Save-PipelineState $state
    Set-DeploymentStatus -DeployState 'success' -Description "Deployed $buildId to $releaseEnv" -EnvironmentUrl $releaseUrl
    Add-StepSummary "`n---`n`n$finalSummary"
}
catch {
    $message = $_.Exception.Message
    Update-PipelineStage -Stage deploy -Status failure -Progress $progress -Detail $message
    if ($deploymentId) {
        try { Set-DeploymentStatus -DeployState 'failure' -Description "Deploy failed: $($message.Substring(0, [Math]::Min(140, $message.Length)))" } catch { }
    }
    $state = Read-PipelineState
    $state.deployment.status = 'failure'
    Save-PipelineState $state
    throw
}
