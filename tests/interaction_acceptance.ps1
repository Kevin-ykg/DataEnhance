#Requires -Version 7.6
param(
    [Parameter(Mandatory)][string]$Baseline,
    [Parameter(Mandatory)][string]$YoloModel,
    [Parameter(Mandatory)][string]$YoloImage,
    [string]$Candidate = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release'),
    [ValidateRange(6,60)][int]$Repeats = 12,
    [switch]$Forward4K
)
$ErrorActionPreference='Stop'
$run=Join-Path $PSScriptRoot ('run_interaction_'+(Get-Date -Format yyyyMMdd_HHmmss_fff)+"_$PID")
$null=New-Item -Type Directory -Path $run
Write-Host "INTERACTION RUN: $run"
$versions=@{Baseline=$Baseline; Release=$Candidate}
$metrics=[Collections.Generic.List[object]]::new()
foreach($round in 1..5) {
    $order=if($round%2){'Baseline','Release'}else{'Release','Baseline'}
    foreach($name in $order) {
        $prefix="$run\$name-$round"
        $app=$versions[$name]
        $row=[ordered]@{Version=$name;Round=$round}
        foreach($page in 0,5) {
            pwsh -NoProfile -Sta -File "$PSScriptRoot\workspace_benchmark.ps1" -AppDirectory $app -Page $page -Benchmark *> "$prefix-$page.log"
            if($LASTEXITCODE){throw "page $page $prefix"}
        }
        $render=Get-Content "$prefix-0.log" -Raw
        if($render -notmatch '1000 objects, class captions True, render median ([\d.]+) ms, managed allocation \(thread\) median ([\d.,]+)'){throw 'No redraw data'}
        $row.RedrawMs=[double]$Matches[1]
        $row.AllocationKiB=[double]$Matches[2].Replace(',','')
        if((Get-Content "$prefix-5.log" -Raw) -notmatch 'Preview median ([\d.]+) ms'){throw 'No preview data'}
        $row.PreviewMs=[double]$Matches[1]
        pwsh -NoProfile -Sta -File "$PSScriptRoot\annotation_benchmark.ps1" -AppDirectory $app -YoloModel $YoloModel -YoloImage $YoloImage -Repeats $Repeats -Forward4K:$Forward4K *> "$prefix-model.log"
        if($LASTEXITCODE){throw "model $prefix"}
        $folder=(Get-Content "$prefix-model.log" -Tail 1) -replace '^ANNOTATION BENCHMARK: ',''
        Copy-Item -LiteralPath "$folder\samples.csv" -Destination "$prefix-samples.csv"
        foreach($metric in Import-Csv "$folder\summary.csv"){
            foreach($key in 'FirstMs','MedianMs','P95Ms'){$row["$($metric.Metric) $key"]=$metric.$key}
        }
        $metrics.Add([pscustomobject]$row)
        $metrics | Export-Csv "$run\interactions.csv"
        Write-Host "$name $round"
    }
}
