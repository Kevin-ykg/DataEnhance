#Requires -Version 7.6
param([string]$AppDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release'))
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run with pwsh -Sta.' }
$bin = (Resolve-Path -LiteralPath $AppDirectory).Path
$desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet/shared/Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($dll in 'WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll))
}
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'DataEnhance.dll'))
$app = [Activator]::CreateInstance($assembly.GetType('DataEnhance.App'))
$app.InitializeComponent()
$run = Join-Path $PSScriptRoot ('run_dataset_audit_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff') + "_$PID")
$images = Join-Path $run 'images/train'
$labels = Join-Path $run 'labels/train'
$null = New-Item -ItemType Directory -Path $images,$labels
Add-Type -AssemblyName System.Drawing
$picture = [Drawing.Bitmap]::new(20,20)
try {
    foreach ($name in '未标注','负样本','正常图','问题_empty','冲突') {
        $picture.Save((Join-Path $images "$name.png"),[Drawing.Imaging.ImageFormat]::Png)
    }
    $picture.Save((Join-Path $images '冲突.jpg'),[Drawing.Imaging.ImageFormat]::Jpeg)
} finally { $picture.Dispose() }
$gray16 = [Windows.Media.Imaging.BitmapSource]::Create(4,4,96,96,[Windows.Media.PixelFormats]::Gray16,$null,[UInt16[]]::new(16),8)
$encoder = [Windows.Media.Imaging.TiffBitmapEncoder]::new()
$encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($gray16))
$stream = [IO.File]::Create((Join-Path $images '高位深.tif'))
try { $encoder.Save($stream) } finally { $stream.Dispose() }
Set-Content -LiteralPath (Join-Path $images '坏图.png') -Value 'not an image'
Set-Content -LiteralPath (Join-Path $run 'class_info.json') -Value '{"class_ids":[0],"class_names":["划痕"]}'
[IO.File]::WriteAllText((Join-Path $labels '负样本.txt'),'')
Set-Content -LiteralPath (Join-Path $labels '问题_empty.txt') -Value @('0 0.5 0.5 0.2 0.2','9 0 0.5 0.2 0.2',
    '0 0.5 0.5 0 0.2','0 NaN 0.5 0.2 0.2')
foreach ($name in '正常图','冲突','高位深','坏图') {
    Set-Content -LiteralPath (Join-Path $labels "$name.txt") -Value '0 0.5 0.5 0.2 0.2'
}

function Snapshot {
    @(Get-ChildItem -LiteralPath $run -Recurse -File | ForEach-Object {
        "{0}:{1}:{2}" -f $_.FullName, $_.LastWriteTimeUtc.Ticks, (Get-FileHash -LiteralPath $_.FullName).Hash
    } | Sort-Object)
}
$baseline = (Snapshot) -join '|'
$optionsType = $assembly.GetType('DataEnhance.Annotations.AnnotationOptions')
$task = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTask'),'Det')
$options = $optionsType.GetConstructors()[0].Invoke([object[]]@((Join-Path $run 'images').PSObject.BaseObject,'','',$task,$true,$false,$false))
$audit = $assembly.GetType('DataEnhance.Annotations.DatasetAudit')
$inspect = $audit.GetMethod('Inspect',[Reflection.BindingFlags]'Static,NonPublic')
$report = $inspect.Invoke($null,[object[]]@($options.PSObject.BaseObject,$null,[Threading.CancellationToken]::None))
if ($report.Images -ne 8 -or $report.Missing -ne 1 -or $report.Empty -ne 1 -or $report.NonEmpty -ne 6 -or
    $report.Clean -ne 1 -or $report.LabelRoot -ne (Join-Path $run 'labels') -or !$report.ClassesChecked) {
    throw 'Invalid audit counts or source paths.'
}
foreach ($kind in '正常标签','标签缺失','空标签','同名冲突','高位深图像','图像头异常','_empty 内容冲突','未知类别','轮廓越界','轮廓退化','标签格式异常') {
    if ($kind -notin $report.Records.Kind) { throw "Missing audit category: $kind" }
}
$unknown = $report.Records | Where-Object Kind -eq '未知类别'
if ($unknown.Line -ne 2 -or $unknown.LineText -ne '9 0 0.5 0.2 0.2' -or $unknown.ImageName -ne 'train\问题_empty.png') {
    throw 'The audit did not preserve relative image, line number and original text.'
}
if (($report.Records | Where-Object Kind -eq '同名冲突').Count -ne 2) { throw 'Both conflicting images must be reported.' }
$windowType = $assembly.GetType('DataEnhance.Annotations.DatasetAuditWindow')
$ctor = $windowType.GetConstructors([Reflection.BindingFlags]'Instance,NonPublic')[0]
$window = $ctor.Invoke([object[]]@($report.PSObject.BaseObject))
$filter = $window.FindName('Filter')
$grid = $window.FindName('Issues')
if ($grid.Items.Count -ne $report.Records.Count -or $window.FindName('Scope').Text -notmatch [regex]::Escape($report.LabelRoot)) {
    throw 'The default audit report must show the full scan and its resolved label directory.'
}
$filter.SelectedItem = $filter.Items | Where-Object { $_.ToString() -like '仅问题*' }
if ($grid.Items.Count -ne $report.Records.Count - 2 -or ($grid.Items | Where-Object { !$_.IsProblem })) {
    throw 'The problems filter included an informational result.'
}
$filter.SelectedItem = $filter.Items | Where-Object { $_.ToString() -like '正常标签*' }
if ($grid.Items.Count -ne 1 -or $grid.Items[0].ImageName -ne 'train\正常图.png') {
    throw 'A valid non-empty label must be visible in the audit results.'
}
$filter.SelectedItem = $filter.Items | Where-Object { $_.ToString() -like '未知类别*' }
if ($window.FindName('Issues').Items.Count -ne 1 -or $window.FindName('LineText').Text -ne $unknown.LineText) {
    throw 'Audit results did not filter and show the original label row.'
}
if (((Snapshot) -join '|') -ne $baseline) { throw 'Read-only audit changed the input dataset.' }
$classFile = Join-Path $run 'class_info.json'
Set-Content -LiteralPath $classFile -Value '{ invalid JSON'
$invalid = $inspect.Invoke($null,[object[]]@($options.PSObject.BaseObject,$null,[Threading.CancellationToken]::None))
$classIssue = $invalid.Records | Where-Object Kind -eq '类别表异常'
if ($classIssue.File -ne $classFile -or $invalid.Images -ne 8 -or $invalid.ClassesChecked) {
    throw 'A malformed class table must be locatable and must not stop the scan.'
}
# 递归目录兼容唯一的扁平标签。同名文件仍须受到保护。
$seg = Join-Path $run 'segments'
$null=New-Item -Type Directory "$seg\images\nested","$seg\labels"
Copy-Item -LiteralPath (Join-Path $images '正常图.png') -Destination "$seg\images\nested\part.png"
$polygon='0 0.1 0.1 0.9 0.1 0.2 0.7'
$cross='0 0.1 0.1 0.8 0.8 0.1 0.9 0.6 0.1'
Set-Content "$seg\labels\part.txt" @($polygon,$polygon,$cross)
Set-Content "$seg\labels\orphan.txt" $polygon
$segTask=[Enum]::Parse($task.GetType(),'Seg')
$options=$optionsType.GetConstructors()[0].Invoke([object[]]@("$seg\images","$seg\labels",'',$segTask,$true,$false,$false))
$segReport=$inspect.Invoke($null,[object[]]@($options.PSObject.BaseObject,$null,[Threading.CancellationToken]::None))
foreach ($kind in '疑似孤立标签','重复标注','轮廓自交或重合') {
    if ($kind -notin $segReport.Records.Kind) { throw "Missing segmentation diagnostic $kind" }
}
$issue=$segReport.Records | Where-Object Kind -eq '轮廓自交或重合'
if ($issue.Line -ne 3 -or $issue.LineText -ne $cross -or $issue.Detail -notmatch '自交') {throw 'Line-number diagnosis for self intersection failed'}
if($segReport.Statistics -notmatch '2 个有效对象'){throw 'Unexpected polygon statistics'}
$worker=Join-Path $bin 'VisionWorker.exe'
$null=& $worker op preview task Seg image "$seg\images\nested\part.png" label "$seg\labels\part.txt" preview "$seg\invalid.png"
if(!$LASTEXITCODE -or (Test-Path "$seg\invalid.png")){throw 'Native preview accepted a self-intersecting polygon'}
Set-Content "$seg\labels\part.txt" "$polygon 0.1 0.1"
$null=& $worker op preview task Seg image "$seg\images\nested\part.png" label "$seg\labels\part.txt" preview "$seg\closed.png"
if($LASTEXITCODE -or !(Test-Path "$seg\closed.png")){throw 'Explicitly closed polygon rejected'}
Write-Host "DATASET AUDIT CHECKS PASSED: $run"
