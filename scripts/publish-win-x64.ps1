#!/usr/bin/env pwsh
<#
.SYNOPSIS
    一键测试并编译发布 Windows x64 单文件自包含 DiskWatcher.exe。
.EXAMPLE
    .\scripts\publish-win-x64.ps1
    .\scripts\publish-win-x64.ps1 -FrameworkDependent
#>
[CmdletBinding()]
param(
    [switch]$FrameworkDependent,
    [string]$OutputDir = "dist/win-x64",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
Push-Location $RepoRoot

try {
    Write-Host "==> 1. 还原依赖..." -ForegroundColor Cyan
    dotnet restore DiskWatcher.slnx

    if (-not $SkipTests) {
        Write-Host "==> 2. 运行核心单元测试..." -ForegroundColor Cyan
        dotnet test tests/DiskWatcher.Core.Tests/DiskWatcher.Core.Tests.csproj -c Release --no-restore
    }

    $selfContained = if ($FrameworkDependent) { "false" } else { "true" }
    $modeLabel = if ($FrameworkDependent) { "框架依赖版（需 .NET 10 Desktop Runtime）" } else { "自包含单文件版（零依赖）" }

    Write-Host "==> 3. 编译发布 Windows x64 ($modeLabel) -> $OutputDir ..." -ForegroundColor Cyan
    if (Test-Path $OutputDir) {
        Remove-Item -Recurse -Force $OutputDir
    }

    dotnet publish src/DiskWatcher.App/DiskWatcher.App.csproj `
        -c Release `
        -r win-x64 `
        --self-contained $selfContained `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:IncludeAllContentForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $OutputDir

    $exePath = Join-Path $OutputDir "DiskWatcher.exe"
    if (Test-Path $exePath) {
        $sizeMb = [Math]::Round((Get-Item $exePath).Length / 1MB, 2)
        Write-Host "`n发布成功：$exePath ($sizeMb MB)" -ForegroundColor Green
    } else {
        throw "未找到预期产物：$exePath"
    }
}
finally {
    Pop-Location
}
