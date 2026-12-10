# 发布 Linux、macOS 版 v2s 命令行：自包含发布后打成 tar.gz（Windows 版命令行随 Build-Release.ps1 一起打包）。
# 用法：./scripts/Build-Cli.ps1 -Runtime linux-x64 -Version 1.2.3 [-Out artifacts]
# 产物：<Out>/v2s-<版本>-<运行时>.tar.gz，解压出 v2s-<版本>-<运行时>/ 目录，可执行文件 v2s 在其中。
# 要在 Linux 或 macOS 上运行：在 Windows 上打的包没有可执行权限，macOS 的启动器也只有在 macOS 上发布才会签名。
# 只提供 ONNX Runtime 有原生库的平台，所以没有 Intel Mac（osx-x64）。
param(
    [Parameter(Mandatory)] [ValidateSet('linux-x64', 'linux-arm64', 'osx-arm64')] [string] $Runtime,
    [string] $Version = '0.0.0-dev',
    [string] $Out = 'artifacts'
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "版本号格式应为 1.2.3 或 1.2.3-beta.1：$Version" }
if ($IsWindows) { throw '请在 Linux 或 macOS 上运行：Windows 上打的 tar 包里 v2s 没有可执行权限' }
if ($Runtime.StartsWith('osx') -and -not $IsMacOS) { throw 'macOS 版要在 macOS 上发布，启动器才会签名，否则 Apple 芯片拒绝运行' }

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$outDir = [IO.Path]::GetFullPath((Join-Path $root $Out))
$name = "v2s-$Version-$Runtime"
$stageRoot = Join-Path $outDir 'stage'
$stage = Join-Path $stageRoot $name
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force $stage | Out-Null

& dotnet publish (Join-Path $root 'src/Video2Subtitle.Cli/Video2Subtitle.Cli.csproj') -c Release -r $Runtime --self-contained `
    "-p:Version=$Version" -o $stage -nologo -v:q
if ($LASTEXITCODE -ne 0) { throw "发布失败：$Runtime" }
$native = $Runtime.StartsWith('osx') ? 'libonnxruntime.dylib' : 'libonnxruntime.so'
foreach ($file in 'v2s', 'Assets/silero_vad.onnx', $native) {
    if (-not (Test-Path (Join-Path $stage $file))) { throw "发布目录缺少 $file" }
}
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $stage 'LICENSE.txt')
Copy-Item (Join-Path $root 'THIRD-PARTY-NOTICES.md') $stage

$archive = Join-Path $outDir "$name.tar.gz"
if (Test-Path $archive) { Remove-Item -Force $archive }
& tar -czf $archive -C $stageRoot $name
if ($LASTEXITCODE -ne 0) { throw 'tar 打包失败' }
'{0,8:N1} MB  {1}' -f ((Get-Item $archive).Length / 1MB), $archive
