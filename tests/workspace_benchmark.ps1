#Requires -Version 7.6
param([string]$AppDirectory='release',[int]$Page=0,[int]$Width=1366,[int]$Height=768,[int]$Seconds=0,[switch]$Benchmark,[switch]$Checks,[switch]$Matrix,[switch]$Cycle)

$ErrorActionPreference='Stop'
$run=Join-Path $PSScriptRoot "run_workspace_$(Get-Date -Format yyyyMMdd_HHmmss_fff)_$PID"
$env:DATAENHANCE_USER_DIR="$run\user"
$folder=(New-Item -ItemType Directory -Path "$run\images").FullName
$null=New-Item -ItemType Directory -Path "$run\labels"
Add-Type -AssemblyName System.Drawing
$sample=[Drawing.Bitmap]::new(810,1080)
$g=[Drawing.Graphics]::FromImage($sample)
$g.Clear([Drawing.Color]::SlateGray)
$g.FillEllipse([Drawing.Brushes]::LightGray,124,284,562,562)
$g.FillEllipse([Drawing.Brushes]::DarkSlateGray,302,462,206,206)
$sample.Save("$folder\part.png",[Drawing.Imaging.ImageFormat]::Png)
$g.Dispose()
$sample.Dispose()
Set-Content "$run\labels\part.txt" '0 0.5 0.523148 0.693827 0.52037'
if ($Cycle) {
    if ($Page -ne 5 -or $Seconds -le 0) { throw 'Use -Cycle with -Page 5 and -Seconds.' }
    Copy-Item -LiteralPath "$folder\part.png" -Destination "$folder\part2.png"
    Copy-Item -LiteralPath "$run\labels\part.txt" -Destination "$run\labels\part2.txt"
}
$output = (Resolve-Path -LiteralPath $AppDirectory).Path
[AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$output)
$desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet/shared/Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($dll in 'WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') { $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll)) }
$null = [Reflection.Assembly]::LoadFrom((Join-Path $output 'Microsoft.ML.OnnxRuntime.dll'))
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $output 'DataEnhance.dll'))
$app = [Activator]::CreateInstance($assembly.GetType('DataEnhance.App'))
$app.InitializeComponent()
[Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new())
$window = [Activator]::CreateInstance($assembly.GetType('DataEnhance.MainWindow'))
$editor=$window.FindName('_annotationEditor')
$tabs=$window.FindName('_tabs')
$view = [Windows.Controls.Border]::new()
$view.Background=$window.Background
$view.Resources.MergedDictionaries.Add($window.Resources)
$tabs.Tag=if ($Width -lt 1020){'compact'}else{''}
if ($window.FindName('_title')){
if ($Height -lt 650){$window.FindName('_title').FontSize=18}
$window.FindName('_previewFrame').Height=[math]::Clamp(0.42*$Height,140,540)}
[Windows.Documents.TextElement]::SetFontFamily($view,$window.FontFamily)
[Windows.Documents.TextElement]::SetFontSize($view,$window.FontSize)
$content=$window.Content
$window.Content = $null
$view.Child = $content
$viewport=[Windows.Size]::new($Width,$Height)
$instance = [Reflection.BindingFlags]'Instance,NonPublic'
$static = [Reflection.BindingFlags]'Static,NonPublic'
$editorType = $editor.GetType()

if($Checks){
    Set-Content "$run\labels\part.txt" @('0 0.2 0.2 0.1 0.1','0 0.5 0.5 0.1 0.1','0 0.8 0.8 0.1 0.1')
    Set-Content "$run\class_info.json" '{"class_ids":[0,1],"class_names":["A","B"]}'
}
$optionsType = $assembly.GetType('DataEnhance.Annotations.AnnotationOptions')
$datasetType = $assembly.GetType('DataEnhance.Annotations.AnnotationDataset')
$task = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTask'),'Det')
$options = $optionsType.GetConstructors()[0].Invoke([object[]]@($folder,'','',$task,$true,$false,$false))
$dataset = $datasetType.GetMethod('Open',$static).Invoke($null,[object[]]@($options.PSObject.BaseObject))
$editorType.GetField('_dataset',$instance).SetValue($editor,$dataset)
$editor.FindName('ImageList').ItemsSource = $datasetType.GetProperty('Images',$instance).GetValue($dataset)
$loadedImage = $editorType.GetMethod('ReadImage',$static).Invoke($null,[object[]]@($dataset.PSObject.BaseObject,[int]0))
$editorType.GetMethod('SetImage',$instance).Invoke($editor,[object[]]@([int]0,$loadedImage.PSObject.BaseObject))
if($Checks){
    $surface=$editor.FindName('Surface')
    $list=$editor.FindName('ShapeList')
    function Edit-Action($name,[object[]]$arguments=$null){
        $editorType.GetMethod($name,$instance).Invoke($editor,$arguments)
    }
    function Select-Rows {
        $list.UnselectAll()
        $list.SelectedItems.Add($list.Items[0])|Out-Null
        $list.SelectedItems.Add($list.Items[2])|Out-Null
        if ($list.SelectedItems.Count -ne 2){throw 'Multi-selection failed'}
    }
    Select-Rows
    $editor.FindName('CategoryList').SelectedIndex=1
    Edit-Action ApplyCategory_Click @($null,$null)
    $field=$editorType.GetField('_shapes',$instance)
    if(($field.GetValue($editor).ClassId -join ',') -ne '1,0,1'){throw 'Repeated caption selected wrong rows'}
    Select-Rows
    $button=[Windows.Controls.Button]::new()
    $button.Tag='lock'
    Edit-Action Display_Click @($button,$null)
    Select-Rows
    Edit-Action DeleteSelected
    if($field.GetValue($editor).Length -ne 3){throw 'Locked objects deleted'}
    $button.Tag='show'
    Edit-Action Display_Click @($button,$null)
    Select-Rows
    Edit-Action DeleteSelected
    if($field.GetValue($editor).Length -ne 1){throw 'Multi-delete failed'}
    Edit-Action Undo
    if($field.GetValue($editor).Length -ne 3){throw 'Undo failed'}
    Edit-Action ToggleFocus
    Edit-Action ToggleFocus
    $split=$window.FindName('_splitPage')
    $picker=$split.FindName('ScopePicker')
    if($picker.SelectedItem.Tag -ne 'Originals' -or $picker.Items.Count -ne 4){throw 'Wrong validation default'}
    Write-Host 'EDITOR GROUP EDIT / LOCK / UNDO PASSED'
    $history=$assembly.GetType('DataEnhance.WorkspaceHistory')
    $owner=$history.GetProperty('Current',$static).GetValue($null)
    $history.GetMethod('Record',$instance).Invoke($owner,[object[]]@('workspace test'))
    $pages=$window.GetType().GetField('_pages',$instance).GetValue($window)
    $augmentPage=$pages['augment']
    $tabs.SelectedIndex=4
    $preset=$window.GetType().GetMethod('Preset_Click',$instance)
    function Invoke-Preset([string]$key){
        $button.Tag=$key
        $preset.Invoke($window,[object[]]@($button,$null))
    }
    $augmentPage.Fields['seed'].Text='108'
    $augmentPage.Checks['autoWorkers'].IsChecked=$false
    Invoke-Preset 'savePreset'
    Invoke-Preset 'reset'
    if ($augmentPage.Fields['seed'].Text -ne '42' -or !$augmentPage.Checks['autoWorkers'].IsChecked){throw 'Wrong preset defaults'}
    $reloaded=$history.GetMethod('Load',$static).Invoke($null,$null)
    if ($reloaded.Runs.Count -ne 1 -or $reloaded.Datasets.Count -ne 1 -or
        $reloaded.Datasets[0].File -ne "$folder\part.png" -or $reloaded.Presets['augment/Det']['seed'] -ne '108' -or
        $reloaded.Presets['augment/Det'].ContainsKey('images')){throw 'Wrong history contents'}
    Invoke-Preset 'loadPreset'
    if ($augmentPage.Fields['seed'].Text -ne '108' -or $augmentPage.Checks['autoWorkers'].IsChecked){throw 'Could not apply preset'}
    $history.GetMethod('Clear',$static).Invoke($null,$null)
    $empty=$history.GetMethod('Load',$static).Invoke($null,$null)
    if($empty.Datasets.Count -or $empty.Runs.Count -or $empty.Presets.Count -or
        !(Test-Path "$folder\part.png") -or !(Test-Path "$run\labels\part.txt")){throw 'History clear failed'}
    $tabs.SelectedIndex=0
    Write-Host 'WORKSPACE HISTORY AND PRESETS PASSED'
}
foreach ($index in @($Page)) {
$tabs.SelectedIndex=$index
if ($index -eq 5) {
    if (!$Cycle) {
        Copy-Item -LiteralPath "$folder\part.png" -Destination "$folder\part2.png"
        Copy-Item -LiteralPath "$run\labels\part.txt" -Destination "$run\labels\part2.txt"
    }
    $preview=$window.GetType().GetField('_pages',$instance).GetValue($window)['preview']
    $preview.Fields['images'].Text=$folder
    $preview.Fields['labels'].Text="$run\labels"
    function Invoke-ViewMethod($name,[object[]]$arguments) {
        $operation=$window.GetType().GetMethod($name,$instance).Invoke($window,$arguments)
        $deadline=[DateTime]::UtcNow.AddSeconds(30)
        while(!$operation.IsCompleted){
            if([DateTime]::UtcNow -gt $deadline){throw 'Preview timeout'}
            [Windows.Threading.Dispatcher]::CurrentDispatcher.Invoke([action]{},[Windows.Threading.DispatcherPriority]::ApplicationIdle)
            Start-Sleep -Milliseconds 1
        }
        $null=$operation.GetAwaiter().GetResult()
    }
    Invoke-ViewMethod LoadPreview $null
    $info=$window.FindName('_previewInfo')
    if($info.Text -notmatch 'part.png'){throw $info.Text}
}
$view.Measure($viewport)
$view.Arrange([Windows.Rect]::new($viewport))
$view.UpdateLayout()
[Windows.Threading.Dispatcher]::CurrentDispatcher.Invoke([action]{},[Windows.Threading.DispatcherPriority]::ApplicationIdle)
$view.UpdateLayout()
$capture=[Windows.Media.Imaging.RenderTargetBitmap]::new($Width,$Height,96,96,[Windows.Media.PixelFormats]::Pbgra32)
$capture.Render($view)
$canvas=if($index -eq 0){$editor.FindName('Surface')}else{$window.FindName('_previewFrame')}
$y=$canvas.TranslatePoint([Windows.Point]::new(0,0),$view).Y
Write-Host "Canvas $($canvas.ActualHeight) top $y"
if ($Benchmark -and $index -eq 5) {
    $samples=foreach($round in 1..12) {
        $watch=[Diagnostics.Stopwatch]::StartNew()
        $delta=if($round%2){1}else{-1}
        $null=Invoke-ViewMethod MovePreview @($delta)
        if ($info.Text -notmatch "part$(if($delta -eq 1){2}).png") { throw $info.Text }
        $view.UpdateLayout()
        $capture.Clear()
        $capture.Render($view)
        if($round -gt 1){ $watch.Elapsed.TotalMilliseconds }
    }
    Write-Host "Preview median $(($samples|Sort-Object)[5]) ms"
}
if ($Benchmark -and $index -eq 0){
$surface=$editor.FindName('Surface')
$shapeType=$assembly.GetType('DataEnhance.Annotations.AnnotationShape')
$setOverlay = $surface.GetType().GetMethod('SetOverlay',$instance)
$setVisibility = $surface.GetType().GetMethod('SetVisibilityOptions',$instance)
$classes = [Collections.Generic.Dictionary[int,string]]::new()
$classes[0]='defect'
$shapeConstructor=$shapeType.GetConstructors()[0]
$process=[System.Diagnostics.Process]::GetCurrentProcess()
$watch=[Diagnostics.Stopwatch]::new()
foreach($n in @(1,256,1000,256,1)){
  $shapes=[array]::CreateInstance($shapeType,$n)
  for($i=0;$i -lt $n;$i++){
    $x=3+($i%25)*32
    $y=4+[math]::Floor($i/25)*26
    [Windows.Point[]]$pt=([Windows.Point]::new($x,$y),[Windows.Point]::new(($x+15),$y),[Windows.Point]::new(($x+15),($y+15)),[Windows.Point]::new($x,($y+15)))
    $shapes[$i]=$shapeConstructor.Invoke([object[]]@(0,$pt,$false,$null))
  }
  $null=$setOverlay.Invoke($surface,[object[]]@($shapes.PSObject.BaseObject,[int]-1,$classes.PSObject.BaseObject,[int]0))
  foreach($captions in @($true,$false)){
    $null=$setVisibility.Invoke($surface,[object[]]@($true,$captions,$true))
    $times = @()
    $allocations = @()
    for($k=0; $k -lt 14; $k++){
       $a=[gc]::GetAllocatedBytesForCurrentThread()
       $watch.Restart()
       $surface.InvalidateVisual()
       $view.UpdateLayout()
       $capture.Clear()
       $capture.Render($view)
       $watch.Stop()
       $alloc = [gc]::GetAllocatedBytesForCurrentThread()-$a
       if($k -ge 3) { $times+=$watch.Elapsed.TotalMilliseconds; $allocations+=$alloc }
    }
    $ms=($times|Sort-Object)[5]
    $kb=($allocations|Sort-Object)[5]/1024
    '{0} objects, class captions {1}, render median {2:N2} ms, managed allocation (thread) median {3:N1} KiB' -f $n,$captions,$ms,$kb
  }
}
}
$encoder=[Windows.Media.Imaging.PngBitmapEncoder]::new()
$encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($capture))
$stream=[IO.File]::Create("$run\$index.png")
try { $encoder.Save($stream) } finally { $stream.Dispose() }
Write-Host "$run\$index.png"
if($Matrix) {
    foreach($dims in '800x600','1366x768','1920x1080','2560x1440') {
        foreach($ratio in 1,1.25,1.50) {
            $w,$h=$dims.Split('x')
            $size=[Windows.Size]::new(([double]$w/$ratio),([double]$h/$ratio))
            $tabs.Tag=if ($size.Width -lt 1020){'compact'}else{'full'}
            [Windows.Media.VisualTreeHelper]::SetRootDpi($view,[Windows.DpiScale]::new($ratio,$ratio))
            $target=[Windows.Media.Imaging.RenderTargetBitmap]::new([int]$w,[int]$h,(96*$ratio),(96*$ratio),[Windows.Media.PixelFormats]::Pbgra32)
            foreach ($id in 0..6){
                $tabs.SelectedIndex=$id
                $view.Measure($size)
                $view.Arrange([Windows.Rect]::new($size))
                $view.UpdateLayout()
                $target.Clear()
                $target.Render($view)
                if ($id -in 0,5){
                    $el=if($id -eq 0){$editor.FindName('Surface')}else{$window.FindName('_previewFrame')}
                    $top=$el.TranslatePoint([Windows.Point]::new(0,0),$view).Y
                    $visible=[Math]::Min($el.ActualHeight,$size.Height-$top)
                    Write-Host "$dims $ratio Page $id visible $([Math]::Round($visible,1)) DIP"
                    if($visible -le 0){throw 'Canvas clipped'}
                }
            }
        }
    }
}
if($Seconds -gt 0){
    $surface=$editor.FindName('Surface')
    $timer=[Diagnostics.Stopwatch]::StartNew()
    $i=0
    $moves=0
    $workers=0
    while($timer.Elapsed.TotalSeconds -lt $Seconds){
        $tabs.SelectedIndex=$i%7
        if ($Cycle -and $i%35 -eq 0) {
            $moves++
            $target=$moves%2
            $move=$editorType.GetMethod('Navigate',$instance).Invoke($editor,[object[]]@([int]$target))
            $deadline=[DateTime]::UtcNow.AddSeconds(30)
            while(!$move.IsCompleted){
                if([DateTime]::UtcNow -gt $deadline){throw 'Navigation timeout'}
                [Windows.Threading.Dispatcher]::CurrentDispatcher.Invoke([action]{},[Windows.Threading.DispatcherPriority]::ApplicationIdle)
                Start-Sleep -Milliseconds 1
            }
            $null=$move.GetAwaiter().GetResult()
            if($editorType.GetField('_imageIndex',$instance).GetValue($editor) -ne $target){throw 'Stale editor image'}
        }
        if ($Cycle -and $i%35 -eq 5) {
            $delta=if($moves%2){1}else{-1}
            $null=Invoke-ViewMethod MovePreview @($delta)
            if ($info.Text -notmatch "part$(if($delta -eq 1){2}).png" -or $info.Text -notmatch '对象：1') { throw $info.Text }
        }
        if ($Cycle -and $i%420 -eq 0) {
            $workers++
            $out="$run\proof-$workers.png"
            $null=& "$output\VisionWorker.exe" op preview task Det image "$folder\part.png" label "$run\labels\part.txt" preview $out
            if ($LASTEXITCODE -or !(Test-Path -LiteralPath $out)) {throw 'Native validation failed'}
        }
        $surface.InvalidateVisual()
        $view.UpdateLayout()
        $capture.Clear()
        $capture.Render($view)
        [Windows.Threading.Dispatcher]::CurrentDispatcher.Invoke([action]{},[Windows.Threading.DispatcherPriority]::ApplicationIdle)
        if ($i%100 -eq 0){
            $p=[Diagnostics.Process]::GetCurrentProcess()
            Write-Host "$i $($timer.Elapsed.TotalSeconds) $($p.WorkingSet64) $($p.PrivateMemorySize64) $($p.HandleCount)"
            $p.Dispose()
        }
        $i++
        Start-Sleep -Milliseconds 100
    }
    Write-Host "Completed $i frames in $($timer.Elapsed.TotalSeconds) seconds, $moves navigations, $workers native checks"
}
}

