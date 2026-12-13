#Requires -Version 7.6
param(
    [ValidateSet('SAM2.1-Tiny','SAM2.1-Small','SlimSAM')][string]$ModelName = 'SAM2.1-Tiny',
    [ValidateSet('Touching','TinyTouching','Rectangle')][string[]]$Scenarios = @('Touching','TinyTouching'),
    [ValidateSet('Det','Seg','Obb')][string]$AnnotationType = 'Seg',
    [string]$AppDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release'),
    [ValidateRange(1,20)][int]$Repeats = 6,
    [switch]$Baseline
)
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run with pwsh -Sta.' }
$bin = (Resolve-Path -LiteralPath $AppDirectory).Path
[AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$bin)
$desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet/shared/Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($dll in 'WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll))
}
$null = [Runtime.InteropServices.NativeLibrary]::Load((Join-Path $bin 'onnxruntime.dll'))
$null = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'Microsoft.ML.OnnxRuntime.dll'))
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'DataEnhance.dll'))
$app = [Activator]::CreateInstance($assembly.GetType('DataEnhance.App'))
$app.InitializeComponent()
[Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new())
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
public static class PromptRaster {
    public static double IoU(double[] coordinates, int[] boxes) {
        if (coordinates.Length < 6) return 0;
        int[] bounds = { boxes[0], boxes[1], boxes[0] + boxes[2], boxes[1] + boxes[3] };
        for (int i=0; i<coordinates.Length; i+=2) {
            bounds[0] = Math.Min(bounds[0], (int)Math.Floor(coordinates[i]));
            bounds[1] = Math.Min(bounds[1], (int)Math.Floor(coordinates[i+1]));
            bounds[2] = Math.Max(bounds[2], (int)Math.Ceiling(coordinates[i]));
            bounds[3] = Math.Max(bounds[3], (int)Math.Ceiling(coordinates[i+1]));
        }
        for (int i=0; i<boxes.Length; i+=4) {
            bounds[0] = Math.Min(bounds[0], boxes[i]); bounds[1] = Math.Min(bounds[1], boxes[i+1]);
            bounds[2] = Math.Max(bounds[2], boxes[i]+boxes[i+2]); bounds[3] = Math.Max(bounds[3], boxes[i+1]+boxes[i+3]);
        }
        int overlap=0, union=0;
        for (int y=bounds[1]; y<bounds[3]; y++)
        for (int x=bounds[0]; x<bounds[2]; x++) {
            bool expected=false, actual=false;
            for (int i=0; i<boxes.Length; i+=4)
                expected |= x>=boxes[i] && y>=boxes[i+1] && x<boxes[i]+boxes[i+2] && y<boxes[i+1]+boxes[i+3];
            for (int i=0, j=coordinates.Length-2; i<coordinates.Length; j=i,i+=2) {
                double yi=coordinates[i+1], yj=coordinates[j+1];
                if ((yi>y+.5)!=(yj>y+.5) && x+.5 < coordinates[i]+(y+.5-yi)*(coordinates[j]-coordinates[i])/(yj-yi))
                    actual=!actual;
            }
            if (expected || actual) union++;
            if (expected && actual) overlap++;
        }
        return union==0 ? 0 : overlap/(double)union;
    }
}
'@
$run = Join-Path $PSScriptRoot ('bench_sam_prompts_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff') + "_$PID")
$env:DATAENHANCE_USER_DIR = Join-Path $run 'user'
$null = New-Item -ItemType Directory -Path $run
$samples = [Collections.Generic.List[object]]::new()
$instance = [Reflection.BindingFlags]'Instance,NonPublic'
$static = [Reflection.BindingFlags]'Static,NonPublic'
$task = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTask'),$AnnotationType)
$tool = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTool'),'Smart')
$datasetType = $assembly.GetType('DataEnhance.Annotations.AnnotationDataset')
$optionsType = $assembly.GetType('DataEnhance.Annotations.AnnotationOptions')
$modelType = $assembly.GetType('DataEnhance.Annotations.PointPromptModel')
$constructor = $modelType.GetConstructors($instance) | Where-Object { $_.GetParameters().Count -eq 1 }
$modelFolder = Join-Path $bin "Models\$ModelName"

function Paint([Drawing.Graphics]$canvas,[Drawing.Brush]$brush,[int[]]$boxes) {
    for ($k=0; $k -lt $boxes.Count; $k+=4) {
        $canvas.FillRectangle($brush,$boxes[$k],$boxes[$k+1],$boxes[$k+2],$boxes[$k+3])
    }
}
function Wait-Candidate([Threading.Tasks.Task]$navigation = $null) {
    $frame = [Windows.Threading.DispatcherFrame]::new()
    $clock = [Windows.Threading.DispatcherTimer]::new([Windows.Threading.DispatcherPriority]::ApplicationIdle)
    $clock.Interval = [TimeSpan]::FromMilliseconds(5)
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    $clock.Add_Tick({
        if ((!$busy.GetValue($smart) -and !$ready.GetValue($smart) -and !$settle.GetValue($smart).IsEnabled -and
            (!$navigation -or $navigation.IsCompleted)) -or
            [DateTime]::UtcNow -ge $deadline) { $frame.Continue = $false }
    })
    try { $clock.Start(); [Windows.Threading.Dispatcher]::PushFrame($frame) }
    finally { $clock.Stop() }
    if ([DateTime]::UtcNow -ge $deadline) { throw 'Timed out waiting for the model or contour worker.' }
    if ($navigation) { [void]$navigation.GetAwaiter().GetResult() }
}
function Position([double]$x,[double]$y) {
    [Windows.Point]::new(($canvas.ActualWidth-$width*$scale)/2+$x*$scale,($canvas.ActualHeight-$height*$scale)/2+$y*$scale)
}
function Record-Candidate([string]$step,[int]$iteration,[double]$elapsed) {
    $points = $proposal.GetValue($smart)
    $iou = 0.0
    if ($points) {
        $coordinates = [double[]]@($points | ForEach-Object { $_.X; $_.Y })
        $iou = [PromptRaster]::IoU($coordinates,$truth)
    }
    $row = [pscustomobject]@{Scenario=$scenario; Model=$ModelName; Task=$AnnotationType; Step=$step; Iteration=$iteration
        Milliseconds=[math]::Round($elapsed,2); IoU=[math]::Round($iou,5); Points=$points.Count}
    $samples.Add($row)
    return $row
}

try {
    foreach ($scenario in $Scenarios) {
        $folder = Join-Path $run $scenario
        $images = Join-Path $folder 'images'
        $null = New-Item -ItemType Directory -Path $images
        $local = $scenario -ne 'Rectangle'
        switch ($scenario) {
            'Touching' {
                $width=480; $height=320
                $truth=110,100,62,72; $other=172,108,75,56
                $seed=138.5,127.5; $negative=217.5,135.5; $extra=153.5,152.5
            }
            'TinyTouching' {
                $width=4096; $height=3072
                $truth=2921,1771,6,24,2921,1789,18,6; $other=2939,1779,28,17
                $seed=2924.5,1781.5; $negative=2952.5,1785.5; $extra=2933.5,1792.5
            }
            default {
                $width=480; $height=320
                $truth=110,72,190,130; $other=@()
                $seed=195.5,124.5; $negative=315.5,125.5; $extra=259.5,174.5
            }
        }
        $file = Join-Path $images '01_目标.png'
        $bitmap = [Drawing.Bitmap]::new($width,$height)
        try {
            $drawing = [Drawing.Graphics]::FromImage($bitmap)
            $neighbor = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(249,156,5))
            try {
                $drawing.Clear([Drawing.Color]::DarkSlateGray)
                if ($scenario -eq 'TinyTouching') { $drawing.FillRectangle([Drawing.Brushes]::DimGray,640,420,3000,2100) }
                Paint $drawing ([Drawing.Brushes]::Orange) $truth
                Paint $drawing $neighbor $other
            } finally { $neighbor.Dispose(); $drawing.Dispose() }
            $bitmap.Save($file,[Drawing.Imaging.ImageFormat]::Png)
        } finally { $bitmap.Dispose() }
        Copy-Item -LiteralPath $file -Destination (Join-Path $images '02_另一张.png')
        $window = [Activator]::CreateInstance($assembly.GetType('DataEnhance.MainWindow'))
        $editor = $window.FindName('_annotationEditor')
        $canvas = $editor.FindName('Surface')
        $editorType = $editor.GetType()
        $canvasType = $canvas.GetType()
        $content = $window.Content
        $window.Content = $null
        $view = [Windows.Controls.Border]::new()
        $view.Child = $content
        $viewport = [Windows.Size]::new(1250,770)
        $view.Measure($viewport)
        $view.Arrange([Windows.Rect]::new($viewport))
        $view.UpdateLayout()
        $options = $optionsType.GetConstructors()[0].Invoke([object[]]@($images.PSObject.BaseObject,'','',$task,$true,$false,$false))
        $dataset = $datasetType.GetMethod('Open',$static).Invoke($null,[object[]]@($options.PSObject.BaseObject))
        $editorType.GetField('_dataset',$instance).SetValue($editor,$dataset)
        $editor.FindName('ImageList').ItemsSource = $datasetType.GetProperty('Images',$instance).GetValue($dataset)
        $loaded = $editorType.GetMethod('ReadImage',$static).Invoke($null,[object[]]@($dataset.PSObject.BaseObject,[int]0))
        $editorType.GetMethod('SetImage',$instance).Invoke($editor,[object[]]@([int]0,$loaded.PSObject.BaseObject))
        $model = $constructor.Invoke([object[]]@($modelFolder.PSObject.BaseObject))
        $smart = $editorType.GetField('_smart',$instance).GetValue($editor)
        $smartType = $smart.GetType()
        $busy = $smartType.GetField('_running',$instance)
        $ready = $smartType.GetField('_ready',$instance)
        $settle = $smartType.GetField('_settle',$instance)
        $proposal = $smartType.GetField('_proposal',$instance)
        $promptState = $editorType.GetField('_smartPrompts',$instance)
        try {
            $smartType.GetMethod('SetModel',$instance).Invoke($smart,[object[]]@($model.PSObject.BaseObject))
            $editorType.GetMethod('SetTool',$instance).Invoke($editor,[object[]]@($tool,$false))
            $editor.FindName('SmallTarget').IsChecked = $local
            if (!$Baseline) {
                $editor.FindName('SmartMultiPrompt').IsChecked = $true
                $editorType.GetMethod('SmartMultiPrompt_Click',$instance).Invoke($editor,[object[]]@($null,$null))
            }
            $view.UpdateLayout()
            $scale = [Math]::Min(($canvas.ActualWidth-28)/$width,($canvas.ActualHeight-28)/$height)
            $watch = [Diagnostics.Stopwatch]::new()
            $label = Join-Path $folder 'labels\01_目标.txt'
            if (!$Baseline) {
                $canvasType.GetMethod('PromptAt',$instance).Invoke($canvas,[object[]]@((Position @negative),$false))
                if ($promptState.GetValue($editor).Count -ne 0) { throw 'A background point started a contour.' }
            }
            for ($i=1; $i -le $Repeats; $i++) {
                $watch.Restart()
                if ($Baseline) {
                    $null = $smartType.GetMethod('Reset',$instance).Invoke($smart,$null)
                    $canvasType.GetMethod('UpdatePointer',$instance).Invoke($canvas,[object[]]@((Position @seed)))
                } else {
                    $editorType.GetMethod('ResetSmartPrompts',$instance).Invoke($editor,$null)
                    $canvasType.GetMethod('PromptAt',$instance).Invoke($canvas,[object[]]@((Position @seed),$true))
                }
                Wait-Candidate
                $initial = Record-Candidate '初始候选' $i $watch.Elapsed.TotalMilliseconds
                if (!$initial.Points) { throw $editor.FindName('Notice').Text }
                if ($Baseline) { continue }
                $canvasType.GetMethod('PromptAt',$instance).Invoke($canvas,[object[]]@((Position @seed),$true))
                $canvasType.GetMethod('PromptAt',$instance).Invoke($canvas,[object[]]@((Position @seed),$false))
                if ($promptState.GetValue($editor).Count -ne 1) { throw 'A duplicate or conflicting pixel changed the prompt set.' }
                $watch.Restart()
                $canvasType.GetMethod('PromptAt',$instance).Invoke($canvas,[object[]]@((Position @negative),$false))
                Wait-Candidate
                $corrected = Record-Candidate '追加背景点' $i $watch.Elapsed.TotalMilliseconds
                if (!$corrected.Points) { throw "$scenario did not produce a refined mask: $($editor.FindName('Notice').Text)" }
                if ($local -and $AnnotationType -eq 'Seg' -and
                    ($corrected.IoU -lt 0.85 -or $corrected.IoU - $initial.IoU -lt 0.25)) {
                    throw "$scenario correction failed the expected overlap improvement."
                }
                $correctedShape = $proposal.GetValue($smart)
                $watch.Restart()
                $canvasType.GetMethod('PromptAt',$instance).Invoke($canvas,[object[]]@((Position @extra),$true))
                Wait-Candidate
                $extraResult = Record-Candidate '追加前景点' $i $watch.Elapsed.TotalMilliseconds
                if (!$extraResult.Points) { throw "$scenario did not retain both foreground points." }
                $watch.Restart()
                $editorType.GetMethod('UndoPrompt',$instance).Invoke($editor,$null)
                Wait-Candidate
                $undone = Record-Candidate '撤回前景点' $i $watch.Elapsed.TotalMilliseconds
                $restoredShape = $proposal.GetValue($smart)
                if ($undone.Points -ne $corrected.Points) { throw 'Undo did not restore the prior contour.' }
                for ($k=0; $k -lt $restoredShape.Count; $k++) {
                    if ($restoredShape[$k] -ne $correctedShape[$k]) { throw 'Undo changed an earlier contour vertex.' }
                }
                if ($editor.FindName('ShapeList').Items.Count -ne 0 -or (Test-Path -LiteralPath $label)) {
                    throw 'Prompt iteration wrote an annotation before acceptance.'
                }
            }
            if (!$Baseline) {
                $view.UpdateLayout()
                $capture = [Windows.Media.Imaging.RenderTargetBitmap]::new(1250,770,96,96,[Windows.Media.PixelFormats]::Pbgra32)
                $capture.Render($view)
                $png = [Windows.Media.Imaging.PngBitmapEncoder]::new()
                $png.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($capture))
                $stream = [IO.File]::Create((Join-Path $folder 'refined.png'))
                try { $png.Save($stream) } finally { $stream.Dispose() }
                $editorType.GetMethod('AcceptRefinedPrompt',$instance).Invoke($editor,$null)
                if ($editor.FindName('ShapeList').Items.Count -ne 1 -or !$editorType.GetMethod('SaveCurrent',$instance).Invoke($editor,$null)) {
                    throw 'Refined contour could not be accepted and saved.'
                }
                $native = & (Join-Path $bin 'VisionWorker.exe') op preview task $AnnotationType image $file label $label preview "$folder\preview.png"
                if ($LASTEXITCODE -ne 0 -or 'OBJECTS 1' -notin $native) { throw "Refined label failed native round trip: $native" }
                if ($promptState.GetValue($editor).Count -ne 0) { throw 'Accept left active prompt points.' }
                $canvasType.GetMethod('PromptAt',$instance).Invoke($canvas,[object[]]@((Position @seed),$true))
                $canvasType.GetMethod('PromptAt',$instance).Invoke($canvas,[object[]]@((Position @negative),$false))
                $navigation = $editorType.GetMethod('Navigate',$instance).Invoke($editor,[object[]]@([int]1))
                Wait-Candidate $navigation
                if ($editorType.GetField('_imageIndex',$instance).GetValue($editor) -ne 1 -or
                    $proposal.GetValue($smart) -or $promptState.GetValue($editor).Count -ne 0) {
                    throw 'A pending prompt result survived image replacement.'
                }
            }
        } finally { $model.Dispose() }
    }
} finally {
    $samples | Export-Csv -LiteralPath (Join-Path $run 'samples.csv') -Encoding utf8
    Write-Host "SAM PROMPT MEASUREMENTS: $run"
}
