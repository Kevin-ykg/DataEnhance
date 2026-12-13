$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$run=Join-Path $PSScriptRoot ('ui_paths_classes_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
$env:DATAENHANCE_USER_DIR=Join-Path $run 'user'
$dataset="$run\训练数据";$images="$dataset\images";$labels="$dataset\labels";$otherLabels="$run\标签来源\labels"
New-Item -ItemType Directory -Path $images,$labels,$otherLabels|Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$b=[Drawing.Bitmap]::new(100,100);$b.Save("$images\a.png",[Drawing.Imaging.ImageFormat]::Png);$b.Dispose()
Copy-Item "$images\a.png" "$images\b.png"
Set-Content "$labels\a.txt" '7 0.5 0.5 0.5 0.5' -Encoding utf8
Set-Content "$labels\b.txt" '99 0.5 0.5 0.5 0.5' -Encoding utf8
Set-Content "$dataset\class_info.json" '{"class_ids":[7,2,42],"class_names":["划痕","凹陷","污渍"]}' -Encoding utf8
Set-Content "$run\override.json" '{"class_ids":[7,2],"class_names":["自定义类别","备用"]}' -Encoding utf8
$noJson="$run\no_json";New-Item -ItemType Directory -Path "$noJson\images","$noJson\labels"|Out-Null
Copy-Item "$images\a.png" "$noJson\images\a.png";Copy-Item "$labels\a.txt" "$noJson\labels\a.txt"
$old="$root\build\perf-baseline-v2\VisionWorker.exe";$new="$root\release\VisionWorker.exe"
if(Test-Path $old){
    & $old op preview task Det image "$images\a.png" label "$labels\a.txt" preview "$run\old.png"|Out-Null
    if($LASTEXITCODE-ne0){throw 'Old overlay failed'}
    $result=& $new op preview task Det image "$images\a.png" label "$labels\a.txt" preview "$run\new.png"
    if($LASTEXITCODE-ne0 -or ($result-join "`n")-notmatch'CLASS_ID 7'){throw 'Class ID protocol failed'}
    if((Get-FileHash "$run\old.png").Hash-ne(Get-FileHash "$run\new.png").Hash){throw 'ID image overlay changed'}
}
$p=Start-Process -FilePath "$root\release\DataEnhance.exe" -WorkingDirectory "$root\release" -WindowStyle Hidden -PassThru
try{
    Start-Sleep -Seconds 2;$p.Refresh();if($p.HasExited-or $p.MainWindowHandle-eq0){throw 'WPF did not start'}
    $w=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    function Find([string]$name,$type){
        $n=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name)
        $t=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$type)
        $e=$w.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.AndCondition]::new($n,$t))
        if(!$e){throw "Control not found: $name"}
        return $e
    }
    function Field([string]$name){(Find $name ([Windows.Automation.ControlType]::Edit)).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)}
    function SetField([string]$name,[string]$value){(Field $name).SetValue($value)}
    function SelectTab([string]$name){(Find $name ([Windows.Automation.ControlType]::TabItem)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select();Start-Sleep -Milliseconds 200}
    function AssertField([string]$name,[string]$value){$actual=(Field $name).Current.Value;if($actual-ne$value){throw "$name expected $value, got $actual"}}
    function AssertDirectories([string[]]$dirs){foreach($dir in $dirs){if(!(Test-Path -LiteralPath $dir -PathType Container)){throw "Auto directory missing: $dir"}}}
    function AssertText([string]$fragment){
        $e=$w.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition)
                if($e|Where-Object {$_.Current.Name -like "*$fragment*"}){return}
        # Read-only log TextBox exposes content through ValuePattern rather than Name.
        foreach($control in $e){
            if($control.Current.ControlType-ne[Windows.Automation.ControlType]::Edit){continue}
            try{
                $value=$control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
                if($value-like"*$fragment*"){return}
            }catch{}
        }
        throw "Missing UI text: $fragment"
    }
    function LoadPreview{
        (Find '加载数据' ([Windows.Automation.ControlType]::Button)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 850
    }
    function AssertClass([string]$name){
        $n=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'类别ID与名称')
        $grid=$w.FindFirst([Windows.Automation.TreeScope]::Descendants,$n)
        if(!$grid){throw 'Class grid not found'}
        $entries=$grid.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition)
        if(!($entries|Where-Object {$_.Current.Name -eq $name})){throw "Class grid entry missing: $name; entries: $($entries|ForEach-Object {$_.Current.Name})"}
    }
    SelectTab '图像裁切'
    SetField '原始图像目录' "$images\";SetField '原始标签目录' "$labels\"
    Start-Sleep -Milliseconds 250
    AssertField '输出图像目录' "$dataset\images_crop";AssertField '输出标签目录' "$dataset\labels_crop"
    AssertDirectories @("$dataset\images_crop","$dataset\labels_crop")
    AssertText '裁切后单个对象的有效像素面积'
    SetField '输出图像目录' "$run\custom_crop"
    AssertField '输出图像目录' "$run\custom_crop"
    SetField '原始标签目录' $otherLabels
    AssertField '输出标签目录' "$run\标签来源\labels_crop";AssertField '输出图像目录' "$dataset\images_crop"
    AssertDirectories @("$run\标签来源\labels_crop")
    SetField '原始图像目录' "$dataset\images_crop"
    AssertField '输出图像目录' '';AssertField '输出标签目录' ''
    AssertText '自动输出目录与原始数据冲突'
    # A parent directory as label input would contain the auto-generated image output.
    SetField '原始图像目录' $images
    SetField '原始标签目录' $dataset
    AssertField '输出图像目录' '';AssertField '输出标签目录' ''
    SetField '原始标签目录' $otherLabels
    $junction="$run\junction_images"
    $junctionCreated=$false
    try {
        New-Item -ItemType Junction -Path $junction -Target $images -ErrorAction Stop | Out-Null
        $junctionCreated=$true
    } catch {
        Write-Warning "Junction fixture unavailable; skipping junction check: $_"
    }
    if($junctionCreated){
        SetField '原始图像目录' $junction
        AssertField '输出图像目录' '';AssertField '输出标签目录' ''
    }
    SelectTab '数据增强'
    SetField '原始图像目录' $images;SetField '原始标签目录' $labels
    AssertField '输出图像目录' "$dataset\images_aug";AssertField '输出标签目录' "$dataset\labels_aug"
    AssertDirectories @("$dataset\images_aug","$dataset\labels_aug")
    AssertText '增强后单个对象的有效像素面积';AssertText '相同图像、参数和随机种子可复现增强结果'
    $advanced=$w.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'高级参数'))
    $advanced.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    SetField '并行图像数 (1-16)' '16';AssertField '并行图像数 (1-16)' '16'
    SetField '每张图像增强倍数' '2'
    $start=Find '开始数据增强' ([Windows.Automation.ControlType]::Button)
    $start.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $deadline=[DateTime]::Now.AddSeconds(20)
    do{Start-Sleep -Milliseconds 200}while((Get-ChildItem "$dataset\labels_aug" -File -Recurse).Count-lt4-and[DateTime]::Now-lt$deadline)
    Start-Sleep -Milliseconds 400
    if((Get-ChildItem "$dataset\images_aug" -File -Recurse -Filter '*.png').Count-ne4-or (Get-ChildItem "$dataset\labels_aug" -File -Recurse).Count-ne4){throw 'Augment outputs incorrect'}
    SelectTab '标注可视化'
    SetField '图像目录' $images;SetField '标签目录' $labels
    LoadPreview
    AssertText '自动加载 class_info.json';AssertClass '7';AssertClass '划痕';AssertClass '2';AssertClass '凹陷';AssertClass '42';AssertClass '污渍'
    (Find '下一张 (D) ▶' ([Windows.Automation.ControlType]::Button)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 850
    AssertClass '99';AssertClass '（未提供类名）'
    # A different class dictionary alongside the labels must not silently override the dataset root.
    Set-Content "$labels\class_info.json" '{"class_ids":[7],"class_names":["冲突名称"]}' -Encoding utf8
    LoadPreview
    AssertText '发现多份不一致的 class_info.json';AssertClass '7';AssertClass '（未提供类名）'
    (Find '数据路径与标注设置' ([Windows.Automation.ControlType]::Group)).GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    SetField '类别信息文件（可选）' "$run\override.json";LoadPreview
    AssertClass '自定义类别'
    (Find '数据路径与标注设置' ([Windows.Automation.ControlType]::Group)).GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    SetField '类别信息文件（可选）' '';SetField '图像目录' "$noJson\images";SetField '标签目录' "$noJson\labels";LoadPreview
    AssertText '未找到 class_info.json';AssertClass '7';AssertClass '（未提供类名）'
    Write-Host "AUTO OUTPUTS / HINTS / 16-WORKER CONFIG / PREVIEW CLASS TABLE PASS: $run"
}finally{
    if(!$p.HasExited){$null=$p.CloseMainWindow();$null=$p.WaitForExit(2500);if(!$p.HasExited){Stop-Process -Id $p.Id}}
}
