#Requires -Version 7.6
param(
    [Parameter(Mandatory)][string]$Baseline,
    [Parameter(Mandatory)][string]$TileFixture,
    [Parameter(Mandatory)][string]$AugmentFixture,
    [switch]$Large,
    [string]$Candidate = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release')
)
$ErrorActionPreference = 'Stop'
$operations=if($Large){@('augment')}else{@('tile','augment')}
$packages = @{
    'Baseline' = (Resolve-Path -LiteralPath $Baseline).Path
    'Release' = (Resolve-Path -LiteralPath $Candidate).Path
}
$fixtures = @{
    tile = (Resolve-Path -LiteralPath $TileFixture).Path
    augment = (Resolve-Path -LiteralPath $AugmentFixture).Path
}
$run = Join-Path $PSScriptRoot ('run_throughput_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff') + "_$PID")
$null = New-Item -ItemType Directory -Path $run
Write-Host "THROUGHPUT RUN: $run"
$measured = [Collections.Generic.List[object]]::new()
$benchmark = Join-Path $PSScriptRoot 'ui_batch_benchmark.ps1'

foreach ($op in $operations) {
    for ($round=1; $round -le 5; $round++) {
        $order = if ($round % 2) { 'Baseline','Release' } else { 'Release','Baseline' }
        foreach ($version in $order) {
            $before = Get-Date
            $log = Join-Path $run "$op-$round-$version.txt"
            pwsh -NoProfile -Sta -File $benchmark -AppDirectory $packages[$version] -FixtureRoot $fixtures[$op] -Operation $op -Large:$Large |
                Tee-Object -LiteralPath $log | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "$op $round $version failed." }
            $case = Get-ChildItem $PSScriptRoot -Directory -Filter 'ui_batch_*' |
                Where-Object CreationTime -ge $before | Sort-Object Name | Select-Object -Last 1
            $row = Import-Csv -LiteralPath (Join-Path $case.FullName 'benchmark.csv')
            $record = [ordered]@{Version=$version; Round=$round}
            foreach ($property in $row.PSObject.Properties) { $record[$property.Name]=$property.Value }
            $measured.Add([pscustomobject]$record)
            $measured | Export-Csv -LiteralPath (Join-Path $run 'batch.csv')
        }
    }
}

# 所有校验在计时结束后统一运行，避免把哈希计算和额外的读盘带进下一轮。
function Hash-One([string]$path) {
    $stream = [IO.File]::OpenRead($path)
    try { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
    finally { $stream.Dispose() }
}
function Hash-List($files) {
    $rows = foreach ($item in $files) {
        "$($item.Name) $(Hash-One $item.FullName)"
    }
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($rows -join [char]10))))
}
$inputRows = @{}
foreach ($op in $operations) {
    $inputRows[$op] = @{}
    foreach ($path in Get-ChildItem -LiteralPath (Join-Path $fixtures[$op] 'images') -Filter '*.jpg' -File) {
        $inputRows[$op][$path.BaseName] = [pscustomobject]@{
            Path=$path.FullName; Sha256=(Hash-One $path.FullName).ToLowerInvariant()
        }
    }
}
$integrity = foreach ($row in $measured) {
    $images = @(Get-ChildItem -LiteralPath (Join-Path $row.Directory 'images') -Recurse -Filter '*.jpg' -File | Sort-Object Name)
    $labels = @(Get-ChildItem -LiteralPath (Join-Path $row.Directory 'labels') -Recurse -Filter '*.txt' -File | Sort-Object Name)
    if ($images.Count -ne [int]$row.Outputs -or $labels.Count -ne [int]$row.Outputs) { throw "Result count mismatch: $($row.Directory)" }
    $originCount = 0
    if ($row.Version -eq 'Release') {
        foreach ($image in $images) {
            $stem = $image.BaseName -replace '(_x[0-9]+_y[0-9]+|_aug[0-9]+)(_empty)?$',''
            $origin = [IO.File]::ReadAllText($image.FullName + '.origin.tsv').TrimEnd([char]13,[char]10).Split([char]9)
            $inputRecord = $inputRows[$row.Operation][$stem]
            if (!$inputRecord -or $origin.Count -ne 5 -or $origin[0] -ne 'dataenhance-origin-v1' -or
                $origin[1] -cne $inputRecord.Sha256 -or $origin[2] -ne $inputRecord.Path -or
                $origin[3] -ne $inputRecord.Path -or $origin[4] -ne $row.Operation) {
                throw "Provenance mismatch: $($image.FullName)"
            }
            $originCount++
        }
    }
    [pscustomobject]@{Version=$row.Version; Round=$row.Round; Operation=$row.Operation
        Images=$images.Count; Labels=$labels.Count; Origins=$originCount; ImageSHA256=(Hash-List $images); LabelSHA256=(Hash-List $labels)}
}
$integrity | Export-Csv -LiteralPath (Join-Path $run 'integrity.csv')

$summary = foreach ($op in $operations) {
    $rows = @($integrity | Where-Object Operation -eq $op)
    if (@($rows.ImageSHA256 | Sort-Object -Unique).Count -ne 1 -or @($rows.LabelSHA256 | Sort-Object -Unique).Count -ne 1) {
        throw "Image or label bytes changed between $op runs."
    }
    $old = @($measured | Where-Object { $_.Operation -eq $op -and $_.Version -eq 'Baseline' } |
        ForEach-Object { [double]$_.TaskSeconds } | Sort-Object)
    $current = @($measured | Where-Object { $_.Operation -eq $op -and $_.Version -eq 'Release' } |
        ForEach-Object { [double]$_.TaskSeconds } | Sort-Object)
    $outputs = $rows[0].Images
    $ratio = $old[2] / $current[2]
    [pscustomobject]@{Operation=$op; BaselineMedianSeconds=$old[2]; ReleaseMedianSeconds=$current[2]
        BaselinePairsPerSecond=[math]::Round($outputs/$old[2],2); ReleasePairsPerSecond=[math]::Round($outputs/$current[2],2)
        BaselinePercent=[math]::Round($ratio*100,2); ThroughputPass=($ratio -ge .95)}
}
$summary | Export-Csv -LiteralPath (Join-Path $run 'summary.csv')
$summary | Format-Table -AutoSize
if (!$Large -and $summary.ThroughputPass -contains $false) { throw 'At least one operation did not reach 95% of Baseline throughput.' }
if ($Large) {
    $private=@{}
    foreach($version in 'Baseline','Release'){
        $private[$version]=@($measured | Where-Object Version -eq $version | ForEach-Object {[double]$_.SampledPrivateMiB} | Sort-Object)[2]
    }
    $drop=[Math]::Round(100*(1-$private.Release/$private.Baseline),2)
    Write-Host "LARGE MEMORY: -$drop% (median sampled peak private MiB) in $run"
    if($drop -lt 20){throw 'Peak private memory did not decrease by 20%.'}
} else { Write-Host "THROUGHPUT ACCEPTANCE PASSED: $run" }
