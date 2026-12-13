#Requires -Version 7.6
param(
    [Parameter(Mandatory)][string]$YoloModel,
    [Parameter(Mandatory)][string]$YoloImage,
    [ValidateSet('Det','Seg','Obb')][string]$AnnotationType = 'Det',
    [ValidateRange(0,1)][double]$Confidence = 0.25,
    [ValidateRange(6,100)][int]$Images = 24,
    [ValidateRange(1,10)][int]$Repeats = 5,
    [string]$AppDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release'),
    [switch]$SkipRecovery
)
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run with pwsh -Sta.' }
$bin = (Resolve-Path -LiteralPath $AppDirectory).Path
$modelPath = (Resolve-Path -LiteralPath $YoloModel).Path
$photo = Get-Item -LiteralPath $YoloImage
$run = Join-Path $PSScriptRoot ('bench_batch_prediction_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff') + "_$PID")
$null = New-Item -ItemType Directory -Path $run
$env:DATAENHANCE_USER_DIR = Join-Path $run 'user'
[AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$bin)
$desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet/shared/Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($dll in 'WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll))
}
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'DataEnhance.dll'))
$app = [Activator]::CreateInstance($assembly.GetType('DataEnhance.App'))
$app.InitializeComponent()
[Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new())
$instance = [Reflection.BindingFlags]'Instance,NonPublic'
$static = [Reflection.BindingFlags]'Static,NonPublic'
$trained = $assembly.GetType('DataEnhance.Annotations.TrainedModel')
$task = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTask'),$AnnotationType)
$tool = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTool'),'Model')
$optionsType = $assembly.GetType('DataEnhance.Annotations.AnnotationOptions')
$datasetType = $assembly.GetType('DataEnhance.Annotations.AnnotationDataset')
$storeType = $assembly.GetType('DataEnhance.Annotations.BatchPredictionStore')
$window = [Activator]::CreateInstance($assembly.GetType('DataEnhance.MainWindow'))
$editor = $window.FindName('_annotationEditor')
$editorType = $editor.GetType()
$list = $editor.FindName('CandidateList')
$notice = $editor.FindName('Notice')
$preview = [Windows.Controls.Border]::new()
$rootContent = $window.Content
$window.Content = $null
$preview.Child = $rootContent
$viewport = [Windows.Size]::new(1250,770)
$preview.Measure($viewport)
$preview.Arrange([Windows.Rect]::new($viewport))
$preview.UpdateLayout()
$samples = [Collections.Generic.List[object]]::new()

function Assert($condition,[string]$message) {
    if (!$condition) { throw "$message ($($notice.Text))" }
}

function Wait-Editor([Threading.Tasks.Task]$operation,[switch]$CancelAfterProgress) {
    if (!$operation.IsCompleted) {
        $frame = [Windows.Threading.DispatcherFrame]::new()
        $timer = [Windows.Threading.DispatcherTimer]::new([Windows.Threading.DispatcherPriority]::ApplicationIdle)
        $timer.Interval = [TimeSpan]::FromMilliseconds(5)
        $deadline = [DateTime]::UtcNow.AddMinutes(3)
        $timer.Add_Tick({
            if ($CancelAfterProgress -and $editor.FindName('CancelDatasetOperation').IsEnabled -and
                $editor.FindName('DatasetOperationProgress').Value -ge 2) {
                Click 'CancelDatasetOperation'
            }
            if ($operation.IsCompleted -or [DateTime]::UtcNow -ge $deadline) { $frame.Continue = $false }
        })
        try { $timer.Start(); [Windows.Threading.Dispatcher]::PushFrame($frame) }
        finally { $timer.Stop() }
    }
    Assert $operation.IsCompleted 'The editor operation timed out.'
    $result = $operation.GetAwaiter().GetResult()
    if ($operation.GetType().IsGenericType -and $result -ne $null -and $result.GetType().Name -ne 'VoidTaskResult') { $result }
}

function Invoke-Editor([string]$method,[object[]]$arguments = @()) {
    $editorType.GetMethod($method,$instance).Invoke($editor,$arguments)
}

function Click([string]$name) {
    $button = $editor.FindName($name)
    Assert $button.IsEnabled "$name is disabled."
    $button.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Primitives.ButtonBase]::ClickEvent))
}

function New-Fixture([string]$name) {
    $parent = Join-Path $run $name
    $imagesPath = Join-Path $parent 'images'
    $null = New-Item -ItemType Directory -Path $imagesPath
    for ($n=0; $n -lt $Images; $n++) {
        Copy-Item -LiteralPath $photo.FullName -Destination (Join-Path $imagesPath ('{0:D3}{1}' -f $n,$photo.Extension))
    }
    $parent
}

function Set-Dataset([string]$parent,[switch]$Restore,[switch]$WithoutModel) {
    $arguments = $optionsType.GetConstructors()[0].Invoke([object[]]@("$parent\images",'','',$task,$true,$false,$false))
    $dataset = $datasetType.GetMethod('Open',$static).Invoke($null,[object[]]@($arguments.PSObject.BaseObject))
    $store = if ($Restore) { $storeType.GetConstructors($instance)[0].Invoke([object[]]@($dataset.PSObject.BaseObject)) }
    Invoke-Editor 'CancelPhotoPrefetch'
    $editorType.GetField('_dataset',$instance).SetValue($editor,$dataset)
    $editorType.GetField('_batchStore',$instance).SetValue($editor,$store)
    $editorType.GetField('_pauseBatchReview',$instance).SetValue($editor,(!$Restore))
    $editorType.GetField('_trainedModel',$instance).SetValue($editor,$(if (!$WithoutModel) { $model }))
    $editor.FindName('ImageFilter').SelectedIndex = 0
    $editor.FindName('ImageList').ItemsSource = $datasetType.GetProperty('Images',$instance).GetValue($dataset)
    if ($Restore) {
        $headers = $storeType.GetMethod('ReadHeaders',$instance).Invoke($store,$null)
        Invoke-Editor 'SetBatchHeaders' (,[object]$headers)
    } else {
        $editorType.GetField('_batchPending',$instance).GetValue($editor).Clear()
    }
    $loaded = $editorType.GetMethod('ReadImage',$static).Invoke($null,[object[]]@($dataset.PSObject.BaseObject,[int]0))
    Invoke-Editor 'SetImage' @([int]0,$loaded.PSObject.BaseObject)
    $editor.FindName('AutoPredict').IsChecked = $false
    $editor.FindName('PredictionConfidence').Text = $Confidence.ToString([Globalization.CultureInfo]::InvariantCulture)
    if (!$WithoutModel) { Invoke-Editor 'SetTool' @($tool,$false) }
}

function Candidate-Geometry {
    $items = $editorType.GetField('_candidates',$instance).GetValue($editor)
    ConvertTo-Json -InputObject $items -Depth 5 -Compress
}

function Record([string]$mode,[string]$metric,[int]$iteration,[int]$frame,[double]$ms) {
    $samples.Add([pscustomobject]@{Mode=$mode; Metric=$metric; Iteration=$iteration; Frame=$frame; Milliseconds=[math]::Round($ms,3)})
}

function Find-Labels([string]$parent) {
    if (Test-Path -LiteralPath "$parent\labels") {
        Get-ChildItem -LiteralPath "$parent\labels" -File -Recurse -Filter '*.txt'
    }
}

$python = $trained.GetMethod('ConfiguredPython',$static).Invoke($null,$null)
Assert $python 'Set DATAENHANCE_YOLO_PYTHON to use the existing YOLO Python environment.'
$model = $null
try {
    $model = Wait-Editor ($trained.GetMethod('Open',$static).Invoke($null,[object[]]@($python,$modelPath,$task)))
    $baseline = New-Fixture '逐图'
    Set-Dataset $baseline
    Wait-Editor (Invoke-Editor 'RunModelPrediction')
    Assert ($list.Items.Count -ge $(if ($SkipRecovery) { 1 } else { 2 })) 'The image did not produce enough candidates for this test.'
    $expected = Candidate-Geometry
    for ($iteration=1; $iteration -le $Repeats; $iteration++) {
        $batch = New-Fixture "批量-$iteration"
        $modes = if ($iteration % 2) { 'Single','Batch' } else { 'Batch','Single' }
        foreach ($mode in $modes) {
            Set-Dataset $(if ($mode -eq 'Single') { $baseline } else { $batch })
            $total = [Diagnostics.Stopwatch]::StartNew()
            if ($mode -eq 'Batch') {
                Wait-Editor (Invoke-Editor 'RunBatchPrediction')
                Record $mode 'Generate' $iteration -1 $total.Elapsed.TotalMilliseconds
                Assert ($notice.Text.Contains("已处理 $Images/$Images") -and $notice.Text.Contains('复用 0') -and
                    $notice.Text.Contains('失败 0')) 'Batch generation failed or reused an existing benchmark result.'
                Assert (@(Find-Labels $batch).Count -eq 0) 'Batch generation wrote a label.'
                Assert (!(Test-Path -LiteralPath "$batch\class_info.json")) 'Batch generation wrote class metadata.'
            }
            for ($n=0; $n -lt $Images; $n++) {
                $watch = [Diagnostics.Stopwatch]::StartNew()
                Wait-Editor (Invoke-Editor 'Navigate' (,[int]$n))
                if ($mode -eq 'Single') { Wait-Editor (Invoke-Editor 'RunModelPrediction') }
                $preview.UpdateLayout()
                $watch.Stop()
                $total.Stop()
                if ($n -gt 0) { Record $mode 'ReviewReady' $iteration $n $watch.Elapsed.TotalMilliseconds }
                Assert ((Candidate-Geometry) -ceq $expected) "Candidate geometry changed at image $n."
                $total.Start()
            }
            if ($mode -eq 'Single') { Record $mode 'Generate' $iteration -1 $total.Elapsed.TotalMilliseconds }
        }
    }

    if ($SkipRecovery) {
        Set-Dataset $batch -Restore -WithoutModel
        Invoke-Editor 'AcceptModelCandidate' (,[int]0)
        if ($list.Items.Count -gt 0) { Click 'ClearPredictions' }
        Wait-Editor (Invoke-Editor 'CompleteBatchReview')
        $saved = @(Find-Labels $batch)
        Assert ($saved.Count -eq 1 -and $saved[0].BaseName -eq '000') 'Review wrote unexpected label files.'
        $native = & (Join-Path $bin 'VisionWorker.exe') op preview task $AnnotationType image "$batch\images\000$($photo.Extension)" label $saved[0].FullName preview "$batch\saved.png"
        Assert ($LASTEXITCODE -eq 0 -and 'OBJECTS 1' -in $native) 'The reviewed label failed native readback.'
        Write-Host "BATCH REVIEW AND NATIVE READBACK PASSED: $AnnotationType"
    }
    if (!$SkipRecovery) {
        $suite = New-Fixture '恢复验证'
        $badImage = Join-Path $suite "images\坏图$($photo.Extension)"
        Set-Content -LiteralPath $badImage 'invalid image'
        Set-Dataset $suite
        Wait-Editor (Invoke-Editor 'RunBatchPrediction') -CancelAfterProgress
        $summary = $notice.Text
        Assert ($summary -match '已停止.*已处理 (\d+)/' -and [int]$Matches[1] -ge 2 -and
            [int]$Matches[1] -lt $Images) 'Cancellation did not retain a partial batch.'
        $partial = [int]$Matches[1]
        Assert (@(Find-Labels $suite).Count -eq 0) 'Cancellation wrote a label.'
        Wait-Editor (Invoke-Editor 'RunBatchPrediction')
        Assert ($notice.Text.Contains("复用 $partial") -and $notice.Text.Contains('失败 1')) 'Resume did not reuse completed results or isolate the corrupt image.'
        $editor.FindName('ImageFilter').SelectedIndex = 6
        Assert ($editor.FindName('ImageList').Items.Count -eq 1) 'The failure filter did not locate the corrupt image.'
        $editor.FindName('ImageFilter').SelectedIndex = 0
        Assert (@(Find-Labels $suite).Count -eq 0) 'Resume wrote a label.'

        $manualOptions=$optionsType.GetConstructors()[0].Invoke([object[]]@("$suite\images",'','',$task,$true,$false,$false))
        Wait-Editor (Invoke-Editor 'OpenSource' @($manualOptions.PSObject.BaseObject,$null,$null))
        $editor.FindName('PredictionConfidence').Text='1'
        Wait-Editor (Invoke-Editor 'ActivateDetector')
        Assert ($list.Items.Count -eq 0 -and $editor.FindName('ImageList').Tag -eq 'Collapsed') 'Single prediction reused stored candidates.'
        $editor.FindName('PredictionConfidence').Text=$Confidence.ToString([Globalization.CultureInfo]::InvariantCulture)
        Wait-Editor (Invoke-Editor 'ActivateDetector')
        Assert ((Candidate-Geometry) -ceq $expected) 'Single inference ignored current threshold.'
        Wait-Editor (Invoke-Editor 'Navigate' (,[int]1))
        Assert ($list.Items.Count -eq 0) 'Unchecked auto-prediction ignored.'
        Set-Dataset $suite -Restore -WithoutModel
        Assert ((Candidate-Geometry) -ceq $expected) 'Reopening without a loaded model did not restore candidates.'
        $draw = [Enum]::Parse($tool.GetType(),'Draw')
        $activeTool = $editorType.GetField('_tool',$instance)
        if ($AnnotationType -eq 'Det') {
            # 同一组测试图片的矩形四角也是合法的 Seg 轮廓。分别写入隔离的 Seg 待审缓存。
            $storeField = $editorType.GetField('_batchStore',$instance)
            $detStore = $storeField.GetValue($editor)
            $task = [Enum]::Parse($task.GetType(),'Seg')
            Set-Dataset $suite -Restore -WithoutModel
            $segStore = $storeField.GetValue($editor)
            $lease = $storeType.GetMethod('LockWrites',$instance).Invoke($segStore,$null)
            try {
                foreach ($n in 0..2) {
                    $item = $storeType.GetMethod('ReadPending',$instance).Invoke($detStore,([object[]]@([int]$n)))
                    $storeType.GetMethod('Write',$instance).Invoke($segStore,[object[]]@([int]$n,$item.Item1,$item.Item2))
                }
            } finally { $lease.Dispose() }
            $segOptions=$optionsType.GetConstructors()[0].Invoke([object[]]@("$suite\images",'','',$task,$true,$false,$false))
            Wait-Editor (Invoke-Editor 'OpenSource' @($segOptions.PSObject.BaseObject,$null,$null))
            Assert ($null -eq $storeField.GetValue($editor) -and $editorType.GetField('_batchPending',$instance).GetValue($editor).Count -eq 0) 'Opened historical predictions automatically.'
            Assert ($editor.FindName('BatchReviewOptions').Visibility -eq 'Collapsed' -and
                $editor.FindName('ImageList').Tag -eq 'Collapsed' -and $list.Items.Count -eq 0) 'Review shown on open.'
            foreach ($n in 1,2,0) {
                Wait-Editor (Invoke-Editor 'Navigate' (,[int]$n))
                Assert ($activeTool.GetValue($editor) -eq $draw -and $list.Items.Count -eq 0) 'Seg tool was changed.'
            }
            Wait-Editor (Invoke-Editor 'ManageBatchHistory' (,$false))
            Assert ($editorType.GetField('_batchPending',$instance).GetValue($editor).Count -eq 3) 'Explicit restore failed.'
            Wait-Editor (Invoke-Editor 'OpenNextBatchReview')
            Assert ($activeTool.GetValue($editor) -eq $tool -and $list.Items.Count -gt 0) 'Explicit next review failed.'
            foreach ($manual in 'Smart','Select','Pan','Draw') {
                Wait-Editor (Invoke-Editor 'Navigate' (,[int]2))
                Assert ($list.Items[0].Caption -match '^[01]\.\d{2} · ') 'Expected a decimal confidence score.'
                Invoke-Editor 'SetTool' @([Enum]::Parse($tool.GetType(),$manual),$false)
                Wait-Editor (Invoke-Editor 'Navigate' (,[int]1))
                Assert ($activeTool.GetValue($editor).ToString() -eq $manual -and $list.Items.Count -eq 0) "Model replaced $manual."
                Wait-Editor (Invoke-Editor 'ManageBatchHistory' (,$false))
            }
            $removed = $storeType.GetMethod('Clear',$instance).Invoke($segStore,(,[Threading.CancellationToken]::None))
            Assert ($removed -eq 3 -and (Test-Path "$suite/images/000$($photo.Extension)")) 'Cache scope error'
            $task = [Enum]::Parse($task.GetType(),'Det')
            Set-Dataset $suite -Restore -WithoutModel
            Write-Host 'SEG POLYGON NAVIGATION PASSED'
        }
        foreach ($auto in $true,$false) {
            $editor.FindName('AutoPredict').IsChecked = $auto
            Invoke-Editor 'SetTool' @($draw,$false)
            foreach ($target in 1,2,1,0) {
                Wait-Editor (Invoke-Editor 'Navigate' (,[int]$target))
                Assert ($activeTool.GetValue($editor) -eq $draw -and $list.Items.Count -eq 0) 'Pending review interrupted manual drawing.'
            }
            Wait-Editor (Invoke-Editor 'ManageBatchHistory' (,$false))
            Assert ((Candidate-Geometry) -ceq $expected) 'Explicit review did not recover pending candidates.'
        }
        Write-Host 'MANUAL TOOL RETENTION AND REVIEW RESTORE PASSED'
        $preview.UpdateLayout()
        $capture = [Windows.Media.Imaging.RenderTargetBitmap]::new(1250,770,96,96,[Windows.Media.PixelFormats]::Pbgra32)
        $capture.Render($preview)
        $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
        $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($capture))
        $file = [IO.File]::Create((Join-Path $run 'review.png'))
        try { $encoder.Save($file) } finally { $file.Dispose() }

        Click 'ClearPredictions'
        Invoke-Editor 'Undo'
        Assert ((Candidate-Geometry) -ceq $expected) 'Undo did not restore rejected candidates.'
        Click 'ClearPredictions'
        Wait-Editor (Invoke-Editor 'CompleteBatchReview')
        Assert (@(Find-Labels $suite).Count -eq 0) 'Rejecting all candidates created a negative label.'
        Assert ($editorType.GetField('_imageIndex',$instance).GetValue($editor) -eq 1) 'Finishing the review did not advance.'
        Invoke-Editor 'AcceptModelCandidate' (,[int]0)
        Assert (!(Invoke-Editor 'SaveCurrent')) 'An incomplete review could be saved.'
        Assert (@(Find-Labels $suite).Count -eq 0) 'Accepting a candidate wrote a label before confirmation.'
        Assert (!(Test-Path -LiteralPath "$suite\class_info.json")) 'Incomplete review wrote class metadata.'
        Click 'ClearPredictions'
        Wait-Editor (Invoke-Editor 'CompleteBatchReview')
        $saved = @(Find-Labels $suite)
        Assert ($saved.Count -eq 1 -and $saved[0].BaseName -eq '001') 'Review wrote unexpected label files.'
        $native = & (Join-Path $bin 'VisionWorker.exe') op preview task $AnnotationType image "$suite\images\001$($photo.Extension)" label $saved[0].FullName preview "$suite\saved.png"
        Assert ($LASTEXITCODE -eq 0 -and 'OBJECTS 1' -in $native) 'The reviewed label failed native readback.'

        Wait-Editor (Invoke-Editor 'Navigate' (,[int]3))
        Invoke-Editor 'AcceptModelCandidate' (,[int]0)
        Click 'ClearPredictions'
        $external = Join-Path $suite 'labels\003.txt'
        Copy-Item -LiteralPath $saved[0].FullName -Destination $external
        $externalHash = (Get-FileHash -LiteralPath $external).Hash
        Assert (!(Invoke-Editor 'SaveCurrent') -and (Get-FileHash -LiteralPath $external).Hash -eq $externalHash) 'Review overwrote a concurrent label change.'

        Copy-Item -LiteralPath $photo.FullName -Destination $badImage -Force
        $changed = Get-Item -LiteralPath "$suite\images\002$($photo.Extension)"
        $changed.LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-1)
        Set-Dataset $suite -Restore
        Wait-Editor (Invoke-Editor 'Navigate' (,[int]2))
        Assert ($list.Items.Count -eq 0 -and $notice.Text.Contains('图像已变更')) 'An outdated candidate was presented for review.'
        Wait-Editor (Invoke-Editor 'RunBatchPrediction')
        Assert ($list.Items.Count -ge 2 -and $notice.Text.Contains('失败 0')) 'Changed and repaired images were not reprocessed.'
        $editor.FindName('PredictionConfidence').Text = '1'
        Wait-Editor (Invoke-Editor 'RunBatchPrediction')
        Assert ($notice.Text.Contains('待审 0') -and @(Find-Labels $suite).Count -eq 2) 'Empty inference wrote labels or left pending candidates.'
        $classFixture = New-Fixture '类别并发'
        Set-Dataset $classFixture
        Wait-Editor (Invoke-Editor 'RunBatchPrediction')
        Invoke-Editor 'AcceptModelCandidate' (,[int]0)
        Click 'ClearPredictions'
        $classFile = Join-Path $classFixture 'class_info.json'
        $externalClass = '{"class_ids":[999],"class_names":["保留外部类别"]}'
        Set-Content -LiteralPath $classFile $externalClass
        Assert ((Invoke-Editor 'SaveCurrent') -and @(Find-Labels $classFixture).Count -eq 1 -and
            (Get-Content -LiteralPath $classFile) -ceq $externalClass) 'A concurrent class metadata change blocked the label or was lost.'
        Write-Host "CANCELLATION / RESUME / REOPEN / STALE IMAGE / REVIEW / EMPTY PASSED: $suite"
    }
} finally {
    if ($model) { $model.Dispose() }
    $samples | Export-Csv -LiteralPath (Join-Path $run 'samples.csv') -Encoding utf8
    Write-Host "BATCH PREDICTION MEASUREMENTS: $run"
}
