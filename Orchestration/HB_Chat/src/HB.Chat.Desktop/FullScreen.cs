using System.Runtime.InteropServices;
using System.Text;

namespace HB.Chat.Desktop;

/// <summary>전체 화면 판정에 보는 창 하나. Shown = 있고 · 보이고 · 최소화되지 않고 · 다른 가상 데스크톱 등에 가려지지 않음.</summary>
public readonly record struct ScreenWindow(IntPtr Handle, Rectangle Bounds, string Class, bool Shown = true, bool Maximized = false, bool Own = false)
{
    public static ScreenWindow Foreground() => Read(GetForegroundWindow());

    public static ScreenWindow Read(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var r)) return new(handle, default, "", Shown: false);
        var name = new StringBuilder(256);
        GetClassName(handle, name, name.Capacity);
        GetWindowThreadProcessId(handle, out var process);
        var cloaked = DwmGetWindowAttribute(handle, DwmwaCloaked, out var value, sizeof(int)) == 0 && value != 0;
        return new(handle, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), name.ToString(),
            IsWindowVisible(handle) && !IsIconic(handle) && !cloaked, IsZoomed(handle), process == Environment.ProcessId);
    }

    private const int DwmwaCloaked = 14;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int max);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr window);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}

/// <summary>펫이 있는 모니터를 전체 화면 창이 덮는지 (순수 계산).</summary>
public static class FullScreen
{
    /// <summary>
    /// 창이 모니터 전체(작업 영역이 아니라)를 덮는가. 이 앱의 창 · 바탕화면 · 작업 표시줄은 아니다.
    /// 최대화한 창은 테두리가 모니터 밖으로 넘친다 — 작업 표시줄이 없는 모니터에서 전체 화면으로 보지 않게, 최대화 상태면 딱 맞을 때만 (Chrome의 F11은 최대화 상태로 남아 딱 맞는다).
    /// </summary>
    public static bool Covers(ScreenWindow window, Rectangle monitor) =>
        window.Shown && !window.Own && !IsShell(window) && (window.Maximized ? window.Bounds == monitor : window.Bounds.Contains(monitor));

    /// <summary>
    /// 펫을 숨기게 하는 창을 다시 고른다 (없으면 null). covering은 앞 판정의 창, front는 지금 앞 창 — 둘 다 막 읽은 값.
    /// 초점이 다른 모니터 · 바탕화면 · 작업 표시줄로만 갔으면 덮던 창이 그대로인 동안 그대로 둔다.
    /// </summary>
    public static ScreenWindow? Next(ScreenWindow? covering, ScreenWindow front, Rectangle monitor)
    {
        if (Covers(front, monitor)) return front;
        if (covering is not { } c || !Covers(c, monitor)) return null;
        return front.Handle != c.Handle && front.Shown && !IsShell(front) && IsOn(front.Bounds, monitor) ? null : c;
    }

    private static bool IsShell(ScreenWindow window) => window.Class is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";

    private static bool IsOn(Rectangle window, Rectangle monitor)
    {
        var shared = Rectangle.Intersect(window, monitor);
        return 2L * shared.Width * shared.Height > (long)window.Width * window.Height;
    }
}
