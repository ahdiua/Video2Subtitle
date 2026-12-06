# 截取指定进程主窗口为 PNG（UI 自查用）。
# 默认用 PrintWindow + PW_RENDERFULLCONTENT，窗口被遮挡也能截到 WinUI/DirectComposition 内容。
# -Screen 改为从屏幕抓取：内嵌 mpv 的 D3D 子窗口只有这样才截得到，要求窗口在最前且屏幕未锁定。
[CmdletBinding(DefaultParameterSetName = 'Name')]
param(
    [Parameter(Mandatory, Position = 0, ParameterSetName = 'Name')] [string] $ProcessName,
    [Parameter(Mandatory, ParameterSetName = 'Id')] [int] $ProcessId,
    [Parameter(Mandatory, Position = 1)] [string] $OutFile,
    [int] $TimeoutSeconds = 15,
    [switch] $Screen
)
$ErrorActionPreference = 'Stop'
$OutFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutFile)

Add-Type -AssemblyName System.Drawing
if (-not ('V2s.Win32' -as [type])) {
    Add-Type -Namespace V2s -Name Win32 -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
[DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT rect, int size);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
[DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
'@
}
# 与 DWM 一样使用物理像素：DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
[void][V2s.Win32]::SetThreadDpiAwarenessContext([IntPtr]::new(-4))

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
do {
    $p = if ($PSCmdlet.ParameterSetName -eq 'Id') {
        Get-Process -Id $ProcessId -ErrorAction Stop | Where-Object MainWindowHandle -ne 0
    } else {
        Get-Process -Name $ProcessName -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0 | Select-Object -First 1
    }
    if (-not $p) { Start-Sleep -Milliseconds 300 }
} while (-not $p -and (Get-Date) -lt $deadline)
if (-not $p) { throw "找不到指定进程的主窗口（$ProcessName $ProcessId）" }

$hwnd = $p.MainWindowHandle
$rect = New-Object V2s.Win32+RECT
[void][V2s.Win32]::GetWindowRect($hwnd, [ref]$rect)
$w = $rect.Right - $rect.Left; $h = $rect.Bottom - $rect.Top
$bmp = [Drawing.Bitmap]::new($w, $h)
$g = [Drawing.Graphics]::FromImage($bmp)
if ($Screen) {
    [void][V2s.Win32]::SetForegroundWindow($hwnd)
    Start-Sleep -Milliseconds 400
    $g.CopyFromScreen($rect.Left, $rect.Top, 0, 0, [Drawing.Size]::new($w, $h))
    $ok = 'Screen'
} else {
    $hdc = $g.GetHdc()
    $ok = [V2s.Win32]::PrintWindow($hwnd, $hdc, 2)  # PW_RENDERFULLCONTENT
    $g.ReleaseHdc($hdc)
}
$g.Dispose()

# 裁掉不可见的缩放边框：DWMWA_EXTENDED_FRAME_BOUNDS = 9
$frame = New-Object V2s.Win32+RECT
if ([V2s.Win32]::DwmGetWindowAttribute($hwnd, 9, [ref]$frame, 16) -eq 0) {
    $crop = [Drawing.Rectangle]::new($frame.Left - $rect.Left, $frame.Top - $rect.Top,
        $frame.Right - $frame.Left, $frame.Bottom - $frame.Top)
    $cropped = $bmp.Clone($crop, $bmp.PixelFormat); $bmp.Dispose(); $bmp = $cropped
}
New-Item -ItemType Directory -Force (Split-Path $OutFile) | Out-Null
$bmp.Save($OutFile, [Drawing.Imaging.ImageFormat]::Png)
"已截图 $($bmp.Width)x$($bmp.Height) -> $OutFile（PrintWindow=$ok）"
$bmp.Dispose()
