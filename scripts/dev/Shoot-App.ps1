# 构建 App（可选）、按指定主题/样例/页面启动并截图，用于 UI 自查。
# 用法：.\scripts\dev\Shoot-App.ps1 -Out project-dark [-Theme Light] [-Demo empty|real] [-Open <视频>] [-Page editor] [-NoBuild]
param(
    [Parameter(Mandatory)] [string] $Out,
    [ValidateSet('Dark', 'Light')] [string] $Theme = 'Dark',
    [ValidateSet('sample', 'empty', 'batch', 'real')] [string] $Demo = 'sample',
    [string] $Open,
    [ValidateSet('project', 'editor', 'bible', 'settings')] [string] $Page = 'project',
    [switch] $NoBuild
)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$proj = Join-Path $root 'src\Video2Subtitle.App\Video2Subtitle.App.csproj'
$exe = Join-Path $root 'src\Video2Subtitle.App\bin\unpackaged\Debug\net10.0-windows10.0.26100.0\win-x64\Video2Subtitle.App.exe'

Get-Process Video2Subtitle.App -ErrorAction SilentlyContinue | Where-Object Path -eq $exe | Stop-Process
if (-not $NoBuild) {
    $log = dotnet build $proj -c Debug -p:Platform=x64 -nodeReuse:false -v:q -nologo 2>&1
    $errors = $log | Select-String ': error ' | ForEach-Object { $_.Line -replace '\s*\[[A-Z]:\\.*$', '' } | Select-Object -Unique
    if ($LASTEXITCODE -ne 0) { $errors; throw '构建失败' }
    $warn = $log | Select-String ': warning ' | ForEach-Object { $_.Line -replace '\s*\[[A-Z]:\\.*$', '' } | Select-Object -Unique
    if ($warn) { $warn }
}

$env:V2S_THEME = $Theme; $env:V2S_PAGE = $Page
# real：读真实设置和项目（可配合 -Open 直接打开视频）；其余为内存样例
$env:V2S_DEMO = $Demo -eq 'real' ? $null : $Demo
$env:V2S_OPEN = $Open
$p = Start-Process $exe -PassThru
$deadline = (Get-Date).AddSeconds(20)
while ((Get-Date) -lt $deadline -and ($p.Refresh(), $p.MainWindowHandle)[1] -eq 0) { Start-Sleep -Milliseconds 300 }
Start-Sleep -Milliseconds 1800
$file = Join-Path $root "samples\shots\$Out.png"
& (Join-Path $PSScriptRoot 'Capture-Window.ps1') -ProcessName Video2Subtitle.App -OutFile $file