#!/usr/bin/env pwsh
<#
.SYNOPSIS
    测试并发布 Windows x64 版 DiskWatcher（本地与 GitHub Actions 共用同一份发布命令）。
.EXAMPLE
    .\scripts\publish-win-x64.ps1
    .\scripts\publish-win-x64.ps1 -FrameworkDependent
    .\scripts\publish-win-x64.ps1 -ZipPath dist/DiskWatcher-win-x64.zip
#>
[CmdletBinding()]
param(
    [switch]$FrameworkDependent,
    [string]$OutputDir = "dist/win-x64",
    [string]$ZipPath,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")

# PowerShell 默认不会因外部命令失败而中断，必须自行检查退出码，否则测试失败后仍会继续发布。
# 参数以字符串数组传入：直接写成函数参数时，PowerShell 会把 -p:Name=Value 拆成两个参数
function Invoke-DotNet([string[]]$Arguments) {
    dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments[0]) 失败，退出码 $LASTEXITCODE"
    }
}

Push-Location $RepoRoot
try {
    if (-not $SkipTests) {
        Write-Host "==> 编译解决方案并运行全部测试（非管理员运行时会跳过 ETW 等集成测试）..." -ForegroundColor Cyan
        Invoke-DotNet @("test", "DiskWatcher.slnx", "-c", "Release", "--logger", "console;verbosity=detailed")
    }

    $selfContained = if ($FrameworkDependent) { "false" } else { "true" }
    $modeLabel = if ($FrameworkDependent) { "框架依赖版，需 .NET 10 Desktop Runtime" } else { "自包含版，无需安装 .NET" }

    Write-Host "==> 发布 Windows x64（$modeLabel）-> $OutputDir ..." -ForegroundColor Cyan
    if (Test-Path $OutputDir) {
        Remove-Item -Recurse -Force $OutputDir
    }

    # 单文件相关的其余选项统一定义在 DiskWatcher.App.csproj 中
    Invoke-DotNet @(
        "publish", "src/DiskWatcher.App/DiskWatcher.App.csproj",
        "-c", "Release",
        "-r", "win-x64",
        "--self-contained", $selfContained,
        "-p:PublishSingleFile=true",
        "-p:DebugType=none",
        "-p:DebugSymbols=false",
        "-o", $OutputDir
    )

    if (-not (Test-Path (Join-Path $OutputDir "DiskWatcher.exe"))) {
        throw "未找到预期产物：$OutputDir/DiskWatcher.exe"
    }

    Get-ChildItem $OutputDir | Format-Table Name, @{ Name = "MB"; Expression = { [Math]::Round($_.Length / 1MB, 2) } }

    if ($ZipPath) {
        Compress-Archive -Path "$OutputDir/*" -DestinationPath $ZipPath -Force
        Write-Host "已打包：$ZipPath ($([Math]::Round((Get-Item $ZipPath).Length / 1MB, 2)) MB)"
    }

    Write-Host "发布成功。" -ForegroundColor Green
}
finally {
    Pop-Location
}
