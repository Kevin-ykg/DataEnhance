#Requires -Version 7.6
param(
    [Parameter(Mandatory)][string]$YoloModel,
    [Parameter(Mandatory)][string]$YoloImage,
    [string]$AppDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release'),
    [ValidateRange(6,60)][int]$Repeats = 6,
    [ValidateRange(0,5000)][int]$DwellMs = 250,
    [switch]$Forward4K
)
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run with pwsh -Sta.' }
$output = (Resolve-Path -LiteralPath $AppDirectory).Path
$modelPath = (Resolve-Path -LiteralPath $YoloModel).Path
$example = Get-Item -LiteralPath $YoloImage
$run = Join-Path $PSScriptRoot ('bench_annotation_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff') + "_$PID")
$env:DATAENHANCE_USER_DIR=Join-Path $run 'user'
$null = New-Item -ItemType Directory -Path "$run\large","$run\yolo","$run\sam"
[AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$output)
$desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet/shared/Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($dll in 'WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll))
}
$null = [Runtime.InteropServices.NativeLibrary]::Load((Join-Path $output 'onnxruntime.dll'))
$null = [Reflection.Assembly]::LoadFrom((Join-Path $output 'Microsoft.ML.OnnxRuntime.dll'))
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $output 'DataEnhance.dll'))
$app = [Activator]::CreateInstance($assembly.GetType('DataEnhance.App'))
$app.InitializeComponent()
[Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new())

Add-Type -AssemblyName System.Drawing
$large = [Drawing.Bitmap]::new(4096,3072)
$small = [Drawing.Bitmap]::new(480,320)
try {
    foreach ($bitmap in $large,$small) {
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.Clear([Drawing.Color]::DarkSlateGray)
            $graphics.FillRectangle([Drawing.Brushes]::Orange,110,72,190,130)
        } finally { $graphics.Dispose() }
    }
    $large.Save("$run\large\00.jpg",[Drawing.Imaging.ImageFormat]::Jpeg)
    $small.Save("$run\sam\00.png",[Drawing.Imaging.ImageFormat]::Png)
} finally { $large.Dispose(); $small.Dispose() }
$last=if($Forward4K){$Repeats}else{1}
foreach($number in 1..$last) {
    Copy-Item -LiteralPath "$run\large\00.jpg" -Destination ("$run\large\{0:D2}.jpg" -f $number)
}
Copy-Item -LiteralPath "$run\sam\00.png" -Destination "$run\sam\01.png"
foreach ($index in 0,1) { Copy-Item -LiteralPath $example.FullName -Destination "$run\yolo\$index$($example.Extension)" }

$window = [Activator]::CreateInstance($assembly.GetType('DataEnhance.MainWindow'))
$editor = $window.FindName('_annotationEditor')
$surface = $editor.FindName('Surface')
$notice = $editor.FindName('Notice')
$view = [Windows.Controls.Border]::new()
$content = $window.Content
$window.Content = $null
$view.Child = $content
$viewport = [Windows.Size]::new(1250,770)
$view.Measure($viewport)
$view.Arrange([Windows.Rect]::new($viewport))
$view.UpdateLayout()
$capture = [Windows.Media.Imaging.RenderTargetBitmap]::new(1250,770,96,96,[Windows.Media.PixelFormats]::Pbgra32)
$instance = [Reflection.BindingFlags]'Instance,NonPublic'
$static = [Reflection.BindingFlags]'Static,NonPublic'
$editorType = $editor.GetType()
$optionsType = $assembly.GetType('DataEnhance.Annotations.AnnotationOptions')
$datasetType = $assembly.GetType('DataEnhance.Annotations.AnnotationDataset')
$task = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTask'),'Det')
$toolType = $assembly.GetType('DataEnhance.Annotations.AnnotationTool')
$samples = [Collections.Generic.List[object]]::new()
$watch = [Diagnostics.Stopwatch]::new()

function Wait-Dispatcher([scriptblock]$Done) {
    if (& $Done) { return }
    $frame = [Windows.Threading.DispatcherFrame]::new()
    $timer = [Windows.Threading.DispatcherTimer]::new([Windows.Threading.DispatcherPriority]::ApplicationIdle)
    $timer.Interval = [TimeSpan]::FromMilliseconds(5)
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    $timer.Add_Tick({ if ((& $Done) -or $deadline.Elapsed.TotalSeconds -ge 90) { $frame.Continue = $false } })
    try { $timer.Start(); [Windows.Threading.Dispatcher]::PushFrame($frame) }
    finally { $timer.Stop() }
    if (!(& $Done)) { throw "Benchmark timed out. $($notice.Text)" }
}

function Setup-Dataset([string]$directory) {
    $options = $optionsType.GetConstructors()[0].Invoke([object[]]@($directory,'','',$task,$true,$false,$false))
    $dataset = $datasetType.GetMethod('Open',$static).Invoke($null,[object[]]@($options.PSObject.BaseObject))
    $editorType.GetField('_dataset',$instance).SetValue($editor,$dataset)
    $editor.FindName('ImageList').ItemsSource = $datasetType.GetProperty('Images',$instance).GetValue($dataset)
    $image = $editorType.GetMethod('ReadImage',$static).Invoke($null,[object[]]@($dataset.PSObject.BaseObject,[int]0))
    $editorType.GetMethod('SetImage',$instance).Invoke($editor,[object[]]@([int]0,$image.PSObject.BaseObject))
}

function Render-Frame {
    $view.UpdateLayout()
    $capture.Clear()
    $capture.Render($view)
}

function Save-ReviewFrame([Windows.Media.Imaging.BitmapSource]$bitmap,[string]$name) {
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.File]::Create((Join-Path $run $name))
    try { $encoder.Save($stream) } finally { $stream.Dispose() }
}

function Record-Sample([string]$name,[int]$iteration,[double]$ms) {
    $samples.Add([pscustomobject]@{Metric=$name; Iteration=$iteration; Milliseconds=[math]::Round($ms,3)})
}

function Wait-Dwell {
    if ($DwellMs -gt 0) {
        $pause = [Threading.Tasks.Task]::Delay($DwellMs)
        Wait-Dispatcher { $pause.IsCompleted }
    }
}

$yolo = $null
$sam = $null
try {
    Setup-Dataset "$run\large"
    $prefetch = $editorType.GetMethod('PrefetchAdjacent',$instance)
    if ($prefetch) { $prefetch.Invoke($editor,[object[]]@([int]1)) }
    Render-Frame
    $cacheHits=0
    for ($i=1; $i -le $Repeats; $i++) {
        Wait-Dwell
        $pendingPhoto=$editorType.GetField('_prefetch',$instance).GetValue($editor)
        $hit=$pendingPhoto -and $pendingPhoto.Work.IsCompletedSuccessfully -and $null -ne $pendingPhoto.Work.Result
        if ($hit){$cacheHits++}
        $destination=if($Forward4K){$i}else{$i % 2}
        $watch.Restart()
        $nav = $editorType.GetMethod('Navigate',$instance).Invoke($editor,[object[]]@([int]$destination))
        Wait-Dispatcher { $nav.IsCompleted }
        $null = $nav.GetAwaiter().GetResult()
        Render-Frame
        Record-Sample '4K 切图到首帧' $i $watch.Elapsed.TotalMilliseconds
        $samples[$samples.Count-1] | Add-Member -NotePropertyName Prefetched -NotePropertyValue $hit
        if($editorType.GetField('_imageIndex',$instance).GetValue($editor) -ne $destination){ throw 'Wrong navigation target' }
    }

    Setup-Dataset "$run\yolo"
    $trained = $assembly.GetType('DataEnhance.Annotations.TrainedModel')
    Write-Host "Adjacent photo ready before 4K navigation: $cacheHits/$Repeats"
    $python = $trained.GetMethod('ConfiguredPython',$static).Invoke($null,$null)
    if (!$python) { throw 'Configure a YOLO Python interpreter before benchmarking.' }
    $watch.Restart()
    $opening = $trained.GetMethod('Open',$static).Invoke($null,[object[]]@($python.PSObject.BaseObject,$modelPath,$task))
    Wait-Dispatcher { $opening.IsCompleted }
    $yolo = $opening.GetAwaiter().GetResult()
    Record-Sample 'YOLO 模型加载' 1 $watch.Elapsed.TotalMilliseconds
    $editorType.GetField('_trainedModel',$instance).SetValue($editor,$yolo)
    $activeTool = [Enum]::Parse($toolType,'Model')
    $editorType.GetMethod('SetTool',$instance).Invoke($editor,[object[]]@($activeTool,$false))
    $editor.FindName('AutoPredict').IsChecked = $true
    for ($i=1; $i -le $Repeats; $i++) {
        Wait-Dwell
        $watch.Restart()
        $nav = $editorType.GetMethod('Navigate',$instance).Invoke($editor,[object[]]@([int]($i % 2)))
        Wait-Dispatcher { $nav.IsCompleted }
        $null = $nav.GetAwaiter().GetResult()
        Wait-Dispatcher { !$editorType.GetField('_predicting',$instance).GetValue($editor) }
        if (!$editorType.GetField('_candidates',$instance).GetValue($editor).Length) { throw $notice.Text }
        Render-Frame
        Record-Sample 'YOLO 切图到候选' $i $watch.Elapsed.TotalMilliseconds
    }
    Save-ReviewFrame $capture 'review.png'
    $editorType.GetField('_trainedModel',$instance).SetValue($editor,$null)
    $yolo.Dispose()
    $yolo = $null

    Setup-Dataset "$run\sam"
    $smart = $editorType.GetField('_smart',$instance).GetValue($editor)
    $smartType = $smart.GetType()
    $samType = $assembly.GetType('DataEnhance.Annotations.PointPromptModel')
    $samDirectory = Join-Path $output 'Models/SAM2.1-Tiny'
    $samConstructor = $samType.GetConstructors($instance) | Where-Object { $_.GetParameters().Count -eq 1 }
    $sam = $samConstructor.Invoke([object[]]@($samDirectory.PSObject.BaseObject))
    $smartType.GetMethod('SetModel',$instance).Invoke($smart,[object[]]@($sam.PSObject.BaseObject))
    $activeTool = [Enum]::Parse($toolType,'Smart')
    $editorType.GetMethod('SetTool',$instance).Invoke($editor,[object[]]@($activeTool,$false))
    Render-Frame
    $scale = [Math]::Min(($surface.ActualWidth-28)/480,($surface.ActualHeight-28)/320)
    for ($i=1; $i -le $Repeats; $i++) {
        $x = 185 + 5 * $i
        if ($x -gt 285) { $x = 185 + 5 * ($i % 20) }
        $position = [Windows.Point]::new(($surface.ActualWidth-480*$scale)/2+$x*$scale,
                                         ($surface.ActualHeight-320*$scale)/2+130*$scale)
        $watch.Restart()
        $surface.GetType().GetMethod('UpdatePointer',$instance).Invoke($surface,[object[]]@($position))
        Wait-Dispatcher { $notice.Text -like '已生成候选轮廓*' -or $notice.Text -like '预标注失败*' }
        if ($notice.Text -notlike '已生成候选轮廓*') { throw $notice.Text }
        Render-Frame
        Record-Sample 'SAM 悬停到轮廓' $i $watch.Elapsed.TotalMilliseconds
    }

    if ($editor.FindName('CandidateList')) {
        # 在计时结束后另做紧凑高 DPI 渲染，避免影响对比口径。
        Setup-Dataset "$run\yolo"
        $opening = $trained.GetMethod('Open',$static).Invoke($null,[object[]]@($python.PSObject.BaseObject,$modelPath,$task))
        Wait-Dispatcher { $opening.IsCompleted }
        $yolo = $opening.GetAwaiter().GetResult()
        $editorType.GetField('_trainedModel',$instance).SetValue($editor,$yolo)
        $activeTool = [Enum]::Parse($toolType,'Model')
        $editorType.GetMethod('SetTool',$instance).Invoke($editor,[object[]]@($activeTool,$false))
        $pending = $editorType.GetMethod('RunModelPrediction',$instance).Invoke($editor,$null)
        Wait-Dispatcher { $pending.IsCompleted }
        $null = $pending.GetAwaiter().GetResult()
        $compact = [Windows.Size]::new(800,600)
        $window.FindName('_tabs').Tag='compact'
        [Windows.Media.VisualTreeHelper]::SetRootDpi($view,[Windows.DpiScale]::new(1.5,1.5))
        $view.Measure($compact)
        $view.Arrange([Windows.Rect]::new($compact))
        $view.UpdateLayout()
        $list=$editor.FindName('CandidateList')
        $count=$list.Items.Count
        if ($count -eq 0 -or $list.ActualHeight -lt 32) { throw "Compact layout has $count candidates at height $($list.ActualHeight)." }
        if ($editor.FindName('CandidateClass')) {
            $editor.FindName('CandidateClass').Text='__unknown_class__'
            if ($list.Items.Count -ne 0) {throw 'Candidate class filter'}
            $editor.FindName('CandidateClass').Text=''
            $editor.FindName('MinScore').Text='1.5'
            if ($list.Items.Count -ne 0) {throw 'Invalid score'}
            $editor.FindName('MinScore').Text='0'
            if ($list.Items.Count -ne $count) {throw 'Candidate filter reset'}
            $view.UpdateLayout()
            Write-Host "Compact candidate height $($list.ActualHeight) DIP, $count candidates"
        }
        $highDpi = [Windows.Media.Imaging.RenderTargetBitmap]::new(1200,900,144,144,[Windows.Media.PixelFormats]::Pbgra32)
        $highDpi.Render($view)
        Save-ReviewFrame $highDpi 'review-compact-150.png'
        if ($editor.FindName('ToolStripScroll')) {
            function Read-EditorLayout {
                $view.UpdateLayout()
                [Windows.Threading.Dispatcher]::CurrentDispatcher.Invoke([action]{},[Windows.Threading.DispatcherPriority]::ApplicationIdle)
                $view.UpdateLayout()
                foreach ($name in 'Surface','SmartTool','PredictTool','ObjectTabs','NextImage','ImageList','FileStatus','ToolStripScroll') {
                    $element=$editor.FindName($name)
                    $point=$element.TranslatePoint([Windows.Point]::new(0,0),$view)
                    "$name $($point.X) $($point.Y) $($element.ActualWidth) $($element.ActualHeight)"
                }
            }
            foreach ($dims in @(@(800,600,1.5),@(1366,768,1.0),@(1920,1080,1.25))) {
                $w,$h,$dpi=$dims
                $size=[Windows.Size]::new($w/$dpi,$h/$dpi)
                $window.FindName('_tabs').Tag=if ($size.Width -lt 1020){'compact'}else{'full'}
                [Windows.Media.VisualTreeHelper]::SetRootDpi($view,[Windows.DpiScale]::new($dpi,$dpi))
                $view.Measure($size)
                $view.Arrange([Windows.Rect]::new($size))
                $initial=Read-EditorLayout
                foreach($mode in 'Smart','Model','Smart','Model'){
                    $editorType.GetMethod('SetTool',$instance).Invoke($editor,[object[]]@([Enum]::Parse($toolType,$mode),$false))
                    if ($mode -eq 'Model') { $editor.FindName('ObjectTabs').SelectedIndex=1 }
                    else {
                        $editor.FindName('SmartMultiPrompt').IsChecked=$true
                        $editor.FindName('SmallTarget').IsChecked=$true
                        $editorType.GetMethod('UpdateSmartPromptActions',$instance).Invoke($editor,$null)
                    }
                    $diff=Compare-Object $initial (Read-EditorLayout)
                    if($diff){throw "$mode layout shifted at $dims $($diff | Out-String)"}
                }
                Write-Host "Stable model/SAM layout $dims $($initial[0])"
            }
        }
    }
} finally {
    if ($yolo) { $yolo.Dispose() }
    if ($sam) { $sam.Dispose() }
    $samples | Export-Csv -LiteralPath "$run\samples.csv" -Encoding utf8
}

$summaries = foreach ($group in $samples | Group-Object Metric) {
    # 首次模型推理单独保留，与稳定运行分开计算分位数。
    $steady = if ($group.Count -gt 1) {
        $group.Group | Select-Object -Skip 1
    } else { $group.Group }
    $values = @($steady.Milliseconds | Sort-Object)
    $middle = [int][math]::Floor($values.Count / 2)
    $median = if ($values.Count % 2) { $values[$middle] } else { ($values[$middle-1] + $values[$middle]) / 2 }
    [pscustomobject]@{Metric=$group.Name; FirstMs=$group.Group[0].Milliseconds; Samples=$values.Count
        MedianMs=[math]::Round($median,2); P95Ms=$values[[int][math]::Ceiling(.95*$values.Count)-1]}
}
$summaries | Export-Csv -LiteralPath "$run\summary.csv" -Encoding utf8
$summaries | Format-Table -AutoSize
Write-Host "ANNOTATION BENCHMARK: $run"
