. (Join-Path $PSScriptRoot 'common.ps1')

$state = Read-PipelineState
$buildId = $state.buildId
$buildVersion = [string]$state.buildVersion
$numericVersion = [string]$state.buildVersionNumeric
$solution = if ($env:SOLUTION_FILE) { $env:SOLUTION_FILE } else { 'AudioCpp-Desktop.csproj' }
$runDir = Get-PipelineRunDir $buildId
$stagingDir = Join-Path $runDir 'payload'
$versionProps = @(
    "-p:Version=$numericVersion",
    "-p:AssemblyVersion=$numericVersion",
    "-p:FileVersion=$numericVersion",
    "-p:InformationalVersion=$buildVersion",
    '-p:IncludeSourceRevisionInInformationalVersion=false'
)
$progress = 5

function Invoke-Dotnet {
    param([Parameter(Mandatory)][string[]]$Arguments)
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE"
    }
}

try {
    Update-PipelineStage -Stage build -Status running -Progress $progress -Detail '准备发布目录'
    if (Test-Path -LiteralPath $stagingDir) { Remove-Item -LiteralPath $stagingDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stagingDir | Out-Null

    Push-Location $RepoRoot
    try {
        $progress = 15
        Update-PipelineStage -Stage build -Status running -Progress $progress -Detail 'dotnet restore -r win-x64'
        Invoke-Dotnet @('restore', $solution, '-r', 'win-x64', '--nologo')

        $progress = 40
        Update-PipelineStage -Stage build -Status running -Progress $progress -Detail "dotnet build -c Release (版本 $buildVersion)"
        Invoke-Dotnet (@('build', $solution, '-c', 'Release', '--no-restore', '--nologo') + $versionProps)

        $progress = 70
        Update-PipelineStage -Stage build -Status running -Progress $progress -Detail "dotnet publish 单文件自包含 win-x64 (版本 $buildVersion)"
        Invoke-Dotnet (@(
            'publish', $solution,
            '-c', 'Release',
            '-r', 'win-x64',
            '--no-restore',
            '--nologo',
            '-p:SelfContained=true',
            '-p:PublishSingleFile=true',
            '-p:IncludeNativeLibrariesForSelfExtract=true',
            '-p:EnableCompressionInSingleFile=true',
            '-p:DebugType=none',
            '-o', $stagingDir
        ) + $versionProps)
    } finally {
        Pop-Location
    }

    $exePath = Join-Path $stagingDir 'AudioCpp-Desktop.exe'
    if (-not (Test-Path -LiteralPath $exePath)) {
        throw "Publish output is missing AudioCpp-Desktop.exe: $exePath"
    }
    $exeInfo = Get-Item -LiteralPath $exePath
    $progress = 100
    Update-PipelineStage -Stage build -Status success -Progress $progress -Detail "发布成功: AudioCpp-Desktop.exe ($('{0:N0}' -f $exeInfo.Length) B)"
}
catch {
    Update-PipelineStage -Stage build -Status failure -Progress $progress -Detail $_.Exception.Message
    throw
}
