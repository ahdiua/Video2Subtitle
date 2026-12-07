# 通过 UI Automation 操作正在运行的 App，用于不依赖鼠标键盘的端到端自查。
# 用法：
#   .\scripts\dev\Invoke-AppUi.ps1 list [-Type Button|Edit|ListItem|Text|TabItem|All]
#   .\scripts\dev\Invoke-AppUi.ps1 click -Name 校对            # 按钮、导航项、开关、列表项都可以
#   .\scripts\dev\Invoke-AppUi.ps1 set -Name 译文 -Value 新译文   # 输入框（AutomationProperties.Name）；-NoFocus 不移动焦点（截图用）
#   .\scripts\dev\Invoke-AppUi.ps1 get -Name 原文
#   .\scripts\dev\Invoke-AppUi.ps1 row -List CueList -Index 3 [-Add]   # 选中列表第 N 行（从 0 起），-Add 追加多选
#   .\scripts\dev\Invoke-AppUi.ps1 texts                      # 列出窗口里所有可见文字，便于核对状态
# 同时开着多个实例时，用 -ProcessId 指定操作哪一个；不指定时取第一个。
param(
    [Parameter(Mandatory, Position = 0)] [ValidateSet('list', 'click', 'set', 'get', 'row', 'texts')] [string] $Action,
    [string] $Name,
    [string] $Value,
    [string] $Type = 'All',
    [string] $List = 'CueList',
    [int] $Index = 0,
    [switch] $Add,
    [switch] $NoFocus,
    [int] $ProcessId,
    [int] $TimeoutSeconds = 20
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$AE = [System.Windows.Automation.AutomationElement]
$Scope = [System.Windows.Automation.TreeScope]

$proc = if ($ProcessId) { Get-Process -Id $ProcessId -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0 }
else { Get-Process Video2Subtitle.App -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0 | Select-Object -First 1 }
if (-not $proc) { throw 'App 没有在运行' }
$root = $AE::FromHandle($proc.MainWindowHandle)

function Get-All([string] $type) {
    $condition = if ($type -eq 'All') { [System.Windows.Automation.Condition]::TrueCondition } else {
        New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::$type)
    }
    $root.FindAll($Scope::Descendants, $condition)
}

# 按名字找元素；可用性、加载需要时间，在超时内重试
function Find-Named([string] $name, [switch] $Enabled, [string] $type = 'All') {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ($true) {
        $hit = Get-All $type | Where-Object { $_.Current.Name -eq $name -and (-not $Enabled -or $_.Current.IsEnabled) } |
            Select-Object -First 1
        if ($hit) { return $hit }
        if ((Get-Date) -gt $deadline) { throw "在 $TimeoutSeconds 秒内没找到「$name」" }
        Start-Sleep -Milliseconds 400
    }
}

function Get-Pattern($element, $pattern) {
    $out = $null
    if ($element.TryGetCurrentPattern($pattern, [ref] $out)) { return $out }
    return $null
}

switch ($Action) {
    'list' {
        Get-All $Type | ForEach-Object {
            '{0,-10} {1}  (enabled={2}, id={3})' -f $_.Current.ControlType.ProgrammaticName.Replace('ControlType.', ''),
                $_.Current.Name, $_.Current.IsEnabled, $_.Current.AutomationId
        }
    }
    'texts' {
        Get-All 'Text' | Where-Object { -not $_.Current.IsOffscreen -and $_.Current.Name } |
            ForEach-Object { $_.Current.Name }
    }
    'click' {
        # 同名的说明文字不可点击，按钮优先
        $e = Get-All 'Button' | Where-Object { $_.Current.Name -eq $Name -and $_.Current.IsEnabled } | Select-Object -First 1
        if (-not $e) { $e = Find-Named $Name -Enabled }
        if ($p = Get-Pattern $e ([System.Windows.Automation.InvokePattern]::Pattern)) { $p.Invoke() }
        elseif ($p = Get-Pattern $e ([System.Windows.Automation.SelectionItemPattern]::Pattern)) { $p.Select() }
        elseif ($p = Get-Pattern $e ([System.Windows.Automation.TogglePattern]::Pattern)) { $p.Toggle() }
        else { throw "「$Name」不支持点击" }
        "已点击「$Name」"
    }
    'set' {
        $e = Find-Named $Name -Enabled -type Edit
        $p = Get-Pattern $e ([System.Windows.Automation.ValuePattern]::Pattern)
        if (-not $p) { throw "「$Name」不是输入框" }
        if (-not $NoFocus) { $e.SetFocus() }
        $p.SetValue($Value)
        "已填写「$Name」"
    }
    'get' {
        # 输入框优先，找不到再取同名文字
        $e = try { Find-Named $Name -type Edit } catch { Find-Named $Name }
        $p = Get-Pattern $e ([System.Windows.Automation.ValuePattern]::Pattern)
        if ($p) { $p.Current.Value } else { $e.Current.Name }
    }
    'row' {
        $listElement = $root.FindFirst($Scope::Descendants,
            (New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, $List)))
        if (-not $listElement) { throw "没找到列表 $List" }
        $items = $listElement.FindAll($Scope::Children,
            (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
        if ($Index -ge $items.Count) { throw "列表只有 $($items.Count) 行（虚拟化时只含已生成的行）" }
        $p = Get-Pattern $items[$Index] ([System.Windows.Automation.SelectionItemPattern]::Pattern)
        if ($Add) { $p.AddToSelection() } else { $p.Select() }
        "已选中第 $Index 行"
    }
}
