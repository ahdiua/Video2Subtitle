# 通过 UI Automation 按名字点击正在运行的 App 里的按钮，用于不依赖鼠标的端到端自查。
# 用法：.\scripts\dev\Invoke-AppButton.ps1 -Name 开始处理 [-TimeoutSeconds 20]
#       .\scripts\dev\Invoke-AppButton.ps1 -List   # 列出当前窗口里所有按钮的名字
param(
    [string] $Name,
    [int] $TimeoutSeconds = 20,
    [switch] $List
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$proc = Get-Process Video2Subtitle.App -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0 | Select-Object -First 1
if (-not $proc) { throw 'App 没有在运行' }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
$isButton = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)

if ($List) {
    $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $isButton) |
        ForEach-Object { '{0}  (enabled={1})' -f $_.Current.Name, $_.Current.IsEnabled }
    return
}
if (-not $Name) { throw '请指定 -Name 或 -List' }

# 按钮可能还没出现或暂时不可用（例如运行计划计算中），在超时内重试
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while ($true) {
    $button = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $isButton) |
        Where-Object { $_.Current.Name -eq $Name -and $_.Current.IsEnabled } | Select-Object -First 1
    if ($button) { break }
    if ((Get-Date) -gt $deadline) { throw "在 $TimeoutSeconds 秒内没找到可用的按钮「$Name」" }
    Start-Sleep -Milliseconds 500
}
$button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
"已点击「$Name」"
