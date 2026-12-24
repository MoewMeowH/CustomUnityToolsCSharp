using Microsoft.Web.WebView2.Core;

namespace HB.Chat.Desktop;

/// <summary>화면 프로세스 오류 뒤 자동 새로 고침: 화면마다 1분에 한 번까지 — 열 때마다 죽는 페이지를 끝없이 새로 고치지 않게.</summary>
public sealed class ReloadLimit
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    private DateTimeOffset? _last;

    /// <summary>지금 새로 고쳐도 되면 true (한 번 쓴 것으로 센다).</summary>
    public bool Take(DateTimeOffset now)
    {
        if (_last is { } last && now - last < Every) return false;
        _last = now;
        return true;
    }

    /// <summary>페이지를 그리는 프로세스가 끝났거나 멈췄다. 그 밖(GPU · 보조 프로세스)은 엔진이 스스로 다시 띄우고 페이지는 살아 있어, 새로 고치면 쓰던 글만 잃는다.</summary>
    public static bool BreaksPage(CoreWebView2ProcessFailedKind kind) => kind is CoreWebView2ProcessFailedKind.RenderProcessExited
        or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive or CoreWebView2ProcessFailedKind.FrameRenderProcessExited;
}
