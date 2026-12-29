. (Join-Path $PSScriptRoot 'common.ps1')

Initialize-PipelineDirs

$now = [DateTime]::UtcNow
$buildTimeStamp = $now.ToString('yyyyMMdd-HHmmss')
$sha = if ($env:GITHUB_SHA) { $env:GITHUB_SHA } else { throw 'GITHUB_SHA is not set.' }
$runId = if ($env:GITHUB_RUN_ID) { $env:GITHUB_RUN_ID } else { 'local' }
$runAttempt = if ($env:GITHUB_RUN_ATTEMPT) { $env:GITHUB_RUN_ATTEMPT } else { '1' }
$releaseEnv = if ($env:RELEASE_ENVIRONMENT) { $env:RELEASE_ENVIRONMENT } else { 'release-instance' }
$serverUrl = if ($env:GITHUB_SERVER_URL) { $env:GITHUB_SERVER_URL } else { 'https://github.com' }
$repository = if ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'local/repo' }
$runUrl = "$serverUrl/$repository/actions/runs/$runId"
$actor = if ($env:GITHUB_ACTOR) { $env:GITHUB_ACTOR } else { 'local' }
$branch = if ($env:GITHUB_REF_NAME) { $env:GITHUB_REF_NAME } else { 'experimental' }

$seed = "$runId-$runAttempt-$sha"
$hashAlgorithm = [System.Security.Cryptography.SHA256]::Create()
try {
    $hashBytes = $hashAlgorithm.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($seed))
} finally {
    $hashAlgorithm.Dispose()
}
$jobHash = ([System.BitConverter]::ToString($hashBytes) -replace '-', '').ToLowerInvariant().Substring(0, 12)
$buildId = "$buildTimeStamp-$jobHash"
$releaseTag = "exp-$buildId"

# 实验版本号：日期(yyyy.MMdd，UTC+8) + 构建提交短哈希(7 位)，例如 2026.1230.d057802
$versionTimeZone = $null
foreach ($tzId in @('China Standard Time', 'Asia/Shanghai')) {
    try { $versionTimeZone = [System.TimeZoneInfo]::FindSystemTimeZoneById($tzId); break } catch { }
}
$versionNow = if ($versionTimeZone) { [System.TimeZoneInfo]::ConvertTimeFromUtc($now, $versionTimeZone) } else { $now }
$shortCommit = $sha.Substring(0, [Math]::Min(7, $sha.Length)).ToLowerInvariant()
$datePart = $versionNow.ToString('yyyy.MMdd')
$buildVersion = "$datePart.$shortCommit"
$buildVersionNumeric = "$datePart.0"
# 最终产物文件名：项目名 + v<构建版本号> + 运行时形态，同时生成自包含版与依赖 .NET 运行时版
$artifactSelfContained = "AudioCpp-Desktop-v$buildVersion-self-contained-win-x64.zip"
$artifactFrameworkDependent = "AudioCpp-Desktop-v$buildVersion-framework-dependent-win-x64.zip"

$state = [ordered]@{
    buildId            = $buildId
    buildVersion       = $buildVersion
    buildVersionNumeric = $buildVersionNumeric
    buildTimeUtc       = $now.ToString('yyyy-MM-ddTHH:mm:ssZ')
    buildTimeDisplay   = $now.ToString('yyyy-MM-dd HH:mm:ss') + ' UTC'
    buildTimeStamp     = $buildTimeStamp
    jobHash            = $jobHash
    commit             = $sha
    branch             = $branch
    runId              = $runId
    runAttempt         = $runAttempt
    runUrl             = $runUrl
    actor              = $actor
    artifactSelfContained     = $artifactSelfContained
    artifactFrameworkDependent = $artifactFrameworkDependent
    releaseTag         = $releaseTag
    releaseEnvironment = $releaseEnv
    startedAt          = $now.ToString('o')
    finishedAt         = $null
    overallStatus      = 'running'
    stages             = @(
        [ordered]@{ id = 'build'; name = '构建 (Restore/Build/Publish)'; status = 'pending'; progress = 0; detail = '等待执行'; startedAt = $null; finishedAt = $null; durationSeconds = $null }
        [ordered]@{ id = 'package'; name = '打包与记录'; status = 'pending'; progress = 0; detail = '等待执行'; startedAt = $null; finishedAt = $null; durationSeconds = $null }
        [ordered]@{ id = 'deploy'; name = "部署到 $releaseEnv"; status = 'pending'; progress = 0; detail = '等待执行'; startedAt = $null; finishedAt = $null; durationSeconds = $null }
    )
    artifacts          = @()
    deployment         = [ordered]@{
        id             = $null
        status         = 'pending'
        environment    = $releaseEnv
        releaseUrl     = $null
        environmentUrl = $null
        logUrl         = $runUrl
    }
}
Save-PipelineState $state

foreach ($line in @(
        "BUILD_ID=$buildId",
        "BUILD_VERSION=$buildVersion",
        "BUILD_VERSION_NUMERIC=$buildVersionNumeric",
        "BUILD_TIME=$buildTimeStamp",
        "JOB_HASH=$jobHash",
        "ARTIFACT_SELF_CONTAINED=$artifactSelfContained",
        "ARTIFACT_FRAMEWORK_DEPENDENT=$artifactFrameworkDependent",
        "RELEASE_TAG=$releaseTag",
        "RELEASE_ENVIRONMENT=$releaseEnv")) {
    if ($env:GITHUB_ENV) { Add-Content -LiteralPath $env:GITHUB_ENV -Value $line -Encoding UTF8 }
}
if ($env:GITHUB_OUTPUT) {
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "build_id=$buildId" -Encoding UTF8
}

Write-Host "BUILD_ID=$buildId"
Write-Host "BUILD_VERSION=$buildVersion"
Write-Host "JOB_HASH=$jobHash"
Write-Host "ARTIFACT_SELF_CONTAINED=$artifactSelfContained"
Write-Host "ARTIFACT_FRAMEWORK_DEPENDENT=$artifactFrameworkDependent"
Write-Host "RELEASE_TAG=$releaseTag"
Write-Host "RELEASE_ENVIRONMENT=$releaseEnv"

if ($env:GITHUB_STEP_SUMMARY) {
    $header = @"
# Experimental CI/CD 可视化反馈

| 项目 | 值 |
| --- | --- |
| 构建 ID | ``$buildId`` |
| 版本号 | ``$buildVersion`` |
| 构建时间 (UTC) | ``$($now.ToString('yyyy-MM-dd HH:mm:ss'))`` |
| 任务哈希 | ``$jobHash`` |
| 提交 | ``$sha`` |
| 分支 | ``$branch`` |
| 触发者 | ``$actor`` |
| 部署环境 | ``$releaseEnv`` |
| 自包含产物（无需 .NET 运行时） | ``$artifactSelfContained`` |
| 依赖 .NET 产物（需 .NET 8 桌面运行时） | ``$artifactFrameworkDependent`` |
| 运行记录 | [Actions Run]($runUrl) |

## 实时阶段进度
"@
    Set-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $header -Encoding UTF8
}
