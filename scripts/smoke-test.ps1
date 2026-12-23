#!/usr/bin/env pwsh
<#
.SYNOPSIS
    启动已发布的 DiskWatcher.exe，验证它能正常工作：窗口出现、ETW 会话建立、重复启动不影响原实例、关闭后清理会话。
    需要管理员权限，运行前请先关闭正在使用的 DiskWatcher。
.EXAMPLE
    .\scripts\smoke-test.ps1 -ExePath dist/win-x64/DiskWatcher.exe
#>
[CmdletBinding()]
param(
    [string]$ExePath = "dist/win-x64/DiskWatcher.exe",
    [string]$ScreenshotPath
)

$ErrorActionPreference = "Stop"
$SessionName = "DiskWatcher-Kernel-Session"
$ExtractionDir = Join-Path ([IO.Path]::GetTempPath()) ".net/DiskWatcher"

function Test-EtwSession {
    logman query $SessionName -ets *> $null
    return $LASTEXITCODE -eq 0
}

function Wait-Until([scriptblock]$Condition, [int]$Seconds, [string]$Expectation) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while (-not (& $Condition)) {
        if ((Get-Date) -gt $deadline) {
            throw "等待 $Seconds 秒后仍未满足：$Expectation"
        }
        Start-Sleep -Milliseconds 300
    }
    Write-Host "  [通过] $Expectation" -ForegroundColor Green
}

function Save-Screenshot([string]$Path) {
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bitmap = [System.Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
    $bitmap.Save($Path)
    $graphics.Dispose()
    $bitmap.Dispose()
}

if (Get-Process DiskWatcher -ErrorAction SilentlyContinue) {
    throw "DiskWatcher 正在运行，请先关闭它再执行冒烟测试。"
}

$exe = (Resolve-Path $ExePath).Path
$hadExtractionDir = Test-Path $ExtractionDir
$app = Start-Process $exe -PassThru
try {
    Wait-Until { $app.Refresh(); $app.HasExited -or $app.MainWindowHandle -ne 0 } 60 "主窗口出现"
    if ($app.HasExited) {
        throw "DiskWatcher 启动后立即退出，退出码 $($app.ExitCode)"
    }
    Wait-Until { Test-EtwSession } 30 "ETW 内核会话已建立"

    if (-not $hadExtractionDir -and (Test-Path $ExtractionDir)) {
        throw "DLL 被解压到了用户可写的 $ExtractionDir"
    }

    $second = Start-Process $exe -PassThru
    Wait-Until { $second.HasExited } 30 "重复启动的实例自行退出"
    if ($app.HasExited -or -not (Test-EtwSession)) {
        throw "重复启动影响了原实例"
    }

    if ($ScreenshotPath) {
        # 产生几秒磁盘读写，让截图中有真实数据
        $file = New-TemporaryFile
        foreach ($i in 1..6) {
            [IO.File]::WriteAllBytes($file.FullName, [byte[]]::new(64MB))
            Start-Sleep -Seconds 1
        }
        Remove-Item $file.FullName
        Save-Screenshot $ScreenshotPath
    }

    $null = $app.CloseMainWindow()
    Wait-Until { $app.HasExited } 30 "关闭窗口后进程退出"
    Wait-Until { -not (Test-EtwSession) } 10 "ETW 内核会话已清理"
}
finally {
    foreach ($process in @($app, $second)) {
        if ($process -and -not $process.HasExited) {
            $process.Kill()
        }
    }
}

Write-Host "冒烟测试通过。" -ForegroundColor Green
# 最后一次 logman 查询因会话已清理而返回非零，不能让它成为本脚本的退出码
exit 0
