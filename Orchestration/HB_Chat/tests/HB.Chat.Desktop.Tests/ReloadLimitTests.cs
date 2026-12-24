using HB.Chat.Desktop;
using Microsoft.Web.WebView2.Core;

namespace HB.Chat.Desktop.Tests;

/// <summary>화면 프로세스 오류 뒤 자동 새로 고침.</summary>
public sealed class ReloadLimitTests
{
    [Fact]
    public void Take_OncePerMinute()
    {
        var limit = new ReloadLimit();
        var now = DateTimeOffset.UnixEpoch;
        Assert.True(limit.Take(now));
        Assert.False(limit.Take(now.AddSeconds(59)));
        Assert.True(limit.Take(now.AddSeconds(60))); // 거절된 것은 세지 않는다
        Assert.False(limit.Take(now.AddSeconds(61)));
    }

    [Theory]
    [InlineData(CoreWebView2ProcessFailedKind.RenderProcessExited, true)]
    [InlineData(CoreWebView2ProcessFailedKind.RenderProcessUnresponsive, false)]
    [InlineData(CoreWebView2ProcessFailedKind.FrameRenderProcessExited, false)]
    [InlineData(CoreWebView2ProcessFailedKind.BrowserProcessExited, false)]
    [InlineData(CoreWebView2ProcessFailedKind.GpuProcessExited, false)]
    [InlineData(CoreWebView2ProcessFailedKind.UtilityProcessExited, false)]
    public void BreaksPage_OnlyWhenPageIsGone(CoreWebView2ProcessFailedKind kind, bool breaks) => Assert.Equal(breaks, ReloadLimit.BreaksPage(kind));
}
