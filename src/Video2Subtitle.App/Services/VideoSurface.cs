using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Video2Subtitle.Core.Players;

namespace Video2Subtitle.App.Services;

// MainWindow 持有这个 HWND。播放器完全退出后才允许销毁。
internal sealed partial class VideoSurface : IDisposable
{
    private const string ClassName = "Video2Subtitle.VideoSurface";
    private const uint WsChild = 0x40000000, WsClipSiblings = 0x04000000, WsClipChildren = 0x02000000;
    private const uint NoActivate = 0x0010, Show = 0x0040;
    private readonly VideoSurfaceLifetime windows;
    private bool disposed;
    private VideoBounds? placed;
    private bool shown, suspended;
    // 子窗口跟不上 XAML 的页面转场：切页后先藏住，等新页落定再显示
    private readonly DispatcherQueueTimer reveal;
    private TimeSpan? holdPending;
    private bool holding;
    internal nint Handle => windows.Current;
    internal Controls.VideoHost? Host { get; set; }

    internal VideoSurface(nint parent)
    {
        nint module = GetModuleHandleW(null);
        unsafe
        {
            // RegisterClassW 会复制类名，固定到调用结束即可
            fixed (char* name = ClassName)
            {
                var cls = new WindowClass { Procedure = &WndProc, Instance = module, ClassName = name };
                if (RegisterClassW(ref cls) == 0 && Marshal.GetLastPInvokeError() != 1410)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        windows = new(() =>
        {
            var hwnd = CreateWindowExW(0, ClassName, "", WsChild | WsClipSiblings | WsClipChildren,
                0, 0, 1, 1, parent, 0, module, 0);
            return hwnd != 0 ? hwnd : throw new Win32Exception(Marshal.GetLastPInvokeError());
        }, hwnd =>
        {
            if (!DestroyWindow(hwnd)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        });
        windows.Acquire();
        reveal = DispatcherQueue.GetForCurrentThread().CreateTimer();
        reveal.IsRepeating = false;
        reveal.Tick += (_, _) =>
        {
            holding = false;
            Host?.RefreshSurface();
        };
        Debug.WriteLine($"视频宿主顶层窗口 WS_EX_NOREDIRECTIONBITMAP = {(GetWindowLongW(parent, -20) & 0x00200000) != 0}");
    }

    // 页面导航前调用。计时从新页的宿主首次摆放开始，那时进场动画才开始播放。
    internal void HoldFor(TimeSpan transition)
    {
        holdPending = transition;
        holding = false;
        reveal.Stop();
    }

    private bool Held()
    {
        if (holdPending is { } transition)
        {
            holdPending = null;
            holding = true;
            reveal.Interval = transition;
            reveal.Start();
        }
        return holding;
    }

    internal void Suspend(bool value)
    {
        suspended = value;
        if (value) Hide();
        else Host?.RefreshSurface();
    }

    internal void Place(VideoBounds bounds, bool visible)
    {
        if (disposed || suspended) return;
        if (Held()) visible = false;
        windows.Acquire();
        if (!visible) Hide();
        if (placed == bounds && shown == visible) return;
        // HWND_TOP，始终保持键盘焦点。即使尚未载入，也预先给 wid 正确的客户区尺寸。
        if (!SetWindowPos(Handle, 0, bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
            NoActivate | (visible ? Show : 0))) throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (visible && (!shown || placed is not { } old || !old.SameSize(bounds)))
            RedrawVideo(bounds);
        placed = bounds;
        shown = visible;
    }

    private void RedrawVideo(VideoBounds bounds)
    {
        var child = FindWindowExW(Handle, 0, "mpv", null);
        if (child == 0) return;
        int width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top;
        if (GetClientRect(child, out var rect) && (rect.Right != width || rect.Bottom != height))
        {
            // 与 mpv 自身的钩子一致，让渲染线程处理尺寸消息，UI 线程不等待驱动。
            const uint asyncPosition = 0x4000, noZOrder = 0x0004, noOwnerZOrder = 0x0200, noSendChanging = 0x0400;
            SetWindowPos(child, 0, 0, 0, width, height, asyncPosition | NoActivate | noZOrder | noOwnerZOrder | noSendChanging);
        }
        // 即使钩子已经调好尺寸，暂停中的交换链也需要 WM_PAINT / VO_EVENT_EXPOSE。
        InvalidateRect(child, 0, false);
    }

    internal async Task<bool> ReleasePlayerAsync(nint wid, Task exit, TimeSpan limit)
    {
        Hide();
        if (await windows.ReleaseAsync(wid, exit, limit)) return true;
        placed = null;
        Host?.RefreshSurface();
        return false;
    }

    internal Task WaitForRetiredAsync() => windows.WaitForRetiredAsync();

    internal void Hide()
    {
        if (Handle != 0 && shown) ShowWindow(Handle, 0);
        shown = false;
    }

    public void Dispose()
    {
        disposed = true;
        reveal.Stop();
        Hide();
        windows.DisposeCurrent();
    }

    [UnmanagedCallersOnly]
    private static nint WndProc(nint window, uint message, nuint wParam, nint lParam)
    {
        if (message == 0x0021) return 3; // WM_MOUSEACTIVATE → MA_NOACTIVATE
        if (message == 0x0201 && App.Window?.Surface is { shown: true, Host: { } host } surface && surface.Handle == window)
        {
            // mpv 会禁用自己的渲染子窗口，Win32 将左键消息交给它的父窗口。
            host.DispatcherQueue.TryEnqueue(host.TogglePlayback);
            return 0;
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    // WNDCLASSW，全部字段可直接复制，供 LibraryImport 原样传递
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WindowClass
    {
        internal uint Style;
        internal delegate* unmanaged<nint, uint, nuint, nint, nint> Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Background;
        internal char* MenuName;
        internal char* ClassName;
    }

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? name);
    [LibraryImport("user32", SetLastError = true)]
    private static partial ushort RegisterClassW(ref WindowClass cls);
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint param);
    [LibraryImport("user32")] private static partial nint DefWindowProcW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32")] private static partial int GetWindowLongW(nint window, int index);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { internal int Left, Top, Right, Bottom; }
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowExW(nint parent, nint after, string cls, string? title);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(nint window, out NativeRect rect);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InvalidateRect(nint window, nint rect, [MarshalAs(UnmanagedType.Bool)] bool erase);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);
}
