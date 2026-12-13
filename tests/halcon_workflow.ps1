$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$run=Join-Path $PSScriptRoot ('ui_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
$env:DATAENHANCE_USER_DIR=Join-Path $run 'user'
$images="$run\images";$labels="$run\labels";$oi="$run\out_images";$ol="$run\out_labels"
New-Item -ItemType Directory -Path $images,$labels,$oi,$ol|Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$b=[Drawing.Bitmap]::new(80,80);$b.Save("$images\a.png",[Drawing.Imaging.ImageFormat]::Png);$b.Dispose()
Set-Content "$labels\a.txt" '0 0.5 0.5 0.5 0.5'
Set-Content "$run\class_info.json" '{"class_ids":[0],"class_names":["workpiece"]}'
$p=Start-Process -FilePath "$root\release\DataEnhance.exe" -WorkingDirectory "$root\release" -WindowStyle Hidden -PassThru
try{
    Start-Sleep -Seconds 2;$p.Refresh();if($p.HasExited -or $p.MainWindowHandle-eq0){throw 'WPF did not start'}
    $w=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    function Find([string]$name,$kind,$scope=$w){
        $n=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name)
        $t=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$kind)
        $cond=[Windows.Automation.AndCondition]::new($n,$t)
        $e=$scope.FindFirst([Windows.Automation.TreeScope]::Descendants,$cond)
        if($null-eq$e){throw "UI element not found: $name"};return $e
    }
    function SelectTab([string]$name){
        (Find $name ([Windows.Automation.ControlType]::TabItem)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 200
    }
    function SetField([string]$name,[string]$value){
        $e=Find $name ([Windows.Automation.ControlType]::Edit)
        $e.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
    }
    function InvokeButton($name,$scope=$w){
        (Find $name ([Windows.Automation.ControlType]::Button) $scope).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    function ConvertViaUI([string]$op){
        $before=Get-Date
        InvokeButton '开始转换'
        $timeout=[DateTime]::Now.AddSeconds(60)
        do{
            Start-Sleep -Milliseconds 200
            $log=Get-ChildItem "$env:DATAENHANCE_USER_DIR\logs" -Filter "*_Det_$op.log" -ErrorAction SilentlyContinue | Where-Object LastWriteTime -ge $before | Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if($log -and (Select-String -LiteralPath $log.FullName -Pattern '结束：成功 1，失败 0')) {
                Start-Sleep -Milliseconds 250
                if(!(Find '转换报告' ([Windows.Automation.ControlType]::Button)).Current.IsEnabled){throw 'Missing report'}
                return
            }
            if($log -and (Select-String -LiteralPath $log.FullName -Pattern '任务错误')){throw "Failed $op, see $log"}
        }while([DateTime]::Now -lt $timeout)
        throw "Timed out $op"
    }
    SelectTab 'YOLO 转 HALCON'
    SetField '原始图像目录' $images
    SetField '原始标签目录' $labels
    SetField '类别信息文件' "$run\class_info.json"
    SetField '输出 .hdict 文件' "$run\fixture.hdict"
    ConvertViaUI 'import'
    SelectTab 'HALCON 转 YOLO'
    SetField 'hdict 文件' "$run\fixture.hdict"
    SetField '输出目录' "$run\roundtrip"
    ConvertViaUI 'export'
    if(!(Test-Path -LiteralPath "$run\roundtrip\labels\a.txt")){throw 'Missing roundtrip labels'}
    InvokeButton '预览结果'
    Start-Sleep -Seconds 1
    $names=$w.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object {
        $_.Current.Name
        if ($_.Current.ControlType -eq [Windows.Automation.ControlType]::Edit) {
            $_.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        }
    }
    if(!($names -match '对象：1')){throw 'Labels not loaded by preview'}
    InvokeButton '转到标注'
    Start-Sleep -Seconds 1
    $null=Find '保存标签' ([Windows.Automation.ControlType]::Button)
    Write-Host "HALCON UI ROUND TRIP + PREVIEW + EDIT PASSED: $run"
}finally{
    if(!$p.HasExited){$null=$p.CloseMainWindow();if(!$p.WaitForExit(2500)){Stop-Process -Id $p.Id}}
}
