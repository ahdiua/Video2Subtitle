# 发布构建：App 和 v2s 命令行自包含发布到同一目录，打成 7z 便携版和 Inno Setup 安装器。
# 用法：.\scripts\Build-Release.ps1 -Version 1.2.3 [-Out artifacts] [-SkipInstaller] [-SevenZip <7z.exe>] [-Iscc <ISCC.exe>]
# 产物：<Out>\Video2Subtitle-<版本>-win-x64.7z、<Out>\Video2Subtitle-<版本>-win-x64-setup.exe、<Out>\SHA256SUMS.txt
# 需要 7-Zip 和 Inno Setup 6（GitHub 的 Windows 运行器自带 7-Zip）。
param(
    [string] $Version = '0.0.0-dev',
    [string] $Out = 'artifacts',
    [switch] $SkipInstaller,
    [string] $SevenZip,
    [string] $Iscc
)

function Find-Tool([string] $Given, [string] $Command, [string[]] $Candidates, [string] $Hint) {
    if ($Given) { return $Given }
    $found = @((Get-Command $Command -ErrorAction SilentlyContinue).Source) + $Candidates |
        Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (-not $found) { throw $Hint }
    $found
}
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "版本号格式应为 1.2.3 或 1.2.3-beta.1：$Version" }

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$outDir = [IO.Path]::GetFullPath((Join-Path $root $Out))
$stage = Join-Path $outDir 'stage\Video2Subtitle'
$name = "Video2Subtitle-$Version-win-x64"
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force $stage | Out-Null

function Invoke-Publish([string] $Project, [string[]] $Extra) {
    $arguments = @('publish', (Join-Path $root $Project), '-c', 'Release', '-r', 'win-x64', '--self-contained',
        "-p:Version=$Version", '-o', $stage, '-nologo', '-v:q') + $Extra
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "发布失败：$Project" }
}

# 先发布命令行，再发布 App：两者共用同一份 .NET 运行时和 Core，App 的 ReadyToRun 版本最后写入。
Invoke-Publish 'src\Video2Subtitle.Cli\Video2Subtitle.Cli.csproj' @()
Invoke-Publish 'src\Video2Subtitle.App\Video2Subtitle.App.csproj' @('-p:Platform=x64')
foreach ($file in 'Video2Subtitle.App.exe', 'v2s.exe', 'Video2Subtitle.App.pri') {
    if (-not (Test-Path (Join-Path $stage $file))) { throw "发布目录缺少 $file" }
}
# ONNX Runtime 包带的 .lib 只用于 C++ 链接（约 21 MB），运行时用不到。
Get-ChildItem $stage -Recurse -File -Filter *.lib | Remove-Item
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $stage 'LICENSE.txt')
Copy-Item (Join-Path $root 'THIRD-PARTY-NOTICES.md') $stage

# 7z（LZMA2）比 zip 小约四成；Windows 11 资源管理器可直接解压，Windows 10 需要 7-Zip。
$SevenZip = Find-Tool $SevenZip '7z.exe' @("$env:ProgramFiles\7-Zip\7z.exe") '找不到 7-Zip 的 7z.exe：用 -SevenZip 指定'
$archive = Join-Path $outDir "$name.7z"
if (Test-Path $archive) { Remove-Item -Force $archive }
& $SevenZip a -t7z -mx=9 -bso0 -bsp0 $archive $stage
if ($LASTEXITCODE -ne 0) { throw '7z 打包失败' }
$artifacts = @($archive)

if (-not $SkipInstaller) {
    $Iscc = Find-Tool $Iscc 'ISCC.exe' @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") `
        '找不到 Inno Setup 6 的 ISCC.exe：用 -Iscc 指定，或加 -SkipInstaller 只打便携版'
    & $Iscc /Q "/DAppVersion=$Version" "/DSourceDir=$stage" "/DOutputDir=$outDir" (Join-Path $root 'installer\Video2Subtitle.iss')
    if ($LASTEXITCODE -ne 0) { throw '安装器编译失败' }
    $artifacts += Join-Path $outDir "$name-setup.exe"
}

$sums = foreach ($file in $artifacts) {
    '{0}  {1}' -f (Get-FileHash -Algorithm SHA256 $file).Hash.ToLowerInvariant(), (Split-Path $file -Leaf)
}
Set-Content -Encoding utf8NoBOM (Join-Path $outDir 'SHA256SUMS.txt') $sums
foreach ($file in $artifacts) { '{0,8:N1} MB  {1}' -f ((Get-Item $file).Length / 1MB), $file }
