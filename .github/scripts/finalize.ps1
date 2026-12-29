. (Join-Path $PSScriptRoot 'common.ps1')

try {
    if (-not (Test-Path -LiteralPath $script:StateFile)) {
        Add-StepSummary "# Experimental CI/CD 状态报告`n`n❌ 流水线未初始化（Checkout 或 Init 阶段失败），请查看上方日志。"
        Write-Host 'Pipeline state not found; skipped final summary generation.'
        exit 0
    }

    $state = Read-PipelineState
    if ($state.overallStatus -ne 'success') {
        foreach ($stage in @($state.stages)) {
            if ($stage.status -in @('pending', 'running')) {
                Update-PipelineStage -Stage $stage.id -Status skipped -Progress ([int]$stage.progress) -Detail '上游阶段未完成，流程终止'
            }
        }
        $state = Read-PipelineState
    }

    $allSuccess = @($state.stages | Where-Object { $_.status -ne 'success' }).Count -eq 0
    $now = (Get-Date).ToUniversalTime()
    $state.overallStatus = if ($allSuccess) { 'success' } else { 'failure' }
    $state.finishedAt = $now.ToString('o')
    $started = [DateTime]::Parse([string]$state.startedAt, $null, [System.Globalization.DateTimeStyles]::RoundtripKind)
    $state | Add-Member -NotePropertyName totalDurationSeconds -NotePropertyValue ([Math]::Round(($now - $started).TotalSeconds, 1)) -Force
    Save-PipelineState $state

    $summary = Get-PipelineSummaryMarkdown $state
    Add-StepSummary "`n---`n`n$summary"
    Write-Host $summary
    if ($allSuccess) {
        Write-Host "::notice title=Experimental CI/CD::Build $($state.buildId) succeeded and deployed to $($state.releaseEnvironment)."
    } else {
        $incomplete = @($state.stages | Where-Object { $_.status -ne 'success' } | ForEach-Object { "$($_.id)($($_.status))" }) -join ', '
        if (-not $incomplete) { $incomplete = 'unknown' }
        Write-Host "::error title=Experimental CI/CD::Build $($state.buildId) did not complete. Stage status: $incomplete"
    }
}
catch {
    Write-Host "::warning title=Finalize summary::Failed to render final summary: $($_.Exception.Message)"
}
