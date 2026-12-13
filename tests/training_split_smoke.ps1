#Requires -Version 7.6
param(
    [string]$AppDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release'),
    [string]$Python,
    [switch]$Train
)
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run with pwsh -Sta.' }
if ($Train -and !$Python) { throw 'Specify -Python to run the YOLO training check.' }
$bin = (Resolve-Path -LiteralPath $AppDirectory).Path
$worker = Join-Path $bin 'VisionWorker.exe'
$run = Join-Path $PSScriptRoot ('run_training_split_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff') + "_$PID")
$output = Join-Path $run '导出'
$null = New-Item -ItemType Directory -Path $output
[AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$bin)
$desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet/shared/Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($dll in 'WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll))
}
Add-Type -AssemblyName System.Drawing
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'DataEnhance.dll'))
$optionsType = $assembly.GetType('DataEnhance.Annotations.AnnotationOptions')
$settingsType = $assembly.GetType('DataEnhance.Annotations.TrainingSplitOptions')
$taskType = $assembly.GetType('DataEnhance.Annotations.AnnotationTask')
$progressType = $assembly.GetType('DataEnhance.Annotations.DatasetProgress')
$splitApi = $assembly.GetType('DataEnhance.Annotations.TrainingSplit').GetMethod('Export',[Reflection.BindingFlags]'Static,NonPublic')
$utf8 = [Text.UTF8Encoding]::new($false)

$cancelOpenType = Add-Type -PassThru -TypeDefinition @'
using System;
using System.Threading;
public sealed class CancelTrainingSplit<T>(CancellationTokenSource source) : IProgress<T> {
    public void Report(T progress) {
        var type = typeof(T);
        if (Equals(type.GetProperty("Stage").GetValue(progress), "导出训练集和验证集") &&
            (int)type.GetProperty("Completed").GetValue(progress) > 0)
            source.Cancel();
    }
}
'@

function Assert($condition,[string]$message) {
    if (!$condition) { throw "ASSERT: $message" }
}
# 暂时持有不允许改名的目录句柄，测试发布时的取消、冲突和恢复。
Add-Type -TypeDefinition @'
using System;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class SplitDirectoryLease {
    [DllImport("kernel32", EntryPoint="CreateFileW", ExactSpelling=true, SetLastError=true, CharSet=CharSet.Unicode)]
    static extern SafeFileHandle Open(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    public static SafeFileHandle Hold(string path, int milliseconds) {
        var handle = Open(path, 0x80000000, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception();
        if (milliseconds > 0) _ = Task.Delay(milliseconds).ContinueWith(_ => handle.Dispose());
        return handle;
    }
}
'@
$publish = $splitApi.DeclaringType.GetMethod('Publish',[Reflection.BindingFlags]'Static,NonPublic')
$staged = (New-Item -ItemType Directory -Path "$run\held").FullName
$final = "$run\delivered"
$held = [SplitDirectoryLease]::Hold($staged,160)
try {
    $publish.Invoke($null,[object[]]@($staged.PSObject.BaseObject,$final.PSObject.BaseObject,[Threading.CancellationToken]::None))
    Assert ($held.IsClosed -and (Test-Path $final)) 'Publication must wait for release of the directory'
} finally { $held.Dispose() }
$staged = (New-Item -ItemType Directory -Path "$run\held2").FullName
$held = [SplitDirectoryLease]::Hold($staged,0)
$ct=[Threading.CancellationTokenSource]::new()
try {
    $ct.CancelAfter(85)
    try { $publish.Invoke($null,[object[]]@($staged.PSObject.BaseObject,"$run\cancelled",$ct.Token)); throw 'Cancellation was ignored' }
    catch { if ($_.Exception.GetBaseException() -isnot [OperationCanceledException]) {throw} }
    Assert (!(Test-Path "$run\cancelled")) 'Published while cancelled'
} finally { $ct.Dispose(); $held.Dispose() }
Set-Content "$final\marker.txt" 'preserve'
try { $publish.Invoke($null,[object[]]@($staged.PSObject.BaseObject,$final.PSObject.BaseObject,[Threading.CancellationToken]::None)); throw 'Overwrote existing directory' }
catch { if ($_.Exception.GetBaseException() -isnot [IO.IOException]) {throw} }
Assert ((Get-Content "$final\marker.txt") -eq 'preserve') 'Conflicting output must remain unchanged'
Write-Host 'PUBLISH RETRY / CANCEL / CONFLICT PASSED'
function Paint([string]$path,[int]$index) {
    $bitmap = [Drawing.Bitmap]::new(96,80)
    try {
        $canvas = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $canvas.Clear([Drawing.Color]::FromArgb(20+$index*5,45+$index*4,70+$index*3))
            $canvas.FillRectangle([Drawing.Brushes]::Orange,21,16,23,21)
            $canvas.FillRectangle([Drawing.Brushes]::LightBlue,64,47,20,17)
        } finally { $canvas.Dispose() }
        $bitmap.Save($path,[Drawing.Imaging.ImageFormat]::Png)
    } finally { $bitmap.Dispose() }
}
function Worker([string[]]$arguments) {
    $result = & $worker @arguments
    Assert ($LASTEXITCODE -eq 0) ($result -join [Environment]::NewLine)
    $result
}
function Source([string]$directory,[string]$annotation = 'Det') {
    $task = [Enum]::Parse($taskType,$annotation)
    $optionsType.GetConstructors()[0].Invoke([object[]]@("$directory\images","$directory\labels",'',$task,$true,$false,$false))
}
function Export-Split([object[]]$sources,[int]$seed = 42,[double]$fraction = 0.7,$progress=$null,
                      [Threading.CancellationToken]$cancel=[Threading.CancellationToken]::None,[switch]$Strict,[switch]$Change,[string]$Scope) {
    $typed = [Array]::CreateInstance($optionsType,$sources.Length)
    for ($i=0; $i -lt $sources.Length; $i++) { $typed.SetValue($sources[$i].PSObject.BaseObject,$i) }
    $settings = $settingsType.GetConstructors()[0].Invoke([object[]]@($output.PSObject.BaseObject,$fraction,$seed))
    if ($Strict -or $Scope) {
        if ($Strict) { $settings.OriginalsOnly=$true } else { $settings.Scope=$Scope }
        $plan=$splitApi.DeclaringType.GetMethod('Preview',[Reflection.BindingFlags]'Static,NonPublic').Invoke($null,[object[]]@($typed.PSObject.BaseObject,$settings.PSObject.BaseObject,$null,$cancel))
        Assert ($plan.Text -match '训练' -and $plan.Text -match '验证') 'Missing preview counts'
        $settingsType.GetProperty('ExpectedFingerprint',[Reflection.BindingFlags]'Instance,NonPublic').SetValue($settings,$plan.Fingerprint)
        if ($Change) { Add-Content -LiteralPath "$duplicate\labels\同字节.txt" -Value '' }
    }
    $splitApi.Invoke($null,[object[]]@($typed.PSObject.BaseObject,$settings.PSObject.BaseObject,$progress.PSObject.BaseObject,$cancel))
}
function Reject-Export([scriptblock]$action,[string]$message) {
    $before = @(Get-ChildItem -LiteralPath $output -Force).Count
    $matched = $false
    try { $null = & $action }
    catch { $matched = $_.Exception.GetBaseException().Message -match $message }
    Assert ($matched -and @(Get-ChildItem -LiteralPath $output -Force).Count -eq $before) "Expected clean rejection for $message"
}
function Rows([string]$directory) {
    Get-Content -LiteralPath "$directory\split-manifest.jsonl" | ConvertFrom-Json
}
function Assert-Disjoint($records) {
    foreach ($property in 'group','sha256') {
        foreach ($group in ($records | Group-Object -Property $property)) {
            Assert (@($group.Group.split | Sort-Object -Unique).Count -eq 1) "Leakage across splits for $property $($group.Name)"
        }
    }
    foreach ($property in 'originalSha256','originalImage') {
        foreach ($group in ($records | Group-Object -Property { $_.origin.$property })) {
            Assert (@($group.Group.split | Sort-Object -Unique).Count -eq 1) "Leakage across splits for $property $($group.Name)"
        }
    }
}

$raw = Join-Path $run '原图'
$tiles = Join-Path $run '裁片'
$augmented = Join-Path $run '二级增强'
$duplicate = Join-Path $run '重命名原图'
foreach ($root in $raw,$tiles,$augmented,$duplicate) {
    $null = New-Item -ItemType Directory -Path "$root\images","$root\labels"
}
Set-Content -LiteralPath "$raw\class_info.json" '{"class_ids":[7,42],"class_names":["刮痕: A","目标 # B"]}'
for ($i=0; $i -le 8; $i++) {
    $folder = if ($i % 2 -eq 0) { '上层' } else { '下层' }
    $stem = "工件-$([math]::Floor($i/2))"
    foreach ($root in $raw,$tiles,$augmented) {
        $null = New-Item -ItemType Directory -Force -Path "$root\images\$folder","$root\labels\$folder"
    }
    $image = "$raw\images\$folder\$stem.png"
    $label = "$raw\labels\$folder\$stem.txt"
    Paint $image $i
    if ($i -eq 8) { continue }
    [string[]]$rows = @()
    if ($i -ne 7) { $rows = '7 0.34 0.33 0.24 0.25','42 0.77 0.69 0.20 0.22' }
    [IO.File]::WriteAllLines($label,$rows,$utf8)
    $null = Worker @('op','tile','task','Det','image',$image,'label',$label,
        'outImages',"$tiles\images\$folder",'outLabels',"$tiles\labels\$folder",
        'width','64','height','56','strideX','48','strideY','48','minArea','1','keepEmpty','1')
    $rootHash = (Get-FileHash -LiteralPath $image).Hash.ToLowerInvariant()
    $tileFiles = @(Get-ChildItem -LiteralPath "$tiles\images\$folder" -Filter "$($stem)_*.png")
    Assert ($tileFiles.Count -eq 4) 'Expected four crop pairs.'
    foreach ($tile in $tileFiles) {
        $tileLabel = "$tiles\labels\$folder\$($tile.BaseName).txt"
        $origin = (Get-Content -LiteralPath "$($tile.FullName).origin.tsv").Split([char]9)
        Assert ($origin[1] -eq $rootHash -and $origin[2] -eq $image -and $origin[4] -eq 'tile') 'Wrong root recorded for crop.'
        $null = Worker @('op','augment','task','Det','image',$tile.FullName,'label',$tileLabel,
            'outImages',"$augmented\images\$folder",'outLabels',"$augmented\labels\$folder",
            'count','1','seed','17','minArea','1','keepEmpty','1',
            'rotate','0','perspective','0','shift','0','flip','1','flipRate','1',
            'brightness','0','contrast','0','noise','0','cutout','0')
        $children = @(Get-ChildItem -LiteralPath "$augmented\images\$folder" -Filter "$($tile.BaseName)*.png" |
            Where-Object { $_.BaseName -eq $tile.BaseName -or $_.BaseName -match ('^' + [regex]::Escape($tile.BaseName) + '_aug1(_empty)?$') })
        Assert ($children.Count -eq 1) 'Expected one augmented result or retained empty crop.'
        $origin = (Get-Content -LiteralPath "$($children[0].FullName).origin.tsv").Split([char]9)
        if ($origin[4] -eq 'augment' -and !(Test-Path "$run\recrop")) {
            $null = New-Item -Type Directory "$run\recrop\images","$run\recrop\labels"
            $null = Worker @('op','tile','task','Det','image',$children[0].FullName,'label',"$augmented\labels\$folder\$($children[0].BaseName).txt",
                'outImages',"$run\recrop\images",'outLabels',"$run\recrop\labels",'width','64','height','56','strideX','48','strideY','48','minArea','1','keepEmpty','1')
            Assert ((Get-Content "$run\recrop\images\*.origin.tsv") -match 'augment$') 'Augmented crop classified as plain tile'
        }
        Assert ($origin[1] -eq $rootHash -and $origin[2] -eq $image -and $origin[3] -eq $tile.FullName -and
            $origin[4] -in 'augment','augment-copy') 'Crop-to-augmentation ancestry was lost.'
    }
}

$original = "$raw\images\上层\工件-0.png"
Copy-Item -LiteralPath $original -Destination "$duplicate\images\同字节.png"
Copy-Item -LiteralPath "$raw\labels\上层\工件-0.txt" -Destination "$duplicate\labels\同字节.txt"
# 保留同一路径的旧派生版本，同时测试重编码后的原图仍与它们同组。
$edited = "$raw\images\上层\重编码.png"
Paint $edited 15
[IO.File]::Move($edited,$original,$true)
$sources = @((Source $raw),(Source $tiles),(Source $augmented),(Source $duplicate))
foreach ($scope in 'Tiles','OriginalsAndTiles','All') {
    $sample = Export-Split $sources -Scope $scope
    $records = @(Rows $sample.Directory)
    Assert-Disjoint $records
    $meta = Get-Content "$($sample.Directory)\split-summary.json" -Raw | ConvertFrom-Json
    Assert ($meta.validationScope -eq $scope -and $meta.excluded+$records.Count -eq 73) 'Scope or count mismatch'
    $ops = @($records | Where-Object split -eq val | ForEach-Object {$_.origin.operation} | Sort-Object -Unique)
    if ($scope -eq 'All') {
        Assert ($meta.excluded -eq 0 -and $ops -contains 'original' -and $ops -contains 'tile') 'Full groups lost samples'
        continue
    }
    $expected = @{Tiles='tile';OriginalsAndTiles='original,tile'}
    Assert (($ops -join ',') -eq $expected[$scope]) "Unexpected validation operations $scope $ops"
}
Reject-Export { Export-Split @($sources[0]) -Scope Tiles } '验证集需要'
$strictExport = Export-Split $sources -Strict
$strictRows = @(Rows $strictExport.Directory)
Assert-Disjoint $strictRows
$summary=Get-Content "$($strictExport.Directory)\split-summary.json" -Raw | ConvertFrom-Json
Assert ($summary.OriginalsOnly -and $summary.excluded -gt 0 -and $summary.excluded+$strictRows.Count -eq 73) 'Derived validation leakage or wrong exclusion count'
Assert (@($strictRows | Where-Object { $_.split -eq 'val' -and $_.origin.operation -ne 'original' }).Count -eq 0) 'Derived sample in validation'
Reject-Export { Export-Split @($sources[1],$sources[2]) -Strict } '验证集需要'
Reject-Export { Export-Split $sources -Strict -Change } '预览后输入'
Write-Host "ORIGINALS ONLY: train $($summary.train.images) val $($summary.val.images) excluded $($summary.excluded)"
$first = Export-Split $sources
$again = Export-Split $sources
$different = Export-Split $sources -seed 907
$records = @(Rows $first.Directory)
Assert ($records.Count -eq 73 -and $first.TrainGroups -eq 6 -and $first.ValidationGroups -eq 2 -and
    $first.SkippedUnlabeled -eq 1) 'Unexpected ratio, member count or skipped unlabeled count.'
Assert-Disjoint $records
Assert ((Get-FileHash -LiteralPath "$($first.Directory)\split-manifest.jsonl").Hash -eq
    (Get-FileHash -LiteralPath "$($again.Directory)\split-manifest.jsonl").Hash) 'Fixed seed did not reproduce assignments.'
$reordered = Export-Split @($sources[3],$sources[2],$sources[0],$sources[1])
$membership = $records | ForEach-Object { "$($_.sourceImage):$($_.split)" }
$reorderedMembership = Rows $reordered.Directory | ForEach-Object { "$($_.sourceImage):$($_.split)" }
Assert (!(Compare-Object $membership $reorderedMembership)) 'Source order changed the seeded grouping.'
$groupMembership = $records | ForEach-Object { "$($_.group):$($_.split)" } | Sort-Object -Unique
$differentMembership = Rows $different.Directory | ForEach-Object { "$($_.group):$($_.split)" } | Sort-Object -Unique
Assert ($null -ne (Compare-Object $groupMembership $differentMembership)) 'Different seeds did not change membership.'
foreach ($row in $records) {
    Assert ((Get-FileHash -LiteralPath (Join-Path $first.Directory $row.image)).Hash.ToLowerInvariant() -eq $row.sha256) 'Export modified image bytes.'
    Assert (Test-Path -LiteralPath (Join-Path $first.Directory ($row.image + '.origin.tsv'))) 'Portable origin record is missing.'
}
Assert (@($records | Where-Object { (Get-Item -LiteralPath (Join-Path $first.Directory $_.label)).Length -eq 0 }).Count -ge 3) 'Saved negatives were not preserved.'
$reExported = Export-Split @((Source $first.Directory))
Assert ($reExported.TrainGroups + $reExported.ValidationGroups -eq 8) 'Group identity was lost on re-export.'
$static = [Reflection.BindingFlags]'Static,NonPublic'
$tileDataset = $assembly.GetType('DataEnhance.Annotations.AnnotationDataset').GetMethod('Open',$static).
    Invoke($null,[object[]]@($sources[1].PSObject.BaseObject))
$format = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.ExportFormat'),'Yolo')
$exportSettings = $assembly.GetType('DataEnhance.Annotations.ExportOptions').GetConstructors()[0].
    Invoke([object[]]@($format,$output.PSObject.BaseObject,$false,$true))
$copied = $assembly.GetType('DataEnhance.Annotations.AnnotationExporter').GetMethod('Export',$static).
    Invoke($null,[object[]]@($tileDataset.PSObject.BaseObject,$null,$exportSettings.PSObject.BaseObject))
$sidecars = @(Get-ChildItem -LiteralPath "$($copied.Directory)\images" -File -Recurse -Filter '*.origin.tsv')
Assert ($sidecars.Count -eq 32) 'The ordinary image export dropped provenance files.'

$legacy = Join-Path $run '旧裁片'
$null = New-Item -ItemType Directory -Path "$legacy\images","$legacy\labels"
Copy-Item -LiteralPath "$duplicate\images\同字节.png" -Destination "$legacy\images\旧_x0_y0.png"
Copy-Item -LiteralPath "$duplicate\labels\同字节.txt" -Destination "$legacy\labels\旧_x0_y0.txt"
Reject-Export { Export-Split @($sources[0],(Source $legacy)) } '缺少来源记录'
$unverified = Join-Path $run '旧裁片二级增强'
$null = New-Item -ItemType Directory -Path "$unverified\images","$unverified\labels"
$null = Worker @('op','augment','task','Det','image',"$legacy\images\旧_x0_y0.png",'label',"$legacy\labels\旧_x0_y0.txt",
    'outImages',"$unverified\images",'outLabels',"$unverified\labels",'count','1','minArea','1')
Reject-Export { Export-Split @($sources[0],(Source $unverified)) } '来源未知'
Set-Content -LiteralPath "$legacy\images\旧_x0_y0.png.origin.tsv" 'invalid'
Reject-Export { Export-Split @($sources[0],(Source $legacy)) } '来源记录无效'
Reject-Export { Export-Split @($sources[3]) } '至少需要两个独立原图组'
$stop = [Threading.CancellationTokenSource]::new()
try {
    $cancelType = $cancelOpenType.MakeGenericType($progressType)
    $progress = [Activator]::CreateInstance($cancelType,[object[]]@($stop))
    Reject-Export { Export-Split $sources -progress $progress -cancel $stop.Token } 'cancel|取消'
    Assert $stop.Token.IsCancellationRequested 'The cancellation checkpoint was not hit.'
} finally { $stop.Dispose() }
Write-Host "REPRODUCIBLE AND DISJOINT: $($first.TrainImages)/$($first.ValidationImages) images, $($first.TrainGroups)/$($first.ValidationGroups) groups"

$exports = @{ detect = $first }
foreach ($kind in 'Seg','Obb') {
    $root = Join-Path $run $kind
    $null = New-Item -ItemType Directory -Path "$root\images","$root\labels"
    Copy-Item -LiteralPath "$raw\class_info.json" -Destination "$root\class_info.json"
    for ($i=0; $i -lt 6; $i++) {
        Paint "$root\images\$i.png" $i
        $line = if ($kind -eq 'Seg') { '7 0.20 0.20 0.50 0.20 0.40 0.55 0.23 0.55' } else { '42 0.5 0.5 0.40 0.26 0.35' }
        Set-Content -LiteralPath "$root\labels\$i.txt" $line
    }
    $export = Export-Split @((Source $root $kind)) -fraction 0.5
    $expected = if ($kind -eq 'Seg') { '0' } else { '1' }
    foreach ($row in (Rows $export.Directory)) {
        $label = Get-Content -LiteralPath (Join-Path $export.Directory $row.label)
        Assert ($label.Split()[0] -eq $expected -and $label.Split().Length -eq 9) "Incorrect $kind geometry or class mapping."
    }
    $exports[$(if ($kind -eq 'Seg') { 'segment' } else { 'obb' })] = $export
}
if ($Python) {
    $pythonPath = (Resolve-Path -LiteralPath $Python).Path
    $env:YOLO_CONFIG_DIR = Join-Path $run 'yolo-config'
    $env:YOLO_AUTOINSTALL = 'false'
    $env:YOLO_OFFLINE = 'true'
    $env:PYTHONDONTWRITEBYTECODE = '1'
    $env:PYTHONIOENCODING = 'utf-8'
    $portable = Join-Path $run '移动后'
    $null = New-Item -ItemType Directory -Path $portable
    foreach ($kind in 'detect','segment','obb') {
        $origin = [IO.Path]::GetFullPath($exports[$kind].Directory)
        $destination = [IO.Path]::GetFullPath((Join-Path $portable $kind))
        $prefix = [IO.Path]::GetFullPath($run) + [IO.Path]::DirectorySeparatorChar
        Assert ($origin.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) -and
            $destination.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) 'Move must stay inside the test fixture.'
        [IO.Directory]::Move($origin,$destination)
        $training = @()
        if ($Train) { $training += '--train' }
        & $pythonPath (Join-Path $PSScriptRoot 'yolo_training_split_check.py') $destination $kind @training
        Assert ($LASTEXITCODE -eq 0) "Ultralytics validation failed for $kind."
    }
}
Write-Host "TRAINING SPLIT CHECKS PASSED: $run"
