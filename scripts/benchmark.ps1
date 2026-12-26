#!/usr/bin/env pwsh
<#
.SYNOPSIS
    在真实 Windows 上实测已发布的 DiskWatcher.exe：启动、CPU、内存、高负载、统计准确度、异常恢复、后台驻留、热插拔与无障碍。
    约需 7 分钟，会产生磁盘负载、创建一块临时虚拟硬盘并模拟键盘鼠标；请在专用机器（例如 CI）上以管理员身份运行。
.EXAMPLE
    .\scripts\benchmark.ps1 -ExePath dist/win-x64/DiskWatcher.exe -OutputDir dist/benchmark
#>
[CmdletBinding()]
param(
    [string]$ExePath = "dist/win-x64/DiskWatcher.exe",
    [string]$OutputDir = "dist/benchmark",
    # 只运行指定步骤，例如 light,session-killed；默认全部运行
    [string[]]$Only = @("all"),
    # 用于对比的另一个版本。不同机器之间的差异往往大于版本之间的差异，因此要在同一台机器上交替测量
    [string]$BaselineExe
)

$ErrorActionPreference = "Stop"
$SessionName = "DiskWatcher-Kernel-Session"
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
$Uia = [System.Windows.Automation.AutomationElement]
$results = [ordered]@{}
$CyclesPerSecond = [Microsoft.Win32.Registry]::GetValue("HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "~MHz", 0) * 1e6

$null = New-Item -ItemType Directory -Force $OutputDir
$OutputDir = (Resolve-Path $OutputDir).Path
$exe = (Resolve-Path $ExePath).Path
$loadGen = Join-Path $OutputDir "loadgen.exe"
$helper = Join-Path $OutputDir "Bench.Win32.dll"

# 系统自带的 csc 只支持 C# 5，但无需处理 PowerShell 自身 .NET 版本与 System.Drawing 的引用关系
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /optimize /unsafe "/out:$loadGen" (Join-Path $PSScriptRoot "benchmark/LoadGen.cs")
if ($LASTEXITCODE -ne 0) { throw "编译负载生成器失败" }
& $csc /nologo /optimize /target:library "/out:$helper" (Join-Path $PSScriptRoot "benchmark/Win32.cs")
if ($LASTEXITCODE -ne 0) { throw "编译界面辅助失败" }
Add-Type -Path $helper

function Set-Result([string]$Name, $Value) {
    $results[$Name] = $Value
    Write-Host ("RESULT {0} = {1}" -f $Name, $Value)
}

function Test-Session { logman query $SessionName -ets *> $null; $LASTEXITCODE -eq 0 }

function Wait-For([scriptblock]$Condition, [double]$Seconds) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.Elapsed.TotalSeconds -lt $Seconds) {
        if (& $Condition) { return [Math]::Round($watch.Elapsed.TotalSeconds, 1) }
        Start-Sleep -Milliseconds 100
    }
    return -1
}

function Start-App {
    $script:app = Start-Process $exe -PassThru
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($app.MainWindowHandle -eq 0) {
        if ($app.HasExited -or $watch.Elapsed.TotalSeconds -gt 60) { throw "程序没有正常启动" }
        Start-Sleep -Milliseconds 20
        $app.Refresh()
    }
    $elapsed = $watch.Elapsed.TotalSeconds
    $null = [Bench.Win32]::SetForegroundWindow($app.MainWindowHandle)
    return [Math]::Round($elapsed, 2)
}

function Stop-App { $null = $app.CloseMainWindow(); if (-not $app.WaitForExit(15000)) { $app.Kill(); return "超时" }; return $app.ExitCode }

function Start-Load([string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($loadGen)
    $Arguments | ForEach-Object { $info.ArgumentList.Add($_) }
    $info.RedirectStandardOutput = $true
    $info.UseShellExecute = $false
    return [Diagnostics.Process]::Start($info)
}

function Measure-Cpu([int]$Seconds) {
    $before = [Bench.Win32]::GetCycles($app.Handle); $watch = [Diagnostics.Stopwatch]::StartNew()
    Start-Sleep -Seconds $Seconds
    return [Math]::Round(([Bench.Win32]::GetCycles($app.Handle) - $before) / $CyclesPerSecond / $watch.Elapsed.TotalSeconds * 100, 1)
}

function Get-Resources {
    $app.Refresh()
    return [pscustomobject]@{
        WorkingSet = [Math]::Round($app.WorkingSet64 / 1MB, 0); Private = [Math]::Round($app.PrivateMemorySize64 / 1MB, 0)
        Handles = $app.HandleCount; Gui = [Bench.Win32]::GetGuiResources($app.Handle, 0) + [Bench.Win32]::GetGuiResources($app.Handle, 1); Threads = $app.Threads.Count
    }
}

# ---------------------------------------------------------------- 界面自动化

function Get-AppWindows {
    $condition = [System.Windows.Automation.PropertyCondition]::new($Uia::ProcessIdProperty, $app.Id)
    return $Uia::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $condition)
}

function Get-Elements {
    $all = [System.Collections.Generic.List[object]]::new()
    foreach ($window in (Get-AppWindows)) {
        foreach ($element in $window.FindAll([System.Windows.Automation.TreeScope]::Subtree, [System.Windows.Automation.Condition]::TrueCondition)) { $all.Add($element) }
    }
    return $all
}

function Find-Element([string]$Name) {
    foreach ($window in (Get-AppWindows)) {
        $condition = [System.Windows.Automation.PropertyCondition]::new($Uia::NameProperty, $Name)
        $found = $window.FindFirst([System.Windows.Automation.TreeScope]::Subtree, $condition)
        if ($found) { return $found }
    }
    return $null
}

function Invoke-Click([string]$Name, [int]$SettleMs = 400) {
    $element = Find-Element $Name
    if (-not $element) { Write-Host "NOT FOUND: $Name"; return $false }
    $r = $element.Current.BoundingRectangle
    [Bench.Win32]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
    Start-Sleep -Milliseconds $SettleMs
    return $true
}

function Send-Keys([string]$Keys, [int]$SettleMs = 300) { [System.Windows.Forms.SendKeys]::SendWait($Keys); Start-Sleep -Milliseconds $SettleMs }

function Save-Shot([string]$Name) {
    $r = (Get-AppWindows)[0].Current.BoundingRectangle
    [Bench.Win32]::Capture((Join-Path $OutputDir "$Name.jpg"), [int]$r.X, [int]$r.Y, [int]$r.Width, [int]$r.Height)
}

function Get-Dropped {
    # “运行诊断”中标题后面紧跟着的文字就是数值
    if (-not (Invoke-Click "更多")) { return @(-1, -1) }
    $null = Invoke-Click "运行诊断" 900
    $texts = @(Get-Elements | Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Text } | ForEach-Object { $_.Current.Name })
    $lost = $texts[[Array]::IndexOf($texts, "系统丢弃的事件") + 1]
    $dropped = $texts[[Array]::IndexOf($texts, "未及处理的事件") + 1]
    Send-Keys "{ESC}" 500
    return @(($lost -replace '[^\d]', ''), ($dropped -replace '[^\d]', ''))
}

function Export-Processes([string]$Name) {
    $path = Join-Path $OutputDir "$Name.csv"
    $null = [Bench.Win32]::SetForegroundWindow($app.MainWindowHandle)
    Send-Keys "^e" 1500
    Send-Keys $path 300
    Send-Keys "{ENTER}" 1200
    if (-not (Test-Path $path)) { Write-Host "NOT EXPORTED: $Name"; Save-Shot "error-$Name"; Send-Keys "{ESC}"; return @() }
    return @(Import-Csv $path)
}

# 负载生成器知道自己实际读写了多少，与导出的统计对比即可得到准确度
function Compare-Statistics([string]$Label, [string]$FileName, $Truth, [int]$ProcessId) {
    $row = Export-Processes $FileName | Where-Object { $_.PSObject.Properties.Value -contains "$ProcessId" } | Select-Object -First 1
    Write-Host ($row | ConvertTo-Json -Compress)
    $bytes = [long]$row."累计读取(B)" + [long]$row."累计写入(B)"
    Set-Result "$Label 统计/实际字节(准确度)" ("{0} / {1} ({2:P2})" -f $bytes, $Truth.bytes, ($bytes / $Truth.bytes))
}

# 单步失败不影响其余测量
function Step([string]$Name, [scriptblock]$Body) {
    if ($Only -notcontains "all" -and $Only -notcontains $Name) { return }
    if ($Name -ne "startup" -and ($null -eq $app -or $app.HasExited)) { $null = Start-App; Start-Sleep -Seconds 3 }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try { & $Body } catch { Write-Host "ERROR $Name : $_ $($_.ScriptStackTrace)"; try { Save-Shot "error-$Name" } catch { } }
    Write-Host ("---- {0} {1:N0}s" -f $Name, $watch.Elapsed.TotalSeconds)
}

Write-Host "分辨率：$([Bench.Win32]::SetResolution(1920, 1080))；处理器：$([Environment]::ProcessorCount) 核"
[Bench.Win32]::EnableAnimations()
Remove-Item HKCU:\Software\DiskWatcher -Recurse -ErrorAction SilentlyContinue

# 注意顺序：UI 自动化会让 WPF 建立整棵自动化树，CPU 与内存必须在第一次使用它之前测完
if ($BaselineExe) {
    $versions = [ordered]@{ "基线" = (Resolve-Path $BaselineExe).Path; "当前" = $exe }
    $samples = @{ "基线" = @(); "当前" = @() }
    $load = Start-Load "light", "400"
    foreach ($name in "基线", "当前", "当前", "基线", "基线", "当前") {
        $exe = $versions[$name]
        $times = foreach ($i in 1..3) { Start-App; Start-Sleep -Seconds 1; if ($i -lt 3) { $null = Stop-App } }
        Start-Sleep -Seconds 25 # 刚启动时的即时编译会占用 CPU，等它结束
        $sample = [pscustomobject]@{ Startup = ($times | Sort-Object)[1]; Cpu = Measure-Cpu 12; Memory = (Get-Resources).WorkingSet; Private = (Get-Resources).Private; CpuMinimized = 0 }
        $null = [Bench.Win32]::ShowWindow($app.MainWindowHandle, 6)
        Start-Sleep -Seconds 5
        $sample.CpuMinimized = Measure-Cpu 15
        $null = Stop-App
        $samples[$name] += $sample
    }
    $load.Kill()
    $exe = $versions["当前"]
    foreach ($metric in "Startup", "Cpu", "CpuMinimized", "Memory", "Private") {
        Set-Result "同机对比 $metric 基线 | 当前" "$($samples["基线"].$metric -join ' / ') | $($samples["当前"].$metric -join ' / ')"
    }
}

Step "startup" {
    $times = foreach ($i in 1..3) { Start-App; Start-Sleep -Seconds 2; $code = Stop-App }
    Set-Result "启动到窗口(秒)" ($times -join " / ")
    Set-Result "启动中位(秒)" (($times | Sort-Object)[1])
    Set-Result "正常退出码" $code
}

Step "light" {
    $load = Start-Load "light", "55"
    Start-Sleep -Seconds 20
    Set-Result "CPU 轻负载 曲线展开(%单核)" (Measure-Cpu 15)
    $r = Get-Resources
    Set-Result "工作集(MB)" $r.WorkingSet
    Set-Result "私有内存(MB)" $r.Private
    $null = [Bench.Win32]::ShowWindow($app.MainWindowHandle, 6)
    Start-Sleep -Seconds 2
    Set-Result "CPU 轻负载 最小化(%单核)" (Measure-Cpu 10)
    $null = [Bench.Win32]::ShowWindow($app.MainWindowHandle, 9)
    $load.WaitForExit()
}

Step "heavy-disk" {
    $load = Start-Load "disk", "20", "16"
    Start-Sleep -Seconds 4
    $latency = [Bench.Win32]::MeasureLatency($app.MainWindowHandle, 12000)
    Set-Result "高负载 界面响应 p50/p95/p99/最大(ms)" $latency
    Set-Result "CPU 高负载(%单核)" (Measure-Cpu 3)
    $output = $load.StandardOutput.ReadToEnd() | ConvertFrom-Json
    Set-Result "高负载 实际次数" $output.ops
    Set-Result "高负载 每秒次数" ([Math]::Round($output.ops / $output.seconds))
    Start-Sleep -Seconds 3
    Compare-Statistics "硬盘模式" "disk" $output $load.Id
    $dropped = Get-Dropped
    Set-Result "高负载 硬盘模式 系统丢弃/未及处理" ($dropped -join " / ")
}

Step "heavy-logical" {
    $null = Invoke-Click "文件读写" 2500
    $load = Start-Load "cache", "15", "4"
    Start-Sleep -Seconds 3
    Set-Result "文件模式 界面响应 p50/p95/p99/最大(ms)" ([Bench.Win32]::MeasureLatency($app.MainWindowHandle, 8000))
    Set-Result "CPU 文件模式高负载(%单核)" (Measure-Cpu 3)
    $output = $load.StandardOutput.ReadToEnd() | ConvertFrom-Json
    Set-Result "文件模式 每秒次数" ([Math]::Round($output.ops / $output.seconds))
    Set-Result "文件模式 实际次数/字节" "$($output.ops) / $($output.bytes)"
    Start-Sleep -Seconds 3
    Compare-Statistics "文件模式" "logical" $output $load.Id
    Set-Result "文件模式 系统丢弃/未及处理" ((Get-Dropped) -join " / ")
    $null = Invoke-Click "硬盘读写" 2000
}

Step "accessibility" {
    $elements = Get-Elements
    $interactive = @($elements | Where-Object { $_.Current.IsKeyboardFocusable -and -not $_.Current.IsOffscreen })
    $unnamed = @($interactive | Where-Object { [string]::IsNullOrWhiteSpace($_.Current.Name) } | ForEach-Object { "$($_.Current.ControlType.ProgrammaticName)#$($_.Current.AutomationId)" })
    Set-Result "可操作控件/未命名" "$($interactive.Count) / $($unnamed.Count) $($unnamed | Sort-Object -Unique)"
    # 没有指定名称的控件会被读屏软件念成类型名
    $typeNames = @($elements | Where-Object { $_.Current.Name -match "DiskWatcher\.|System\.Windows" })
    Set-Result "名称为内部类型名的控件" "$($typeNames.Count) $($typeNames | Select-Object -First 3 | ForEach-Object { $_.Current.Name })"
    Send-Keys "^f"
    $visited = foreach ($i in 1..45) { Send-Keys "{TAB}" 40; $f = $Uia::FocusedElement.Current; "$($f.ControlType.ProgrammaticName -replace 'ControlType\.', ''):$($f.Name)" }
    Set-Result "Tab 经过的不同控件" (@($visited | Sort-Object -Unique).Count)
    Write-Host "TAB: $($visited -join ' > ')"

    # 用键盘走完“搜索 → 选中结果 → 下移一行”，并确认列表刷新几秒后焦点仍在同一行
    Send-Keys "^f"; Send-Keys "{DOWN}" 300; Send-Keys "{DOWN}" 300
    $before = $Uia::FocusedElement.Current.Name
    Start-Sleep -Seconds 5
    Set-Result "列表刷新 5 秒前后的键盘焦点" "$before / $($Uia::FocusedElement.Current.Name)"
    Save-Shot "keyboard"
    Send-Keys "{ESC}" 500
    Send-Keys "{F1}" 900
    Set-Result "F1 显示快捷键与版本" ($null -ne (Find-Element "看懂数据"))
    Save-Shot "about"
    Send-Keys "{ESC}" 500
}

function Measure-Contrast([string]$Theme) {
    # 列表每秒刷新，元素随时可能消失，因此名称与位置只读取一次
    $texts = @(Get-Elements | ForEach-Object { $_.Current } | Where-Object { $_.ControlType -eq [System.Windows.Automation.ControlType]::Text -and -not $_.IsOffscreen -and $_.IsEnabled -and $_.Name } |
        ForEach-Object { [pscustomobject]@{ Name = $_.Name; Bounds = $_.BoundingRectangle } } |
        Where-Object { [double]::IsFinite($_.Bounds.X) -and $_.Bounds.Width -ge 1 })
    $rects = [int[]]@($texts | ForEach-Object { [int]$_.Bounds.X, [int]$_.Bounds.Y, [int]$_.Bounds.Width, [int]$_.Bounds.Height })
    $ratios = [Bench.Win32]::Contrast($rects)
    $low = @(for ($i = 0; $i -lt $texts.Count; $i++) { if ($ratios[$i] -gt 1.05 -and $ratios[$i] -lt 4.5) { "{0}={1:N1}" -f $texts[$i].Name, $ratios[$i] } })
    Set-Result "对比度 $Theme 文字数/低于4.5" "$($texts.Count) / $($low.Count)"
    Write-Host "LOW $Theme : $($low -join ' ; ')"
}

Step "visual" {
    $load = Start-Load "light", "40"
    Start-Sleep -Seconds 4
    [Bench.Win32]::MoveMouse(5, 5)
    Save-Shot "light"; Measure-Contrast "浅色"
    if (Invoke-Click "loadgen.exe" 900) { [Bench.Win32]::MoveMouse(5, 5); Save-Shot "light-detail"; Send-Keys "{ESC}" }
    $null = Invoke-Click "更多"; Save-Shot "light-menu"
    $null = Invoke-Click "主题" 500; $null = Invoke-Click "深色" 900
    [Bench.Win32]::MoveMouse(5, 5); Start-Sleep -Milliseconds 500
    Save-Shot "dark"; Measure-Contrast "深色"
    $null = Invoke-Click "活动日志" 900; [Bench.Win32]::MoveMouse(5, 5); Save-Shot "dark-log"; $null = Invoke-Click "应用与服务"
    $null = [Bench.Win32]::MoveWindow($app.MainWindowHandle, 100, 60, 1060, 640, $true); Start-Sleep -Milliseconds 800
    Save-Shot "dark-min"
    $null = [Bench.Win32]::MoveWindow($app.MainWindowHandle, 100, 60, 1280, 820, $true)
    $load.WaitForExit()
}

Step "session-killed" {
    logman stop $SessionName -ets *> $null
    Start-Sleep -Milliseconds 700
    Save-Shot "session-killed"
    Set-Result "会话被外部停止后自动恢复(秒，-1 为未恢复)" (Wait-For { Test-Session } 12)
    Start-Sleep -Milliseconds 500
    Save-Shot "session-recovered"

    # 短时间内反复被停，说明有其他程序在争用会话：应停止自动恢复并交给用户决定
    foreach ($i in 1..3) { $null = Wait-For { Test-Session } 12; Start-Sleep -Milliseconds 800; logman stop $SessionName -ets *> $null }
    Start-Sleep -Seconds 3
    Save-Shot "session-contested"
    Set-Result "反复中断后 仍在自动恢复/手动恢复" "$(Test-Session) / $(Send-Keys '^p' 2500; Test-Session)"
}

Step "background" {
    $window = $app.MainWindowHandle
    $null = Invoke-Click "更多"
    $null = Invoke-Click "关闭窗口后继续在后台监控"
    $null = $app.CloseMainWindow()
    Start-Sleep -Seconds 3
    Set-Result "关闭窗口后 进程存活/会话存活/窗口可见" "$(-not $app.HasExited) / $(Test-Session) / $([Bench.Win32]::IsWindowVisible($window))"
    $load = Start-Load "light", "20"
    Start-Sleep -Seconds 3
    Set-Result "CPU 后台监控(%单核)" (Measure-Cpu 12)

    # 再次启动程序应唤回已有窗口，而不是另开一个
    $second = Start-Process $exe -PassThru
    Set-Result "再次启动后唤回窗口(秒)" (Wait-For { [Bench.Win32]::IsWindowVisible($window) } 10)
    $null = $second.WaitForExit(10000)
    $load.WaitForExit()

    # 离开期间的读写应能从长时间曲线上回看，并看出主要是谁
    $null = Invoke-Click "1 小时" 800
    $chart = (Find-Element "读写速率曲线").Current.BoundingRectangle
    [Bench.Win32]::MoveMouse([int]($chart.X + $chart.Width - 20), [int]($chart.Y + $chart.Height / 2))
    Start-Sleep -Milliseconds 800
    Save-Shot "history"
    $null = Invoke-Click "1 分钟"

    $null = Invoke-Click "更多"
    $null = Invoke-Click "关闭窗口后继续在后台监控"
}

Step "toggle" {
    $null = [Bench.Win32]::SetForegroundWindow($app.MainWindowHandle)
    foreach ($i in 1..12) { Send-Keys "^p" 350 }
    Start-Sleep -Seconds 3
    foreach ($i in 1..5) { $null = Invoke-Click "文件读写" 150; $null = Invoke-Click "硬盘读写" 150 }
    Start-Sleep -Seconds 4
    $paused = $null -ne (Find-Element "监控已暂停")
    Set-Result "连续暂停/切换后 存活/会话/显示暂停" "$(-not $app.HasExited) / $(Test-Session) / $paused"
    if ($paused) { Send-Keys "^p" 2500 }
}

Step "hotplug" {
    $vhd = Join-Path $OutputDir "bench.vhdx"
    $attach = "create vdisk file=`"$vhd`" maximum=300 type=expandable`nselect vdisk file=`"$vhd`"`nattach vdisk`ncreate partition primary`nformat fs=ntfs quick label=BENCH`nassign letter=V`n"
    $attach | diskpart | Out-Null
    $seen = Wait-For { $null -ne (Find-Element "V: (BENCH)") } 12
    Set-Result "插入虚拟硬盘后出现(秒)" $seen
    $load = Start-Load "light", "6", "V:\"
    Start-Sleep -Seconds 4
    Save-Shot "hotplug"
    "select vdisk file=`"$vhd`"`ndetach vdisk`n" | diskpart | Out-Null
    Set-Result "拔出后消失(秒)" (Wait-For { $null -eq (Find-Element "V: (BENCH)") } 12)
    Set-Result "热插拔后 存活/会话" "$(-not $app.HasExited) / $(Test-Session)"
    Stop-Process -Id $load.Id -ErrorAction SilentlyContinue
}

Step "soak" {
    # 大量不同文件加大量短命进程，是最容易让缓存无限增长的负载
    $load = Start-Load "churn", "110"
    Start-Sleep -Seconds 15
    $samples = foreach ($i in 1..19) { Get-Resources; Start-Sleep -Seconds 5 }
    $churn = $load.StandardOutput.ReadToEnd() | ConvertFrom-Json
    Set-Result "持续负载 文件数/进程数" "$($churn.files) / $($churn.processes)"
    foreach ($metric in "Private", "Handles", "Gui", "Threads") {
        $first = ($samples[0..4].$metric | Measure-Object -Average).Average
        $last = ($samples[-5..-1].$metric | Measure-Object -Average).Average
        Set-Result "持续负载 $metric 前后与增长" ("{0:N0} -> {1:N0} ({2:P1})" -f $first, $last, (($last - $first) / $first))
    }
    Write-Host "SAMPLES $(($samples.Private) -join ',')"
}

Step "kill-restart" {
    $app.Kill(); $app.WaitForExit()
    Start-Sleep -Milliseconds 500
    $null = Start-App
    Set-Result "强行结束后重新启动 会话建立(秒)" (Wait-For { Test-Session } 15)
    Start-Sleep -Seconds 2
    Set-Result "再次退出码" (Stop-App)
    Set-Result "退出后会话已清理" (-not (Test-Session))
}

if ($app -and -not $app.HasExited) { $app.Kill() }
$results | ConvertTo-Json | Set-Content (Join-Path $OutputDir "results.json")
exit 0
