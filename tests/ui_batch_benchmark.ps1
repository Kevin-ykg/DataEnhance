param([string]$FixtureRoot, [string]$AppDirectory, [ValidateSet('tile','augment')][string]$Operation='tile',[switch]$Large)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
if(!$AppDirectory){$AppDirectory=Join-Path $root 'release'}
$AppDirectory=(Resolve-Path -LiteralPath $AppDirectory).Path
if(!$FixtureRoot){
    $pattern=if($Operation -eq 'tile'){'bench_small_*'}else{'bench_aug_parallel_*'}
    $FixtureRoot=(Get-ChildItem $PSScriptRoot -Directory -Filter $pattern|Sort-Object Name -Descending|Select-Object -First 1).FullName
}
if(!(Test-Path "$FixtureRoot\images") -or !(Test-Path "$FixtureRoot\labels")){throw 'Run batch_benchmark.ps1 first or specify a valid fixture'}
$FixtureRoot=(Resolve-Path -LiteralPath $FixtureRoot).Path
$count=(Get-ChildItem "$FixtureRoot\images" -File | Where-Object Extension -ne '.tsv').Count
$run=Join-Path $PSScriptRoot ('ui_batch_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff')+"_$PID")
$env:DATAENHANCE_USER_DIR=Join-Path $run 'user'
$oi="$run\images";$ol="$run\labels";New-Item -ItemType Directory -Path $oi,$ol|Out-Null
Add-Type -AssemblyName UIAutomationClient;Add-Type -AssemblyName UIAutomationTypes
$p=Start-Process -FilePath "$AppDirectory\DataEnhance.exe" -WorkingDirectory $AppDirectory -WindowStyle Hidden -PassThru
try{
    $startup=[Diagnostics.Stopwatch]::StartNew()
    do { Start-Sleep -Milliseconds 125; $p.Refresh() } while (!$p.HasExited -and $p.MainWindowHandle -eq 0 -and $startup.Elapsed.TotalSeconds -lt 20)
    $cold=$startup.Elapsed.TotalMilliseconds
    Start-Sleep -Milliseconds 500
    if($p.HasExited -or $p.MainWindowHandle-eq0){throw "App did not start (exited $($p.HasExited), $cold ms)."}
    $w=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    function Find([string]$name,$kind){
        $a=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name)
        $b=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$kind)
        $e=$w.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.AndCondition]::new($a,$b))
        if(!$e){throw "UI not found: $name"};return $e
    }
    function Select-Tab($name){(Find $name ([Windows.Automation.ControlType]::TabItem)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select();Start-Sleep -Milliseconds 200}
    function Field($name,$value){(Find $name ([Windows.Automation.ControlType]::Edit)).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)}
    Select-Tab 'YOLO 转 HALCON'
    $classBox=Find '类别信息文件' ([Windows.Automation.ControlType]::Edit)
    if($classBox.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value-ne''){throw 'Placeholder must not be actual input'}
    $hint=Find 'class_info.json  示例：{"class_ids":[0,1],"class_names":["A","B"]}' ([Windows.Automation.ControlType]::Text)
    if($hint.Current.IsOffscreen){throw 'Class format placeholder not visible'}
    $tabName=if($Operation -eq 'tile'){'图像裁切'}else{'数据增强'}
    Select-Tab $tabName
    Field '原始图像目录' "$FixtureRoot\images";Field '原始标签目录' "$FixtureRoot\labels";Field '输出图像目录' $oi;Field '输出标签目录' $ol
    $advanced=$w.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'高级参数'))
    if($advanced){$advanced.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()}
    if($Operation -eq 'tile'){
        Field '裁切宽度 (px)' '256';Field '裁切高度 (px)' '256';Field '水平重叠 (px)' '0';Field '垂直重叠 (px)' '0'
        Field '并行图像数 (1-4)' '2';Field '最小面积 (px²)' '1'
        $start=Find '开始裁切' ([Windows.Automation.ControlType]::Button)
        $outputs=$count; $lanes=2
    }else{
        Field '每张图像增强倍数' '5';Field '并行图像数 (1-16)' '8'
        $start=Find '开始数据增强' ([Windows.Automation.ControlType]::Button)
        $outputs=5*$count; $lanes=8
        if($Large) {
            $outputs=$count; $lanes=5
            Field '每张图像增强倍数' '1';Field '并行图像数 (1-16)' '5'
            $noise=Find '添加噪声' ([Windows.Automation.ControlType]::CheckBox)
            $toggle=$noise.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
            if ($toggle.Current.ToggleState -eq 'Off'){$toggle.Toggle()}
        }
    }
    if(!$start.Current.IsEnabled){throw 'Start button is disabled before the batch.'}
    $before=Get-Date
    $timer=[Diagnostics.Stopwatch]::StartNew()
    $start.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $deadline=[DateTime]::Now.AddSeconds(90)
    $summary=''
    $peak=0L; $peakPrivate=0L; $cpuSamples=@{}
    do{
      Start-Sleep -Milliseconds 100
      $p.Refresh()
      $workingSet=$p.WorkingSet64; $private=$p.PrivateMemorySize64; $cpuSamples[$p.Id]=$p.TotalProcessorTime.TotalSeconds
      foreach($child in Get-CimInstance Win32_Process -Filter "ParentProcessId=$($p.Id)"){
          $worker=Get-Process -Id $child.ProcessId -ErrorAction SilentlyContinue
          if($worker){
              try { $workingSet+=$worker.WorkingSet64; $private+=$worker.PrivateMemorySize64; $cpuSamples[$worker.Id]=$worker.TotalProcessorTime.TotalSeconds }
              catch [InvalidOperationException] { }
              finally { $worker.Dispose() }
          }
      }
      $peakPrivate=[Math]::Max($peakPrivate,$private)
      $peak=[Math]::Max($peak,$workingSet)
      $last=Get-ChildItem "$env:DATAENHANCE_USER_DIR\logs","$AppDirectory\logs" -Filter "*_Det_$Operation.log" -ErrorAction SilentlyContinue|Where-Object LastWriteTime -ge $before|Sort-Object LastWriteTime -Descending|Select-Object -First 1
      if($last){$summary=(Get-Content -LiteralPath $last.FullName -Tail 2 -Encoding utf8 -ErrorAction SilentlyContinue)-join "`n"}
      if(!$last -and $timer.Elapsed.TotalSeconds -gt 12){throw 'The application did not create a batch log after Start.'}
    }while($summary-notmatch"结束：成功 $count，失败 0" -and [DateTime]::Now-lt$deadline)
    $timer.Stop()
    if($summary-notmatch"结束：成功 $count，失败 0"){throw "Batch did not complete: $summary"}
    if((Get-ChildItem $oi -File -Recurse | Where-Object Extension -ne '.tsv').Count-ne$outputs -or (Get-ChildItem $ol -File -Recurse).Count-ne$outputs){throw 'Output count mismatch'}
    $actual=(Select-String -LiteralPath $last.FullName -Pattern '并行数：配置' | Select-Object -First 1).Line
    $report="UI benchmark $Operation, $count images, $lanes lanes, $([Math]::Round($timer.Elapsed.TotalSeconds,2)) s; outputs verified."
    Set-Content "$run\results.txt" ($report+"`n"+$summary) -Encoding utf8
    Write-Host $report;Write-Host $summary
    if($summary -notmatch '耗时 (?<seconds>[\d.]+) 秒'){throw "Task time missing: $summary"}
    $seconds=[double]::Parse($Matches.seconds,[Globalization.CultureInfo]::CurrentCulture)
    [pscustomobject]@{AppDirectory=$AppDirectory; Directory=$run; Operation=$Operation; Images=$count; Outputs=$outputs; TaskSeconds=$seconds
        UiSeconds=[math]::Round($timer.Elapsed.TotalSeconds,3); OutputsPerSecond=[math]::Round($outputs/$seconds,1)
        Scheduler=$actual
        WindowReadyMs=[math]::Round($cold)
        SampledPrivateMiB=[math]::Round($peakPrivate/1MB,1)
        SampledCpuSeconds=[math]::Round(($cpuSamples.Values | Measure-Object -Sum).Sum,2)
        OutputBytes=((Get-ChildItem $oi,$ol -File -Recurse | Measure-Object Length -Sum).Sum)
        SampledProcessTreeMiB=[math]::Round($peak/1MB,1)} |
        Export-Csv -LiteralPath "$run\benchmark.csv" -Encoding utf8
}finally{
    if(!$p.HasExited){$null=$p.CloseMainWindow();$null=$p.WaitForExit(2500);if(!$p.HasExited){Stop-Process -Id $p.Id}}
}
