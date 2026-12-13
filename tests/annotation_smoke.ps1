param([ValidateSet('Debug','Release')][string]$Configuration = 'Release', [string]$CocoFixture, [switch]$SamPrompts)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$run = Join-Path $PSScriptRoot ('run_annotation_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
$env:DATAENHANCE_USER_DIR = Join-Path $run 'user'
$app = Join-Path $root "artifacts\app\$Configuration\DataEnhance.exe"
if (!(Test-Path -LiteralPath $app)) { throw 'Build DataEnhance before running this test.' }

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -Namespace AnnotationSmoke -Name Mouse -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
[System.Runtime.InteropServices.DllImport("user32.dll")]
static extern IntPtr GetForegroundWindow();
[System.Runtime.InteropServices.DllImport("user32.dll")]
static extern IntPtr WindowFromPhysicalPoint(Position point);
[System.Runtime.InteropServices.DllImport("user32.dll")]
static extern bool GetPhysicalCursorPos(out Position point);
[System.Runtime.InteropServices.DllImport("user32.dll")]
static extern bool SetPhysicalCursorPos(int x, int y);
[System.Runtime.InteropServices.DllImport("user32.dll")]
static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern int GetDpiForWindow(IntPtr hwnd);
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
struct Position { public int X, Y; }
static Position original;
static bool haveOriginal;
static uint pendingRelease;

public static bool Send(IntPtr hwnd, uint flags, int x, int y) {
    var point = new Position { X = x, Y = y };
    if (GetForegroundWindow() != hwnd || WindowFromPhysicalPoint(point) != hwnd)
        return false;
    if (!haveOriginal)
        haveOriginal = GetPhysicalCursorPos(out original);
    if (!SetPhysicalCursorPos(x, y))
        return false;
    if (flags != 0) {
        mouse_event(flags, 0, 0, 0, UIntPtr.Zero);
        pendingRelease = flags == 2 || flags == 8 ? flags << 1 : 0;
    }
    return true;
}

public static void Restore() {
    if (pendingRelease != 0)
        mouse_event(pendingRelease, 0, 0, 0, UIntPtr.Zero);
    if (haveOriginal)
        SetPhysicalCursorPos(original.X, original.Y);
}
'@

function Assert($condition, [string]$message) { if (!$condition) { throw "ASSERT: $message" } }
function Find($parent, [string]$name, $type = $null) {
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name)
    if ($type) {
        $kind = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, $type)
        $condition = [Windows.Automation.AndCondition]::new($condition, $kind)
    }
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
}
function Await([scriptblock]$check, [string]$description) {
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    do {
        $value = & $check
        if ($value) { return $value }
        if ($process.HasExited) { throw "Application exited ($($process.ExitCode)): $description" }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out: $description"
}
function Click($parent, [string]$name) {
    $element = Await {
        $button = Find $parent $name ([Windows.Automation.ControlType]::Button)
        if ($button -and $button.Current.IsEnabled) { $button }
    } $name
    $element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function EditCommand([string]$name) {
    $menu = Find $window '编辑' ([Windows.Automation.ControlType]::MenuItem)
    $menu.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $entry = Await {
        $item = Find $menu $name ([Windows.Automation.ControlType]::MenuItem)
        if ($item -and $item.Current.IsEnabled) { $item }
    } "编辑/$name"
    $entry.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Edit($parent, [string]$name, [string]$value) {
    $element = Find $parent $name ([Windows.Automation.ControlType]::Edit)
    $element.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}
function Pick($parent, [string]$control, [string]$value) {
    $combo = Find $parent $control ([Windows.Automation.ControlType]::ComboBox)
    $expand = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    $choice = Await { Find $combo $value } $value
    $choice.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    if ($expand.Current.ExpandCollapseState -eq 'Expanded') { $expand.Collapse() }
}
function OpenDataset([string]$source, [string]$task, [string]$file, [switch]$Degrees) {
    Click $window '打开数据…'
    $dialog = Await { Find $window '打开标注数据' ([Windows.Automation.ControlType]::Window) } 'data dialog'
    Edit $dialog '图像目录或文件' $source
    Pick $dialog '标注类型' $task
    if ($Degrees) { Pick $dialog '标注角度单位' 'deg（角度）' }
    Click $dialog '打开'
    $condition = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty, 'FileStatus')
    $null = Await {
        $status = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
        if ($status -and $status.Current.Name.Contains($file)) { $status }
    } "loaded $file"
}
function ImageScreen([double]$x, [double]$y) {
    $bounds = $canvas.Current.BoundingRectangle
    $dpi = [AnnotationSmoke.Mouse]::GetDpiForWindow($handle) / 96.0
    $scale = [Math]::Min(($bounds.Width - 28 * $dpi) / 480, ($bounds.Height - 28 * $dpi) / 320)
    $left = $bounds.Left + ($bounds.Width - 480 * $scale) / 2
    $top = $bounds.Top + ($bounds.Height - 320 * $scale) / 2
    [pscustomobject]@{X=[int]($left + $x * $scale);Y=[int]($top + $y * $scale)}
}
function SendPosition([uint32]$flags, [double]$x, [double]$y) {
    $screen = ImageScreen $x $y
    Assert ([AnnotationSmoke.Mouse]::Send($handle, $flags, $screen.X, $screen.Y)) 'mouse input must target the foreground annotation window'
    Start-Sleep -Milliseconds 100
}
function ClickPoint([double]$x, [double]$y, [switch]$Right) {
    SendPosition 0 $x $y
    if ($Right) {
        SendPosition 8 $x $y
        SendPosition 16 $x $y
    } else {
        SendPosition 2 $x $y
        SendPosition 4 $x $y
    }
}
function Drag([double]$x, [double]$y, [double]$endX, [double]$endY) {
    SendPosition 0 $x $y
    SendPosition 2 $x $y
    SendPosition 0 $endX $endY
    SendPosition 4 $endX $endY
}
function AssertCount([int]$count) {
    $null = Await { Find $window "已标对象 · $count" } "$count shapes"
}
function AssertPreview([string]$task, [string]$image, [string]$label, [int]$count, [switch]$Degrees) {
    $worker = Join-Path (Split-Path $app -Parent) 'VisionWorker.exe'
    $preview = Join-Path $run ("preview-" + [IO.Path]::GetFileNameWithoutExtension($image) + ".png")
    $flag = if ($Degrees) { '1' } else { '0' }
    $result = & $worker 'op' 'preview' 'task' $task 'image' $image 'label' $label 'degrees' $flag 'preview' $preview
    Assert ($LASTEXITCODE -eq 0 -and "OBJECTS $count" -in $result) "worker accepts $label ($result)"
}

$det = Join-Path $run '检测数据'
$detImage = Join-Path $det 'images\train\01-检测.png'
$segImage = Join-Path $run '分割数据\images\分割.png'
$obbImage = Join-Path $run '旋转框数据\images\四点.png'
$angleImage = Join-Path $run '角度数据\images\角度.png'
$angleLabel = Join-Path $run '角度数据\labels\角度.txt'
$bitmap = [Drawing.Bitmap]::new(480, 320)
try {
    $drawing = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $drawing.Clear([Drawing.Color]::DarkSlateGray)
        $drawing.FillRectangle([Drawing.Brushes]::Orange, 110, 72, 190, 130)
    } finally { $drawing.Dispose() }
    foreach ($image in @($detImage, $segImage, $obbImage, $angleImage)) {
        $null = New-Item -Path (Split-Path $image -Parent) -ItemType Directory -Force
        $bitmap.Save($image, [Drawing.Imaging.ImageFormat]::Png)
    }
} finally { $bitmap.Dispose() }
$detLabels = Join-Path $det 'labels\train'
$null = New-Item -Path $detLabels, (Split-Path $angleLabel -Parent) -ItemType Directory -Force
Copy-Item -LiteralPath $detImage -Destination (Join-Path (Split-Path $detImage -Parent) '02-背景.png')
Copy-Item -LiteralPath $detImage -Destination (Join-Path (Split-Path $detImage -Parent) '03-错误.png')
$invalidLabel = Join-Path $detLabels '03-错误.txt'
Set-Content -LiteralPath $invalidLabel -Value '3 bad 0.4 0.3 0.2' -Encoding UTF8
$invalidHash = (Get-FileHash -LiteralPath $invalidLabel).Hash
$classInfo = Join-Path $det 'class_info.json'
Set-Content -LiteralPath $classInfo -Value '{"class_ids":[3],"class_names":["划痕"],"source":"test"}' -Encoding UTF8
$legacyAngle = '2 0.4 0.45 0.3 0.2 30'
Set-Content -LiteralPath $angleLabel -Value $legacyAngle -Encoding UTF8

$process = Start-Process -FilePath $app -WorkingDirectory (Split-Path $app -Parent) -WindowStyle Normal -PassThru
try {
    $handle = Await {
        $process.Refresh()
        if ($process.MainWindowHandle -ne [IntPtr]::Zero -and $process.MainWindowTitle -like 'YOLO 数据处理工具集*') {
            $process.MainWindowHandle
        }
    } 'main window'
    $window = [Windows.Automation.AutomationElement]::FromHandle($handle)
    $tab = Await { Find $window '图像标注' ([Windows.Automation.ControlType]::TabItem) } 'annotation tab'
    Assert ($tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) 'annotation is the startup tab'
    $canvas = Await { Find $window '标注画布' } 'annotation canvas'
    Assert ((Find $window '调整画布和标注面板宽度').Current.BoundingRectangle.Width -ge 5) 'canvas divider'
    Assert ((Find $window '调整对象和图像列表高度').Current.BoundingRectangle.Height -ge 5) 'list divider'

    OpenDataset (Join-Path $det 'images') 'Det · 矩形框' '01-检测.png'
    $infoId = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'FileStatus')
    $info = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $infoId)
    $infoText = $info.GetCurrentPattern([Windows.Automation.TextPattern]::Pattern)
    $infoText.DocumentRange.Select()
    Assert ($infoText.GetSelection()[0].GetText(-1).Contains('01-检测.png')) 'selectable status text'
    Click $window '绘制'
    $null = Await { Find $window '按住左键拖出矩形框  ·  滚轮缩放  ·  中键拖动平移' } 'rectangle tool'
    Drag 110 72 300 202
    AssertCount 1
    EditCommand '撤销'
    AssertCount 0
    EditCommand '重做'
    AssertCount 1
    Click $window '保存标签'
    $detLabel = Join-Path $detLabels '01-检测.txt'
    $null = Await { Test-Path -LiteralPath $detLabel } 'nested Det label'
    $detRow = (Get-Content -LiteralPath $detLabel).Split()
    Assert ($detRow.Count -eq 5 -and $detRow[0] -eq '3') 'Det field count and class metadata'
    Assert ([Math]::Abs([double]$detRow[1] - 205/480.0) -lt 0.005 -and
            [Math]::Abs([double]$detRow[4] - 130/320.0) -lt 0.005) 'Det image-space geometry'
    AssertPreview 'Det' $detImage $detLabel 1

    Click $window '选择'
    ClickPoint 200 130
    EditCommand '复制'
    EditCommand '粘贴'
    AssertCount 2
    EditCommand '撤销'
    AssertCount 1
    ClickPoint 200 130
    $classes = Find $window '添加类别或改名'
    $classes.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Edit $window '类别 ID' '7'
    Edit $window '类别名称' '凹陷'
    Click $window '保存类别'
    # 等待保存回调收起表单再读文件，避免轮询占用正在原子替换的类别表。
    $null = Await {
        $classes.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState -eq 'Collapsed'
    } 'added class'
    $classData = Get-Content -LiteralPath $classInfo -Raw | ConvertFrom-Json
    Assert ($classData.class_names[0] -eq '划痕' -and $classData.class_names[1] -eq '凹陷' -and
            $classData.source -eq 'test') 'class IDs and existing metadata'
    Click $window '应用'
    Click $window '选择'
    Drag 200 130 220 150
    $null = Await { $button = Find $window '保存标签'; $button -and $button.Current.IsEnabled } 'drag updates the current annotation'
    $autoSave = Find $window '离开图像时自动保存' ([Windows.Automation.ControlType]::CheckBox)
    $switch = $autoSave.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($switch.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $switch.Toggle() }
    $null = Await { $switch.Current.ToggleState -eq [Windows.Automation.ToggleState]::On } 'autosave enabled'
    Click $window '下一张图像'
    # 先等待 UI 完成切图。轮询 TXT 会持有不共享删除的文件句柄，干扰原子替换。
    $null = Await {
        $dialog = Find $window '保存图像标注' ([Windows.Automation.ControlType]::Window)
        if ($dialog) {
            $text = $dialog.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition) |
                ForEach-Object { $_.Current.Name }
            throw "Unexpected autosave prompt: $text"
        }
        $info.Current.Name.Contains('02-背景.png')
    } 'autosave after moving object'
    $moved = (Get-Content -LiteralPath $detLabel).Split()
    $dx = ([double]$moved[1] - [double]$detRow[1]) * 480
    $dy = ([double]$moved[2] - [double]$detRow[2]) * 320
    # 桌面可能合并鼠标位置事件。核对类别、平移方向与框尺寸。
    Assert ($moved[0] -eq '7' -and $dx -ge 4 -and $dx -le 26 -and $dy -ge 4 -and $dy -le 26 -and
        [Math]::Abs([double]$moved[3] - [double]$detRow[3]) -lt .00001 -and
        [Math]::Abs([double]$moved[4] - [double]$detRow[4]) -lt .00001) 'class change and rigid drag'
    AssertCount 0
    $emptyLabel = Join-Path $detLabels '02-背景.txt'
    Assert (!(Test-Path -LiteralPath $emptyLabel)) 'untouched background before leaving'
    Click $window '下一张图像'
    $null = Await { Find $window '标签只读 · 03-错误.txt 第 1 行 · 坐标或角度无效。' } 'malformed label warning'
    Assert (!(Test-Path -LiteralPath $emptyLabel)) 'leaving untouched background preserves a missing label'
    Assert (!(Find $window '保存标签').Current.IsEnabled) 'bad label cannot be overwritten'
    Assert ((Get-FileHash -LiteralPath $invalidLabel).Hash -eq $invalidHash) 'original label bytes'
    Click $window '上一张图像'
    Click $window '标记负样本'
    $null = Await { Test-Path -LiteralPath $emptyLabel } 'explicit negative sample'
    Assert ((Get-Item -LiteralPath $emptyLabel).Length -eq 0) 'empty negative sample'
    Write-Host 'Det · edit, class metadata, autosave, negative and invalid labels'

    OpenDataset $segImage 'Seg · 多边形' '分割.png'
    Click $window '绘制'
    ClickPoint 110 72
    ClickPoint 300 72
    ClickPoint 200 202
    ClickPoint 200 202 -Right
    AssertCount 1
    Click $window '保存标签'
    $segLabel = Join-Path $run '分割数据\labels\分割.txt'
    $null = Await { Test-Path -LiteralPath $segLabel } 'Seg label'
    Assert (((Get-Content -LiteralPath $segLabel).Split()).Count -eq 7) 'triangle coordinates'
    AssertPreview 'Seg' $segImage $segLabel 1
    Write-Host 'Seg · polygon and native preview'
    if ($SamPrompts) {
        Click $window '智能标注'
        $toggle = Await {
            $box = Find $window '多点修正' ([Windows.Automation.ControlType]::CheckBox)
            if ($box -and $box.Current.IsEnabled) { $box }
        } 'SAM prompt mode'
        $boxBounds = $toggle.Current.BoundingRectangle
        $x = [int]($boxBounds.Left + $boxBounds.Width / 2)
        $y = [int]($boxBounds.Top + $boxBounds.Height / 2)
        Assert ([AnnotationSmoke.Mouse]::Send($handle, 2, $x, $y)) 'click the multi-point checkbox'
        Assert ([AnnotationSmoke.Mouse]::Send($handle, 4, $x, $y)) 'release the multi-point checkbox'
        $null = Await { Find $window '前景 0 · 背景 0' } 'empty prompt set'
        ClickPoint 195 124
        ClickPoint 315 125 -Right
        ClickPoint 259 174
        $null = Await { Find $window '前景 2 · 背景 1' } 'positive and negative prompt counts'
        Click $window '撤回提示'
        $null = Await { Find $window '前景 1 · 背景 1' } 'undo the last prompt'
        AssertCount 1
        Click $window '采纳轮廓'
        AssertCount 2
        Click $window '保存标签'
        $null = Await { @(Get-Content -LiteralPath $segLabel).Count -eq 2 } 'save the SAM contour'
        AssertPreview 'Seg' $segImage $segLabel 2
        Write-Host 'SAM · physical left/right input, prompt undo, acceptance and native preview'
    }

    OpenDataset $obbImage 'Obb · 旋转框' '四点.png'
    Click $window '绘制'
    ClickPoint 100 100
    ClickPoint 245 160
    ClickPoint 130 180
    AssertCount 1
    Click $window '保存标签'
    $obbLabel = Join-Path $run '旋转框数据\labels\四点.txt'
    $null = Await { Test-Path -LiteralPath $obbLabel } 'Obb four-point label'
    Assert (((Get-Content -LiteralPath $obbLabel).Split()).Count -eq 9) 'four-point OBB coordinates'
    AssertPreview 'Obb' $obbImage $obbLabel 1

    OpenDataset $angleImage 'Obb · 旋转框' '角度.png' -Degrees
    AssertCount 1
    Click $window '绘制'
    ClickPoint 100 100
    ClickPoint 245 160
    ClickPoint 130 180
    AssertCount 2
    Click $window '保存标签'
    $null = Await { (Get-Content -LiteralPath $angleLabel).Count -eq 2 } 'angle label updated'
    $angleRows = Get-Content -LiteralPath $angleLabel
    Assert ($angleRows[0] -eq $legacyAngle -and $angleRows[1].Split().Count -eq 6) 'existing angle encoding preserved'
    Assert ([Math]::Abs([double]($angleRows[1].Split()[5]) - 22.48) -lt 0.8) 'clockwise angle in degrees'
    AssertPreview 'Obb' $angleImage $angleLabel 2 -Degrees
    Write-Host 'Obb · four points and legacy angle encoding'

    $tile = Find $window '图像裁切' ([Windows.Automation.ControlType]::TabItem)
    $tile.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Click $window '使用当前标注数据'
    $scope = Await { Find $window '确认处理范围' } 'single image scope warning'
    $yes = $scope.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,'6'))
    Assert ($yes.Current.NativeWindowHandle -ne 0) 'scope confirmation button missing'
    $null=[AnnotationSmoke.Mouse]::SendMessage($yes.Current.NativeWindowHandle,0xF5,0,0)
    Start-Sleep -Milliseconds 200
    $source = Find $window '原始图像目录' ([Windows.Automation.ControlType]::Edit)
    $labels = Find $window '原始标签目录' ([Windows.Automation.ControlType]::Edit)
    Assert ($source.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -eq
        (Split-Path $angleImage -Parent)) 'carry the active image directory into the batch form'
    Assert ($labels.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -eq
        (Split-Path $angleLabel -Parent)) 'carry the active label directory into the batch form'

    $annotation = Find $window '图像标注' ([Windows.Automation.ControlType]::TabItem)
    $annotation.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Click $window '数据质检…'
    $auditDialog = Await { Find $window '选择要质检的数据' ([Windows.Automation.ControlType]::Window) } 'audit source dialog'
    Click $auditDialog '打开'
    $auditReport = Await { Find $window '数据集质检结果' ([Windows.Automation.ControlType]::Window) } 'audit results'
    Assert ($null -ne (Find $auditReport '质检记录' ([Windows.Automation.ControlType]::DataGrid))) 'audit results displayed'
    Click $auditReport '关闭'

    if ($CocoFixture) {
        $largeImages = (Resolve-Path -LiteralPath (Join-Path $CocoFixture 'images')).Path
        OpenDataset $largeImages 'Det · 矩形框' '000000.jpg'
        $destination = Join-Path $run 'cancelled-coco'
        $null = New-Item -ItemType Directory -Path $destination
        Click $window '导出…'
        $dialog = Await { Find $window '导出标注' ([Windows.Automation.ControlType]::Window) } 'COCO export settings'
        Pick $dialog '标注格式' 'COCO JSON'
        Edit $dialog '导出到' $destination
        Click $dialog '导出'
        $condition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::AutomationIdProperty,'CancelDatasetOperation')
        $cancel = Await {
            $control = $window.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
            if ($control -and $control.Current.IsEnabled -and !$control.Current.IsOffscreen) { $control }
        } 'export progress and cancel'
        $cancel.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $null = Await { Find $window '已取消导出。' } 'export cancellation result'
        Assert ((Get-ChildItem -LiteralPath $destination -Force).Count -eq 0) 'desktop cancel leaves no partial export'
    }

    Write-Host "ANNOTATION CHECKS PASSED: $run"
} finally {
    [AnnotationSmoke.Mouse]::Restore()
    if (!$process.HasExited) {
        $null = $process.CloseMainWindow()
        if (!$process.WaitForExit(1800)) { Stop-Process -Id $process.Id }
    }
}
