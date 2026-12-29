. (Join-Path $PSScriptRoot 'common.ps1')

$state = Read-PipelineState
$buildId = $state.buildId
$buildVersion = [string]$state.buildVersion
$numericVersion = [string]$state.buildVersionNumeric
$solution = if ($env:SOLUTION_FILE) { $env:SOLUTION_FILE } else { 'AudioCpp-Desktop.csproj' }
$runDir = Get-PipelineRunDir $buildId
$stagingSelfContained = Join-Path $runDir 'payload-self-contained'
$stagingFrameworkDependent = Join-Path $runDir 'payload-framework-dependent'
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
    Update-PipelineStage -Stage build -Status running -Progress $progress -Detail '准备两种产物的发布目录'
    foreach ($dir in @($stagingSelfContained, $stagingFrameworkDependent)) {
        if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $dir | Out-Null
    }

    Push-Location $RepoRoot
    try {
        $progress = 15
        Update-PipelineStage -Stage build -Status running -Progress $progress -Detail 'dotnet restore -r win-x64'
        Invoke-Dotnet @('restore', $solution, '-r', 'win-x64', '--nologo')

        $progress = 35
        Update-PipelineStage -Stage build -Status running -Progress $progress -Detail "dotnet build -c Release (版本 $buildVersion)"
        Invoke-Dotnet (@('build', $solution, '-c', 'Release', '--no-restore', '--nologo') + $versionProps)

        $progress = 55
        Update-PipelineStage -Stage build -Status running -Progress $progress -Detail "dotnet publish 自包含单文件 win-x64 (版本 $buildVersion)"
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
            '-o', $stagingSelfContained
        ) + $versionProps)

        $progress = 80
        Update-PipelineStage -Stage build -Status running -Progress $progress -Detail "dotnet publish 依赖 .NET 运行时 win-x64 (版本 $buildVersion)"
        Invoke-Dotnet (@(
            'publish', $solution,
            '-c', 'Release',
            '-r', 'win-x64',
            '--no-restore',
            '--nologo',
            '-p:SelfContained=false',
            '-p:PublishSingleFile=false',
            '-p:DebugType=none',
            '-o', $stagingFrameworkDependent
        ) + $versionProps)
    } finally {
        Pop-Location
    }

    $scExePath = Join-Path $stagingSelfContained 'AudioCpp-Desktop.exe'
    if (-not (Test-Path -LiteralPath $scExePath)) {
        throw "Self-contained publish output is missing AudioCpp-Desktop.exe: $scExePath"
    }
    $fdExePath = Join-Path $stagingFrameworkDependent 'AudioCpp-Desktop.exe'
    $fdDllPath = Join-Path $stagingFrameworkDependent 'AudioCpp-Desktop.dll'
    $fdConfigPath = Join-Path $stagingFrameworkDependent 'AudioCpp-Desktop.runtimeconfig.json'
    foreach ($required in @($fdExePath, $fdDllPath, $fdConfigPath)) {
        if (-not (Test-Path -LiteralPath $required)) {
            throw "Framework-dependent publish output is missing required file: $required"
        }
    }
    $scExe = Get-Item -LiteralPath $scExePath
    $fdExe = Get-Item -LiteralPath $fdExePath
    $progress = 100
    Update-PipelineStage -Stage build -Status success -Progress $progress -Detail "双产物发布成功: 自包含 EXE $('{0:N0}' -f $scExe.Length) B；依赖 .NET 版 EXE $('{0:N0}' -f $fdExe.Length) B"
}
catch {
    Update-PipelineStage -Stage build -Status failure -Progress $progress -Detail $_.Exception.Message
    throw
}
