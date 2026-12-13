$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$run=Join-Path $PSScriptRoot ('ui_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
$env:DATAENHANCE_USER_DIR=Join-Path $run 'user'
$images="$run\images";$labels="$run\labels";$oi="$run\out_images";$ol="$run\out_labels"
New-Item -ItemType Directory -Path $images,$labels,$oi,$ol|Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName PresentationCore
Add-Type -Namespace DepthTest -Name Dialog -MemberDefinition '[System.Runtime.InteropServices.DllImport("user32.dll")]public static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);'
$bmp=[Windows.Media.Imaging.BitmapSource]::Create(80,80,96,96,[Windows.Media.PixelFormats]::Gray16,$null,[uint16[]]::new(6400),160)
$encoder=[Windows.Media.Imaging.PngBitmapEncoder]::new()
$encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bmp))
$stream=[IO.File]::Create("$images\depth.png")
try {$encoder.Save($stream)} finally { $stream.Dispose() }
Set-Content "$labels\depth.txt" '0 0.5 0.5 0.5 0.5'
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
    foreach($name in @('HALCON 转 YOLO','YOLO 转 HALCON','图像裁切','数据增强','标注可视化')){Find $name ([Windows.Automation.ControlType]::TabItem)|Out-Null}
    $tab=Find '图像裁切' ([Windows.Automation.ControlType]::TabItem)
    $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 500
    function SetField([string]$name,[string]$value){
        $e=Find $name ([Windows.Automation.ControlType]::Edit)
        $e.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
    }
    SetField '原始图像目录' $images; SetField '原始标签目录' $labels; SetField '输出图像目录' $oi; SetField '输出标签目录' $ol
    function InvokeButton($name,$scope=$w){
        (Find $name ([Windows.Automation.ControlType]::Button) $scope).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    foreach($buttonId in '7','6'){
        InvokeButton '开始裁切'
        $dialog=$null
        for($i=0;$i -lt 80 -and !$dialog;$i++){
            Start-Sleep -Milliseconds 150
            try { $dialog=Find '确认位深转换' ([Windows.Automation.ControlType]::Window) } catch {}
        }
        if(!$dialog){ throw 'No high-depth prompt.' }
        if(Get-ChildItem $oi,$ol -Recurse -File){throw 'Data written before confirmation'}
        $button=$dialog.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$buttonId))
        if(!$button.Current.NativeWindowHandle){throw "Missing dialog action $buttonId"}
        $null=[DepthTest.Dialog]::SendMessage($button.Current.NativeWindowHandle,0xF5,0,0)
        Start-Sleep -Seconds 1
    }
    if(!(Get-ChildItem $oi -Recurse -File -Filter '*.png')){throw 'Missing confirmed crop'}
    Write-Host '16-BIT CANCEL AND CONFIRM PASSED'
}finally{
    if(!$p.HasExited){$null=$p.CloseMainWindow();if(!$p.WaitForExit(2500)){Stop-Process -Id $p.Id}}
}
