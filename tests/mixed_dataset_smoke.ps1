#Requires -Version 7.6
param([string]$AppDirectory='release',[int]$Count=10000)
$ErrorActionPreference='Stop'
$bin=(Resolve-Path $AppDirectory).Path
[AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$bin)
$run=Join-Path $PSScriptRoot ('run_mixed_'+(Get-Date -Format yyyyMMdd_HHmmss_fff)+"_$PID")
$env:DATAENHANCE_USER_DIR="$run\user"
$null=New-Item -Type Directory "$run\images","$run\labels","$run\8K\images","$run\8K\labels"
Write-Host "MIXED RUN $run"
Add-Type -AssemblyName System.Drawing
foreach($d in @(128,512,4096,7680)){
    $height=if($d -eq 7680){4320}else{[int]($d*0.75)}
    $bmp=[Drawing.Bitmap]::new($d,$height)
    $g=[Drawing.Graphics]::FromImage($bmp)
    $g.Clear([Drawing.Color]::DarkSlateBlue)
    $g.FillRectangle([Drawing.Brushes]::Silver,($d/4),($height/4),($d/2),($height/2))
    $bmp.Save("$run\$d.jpg",[Drawing.Imaging.ImageFormat]::Jpeg)
    $g.Dispose()
    $bmp.Dispose()
}
for($i=0;$i -lt $Count;$i++){
    $d=if ($i -lt 10){7680}elseif($i -lt 30){4096}elseif($i%5){128}else{512}
    [IO.File]::Copy("$run\$d.jpg","$run\images\$i.jpg")
    $label=if($i%10 -eq 9){''}else{'0 0.5 0.5 0.5 0.5'}
    [IO.File]::WriteAllText("$run\labels\$i.txt",$label)
    if ($i -lt 10) {
        [IO.File]::Copy("$run\$d.jpg","$run\8K\images\$i.jpg")
        [IO.File]::WriteAllText("$run\8K\labels\$i.txt",'0 0.5 0.5 0.5 0.5')
    }
}
$desktop=Get-ChildItem -LiteralPath "$env:ProgramFiles\dotnet\shared\Microsoft.WindowsDesktop.App" -Directory -Filter '10.*' | Sort-Object {[version]$_.Name} -Descending | Select-Object -First 1
foreach($dll in 'WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') { $null=[Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll)) }
$assembly=[Reflection.Assembly]::LoadFrom("$bin\DataEnhance.dll")
$optionsType=$assembly.GetType('DataEnhance.Annotations.AnnotationOptions')
$task=[Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTask'),'Det')
$options=$optionsType.GetConstructors()[0].Invoke([object[]]@("$run\images","$run\labels",'',$task,$true,$false,$false))
$api=$assembly.GetType('DataEnhance.Annotations.DatasetAudit').GetMethod('Inspect',[Reflection.BindingFlags]'Static,NonPublic')
$timer=[Diagnostics.Stopwatch]::StartNew()
$report=$api.Invoke($null,[object[]]@($options.PSObject.BaseObject,$null,[Threading.CancellationToken]::None))
$timer.Stop()
if($report.Images -ne $Count -or $report.Missing -ne 0 -or $report.Empty -ne [Math]::Floor($Count/10) -or $report.Clean -ne ($Count-$report.Empty)){
    throw "Unexpected counts: $($report.Images), clean $($report.Clean), empty $($report.Empty)"
}
Write-Host "Audit $($report.Images) images, $($report.Empty) negatives, $($timer.Elapsed.TotalSeconds) seconds, process peak working set $([Diagnostics.Process]::GetCurrentProcess().PeakWorkingSet64 / 1MB) MiB"
Write-Host $report.Statistics
