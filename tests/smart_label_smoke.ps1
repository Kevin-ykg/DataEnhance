#Requires -Version 7.6
param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [ValidateSet('SlimSAM','SAM2.1-Tiny','SAM2.1-Small')][string]$ModelName = 'SlimSAM',
    [ValidateSet('Rectangle','SmallTarget','LocalModel')][string]$Scenario = 'Rectangle',
    [int]$ContourOffset = 0
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$output = Join-Path $root "artifacts\app\$Configuration"
$modelFolder = Join-Path $output "Models\$ModelName"
if (!(Test-Path -LiteralPath (Join-Path $modelFolder 'vision_encoder_quantized.onnx')) -and
    !(Test-Path -LiteralPath (Join-Path $modelFolder 'vision_encoder.onnx'))) {
    throw "Build with the ONNX files for $ModelName before running this test."
}
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    throw 'Run with pwsh -Sta -File tests\smart_label_smoke.ps1.'
}

$oldBase = [AppContext]::GetData('APP_CONTEXT_BASE_DIRECTORY')
[AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$output)
$oldContext = [Threading.SynchronizationContext]::Current
$model = $null
try {
    $desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    foreach ($dll in @('WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll')) {
        $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll))
    }
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $output 'Microsoft.ML.OnnxRuntime.dll'))
    $assembly = [Reflection.Assembly]::LoadFrom((Join-Path $output 'DataEnhance.dll'))
    $app = [Activator]::CreateInstance($assembly.GetType('DataEnhance.App'))
    $app.InitializeComponent()
    [Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new())

    $run = Join-Path $PSScriptRoot ('run_smart_label_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff') + "_$PID")
    $env:DATAENHANCE_USER_DIR = Join-Path $run 'user'
    $images = Join-Path $run 'images'
    $null = New-Item -ItemType Directory -Path $images
    $file = Join-Path $images '目标.png'
    Add-Type -AssemblyName System.Drawing
    $local = $Scenario -ne 'Rectangle'
    $width, $height, $seedX, $seedY = switch ($Scenario) {
        'SmallTarget' { 4096,3072,2924,1781 }
        'LocalModel' { 960,640,724,431 }
        default { 480,320,200,130 }
    }
    if ($Scenario -eq 'SmallTarget' -and $ContourOffset -lt 0) {
        # 内缩会移除提示点所在的边缘像素，仍需能在原悬停位置采纳。
        $seedX = 2921.5
        $seedY = 1781.5
    }
    $bitmap = [Drawing.Bitmap]::new($width,$height)
    try {
        $drawing = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $drawing.Clear([Drawing.Color]::DarkSlateGray)
            if ($local) {
                if ($Scenario -eq 'SmallTarget') {
                    # 6 像素宽的 L 形目标位于大底板上，用于验证细边缘和窗口偏移。
                    $drawing.FillRectangle([Drawing.Brushes]::DimGray,640,420,3000,2100)
                    $drawing.FillRectangle([Drawing.Brushes]::Orange,2921,1771,6,24)
                    $drawing.FillRectangle([Drawing.Brushes]::Orange,2921,1789,18,6)
                } else {
                    # 超过颜色分支的面积上限，强制走局部模型。
                    $drawing.FillRectangle([Drawing.Brushes]::DimGray,230,140,600,420)
                    $drawing.FillRectangle([Drawing.Brushes]::Orange,652,359,144,144)
                }
            } else {
                $drawing.FillRectangle([Drawing.Brushes]::Orange,110,72,190,130)
            }
        } finally { $drawing.Dispose() }
        $bitmap.Save($file,[Drawing.Imaging.ImageFormat]::Png)
    } finally { $bitmap.Dispose() }

    $window = [Activator]::CreateInstance($assembly.GetType('DataEnhance.MainWindow'))
    $editor = $window.FindName('_annotationEditor')
    $canvas = $editor.FindName('Surface')
    $view = [Windows.Controls.Border]::new()
    $content = $window.Content
    $size = [Windows.Size]::new(1250,770)
    $window.Content = $null
    $view.Child = $content
    $view.Measure($size)
    $view.Arrange([Windows.Rect]::new($size))
    $view.UpdateLayout()

    $instance = [Reflection.BindingFlags]'Instance,NonPublic'
    $static = [Reflection.BindingFlags]'Static,NonPublic'
    $optionsType = $assembly.GetType('DataEnhance.Annotations.AnnotationOptions')
    $datasetType = $assembly.GetType('DataEnhance.Annotations.AnnotationDataset')
    $taskName = if ($local) { 'Seg' } else { 'Det' }
    $task = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTask'),$taskName)
    $tool = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTool'),'Smart')
    $ctor = $optionsType.GetConstructors() | Where-Object { $_.GetParameters().Count -eq 7 }
    $options = $ctor.Invoke([object[]]@($images.PSObject.BaseObject,'','',$task,$true,$false,$false))
    $dataset = $datasetType.GetMethod('Open',$static).Invoke($null,[object[]]@($options.PSObject.BaseObject))
    $editorType = $editor.GetType()
    $editorType.GetField('_dataset',$instance).SetValue($editor,$dataset)
    $editor.FindName('ImageList').ItemsSource = $datasetType.GetProperty('Images',$instance).GetValue($dataset)
    $image = $editorType.GetMethod('ReadImage',$static).Invoke($null,[object[]]@($dataset.PSObject.BaseObject,[int]0))
    $editorType.GetMethod('SetImage',$instance).Invoke($editor,[object[]]@([int]0,$image.PSObject.BaseObject))
    $modelType = $assembly.GetType('DataEnhance.Annotations.PointPromptModel')
    $constructor = $modelType.GetConstructors($instance) | Where-Object { $_.GetParameters().Count -eq 1 }
    $model = $constructor.Invoke([object[]]@($modelFolder.PSObject.BaseObject))
    $smart = $editorType.GetField('_smart',$instance).GetValue($editor)
    $smart.GetType().GetMethod('SetModel',$instance).Invoke($smart,[object[]]@($model.PSObject.BaseObject))
    $editorType.GetMethod('SetTool',$instance).Invoke($editor,[object[]]@($tool,$false))
    $editor.FindName('SmallTarget').IsChecked = $local
    if ($local -and $ContourOffset -ne 0) {
        $editor.FindName('ContourOffsetMode').SelectedIndex = if ($ContourOffset -gt 0) { 1 } else { 2 }
        $editor.FindName('ContourOffsetPixels').Text = [string][Math]::Abs($ContourOffset)
    }
    $view.UpdateLayout()

    # 使用画布的鼠标位置处理入口，避免测试依赖桌面鼠标是否停留在某个窗口上。
    $scale = [Math]::Min(($canvas.ActualWidth - 28)/$width,($canvas.ActualHeight - 28)/$height)
    $position = [Windows.Point]::new(($canvas.ActualWidth-$width*$scale)/2+$seedX*$scale,
                                    ($canvas.ActualHeight-$height*$scale)/2+$seedY*$scale)
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $canvas.GetType().GetMethod('UpdatePointer',$instance).Invoke($canvas,[object[]]@($position))
    $frame = [Windows.Threading.DispatcherFrame]::new()
    $notice = $editor.FindName('Notice')
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $timer = [Windows.Threading.DispatcherTimer]::new()
    $timer.Interval = [TimeSpan]::FromMilliseconds(100)
    $timer.Add_Tick({
        if ($notice.Text -like '已生成候选轮廓*' -or $notice.Text -like '预标注失败*' -or
            $notice.Text -like '内缩后没有剩余轮廓*' -or [DateTime]::UtcNow -ge $deadline) {
            $timer.Stop()
            $frame.Continue = $false
        }
    })
    $timer.Start()
    [Windows.Threading.Dispatcher]::PushFrame($frame)
    $objects = $editor.FindName('ShapeList')
    $label = Join-Path $run 'labels\目标.txt'
    if ($objects.Items.Count -ne 0 -or (Test-Path -LiteralPath $label)) { throw 'Hover modified labels.' }
    if ($Scenario -eq 'SmallTarget' -and $ContourOffset -le -6) {
        if ($notice.Text -notlike '内缩后没有剩余轮廓*') { throw "Expected the contour to disappear: $($notice.Text)" }
        Write-Host "OFFSET EMPTY CHECK PASSED ($ContourOffset px): $run"
        return
    }
    if ($notice.Text -notlike '已生成候选轮廓*') { throw $notice.Text }
    $watch.Stop()
    $editorType.GetMethod('AcceptSmartLabel',$instance).Invoke($editor,[object[]]@([Windows.Point]::new($seedX,$seedY),[double]5))
    if ($objects.Items.Count -ne 1 -or !$editorType.GetMethod('SaveCurrent',$instance).Invoke($editor,$null)) {
        throw 'Accepted proposal did not save.'
    }
    $row = (Get-Content -LiteralPath $label).Split()
    if ($local) {
        $points = for ($i=1; $i+1 -lt $row.Length; $i+=2) {
            [Windows.Point]::new([double]$row[$i]*$width,[double]$row[$i+1]*$height)
        }
        $boundsX = $points.X | Measure-Object -Minimum -Maximum
        $boundsY = $points.Y | Measure-Object -Minimum -Maximum
        $area = 0.0
        for ($i=0; $i -lt $points.Count; $i++) {
            $a = $points[$i]
            $b = $points[($i+1)%$points.Count]
            $area += $a.X*$b.Y - $a.Y*$b.X
        }
        $area = [Math]::Abs($area) / 2
        $left, $right, $top, $bottom, $tolerance, $referenceArea = if ($Scenario -eq 'SmallTarget') {
            2921,2939,1771,1795,1,216
        } else {
            652,796,359,503,6,20736
        }
        $left -= $ContourOffset
        $right += $ContourOffset
        $top -= $ContourOffset
        $bottom += $ContourOffset
        $areaMatches = switch ([Math]::Sign($ContourOffset)) {
            1 { $area -gt $referenceArea }
            -1 { $area -gt 0 -and $area -lt $referenceArea }
            default { [Math]::Abs($area / $referenceArea - 1) -le .10 }
        }
        if ([Math]::Abs($boundsX.Minimum - $left) -gt $tolerance -or [Math]::Abs($boundsX.Maximum - $right) -gt $tolerance -or
            [Math]::Abs($boundsY.Minimum - $top) -gt $tolerance -or [Math]::Abs($boundsY.Maximum - $bottom) -gt $tolerance -or
            !$areaMatches) { throw "Unexpected contour offset: area=$area row=$row" }
        Write-Host "$Scenario offset $ContourOffset px -> bounds [$($boundsX.Minimum),$($boundsY.Minimum)]–[$($boundsX.Maximum),$($boundsY.Maximum)] area=$area (base reference $referenceArea px²)"
    } elseif ([Math]::Abs([double]$row[1] - 205/480.0) -gt .02 -or [Math]::Abs([double]$row[4] - 130/320.0) -gt .03) {
        throw "Unexpected model geometry: $row"
    }
    $lines = & (Join-Path $output 'VisionWorker.exe') op preview task $taskName image $file label $label preview (Join-Path $run 'preview.png')
    if ($LASTEXITCODE -ne 0 -or 'OBJECTS 1' -notin $lines) { throw "Saved label did not read back: $lines" }
    Write-Host "SMART LABEL CHECKS PASSED ($ModelName, $taskName, first proposal $($watch.ElapsedMilliseconds) ms): $run"
} finally {
    if ($model) { $model.Dispose() }
    [Threading.SynchronizationContext]::SetSynchronizationContext($oldContext)
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$oldBase)
}
