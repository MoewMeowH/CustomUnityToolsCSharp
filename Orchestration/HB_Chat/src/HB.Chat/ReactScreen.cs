using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;

namespace HB.Chat;

/// <summary>
/// React 화면 (원본 src/HB.Chat.Web, 빌드 결과 wwwroot/v2는 git에 없음). 주소는 옛 화면과 같다 — `/` · `/Settings` · `/Room/{id}`를 그냥 열면
/// React 화면을 주고, `?handler=…`와 POST는 Razor가 그대로 받는다. 빌드하지 않았거나 Chat:Screen이 old면 옛 화면(Razor)이 열린다.
/// 스크립트 · 스타일(/v2/assets/…)은 정적 파일이 준다 — /v2/ 전체를 끝점으로 받으면 정적 파일이 비켜 간다.
/// </summary>
public static class ReactScreen
{
    /// <summary>끝점으로 두면 같은 주소의 Razor 페이지와 겹치므로 그 앞에서 가른다.</summary>
    public static void UseReactScreen(this WebApplication app) => app.Use(async (ctx, next) =>
    {
        var get = HttpMethods.IsGet(ctx.Request.Method);
        if (!(get || HttpMethods.IsHead(ctx.Request.Method)) || ctx.Request.Query.ContainsKey("handler")
            || !IsScreen(ctx.Request.Path, out var room)
            || string.Equals(ctx.RequestServices.GetRequiredService<IOptions<ChatOptions>>().Value.Screen, "old", StringComparison.OrdinalIgnoreCase)
            || app.Environment.WebRootFileProvider.GetFileInfo("v2/index.html") is not { Exists: true } index)
        {
            await next();
            return;
        }
        // 없는 방은 404로 답하되 화면은 준다 — "방을 찾지 못했어요"와 방 목록이 보인다
        if (room is not null && (!RoomStore.IsRoomId(room) || ctx.RequestServices.GetRequiredService<RoomStore>().Get(room) is null))
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-cache"; // 빌드할 때마다 스크립트 이름이 바뀐다
        if (!get) return;
        // 테마를 심어 보낸다 — 스크립트가 물어 온 뒤에 칠하면 밝은 테마에서 어두운 화면이 먼저 보인다
        using var html = new StreamReader(index.CreateReadStream());
        var theme = ctx.RequestServices.GetRequiredService<ProfileStore>().Theme();
        await ctx.Response.WriteAsync((await html.ReadToEndAsync()).Replace("<html lang=\"ko\">", $"<html lang=\"ko\" data-theme=\"{theme}\">"));
    });

    public static void MapReactScreen(this WebApplication app)
    {
        // 시험판 때 저장한 주소
        app.MapGet("/v2", (HttpContext ctx) => Results.LocalRedirect("/" + ctx.Request.QueryString));
        app.MapGet("/v2/room/{id}", (string id, HttpContext ctx) => Results.LocalRedirect($"/Room/{Uri.EscapeDataString(id)}{ctx.Request.QueryString}"));
        app.MapGet("/v2/trash", () => Results.LocalRedirect("/?trash=1"));
        app.MapGet("/v2/settings", () => Results.LocalRedirect("/Settings"));
        // POST에 붙일 위조 방지 토큰 — Razor 화면은 폼에 심어 받는 것을 여기서는 주소로 받는다 (다른 출처는 CORS가 없어 읽지 못한다)
        app.MapGet("/v2/token", (IAntiforgery antiforgery, HttpContext ctx) =>
        {
            var token = antiforgery.GetAndStoreTokens(ctx).RequestToken;
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { token });
        });
    }

    private static bool IsScreen(PathString path, out string? room)
    {
        room = null;
        var parts = (path.Value ?? "").Trim('/').Split('/');
        if (parts.Length == 1) return parts[0].Length == 0 || parts[0].Equals("Settings", StringComparison.OrdinalIgnoreCase);
        if (parts.Length != 2 || !parts[0].Equals("Room", StringComparison.OrdinalIgnoreCase)) return false;
        room = parts[1];
        return true;
    }
}
