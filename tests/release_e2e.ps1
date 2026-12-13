#Requires -Version 7.6
param(
    [Parameter(Mandatory)][string]$YoloModel,
    [Parameter(Mandatory)][string]$PrimaryImage,
    [Parameter(Mandatory)][string]$SecondaryImage,
    [Parameter(Mandatory)][string]$Python,
    [string]$AppDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release')
)
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run with pwsh -Sta.' }
$bin = (Resolve-Path -LiteralPath $AppDirectory).Path
$modelPath = (Resolve-Path -LiteralPath $YoloModel).Path
$pythonPath = (Resolve-Path -LiteralPath $Python).Path
$run = Join-Path $PSScriptRoot ('run_release_e2e_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff') + "_$PID")
$raw = Join-Path $run '原图'
$null = New-Item -ItemType Directory -Path "$raw\images"
$env:DATAENHANCE_USER_DIR = Join-Path $run 'user'
$env:DATAENHANCE_YOLO_PYTHON = $pythonPath
$env:YOLO_CONFIG_DIR = Join-Path $run 'yolo-config'
$env:YOLO_AUTOINSTALL = 'false'
$env:YOLO_OFFLINE = 'true'
$env:PYTHONDONTWRITEBYTECODE = '1'
$env:PYTHONIOENCODING = 'utf-8'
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
Add-Type -AssemblyName System.Drawing
$a = Get-Item -LiteralPath $PrimaryImage
$b = Get-Item -LiteralPath $SecondaryImage
$aName = '00-第一图' + $a.Extension
$bName = '01-第二图' + $b.Extension
$rejectedName = '03-拒绝样本' + $a.Extension
Copy-Item -LiteralPath $a.FullName -Destination "$raw\images\$aName"
Copy-Item -LiteralPath $b.FullName -Destination "$raw\images\$bName"
Copy-Item -LiteralPath $a.FullName -Destination "$raw\images\$rejectedName"
$blank = [Drawing.Bitmap]::new(640,640)
try {
    $graphics = [Drawing.Graphics]::FromImage($blank)
    try { $graphics.Clear([Drawing.Color]::DimGray) } finally { $graphics.Dispose() }
    $blank.Save("$raw\images\02-负样本.png",[Drawing.Imaging.ImageFormat]::Png)
} finally { $blank.Dispose() }

$instance = [Reflection.BindingFlags]'Instance,NonPublic'
$static = [Reflection.BindingFlags]'Static,NonPublic'
$task = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTask'),'Det')
$optionsType = $assembly.GetType('DataEnhance.Annotations.AnnotationOptions')
$datasetType = $assembly.GetType('DataEnhance.Annotations.AnnotationDataset')
$trainedType = $assembly.GetType('DataEnhance.Annotations.TrainedModel')
$window = [Activator]::CreateInstance($assembly.GetType('DataEnhance.MainWindow'))
$windowType = $window.GetType()
$editor = $window.FindName('_annotationEditor')
$editorType = $editor.GetType()
$list = $editor.FindName('CandidateList')
$notice = $editor.FindName('Notice')
$pages = $windowType.GetField('_pages',$instance).GetValue($window)

function Assert($condition,[string]$message) {
    if (!$condition) { throw "ASSERT: $message ($($notice.Text))" }
}
function Wait-Task([Threading.Tasks.Task]$taskToWait) {
    if (!$taskToWait.IsCompleted) {
        $frame = [Windows.Threading.DispatcherFrame]::new()
        $timer = [Windows.Threading.DispatcherTimer]::new([Windows.Threading.DispatcherPriority]::ApplicationIdle)
        $timer.Interval = [TimeSpan]::FromMilliseconds(10)
        $deadline = [DateTime]::UtcNow.AddMinutes(3)
        $timer.Add_Tick({ if ($taskToWait.IsCompleted -or [DateTime]::UtcNow -ge $deadline) { $frame.Continue = $false } })
        try { $timer.Start(); [Windows.Threading.Dispatcher]::PushFrame($frame) } finally { $timer.Stop() }
    }
    Assert $taskToWait.IsCompleted 'Dispatcher timed out.'
    $result = $taskToWait.GetAwaiter().GetResult()
    if ($result -ne $null -and $result.GetType().Name -ne 'VoidTaskResult') { $result }
}
function Invoke-Editor([string]$method,[object[]]$arguments = @()) {
    $editorType.GetMethod($method,$instance).Invoke($editor,$arguments)
}
function Click([string]$name) {
    $button = $editor.FindName($name)
    Assert $button.IsEnabled "$name is disabled."
    $button.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Primitives.ButtonBase]::ClickEvent))
}
function Source([string]$images,[string]$labels) {
    $optionsType.GetConstructors()[0].Invoke([object[]]@($images.PSObject.BaseObject,$labels.PSObject.BaseObject,'',$task,$true,$false,$false))
}
function Invoke-MainBatch([string]$op,[string]$images,[string]$labels,[hashtable]$values) {
    $page = $pages[$op]
    $type = $page.GetType()
    $fields = $type.GetField('Fields').GetValue($page)
    $checks = $type.GetField('Checks').GetValue($page)
    $fields['images'].Text = $images
    $fields['labels'].Text = $labels
    $fields['outImages'].Text = "$run\$op\images"
    $fields['outLabels'].Text = "$run\$op\labels"
    foreach ($key in $values.Keys) {
        if ($checks.ContainsKey($key)) { $checks[$key].IsChecked = $values[$key] }
        else { $fields[$key].Text = $values[$key] }
    }
    Wait-Task ($windowType.GetMethod('Run',$instance).Invoke($window,[object[]]@($page.PSObject.BaseObject,$op)))
    $report = $type.GetField('Reports').GetValue($page)['Det']
    Assert ($report -and $report.Failures.Count -eq 0) "$op did not complete successfully."
    $outputs = @(Get-ChildItem -LiteralPath $report.OutImages -File -Recurse |
        Where-Object Extension -In '.jpg','.jpeg','.png')
    $texts = @(Get-ChildItem -LiteralPath $report.OutLabels -File -Recurse -Filter '*.txt')
    $origins = @(Get-ChildItem -LiteralPath $report.OutImages -File -Recurse -Filter '*.origin.tsv')
    Assert ($outputs.Count -gt 0 -and $outputs.Count -eq $texts.Count -and $texts.Count -eq $origins.Count) "$op pair or origin count mismatch."
    Write-Host "$op : $($report.Summary)"
    [pscustomobject]@{Images=$report.OutImages; Labels=$report.OutLabels; Count=$outputs.Count}
}
function Groups-DoNotCross($records) {
    foreach ($key in @({$_.group},{$_.sha256},{$_.origin.originalSha256},{$_.origin.originalImage})) {
        foreach ($group in ($records | Group-Object -Property $key)) {
            Assert (@($group.Group.split | Sort-Object -Unique).Count -eq 1) "Leakage for $($group.Name)."
        }
    }
}

Write-Host "RELEASE E2E RUN: $run"
$initial = Source "$raw\images" "$raw\labels"
$dataset = $datasetType.GetMethod('Open',$static).Invoke($null,[object[]]@($initial.PSObject.BaseObject))
$model = Wait-Task ($trainedType.GetMethod('Open',$static).Invoke($null,[object[]]@($pythonPath.PSObject.BaseObject,$modelPath.PSObject.BaseObject,$task)))
try {
    $editorType.GetField('_dataset',$instance).SetValue($editor,$dataset)
    $editorType.GetField('_trainedModel',$instance).SetValue($editor,$model)
    $editor.FindName('ImageList').ItemsSource = $datasetType.GetProperty('Images',$instance).GetValue($dataset)
    $image = $editorType.GetMethod('ReadImage',$static).Invoke($null,[object[]]@($dataset.PSObject.BaseObject,[int]0))
    Invoke-Editor 'SetImage' @([int]0,$image.PSObject.BaseObject)
    $editor.FindName('AutoPredict').IsChecked = $false
    $editor.FindName('PredictionConfidence').Text = '0.25'
    Wait-Task (Invoke-Editor 'RunBatchPrediction')
    Assert ($notice.Text.Contains('已处理 4/4') -and $notice.Text.Contains('失败 0') -and $notice.Text.Contains('待审 3')) 'Incorrect preannotation statuses.'
    Assert (!(Test-Path -LiteralPath "$raw\labels")) 'Prediction wrote labels before review.'
    Write-Host $notice.Text
    $candidateField = $editorType.GetField('_candidates',$instance)
    $indexField = $editorType.GetField('_imageIndex',$instance)
    for ($i=0; $i -lt 2; $i++) {
        Assert ($indexField.GetValue($editor) -eq $i) 'Review did not advance to the next positive image.'
        $candidates = @($candidateField.GetValue($editor))
        $person = $candidates | Where-Object Name -eq 'person' | Select-Object -First 1
        Assert $person 'Each positive source should provide a person candidate.'
        $index = [Array]::IndexOf($candidates,$person)
        Assert ($index -ge 0) 'The selected proposal no longer belongs to this image.'
        Invoke-Editor 'AcceptModelCandidate' (,[int]$index)
        if ($list.Items.Count -gt 0) {
            Assert (!(Invoke-Editor 'SaveCurrent')) 'Incomplete review unexpectedly saved labels.'
            Click 'ClearPredictions'
            Invoke-Editor 'Undo'
            Assert ($list.Items.Count -gt 0) 'Undo did not restore the rejected candidates.'
            Click 'ClearPredictions'
        }
        $stem = [IO.Path]::GetFileNameWithoutExtension(@($aName,$bName)[$i])
        Assert (!(Test-Path -LiteralPath "$raw\labels\$stem.txt")) 'Acceptance wrote before the review was finished.'
        Wait-Task (Invoke-Editor 'CompleteBatchReview')
        Assert (@(Get-Content -LiteralPath "$raw\labels\$stem.txt").Count -eq 1) 'The completed review did not publish one person label.'
    }
    Assert ($indexField.GetValue($editor) -eq 3) 'The next pending image was not the rejection test.'
    Click 'ClearPredictions'
    Wait-Task (Invoke-Editor 'CompleteBatchReview')
    Assert (!(Test-Path -LiteralPath "$raw\labels\03-拒绝样本.txt")) 'Rejecting all candidates created a label.'
    Wait-Task (Invoke-Editor 'Navigate' (,[int]2))
    Assert ($list.Items.Count -eq 0 -and !(Test-Path -LiteralPath "$raw\labels\02-负样本.txt")) 'An empty prediction was treated as a negative.'
    Click 'MarkNegative'
    Assert ((Get-Item -LiteralPath "$raw\labels\02-负样本.txt").Length -eq 0) 'Explicit negative was not stored.'
    Write-Host 'REVIEW PASSED: two positive labels, one explicit negative, one rejected image with no TXT.'
} finally { $model.Dispose() }

$fmt = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.ExportFormat'),'Yolo')
$exportOptions = $assembly.GetType('DataEnhance.Annotations.ExportOptions').GetConstructors()[0].
    Invoke([object[]]@($fmt,$run.PSObject.BaseObject,$false,$true))
$approved = $assembly.GetType('DataEnhance.Annotations.AnnotationExporter').GetMethod('Export',$static).
    Invoke($null,[object[]]@($dataset.PSObject.BaseObject,$null,$exportOptions.PSObject.BaseObject))
Assert ($approved.Images -eq 3 -and $approved.Objects -eq 2) 'Reviewed YOLO export included an unreviewed image.'
$tile = Invoke-MainBatch 'tile' "$($approved.Directory)\images" "$($approved.Directory)\labels" @{
    width='640'; height='640'; overlapX='0'; overlapY='0'; minArea='1'; workers='2'; keepEmpty=$true
}
$aug = Invoke-MainBatch 'augment' $tile.Images $tile.Labels @{
    count='2'; seed='42'; minArea='1'; workers='8'; keepEmpty=$true; rotate=$false; perspective=$false
    shift=$false; flip=$true; flipRate='1'; brightness=$false; contrast=$false; noise=$false; cutout=$false
}
$optionsTypeSplit = $assembly.GetType('DataEnhance.Annotations.TrainingSplitOptions')
$splitApi = $assembly.GetType('DataEnhance.Annotations.TrainingSplit').GetMethod('Export',$static)
$sources = @((Source "$raw\images" "$raw\labels"),(Source $tile.Images $tile.Labels),(Source $aug.Images $aug.Labels))
$typed = [Array]::CreateInstance($optionsType,$sources.Count)
for ($i=0; $i -lt $sources.Count; $i++) { $typed.SetValue($sources[$i].PSObject.BaseObject,$i) }
$settings = $optionsTypeSplit.GetConstructors()[0].Invoke([object[]]@($run.PSObject.BaseObject,[double]0.67,[int]42))
$splitArgs = [object[]]@($typed.PSObject.BaseObject,$settings.PSObject.BaseObject,$null,[Threading.CancellationToken]::None)
$split = $splitApi.Invoke($null,$splitArgs)
$duplicate = $splitApi.Invoke($null,$splitArgs)
$manifest = Join-Path $split.Directory 'split-manifest.jsonl'
$records = @(Get-Content -LiteralPath $manifest | ConvertFrom-Json)
Assert ($records.Count -eq $tile.Count + $aug.Count + 3 -and $split.SkippedUnlabeled -eq 1 -and
    $split.TrainGroups -eq 2 -and $split.ValidationGroups -eq 1) 'Split totals do not correspond to reviewed sources and their derivatives.'
Assert ((Get-FileHash -LiteralPath $manifest).Hash -eq
    (Get-FileHash -LiteralPath (Join-Path $duplicate.Directory 'split-manifest.jsonl')).Hash) 'Repeated seed changed the manifest.'
Groups-DoNotCross $records
$settings.OriginalsOnly=$true
$strict=$splitApi.Invoke($null,$splitArgs)
$clean=@(Get-Content -LiteralPath (Join-Path $strict.Directory 'split-manifest.jsonl') | ConvertFrom-Json)
Groups-DoNotCross $clean
$summaryStrict=Get-Content -LiteralPath (Join-Path $strict.Directory 'split-summary.json') -Raw | ConvertFrom-Json
Assert (@($clean | Where-Object {$_.split -eq 'val' -and $_.origin.operation -ne 'original'}).Count -eq 0 -and
    $strict.ValidationImages -eq 1 -and $summaryStrict.excluded+$clean.Count -eq $records.Count) 'Strict validation did not isolate originals.'
Write-Host "ORIGINALS ONLY: $($strict.TrainImages)/$($strict.ValidationImages), excluded $($summaryStrict.excluded)"
foreach ($family in ($records | Group-Object { $_.origin.originalSha256 })) {
    Assert ('original' -in $family.Group.origin.operation -and 'tile' -in $family.Group.origin.operation -and
        ('augment' -in $family.Group.origin.operation -or 'augment-copy' -in $family.Group.origin.operation)) 'An original family lost a processing stage.'
}
Write-Host "SPLIT PASSED: $($split.TrainImages)/$($split.ValidationImages) images, $($split.TrainGroups)/$($split.ValidationGroups) original groups."
& $pythonPath (Join-Path $PSScriptRoot 'yolo_training_split_check.py') ($strict.Directory) detect --train
Assert ($LASTEXITCODE -eq 0) 'YOLO did not train on the reviewed and split data.'
$summary = [ordered]@{ Release=$bin; Model=$modelPath; Inputs=4; ReviewedPositives=2; ConfirmedNegatives=1; Rejected=1
    Tiles=$tile.Count; Augmented=$aug.Count; TrainImages=$split.TrainImages; ValidationImages=$split.ValidationImages
    OriginalsOnly=$summaryStrict; StrictDirectory=$strict.Directory; TrainGroups=$split.TrainGroups; ValidationGroups=$split.ValidationGroups; Seed=42; DataYaml=(Join-Path $split.Directory 'data.yaml')
    ModelSha256=(Get-FileHash -LiteralPath $modelPath).Hash; AppSha256=(Get-FileHash -LiteralPath (Join-Path $bin 'DataEnhance.dll')).Hash }
$summary | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $run 'acceptance.json')
Write-Host "RELEASE E2E PASSED: $run"
