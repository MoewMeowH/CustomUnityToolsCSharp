using HB.Chat.Desktop;

namespace HB.Chat.Desktop.Tests;

/// <summary>전체 화면이면 펫 숨기기: 덮는가 · 언제 되돌리는가 · 창 읽기.</summary>
public sealed class FullScreenTests
{
    private static readonly Rectangle Main = new(0, 0, 1920, 1080), Left = new(-1920, 0, 1920, 1080);

    private static ScreenWindow W(int id, Rectangle bounds, string name = "App", bool shown = true, bool maximized = false, bool own = false) =>
        new(id, bounds, name, shown, maximized, own);

    [Fact]
    public void Covers_WholeMonitorOnly()
    {
        Assert.True(FullScreen.Covers(W(1, Main), Main));
        Assert.True(FullScreen.Covers(W(1, Main, maximized: true), Main)); // Chrome F11은 최대화 상태로 남는다
        Assert.True(FullScreen.Covers(W(1, Rectangle.Union(Main, Left)), Main)); // 모니터 여럿에 걸친 게임
        Assert.False(FullScreen.Covers(W(1, Left), Main)); // 다른 모니터의 전체 화면
        Assert.False(FullScreen.Covers(W(1, new(-8, -8, 1936, 1048), maximized: true), Main)); // 최대화 (작업 영역)
        Assert.False(FullScreen.Covers(W(1, new(-8, -8, 1936, 1096), maximized: true), Main)); // 작업 표시줄 없는 모니터의 최대화
        Assert.False(FullScreen.Covers(W(1, Main, shown: false), Main));
        Assert.False(FullScreen.Covers(W(1, Main, own: true), Main));
        foreach (var shell in new[] { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" }) Assert.False(FullScreen.Covers(W(1, Main, shell), Main));
    }

    [Fact]
    public void Next_StaysWhenFocusLeavesMonitor_EndsWhenGoneOrOtherWindowInFront()
    {
        var movie = W(1, Main);
        Rectangle small = new(100, 100, 600, 400), smallLeft = new(-1500, 100, 600, 400);
        Assert.Equal(movie, FullScreen.Next(null, movie, Main));
        Assert.Null(FullScreen.Next(null, W(2, small), Main));

        Assert.Equal(movie, FullScreen.Next(movie, W(2, smallLeft), Main)); // 초점만 다른 모니터로
        Assert.Equal(movie, FullScreen.Next(movie, W(2, Left), Main));
        Assert.Equal(movie, FullScreen.Next(movie, W(3, Rectangle.Union(Main, Left), "Progman"), Main));
        Assert.Equal(movie, FullScreen.Next(movie, W(4, new(0, 1032, 1920, 48), "Shell_TrayWnd"), Main));
        Assert.Equal(movie, FullScreen.Next(movie, W(0, default, "", shown: false), Main)); // 앞 창이 잠깐 없음

        Assert.Null(FullScreen.Next(movie, W(2, small), Main)); // 같은 모니터에서 다른 창이 앞에
        Assert.Null(FullScreen.Next(movie, W(2, small, own: true), Main));
        Assert.Equal(W(2, Main), FullScreen.Next(movie, W(2, Main), Main)); // 다른 전체 화면으로
        Assert.Null(FullScreen.Next(movie with { Shown = false }, W(2, smallLeft), Main)); // 닫힘 · 최소화
        Assert.Null(FullScreen.Next(movie with { Bounds = small }, W(1, small), Main)); // 작아짐
        Assert.Null(FullScreen.Next(movie, W(1, Main), Left)); // 펫이 다른 모니터로
    }

    [Fact]
    public void Read_RealWindow()
    {
        ScreenWindow shown = default, hidden = default;
        var bounds = new Rectangle(-30000, -30000, 300, 200); // 화면 밖
        var thread = new Thread(() =>
        {
            using var form = new QuietForm { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = bounds, ShowInTaskbar = false };
            form.Show();
            shown = ScreenWindow.Read(form.Handle);
            form.Hide();
            hidden = ScreenWindow.Read(form.Handle);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Equal((bounds, true, false, true), (shown.Bounds, shown.Shown, shown.Maximized, shown.Own));
        Assert.StartsWith("WindowsForms", shown.Class);
        Assert.False(hidden.Shown);
        Assert.False(ScreenWindow.Read(shown.Handle).Shown); // 닫힌 창
        Assert.False(ScreenWindow.Read(IntPtr.Zero).Shown);
    }

    /// <summary>시험 중 사용자의 초점을 뺏지 않는 창.</summary>
    private sealed class QuietForm : Form
    {
        protected override bool ShowWithoutActivation => true;
    }
}
