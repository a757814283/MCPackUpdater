[CmdletBinding()]
param(
    [string]$OutputRoot = "dist",
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

# Some machines have a stale MSBuildSDKsPath pointing at a different SDK.
# Let dotnet select the SDK that actually matches this solution.
Remove-Item Env:MSBuildSDKsPath -ErrorAction SilentlyContinue

$clientOutput = Join-Path $repoRoot (Join-Path $OutputRoot "PackUp")
$minimalClientOutput = Join-Path $repoRoot (Join-Path $OutputRoot "PackUp-minimal")
$serverOutput = Join-Path $repoRoot (Join-Path $OutputRoot "PackMan")

# 不递归清空 dist 输出目录：本地测试时玩家/客户端数据可能就放在
# dist\PackUp\minecraft 等子目录里。dotnet publish 会覆盖本次产物。
New-Item -ItemType Directory -Force -Path $clientOutput | Out-Null
New-Item -ItemType Directory -Force -Path $minimalClientOutput | Out-Null
New-Item -ItemType Directory -Force -Path $serverOutput | Out-Null

# 只保留中英文资源，避免把整套 .NET 多语言卫星程序集打进单文件。
$sharedPublishArgs = @(
    "--configuration", "Release",
    "--runtime", "win-x64",
    "--nologo",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "-p:SatelliteResourceLanguages=zh-Hans%3Ben"
)

if ($Version) {
    $sharedPublishArgs += "-p:Version=$Version"
}

$selfContainedArgs = @(
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:EnableCompressionInSingleFile=true"
)

# 最小分发版：单文件 + 依赖已安装的 .NET 9 Desktop Runtime。
# WPF 不支持 PublishTrimmed（NETSDK1168），这是官方支持的最小体积方案。
$minimalArgs = @(
    "--self-contained", "false",
    "-p:PublishSingleFile=true"
)

$selfContainedPublishArgs = $sharedPublishArgs + $selfContainedArgs
$minimalPublishArgs = $sharedPublishArgs + $minimalArgs

Write-Host "Publishing PackUp (self-contained single file, no runtime required)..."
& dotnet publish (Join-Path $repoRoot "PackUp\PackUp.csproj") `
    @selfContainedPublishArgs `
    "--output" $clientOutput
if ($LASTEXITCODE -ne 0) {
    throw "PackUp publish failed with exit code $LASTEXITCODE."
}

Write-Host "Publishing PackUp (minimal framework-dependent single file)..."
& dotnet publish (Join-Path $repoRoot "PackUp\PackUp.csproj") `
    @minimalPublishArgs `
    "--output" $minimalClientOutput
if ($LASTEXITCODE -ne 0) {
    throw "PackUp minimal publish failed with exit code $LASTEXITCODE."
}

Write-Host "Publishing PackMan (self-contained single file)..."
& dotnet publish (Join-Path $repoRoot "PackMan\PackMan.csproj") `
    @selfContainedPublishArgs `
    "--output" $serverOutput
if ($LASTEXITCODE -ne 0) {
    throw "PackMan publish failed with exit code $LASTEXITCODE."
}

function Format-Megabytes([long]$bytes) {
    return "{0:N1} MB" -f ($bytes / 1MB)
}

$clientExe = Join-Path $clientOutput "PackUp.exe"
$minimalExe = Join-Path $minimalClientOutput "PackUp.exe"
$serverExe = Join-Path $serverOutput "PackMan.exe"

Write-Host ""
Write-Host "Publish complete:"
Write-Host ("  Client (self-contained): {0} ({1})" -f $clientExe, (Format-Megabytes (Get-Item $clientExe).Length))
Write-Host ("  Client (minimal):        {0} ({1})" -f $minimalExe, (Format-Megabytes (Get-Item $minimalExe).Length))
Write-Host ("  Server (self-contained): {0} ({1})" -f $serverExe, (Format-Megabytes (Get-Item $serverExe).Length))
Write-Host ""
Write-Host "PackUp can live anywhere writable. By default it updates its own directory;"
Write-Host "set another target game folder in the settings UI."
Write-Host "Relative target paths are resolved against PackUp.exe's directory and are"
Write-Host "preserved in packup.settings.json, so the whole client folder can be moved."
Write-Host "The minimal PackUp.exe requires the .NET 9 Desktop Runtime (win-x64);"
Write-Host "the self-contained PackUp.exe and PackMan.exe do not."
