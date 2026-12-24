namespace HB.Orchestration.Dashboard;

/// <summary>세션 화면으로 합친 옛 화면의 주소 — 북마크 · 예전 글 속 링크가 계속 열리게 새 주소로 보낸다.</summary>
public static class OldSessionPages
{
    public static void MapOldSessionPages(this WebApplication app)
    {
        app.MapGet("/Rooms", () => Results.Redirect("/Sessions"));
        app.MapGet("/ClaudeSessions", () => Results.Redirect("/Sessions"));
        app.MapGet("/ClaudeSession", (string? id) => Results.Redirect(Session(id)));
    }

    public static string Session(string? id) =>
        string.IsNullOrWhiteSpace(id) ? "/Sessions" : $"/Room/{Uri.EscapeDataString(id)}";
}
