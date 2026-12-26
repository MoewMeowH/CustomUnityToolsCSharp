using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace HB.Chat;

/// <summary>
/// 지휘자가 파일 · 그림을 사용자 화면에 보이는 file_show. 어느 방인지는 요청 헤더의 실행 토큰으로 (모든 단계). 실패는 '['로 시작하는 글.
/// 카드로 묻는 파일(<see cref="ShownFiles.Source"/>의 Ask)은 승인 카드에서 허용한 그 경로 목록만, 한 번만 보인다.
/// </summary>
[McpServerToolType]
public sealed class FileTools(RunTokens tokens, RoomStore store, RoomHub hub, IOptions<ChatOptions> options, IHttpContextAccessor http)
{
    public const string ShowTool = "mcp__" + TerminalMcp.Server + "__file_show";

    /// <summary>카드에서 허용한 파일의 표 이름 (<see cref="RunTokens.Approve"/>) — 콜론이 있어 터미널 이름과 겹치지 않는다.</summary>
    private const string Ticket = "file_show:";

    [McpServerTool(Name = "file_show")]
    [Description("파일이나 그림을 사용자 화면의 대화에 보인다 — 그림(png · jpg · gif · webp)과 문서(md · txt · log · csv · docx)는 바로 보이고, 그 밖은 내려받기 단추로. 보낸 때의 사본이 방에 남는다. " +
                 "그림이 아닌 파일은 작업 폴더(워크트리 방은 원래 작업 폴더도) · 이 방 임시 폴더 · 설정의 늘 허용 폴더 밖이면 사용자 승인 카드를 거친다. .env · 키 같은 비밀 파일은 거절된다. 파일 내용은 돌려주지 않는다.")]
    public string Show(
        [Description("보일 파일 1~10개 — 절대 경로, 또는 작업 폴더 기준 상대 경로 (하나 20MB까지)")] string[] paths,
        [Description("무엇인지 짧은 설명 (300자까지). 말풍선 첫 줄에 보인다")] string? note = null)
    {
        if (tokens.RoomFor(http.HttpContext?.Request.Headers[TerminalMcp.TokenHeader]) is not { } roomId || store.Get(roomId) is not { } room)
            return "[거절] 채팅방 실행에서만 쓸 수 있습니다.";
        if (RoomPaths.WorkDir(options.Value, room) is not { } workspace) return "[거절] 이 방의 작업 폴더를 쓸 수 없습니다.";
        var (files, bad) = ShownFiles.Check(paths, note, workspace, room.SessionId, options.Value.DataFolder, ShownFiles.AllowedFolders(options.Value, room));
        if (bad is not null) return "[거절] " + bad;
        if (files.Any(f => f.Ask) && !TakeApproval(tokens, roomId, files)) return "[거절] 승인 카드에서 허용되지 않은 파일입니다.";
        ShownBatch batch;
        try { batch = ShownFiles.Save(options.Value.DataFolder, roomId, files, note, DateTimeOffset.Now); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "[실패] 사본을 만들지 못했습니다: " + ex.Message; }
        hub.FilesShown(roomId, ShownFiles.View(options.Value.DataFolder, roomId, batch));
        return "사용자 화면에 보였습니다: " + string.Join(", ", batch.Files.Select(f => $"{f.Name} ({ShownFiles.Size(f.Bytes)})"));
    }

    internal static void Approve(RunTokens tokens, string roomId, IReadOnlyList<ShownFiles.Source> files) => tokens.Approve(roomId, Ticket, Asked(files));

    internal static bool TakeApproval(RunTokens tokens, string roomId, IReadOnlyList<ShownFiles.Source> files) => tokens.TakeApproval(roomId, Ticket, Asked(files));

    internal static void DropApprovals(RunTokens tokens, string roomId) => tokens.DropApprovals(roomId, Ticket);

    private static string Asked(IReadOnlyList<ShownFiles.Source> files) => string.Join('\n', files.Where(f => f.Ask).Select(f => f.Path));

    /// <summary>승인 요청 입력. paths가 글 배열이 아니거나 note가 글이 아니면 null.</summary>
    public static (IReadOnlyList<string> Paths, string? Note)? Parse(string inputJson)
    {
        try
        {
            if (JsonNode.Parse(inputJson) is not JsonObject input || input["paths"] is not JsonArray list) return null;
            if (list.Any(p => p?.GetValueKind() != JsonValueKind.String) || input["note"] is { } n && n.GetValueKind() != JsonValueKind.String) return null;
            return ([.. list.Select(p => p!.GetValue<string>())], input["note"]?.GetValue<string>());
        }
        catch (JsonException) { return null; }
    }
}
