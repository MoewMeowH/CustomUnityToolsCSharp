using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;

namespace HB.Chat;

/// <summary>첫 화면 · 설정 처리기의 JSON 답. Id는 만들거나 되살린 방, Text는 한 일을 알리는 글, Failed는 돌리기는 했는데 결과가 실패인 것 (자가 시험 · 올리기 · 카나리).</summary>
public sealed record PostedJson(string? Id, string? Text, bool Failed);

/// <summary>
/// React 화면(Accept: application/json)이 부른 양식 처리기의 답을 JSON으로 바꾼다 — 처리기는 옛 화면과 같이 쓴다.
/// 옮겨 가기(Redirect)는 성공, 다시 그리기(Page)는 오류가 있으면 400과 그 글. 파일 · 404는 그대로.
/// </summary>
public static class JsonPosts
{
    public static bool Wanted(HttpRequest request) => request.Headers.Accept.Any(a => a?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true);

    /// <param name="error">처리기가 남긴 오류.</param>
    /// <param name="text">처리기가 끝까지 돌았을 때 보일 글과, 그 결과가 실패인지 — 옮겨 갈 주소의 done 코드로 고른다 (글이 없으면 null).</param>
    public static void Answer(PageHandlerExecutedContext context, Func<string?> error, Func<string?, (string? Text, bool Failed)> text)
    {
        if (context.Exception is not null || !HttpMethods.IsPost(context.HttpContext.Request.Method) || !Wanted(context.HttpContext.Request)) return;
        context.Result = context.Result switch
        {
            RedirectResult r => Done(RoomIn(r.Url), text(Query(r.Url, "done"))),
            RedirectToPageResult r => Done(null, text(r.RouteValues?["done"]?.ToString())),
            PageResult when error() is { } why => new ContentResult { StatusCode = StatusCodes.Status400BadRequest, Content = why, ContentType = "text/plain; charset=utf-8" },
            PageResult => Done(null, text(null)),
            var other => other,
        };
    }

    private static JsonResult Done(string? id, (string? Text, bool Failed) result) => new(new PostedJson(id, result.Text, result.Failed), System.Text.Json.JsonSerializerOptions.Web);

    private static string? RoomIn(string url) => url.StartsWith("/Room/", StringComparison.Ordinal) ? url["/Room/".Length..] : null;

    private static string? Query(string url, string name)
    {
        var from = url.IndexOf('?');
        if (from < 0) return null;
        var to = url.IndexOf('#', from);
        return QueryHelpers.ParseQuery(to < 0 ? url[from..] : url[from..to]).TryGetValue(name, out var value) ? value.ToString() : null;
    }
}
