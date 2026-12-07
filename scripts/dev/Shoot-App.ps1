# 构建 App（可选）、按指定主题/样例/页面启动并截图，用于 UI 自查。
# 用法：.\scripts\dev\Shoot-App.ps1 -Out project-dark [-Theme Light] [-Demo empty|real] [-Open <视频>] [-Page editor] [-NoBuild] [-Keep]
# -Steps { param($id) ... } 在截图前操作本次启动的实例（例如配合 Invoke-AppUi.ps1 -ProcessId $id 选中一行），之后照常截图并关闭。
param(
    [Parameter(Mandatory)] [string] $Out,
    [ValidateSet('Dark', 'Light')] [string] $Theme = 'Dark',
    [ValidateSet('zh-CN', 'en-US')] [string] $Language,
    [ValidateSet('sample', 'empty', 'batch', 'real')] [string] $Demo = 'sample',
    [string] $Open,
    [ValidateSet('project', 'editor', 'bible', 'settings')] [string] $Page = 'project',
    [switch] $NoBuild,
    [switch] $Keep,
    [scriptblock] $Steps
)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$proj = Join-Path $root 'src\Video2Subtitle.App\Video2Subtitle.App.csproj'
$exe = Join-Path $root 'src\Video2Subtitle.App\bin\unpackaged\Debug\net10.0-windows10.0.26100.0\win-x64\Video2Subtitle.App.exe'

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
$launchOptions = @{}
if ($Language) { $launchOptions.Environment = @{ V2S_LANG = $Language } }
$p = Start-Process $exe -PassThru @launchOptions
try {
    $deadline = (Get-Date).AddSeconds(20)
    do {
        $p.Refresh()
        if ($p.HasExited) { throw "本次启动的 App（PID $($p.Id)）已退出" }
        if ($p.MainWindowHandle -ne 0) { break }
        Start-Sleep -Milliseconds 300
    } while ((Get-Date) -lt $deadline)
    Start-Sleep -Milliseconds 1800
    if ($Steps) { & $Steps $p.Id }
    $file = Join-Path $root "samples\shots\$Out.png"
    & (Join-Path $PSScriptRoot 'Capture-Window.ps1') -ProcessId $p.Id -OutFile $file
} finally {
    try {
        if (-not $Keep -and -not $p.HasExited) {
            $p.Refresh()
            if (-not $p.CloseMainWindow() -and -not $p.HasExited) {
                throw "无法请求本次启动的 App（PID $($p.Id)）关闭，请检查其窗口。"
            }
            if (-not $p.WaitForExit(15000)) { throw "App（PID $($p.Id)）尚未退出，请检查是否有待确认的对话框。" }
        }
    } finally { $p.Dispose() }
}
