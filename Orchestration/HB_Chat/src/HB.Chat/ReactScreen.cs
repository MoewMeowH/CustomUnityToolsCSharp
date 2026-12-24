using Microsoft.AspNetCore.Antiforgery;

namespace HB.Chat;

/// <summary>
/// React 화면 (/v2/…, 원본 src/HB.Chat.Web). 빌드 결과 wwwroot/v2는 git에 없어 빌드하지 않았으면 404다.
/// 스크립트 · 스타일(/v2/assets/…)은 정적 파일이 준다 — 여기서 /v2/ 전체를 받으면 끝점이 먼저 골라져 정적 파일이 비켜 간다.
/// </summary>
public static class ReactScreen
{
    public static void MapReactScreen(this WebApplication app)
    {
        app.MapGet("/v2", Index);
        app.MapGet("/v2/room/{id}", Index);
        app.MapGet("/v2/trash", Index);
        app.MapGet("/v2/settings", Index);
        // POST에 붙일 위조 방지 토큰 — Razor 화면은 폼에 심어 받는 것을 여기서는 주소로 받는다 (다른 출처는 CORS가 없어 읽지 못한다)
        app.MapGet("/v2/token", (IAntiforgery antiforgery, HttpContext ctx) =>
        {
            var token = antiforgery.GetAndStoreTokens(ctx).RequestToken;
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { token });
        });
    }

    /// <summary>빌드한 화면이 있는지 — 옛 화면은 있을 때만 새 화면으로 가는 링크를 보인다.</summary>
    public static bool Built(IWebHostEnvironment env) => env.WebRootFileProvider.GetFileInfo("v2/index.html").Exists;

    private static IResult Index(IWebHostEnvironment env, HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-cache"; // 빌드할 때마다 스크립트 이름이 바뀐다
        return env.WebRootFileProvider.GetFileInfo("v2/index.html") is { Exists: true, PhysicalPath: { } path }
            ? Results.File(path, "text/html; charset=utf-8")
            : Results.Text("새 화면을 아직 빌드하지 않았습니다 — Node 24를 설치하고 src/HB.Chat.Web/build.cmd를 실행하세요", statusCode: StatusCodes.Status404NotFound);
    }
}
