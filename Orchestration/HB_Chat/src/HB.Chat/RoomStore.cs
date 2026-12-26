using System.Text.Json;
using System.Text.Json.Serialization;

namespace HB.Chat;

/// <summary>
/// 방 하나 = 앱이 만든 Claude 세션 하나. 말 본문은 여기 두지 않는다 — 세션 기록이 저장소다.
/// KnownSize: 앱이 마지막 실행 뒤 본 세션 기록 크기. 다음 말 때 다르면 이 앱 밖에서 이어 썼다는 뜻이라 경고한다.
/// TotalCostUsd: 마지막 result의 total_cost_usd (resume한 세션은 앞 실행까지 합친 클라이언트 추정).
/// </summary>
public sealed record Room
{
    public required string Id { get; init; }
    public required string SessionId { get; init; }
    public required string Workspace { get; init; }
    public required PermissionLevel Level { get; init; }
    public required string Model { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public string? Title { get; init; }
    public DateTimeOffset? LastRunAt { get; init; }
    public string? LastError { get; init; }
    public double? TotalCostUsd { get; init; }
    public long? KnownSize { get; init; }

    /// <summary>
    /// 실행을 시작하면 적고, 결과를 남길 때 지운다. 다음 실행 때 남아 있으면 앞 실행이 앱 종료(충돌 · 강제 종료)로 끊긴 것 —
    /// 그 실행이 쓴 세션 기록 때문에 크기가 달라도 "앱 밖에서 바뀜"이 아니다 (Job Object 실제 확인에서 발견).
    /// </summary>
    public DateTimeOffset? RunStartedAt { get; init; }


    /// <summary>
    /// 사용자가 본 마지막 말의 세션 기록 줄 번호 (<see cref="HB.Orchestration.Shared.ChatEntry.Line"/>). 안 읽은 수 = 이 줄 뒤의 지휘자 말 수.
    /// 새 방은 0(아무것도 안 읽음). null은 이 필드 전에 만든 방뿐이고, 켤 때 마지막 줄까지 읽음으로 옮긴다 (<see cref="RoomList.MarkLegacyRead"/>,
    /// /self-review 5225b1ffaf C4 — 안 그러면 업그레이드 직후 기존 방이 전부 안 읽음으로 뜬다).
    /// </summary>
    public int? ReadUpTo { get; init; }

    /// <summary>휴지통에 넣은 시각. 있으면 목록에서 빠지고 말을 보내지 않는다.</summary>
    public DateTimeOffset? DeletedAt { get; init; }

    /// <summary>
    /// 갈래 방(방 복제): 이어받을 원래 세션 ID. 첫 실행을 <c>--resume 원래 --fork-session --session-id 이 방</c>으로 하고,
    /// 성공하면 비운다 (2-2 0번 실측: fork-session에 session-id를 주면 그 ID로 갈라진다).
    /// </summary>
    public string? ForkOf { get; init; }

    /// <summary>갈래를 만들 때 원래 세션 기록의 크기. 첫 말 전에 원래 방이 더 진행됐는지 방 칸에 알리는 기준.</summary>
    public long? ForkSourceSize { get; init; }

    /// <summary>마지막 실행이 끝날 때의 컨텍스트 크기 · 창 (토큰, 컨텍스트 표시). 첫 턴 전에는 없다.</summary>
    public long? ContextTokens { get; init; }
    public int? ContextWindow { get; init; }

    /// <summary>마지막 턴의 지휘자 상태 한 줄 (CLI post_turn_summary, 3차 b). 방 머리 · 목록 · 미니 창에 보인다.</summary>
    public RoomStatus? Status { get; init; }

    /// <summary>이 방만 쓸 스티커 팩 (4차 D2, 폴더 이름). null이면 전체 설정을 따른다 (StickerPacks.Effective).</summary>
    public string? StickerPack { get; init; }

    /// <summary>추론 강도 (claude --effort, <see cref="RoomEffort.Levels"/> 중 하나). null이면 인자를 넣지 않는다 — CLI 기본.</summary>
    public string? Effort { get; init; }

    /// <summary>"계획 먼저" (Claude 앱 기능 C): 다음 실행을 계획 모드로. 계획을 승인하면 앱이 끈다. 명령 단계에서만 쓰인다.</summary>
    public bool PlanNext { get; init; }

    /// <summary>
    /// "외부 요청 전에 묻기" (결정 "방 설정 스위치"): 켜면 다음 실행부터 run_mode를 미리 허용하지 않고 모델 선택 카드로 묻는다.
    /// </summary>
    public bool AskRunMode { get; init; }

    /// <summary>"Chrome 쓰기" (결정 "앱 단계만"): 켜면 다음 실행부터 claude --chrome — 사용자의 실제 Chrome(확장)을 지휘자가 쓴다. 앱 단계에서만 붙는다.</summary>
    public bool Chrome { get; init; }

    /// <summary>"다른 세션과 대화" (결정 "앱 단계만"): 켜면 다음 실행부터 ListAgents · SendMessage — 이 PC의 다른 Claude 세션에 말을 보낸다 (보낼 때마다 카드).</summary>
    public bool Peers { get; init; }

    /// <summary>
    /// 이 방에 더 붙일 작업 폴더 .mcp.json의 MCP 서버 이름 (Notion E). 읽기 이상 단계에서만 붙는다.
    /// 기본 서버(hb-orchestration)는 여기 넣지 않는다 — 늘 붙고, 끄려면 <see cref="McpOff"/>.
    /// </summary>
    public IReadOnlyList<string> McpExtra { get; init; } = [];

    /// <summary>이 방에서 끈 기본 연결: 기본 MCP 서버 이름(hb-orchestration) · 앱 MCP(<see cref="TerminalMcp.Server"/>). 다음 실행부터 안 붙는다.</summary>
    public IReadOnlyList<string> McpOff { get; init; } = [];

    /// <summary>연결한 Unity 프로젝트 이름 (설정에 등록한 것). 명령 방에서만 그 실행에 `unity mcp`가 붙는다 (결정 "명령 방만").</summary>
    public string? UnityProject { get; init; }

    /// <summary>
    /// 마지막 실행 init의 MCP 서버 상태 · MCP 도구 이름 · 그 시각 — 연결 탭이 앱을 다시 켠 뒤에도 보이게 (사용자 확인 2026-10-29 "첫 실행 때도 안 보임").
    /// 실행 시작(init)마다 바꾼다.
    /// </summary>
    public IReadOnlyList<McpServerState> McpStatus { get; init; } = [];
    public IReadOnlyList<string> McpTools { get; init; } = [];
    public DateTimeOffset? McpStatusAt { get; init; }

    /// <summary>
    /// 지휘자가 마지막으로 받은 방 규칙의 지문 (<see cref="RoomRules.Hash"/>). 이어 쓰는 세션은 CLI가 처음 시스템 프롬프트를 계속 쓰므로,
    /// 지금 규칙과 다르면 다음 말 앞에 새 규칙을 붙인다. null이면 이 칸 전에 만든 방 — 한 번 받는다.
    /// </summary>
    public string? RulesHash { get; init; }

    /// <summary>
    /// 갈래 방이 이어받은 방들의 ID (조상 먼저 · 원래 방 마지막). 그 방들의 첨부 폴더도 읽게 한다 — 이어받은 대화의 [첨부] 줄은 원래 방 폴더를 가리킨다
    /// (2-2 리뷰 C6). <see cref="ForkOf"/>는 첫 실행 뒤 지워지므로 따로 둔다.
    /// </summary>
    public IReadOnlyList<string> AttachFrom { get; init; } = [];

    /// <summary>
    /// 실행 엔진: null = Claude Code, <see cref="RoomEngines.Codex"/> = Codex CLI (<see cref="IsCodexConductor"/>). Codex면 Model은 Codex 모델(빈 값 = Codex 기본).
    /// </summary>
    public string? Engine { get; init; }

    /// <summary>Codex 지휘자 방 (codex app-server로 돈다).</summary>
    [JsonIgnore]
    public bool IsCodexConductor => Engine == RoomEngines.Codex;

    /// <summary>Codex 스레드 ID — 둘째 턴부터 resume으로 이어 간다.</summary>
    public string? CodexThread { get; init; }

    /// <summary>Codex 방이 쓴 토큰 누적 (턴마다 더함 — 입력은 캐시 포함, OpenAI 뜻).</summary>
    public long CodexInputTokens { get; init; }
    public long CodexOutputTokens { get; init; }

    /// <summary>놀이방 창에서 고른 캐릭터: <see cref="HousePetCatalog.MainKey"/> → 펫 이름. 없는 키는 기본값 (HousePetCatalog.For).</summary>
    public IReadOnlyDictionary<string, string>? HousePets { get; init; }

    /// <summary>
    /// 워크트리 방이면 그 워크트리 (<see cref="WorktreeService"/>). <see cref="Workspace"/>는 원래 작업 폴더 이름 그대로 — 실행 폴더는 <see cref="RoomPaths.WorkDir"/>.
    /// 갈래 · /clear는 같은 값을 이어받아 한 워크트리를 함께 쓰고, 이 값을 가진 방(휴지통 포함)이 모두 지워지면 정리한다.
    /// </summary>
    public WorktreeRef? Worktree { get; init; }

    /// <summary>
    /// 총괄 방에 딸린 하위 방 (총괄 방이 열었거나 사용자가 넣음). 새 방을 열거나 다른 방에 말을 보내지 못한다. 총괄 방이 지워지거나 갈래로 관계가 끊겨도 남고, 총괄 방에서 빼면 없어진다.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] // 관계 없는 방의 파일 모양은 그대로
    public bool IsSub { get; init; }

    /// <summary>이 하위 방이 보고할 총괄 방 ID. 갈래 방 · /clear 뒤의 옛 방은 null.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Lead { get; init; }

    /// <summary>이 하위 방의 마지막 보고.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoomReport? Report { get; init; }

    /// <summary>총괄 방: 하위 방 보고가 와도 저절로 깨우지 않는다 (현황판의 '지금 전하기'로만).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WakeOff { get; init; }

    /// <summary>총괄 방: 사용자가 중지했다 — 끝까지 간 턴이 생길 때까지 하위 방 보고로 깨우지 않는다 (앱을 다시 켜도).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReportsStopped { get; init; }

    /// <summary>되살릴 수 있는 되돌리기 (마지막 것이 맨 뒤). 새 말을 보내면 null.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<UndoneAnswer>? Undone { get; init; }

    /// <summary>되돌린 답이 돌던 시각들 — 세션 기록이 아니라 시각으로 끼우는 줄(<see cref="RoomNotes"/>)을 숨긴다. 새 말을 보낸 뒤에도 남는다.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<HiddenSpan>? Hidden { get; init; }

    /// <summary>답을 되돌리기 전에 쓰던 세션 ID들 — 그 기록의 첨부 · 쓴 한도도 이 방 것이다.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? PastSessions { get; init; }

    /// <summary>지금 세션과 앞 세션들.</summary>
    [JsonIgnore]
    public IEnumerable<string> Sessions => [SessionId, .. PastSessions ?? []];

    [JsonIgnore]
    public RoomRole Role => !IsSub ? RoomRole.Normal : Lead is null ? RoomRole.DetachedSub : RoomRole.Sub;
}

/// <summary>숨길 시각 범위 (양 끝 포함).</summary>
public sealed record HiddenSpan(DateTimeOffset From, DateTimeOffset To)
{
    public bool Has(DateTimeOffset at) => at >= From && at <= To;
}

/// <summary>
/// 되돌린 답 하나 — 되살릴 때 방을 이 값으로 돌린다. Id는 떠 둔 파일의 자리(<see cref="RoomUndo"/>)이기도 하다. Kept는 새 세션이 이어받은 줄 수,
/// Restored · Skipped는 돌린 · 건너뛴 파일 수 (파일을 되돌리지 않았으면 null).
/// </summary>
public sealed record UndoneAnswer(string Id, string SessionId, long? KnownSize, int Kept, HiddenSpan Span)
{
    public int? Restored { get; init; }
    public int? Skipped { get; init; }
    public int? ReadUpTo { get; init; }
    public RoomStatus? Status { get; init; }
    public string? LastError { get; init; }
    public long? ContextTokens { get; init; }
    public string? RulesHash { get; init; }
    public DateTimeOffset? RunStartedAt { get; init; }
}

/// <summary>총괄 · 하위 관계에서 이 방의 자리 — 앱 도구와 규칙 글이 이것으로 갈린다.</summary>
public enum RoomRole
{
    /// <summary>보통 방. 하위 방을 열 수 있다.</summary>
    Normal,
    /// <summary>총괄 방에 보고하는 하위 방.</summary>
    Sub,
    /// <summary>보고할 총괄 방이 없는 하위 방 (갈래 등) — 제한은 그대로.</summary>
    DetachedSub,
}

/// <summary>MCP 서버 하나의 실행 상태 (init mcp_servers 한 항목: connected · failed · needs-auth …).</summary>
public sealed record McpServerState(string Name, string Status);

/// <summary>추론 강도 (Claude 앱 기능 B): claude 2.1.312 --effort가 받는 값. 화면 select · 저장 · 인자 검사가 같이 쓴다.</summary>
public static class RoomEffort
{
    public static readonly IReadOnlyList<string> Levels = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>빈 값은 null(기본), 목록 값은 그대로, 그 밖은 오류.</summary>
    public static (string? Value, string? Error) Clean(string? effort) =>
        string.IsNullOrWhiteSpace(effort) ? (null, null)
        : Levels.Contains(effort.Trim(), StringComparer.Ordinal) ? (effort.Trim(), null)
        : (null, "알 수 없는 추론 강도예요.");

    /// <summary>화면 이름.</summary>
    public static string Name(string? effort) => effort switch
    {
        null => "기본",
        "low" => "low (빠름)",
        "max" => "max (가장 깊게)",
        _ => effort,
    };
}

/// <summary>지휘자 상태 한 줄: 종류(blocked · completed · review_ready …) · 상태 글 · 사용자가 할 일.</summary>
public sealed record RoomStatus(string? Category, string? Detail, string? NeedsAction);

/// <summary>
/// 방 색인 rooms.json. 쓸 때마다 임시 파일 → 바꾸기로 원자적으로 쓰고, 바로 앞 내용을 rooms.json.prev에 남긴다.
/// 켤 때 파일이 깨졌거나 없어졌으면 .prev로 돌아가고 깨진 파일은 rooms.json.broken-시각으로 남긴다. 잠김 · 더 새 판이거나 .prev도 못 쓰면
/// 덮어쓰지 않는다: LoadError를 두고 모든 쓰기를 거절한다 (사람이 고치거나 옮긴 뒤 다시 켠다).
/// 둘 다 없는데 방의 파일이 남아 있으면 새 설치가 아니라 목록을 잃은 것이다 — 빈 목록으로 시작하되 rooms.json.broken-시각-lost를 남겨 알린다.
/// </summary>
public sealed class RoomStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new PermissionLevelConverter(), new JsonStringEnumConverter() },
    };

    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly JsonFile<RoomFile> _file;
    private readonly Func<string, IReadOnlyList<string>>? _startOff;
    private List<Room> _rooms = [];
    /// <summary>디스크에 있는 rooms.json 내용 — 다음 저장 때 .prev가 된다. 아직 파일이 없으면 null.</summary>
    private string? _saved;

    public string? LoadError { get; }

    /// <summary>
    /// 되살릴 때 남긴 깨진 파일 (가장 최근 것). 이 파일이 있는 동안은 목록에서 빠진 방이 있을 수 있다 — 사람이 치우고 다시 켜면 null.
    /// </summary>
    public string? BrokenCopy { get; }

    private const string LostMark = "-lost";

    /// <summary>되살린 것이 아니라 목록도 직전 저장본도 없어져 빈 목록으로 시작했는지.</summary>
    public bool ListLost => BrokenCopy?.EndsWith(LostMark, StringComparison.Ordinal) == true;

    /// <summary>목록에 없다는 것만으로 방의 파일 · 워크트리를 지우면 안 되는 까닭 (못 읽었거나 되살린 목록). 지워도 되면 null.</summary>
    public string? Untrusted =>
        LoadError is not null ? "방 색인을 읽지 못했어요"
        : ListLost ? $"방 색인이 없어져 빈 목록으로 시작했어요 — 표시 파일({BrokenCopy})을 확인해 치우고 앱을 다시 켜면 이어서 정리해요"
        : BrokenCopy is not null ? $"방 색인을 직전 상태로 되살렸어요 — 깨진 파일({BrokenCopy})을 확인해 치우고 앱을 다시 켜면 이어서 정리해요"
        : null;

    /// <param name="startOff">작업 폴더 이름 → 새 방이 끈 채 시작할 기본 연결 (그 폴더 .mcp.json에 항목이 없으면 첫 말이 막힌다). 이미 있는 방에는 쓰지 않는다.</param>
    public RoomStore(string path, Func<string, IReadOnlyList<string>>? startOff = null)
    {
        _path = path;
        _startOff = startOff;
        _file = new(path, Json, version: 1);
        var read = _file.Read(patient: true);
        LoadError = read.Error;
        if (read.State is JsonState.Broken or JsonState.Missing)
        {
            if (Restore(out var why) is { } previous) (read, LoadError) = (previous, null);
            else if (why is not null) LoadError = $"{read.Error ?? "rooms.json이 없어요"} · {why}";
            else if (read.State == JsonState.Missing) LoadError = MarkLost();
        }
        _rooms = [.. (read.Value?.Rooms ?? []).Where(r => r is not null).Select(Clean)];
        if (read.Value is not null) _saved = Serialize();
        BrokenCopy = LatestBrokenCopy();
    }

    private string PreviousPath => _path + ".prev";

    /// <summary>
    /// 깨졌거나 없어진 rooms.json 대신 .prev를 쓴다 (없어졌으면 깨진 파일 자리에는 .prev 사본을 남긴다 — 되살렸다는 표시). 깨진 내용을 먼저 복사해 두고 나서 바꾼다 — 중간에 꺼져도 다음 켤 때 처음부터 다시 할 수 있게.
    /// .prev가 없으면 null, 있는데 못 읽거나 디스크에 쓰지 못하면 null과 까닭 (저장을 거절하는 쪽으로 — 저장하면 .prev까지 덮는다).
    /// </summary>
    private JsonRead<RoomFile>? Restore(out string? why)
    {
        why = null;
        var previous = new JsonFile<RoomFile>(PreviousPath, Json, version: 1).Read(patient: true);
        if (previous.Value is null)
        {
            if (previous.Error is not null) why = $"직전 저장본({PreviousPath})도 읽지 못했어요: {previous.Error}";
            return null;
        }
        var copy = NewBrokenPath();
        try
        {
            File.Copy(File.Exists(_path) ? _path : PreviousPath, copy);
            _file.Write(previous.Value);
            return previous;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            why = $"직전 저장본({PreviousPath})으로 되돌리지 못했어요: {ex.Message}";
            DeleteCopy(copy);
            return null;
        }
    }

    private string NewBrokenPath() => $"{_path}.broken-{DateTime.Now:yyyyMMdd-HHmmss-fff}";

    /// <summary>되살리지 못했으면 사본도 남기지 않는다 — 켤 때마다 늘지 않게.</summary>
    private static void DeleteCopy(string copy)
    {
        try
        {
            if (!File.Exists(copy)) return;
            File.SetAttributes(copy, FileAttributes.Normal); // 읽기 전용도 같이 복사된다
            File.Delete(copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>목록이 없는데 방의 파일이 남아 있으면 표시 파일을 남긴다 (이미 있으면 그대로). 남기지 못하면 까닭 — 표시 없이 시작하면 옛 방 파일을 주인 없다고 지운다.</summary>
    private string? MarkLost()
    {
        if (!RoomFiles.Any(Path.GetDirectoryName(Path.GetFullPath(_path))!) || LatestBrokenCopy()?.EndsWith(LostMark, StringComparison.Ordinal) == true) return null;
        try
        {
            AtomicFile.WriteAllText(NewBrokenPath() + LostMark,
                "방 목록(rooms.json)과 직전 저장본이 없어져 빈 목록으로 시작했다는 표시예요. 이 파일을 지우고 앱을 다시 켜면 목록에 없는 방의 파일이 자동으로 지워져요.");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"rooms.json이 없는데 방의 파일이 남아 있어요 (표시 파일을 쓰지 못함: {ex.Message})"; }
    }

    private string? LatestBrokenCopy()
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(_path))!;
        return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, Path.GetFileName(_path) + ".broken-*").Max(StringComparer.Ordinal) : null;
    }

    /// <summary>
    /// 파일의 목록 칸이 null이면(손으로 고침 · 다른 판이 씀) 빈 목록으로 — JSON의 null이 기본값 []를 덮으면 그 칸을 쓰는 곳마다 NullReference가 났다
    /// </summary>
    private static Room Clean(Room r) => r with
    {
        McpExtra = r.McpExtra ?? [], McpOff = r.McpOff ?? [], McpStatus = r.McpStatus ?? [],
        McpTools = r.McpTools ?? [], AttachFrom = r.AttachFrom ?? [],
    };

    public IReadOnlyList<Room> All()
    {
        lock (_lock) return [.. _rooms];
    }

    public Room? Get(string id)
    {
        lock (_lock) return _rooms.FirstOrDefault(r => r.Id == id);
    }

    /// <summary>
    /// 새 방. forkOf가 있으면 그 세션의 대화를 이어받는 갈래 방 — 읽음 위치는 null(이어받은 말은 읽은 것으로, 켤 때 마지막 줄로 옮겨짐).
    /// </summary>
    /// <param name="shape">저장 전에 칸을 더 채운다 (엔진 · 워크트리 · 갈래가 이어받는 값).</param>
    /// <param name="id">미리 정한 방 ID (<see cref="NewId"/> — 워크트리 폴더 · 브랜치 이름을 방보다 먼저 만든다). 비우면 새로.</param>
    public Room Create(string workspace, PermissionLevel level, string model, string? title, string? forkOf = null, long? forkSourceSize = null,
        string? effort = null, Func<Room, Room>? shape = null, string? id = null)
    {
        if (id is not null && !IsRoomId(id)) throw new ArgumentException("방 ID 모양이 아닙니다.", nameof(id));
        var room = new Room
        {
            Id = id ?? NewId(),
            SessionId = Guid.NewGuid().ToString("D"),
            Workspace = workspace,
            Level = level,
            Model = model,
            Effort = effort,
            CreatedAt = DateTimeOffset.Now,
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            ReadUpTo = forkOf is null ? 0 : null,
            ForkOf = forkOf,
            ForkSourceSize = forkOf is null ? null : forkSourceSize,
        };
        if (shape is not null) room = shape(room) with { Id = room.Id, SessionId = room.SessionId };
        if (_startOff?.Invoke(room.Workspace) is { Count: > 0 } off) room = room with { McpOff = [.. room.McpOff.Union(off)] };
        lock (_lock)
        {
            ThrowIfBroken();
            if (_rooms.Any(r => r.Id == room.Id)) throw new InvalidOperationException($"이미 있는 방 ID입니다: {room.Id}");
            _rooms.Add(room);
            try
            {
                Save();
            }
            catch
            {
                _rooms.RemoveAt(_rooms.Count - 1); // 저장하지 못한 방은 목록에도 남기지 않는다.
                throw;
            }
        }
        return room;
    }

    /// <summary>방을 고쳐 쓴다. 없는 방이면 null.</summary>
    public Room? Update(string id, Func<Room, Room> change)
    {
        lock (_lock)
        {
            ThrowIfBroken();
            var i = _rooms.FindIndex(r => r.Id == id);
            if (i < 0) return null;
            var before = _rooms[i];
            _rooms[i] = change(before) with { Id = id };
            try
            {
                Save();
            }
            catch
            {
                _rooms[i] = before; // 메모리와 디스크가 어긋나지 않게.
                throw;
            }
            return _rooms[i];
        }
    }

    /// <summary>여러 방을 한 번에 바꾼다 — 저장은 한 번이고, 실패하면 모두 되돌린다. 바꾸지 않을 방은 받은 그대로 돌려준다.</summary>
    public void UpdateAll(Func<Room, Room> change)
    {
        lock (_lock)
        {
            ThrowIfBroken();
            var before = _rooms.ToList();
            for (var i = 0; i < _rooms.Count; i++) _rooms[i] = change(before[i]) with { Id = before[i].Id };
            try
            {
                Save();
            }
            catch
            {
                for (var i = 0; i < before.Count; i++) _rooms[i] = before[i];
                throw;
            }
        }
    }

    /// <summary>
    /// 조건에 맞는 방을 색인에서 뺀다 (휴지통 30일 지남 · 휴지통 즉시 비우기 — Trash). 뺀 방 ID 목록. 조건은 잠금 안에서 본다 — 같은 순간의 되살리기와 겹쳐도
    /// 되살린 방은 지우지 않는다. 저장에 실패하면 메모리도 되돌린다.
    /// </summary>
    public IReadOnlyList<string> RemoveWhere(Func<Room, bool> remove)
    {
        lock (_lock)
        {
            ThrowIfBroken();
            var before = _rooms;
            var removed = _rooms.Where(remove).Select(r => r.Id).ToList();
            if (removed.Count == 0) return [];
            _rooms = [.. _rooms.Where(r => !removed.Contains(r.Id))];
            try
            {
                Save();
            }
            catch
            {
                _rooms = before;
                throw;
            }
            return removed;
        }
    }

    private void ThrowIfBroken()
    {
        if (LoadError is not null) throw new InvalidOperationException($"방 색인을 읽지 못해 쓰지 않아요 ({_path}): {LoadError}");
    }

    private void Save()
    {
        var text = Serialize();
        if (_saved is not null)
        {
            try { AtomicFile.WriteAllText(PreviousPath, _saved); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // 직전 내용은 덤 — 본 저장은 한다
        }
        AtomicFile.WriteAllText(_path, text);
        _saved = text;
    }

    private string Serialize() => _file.Serialize(new RoomFile { Rooms = _rooms });

    private sealed class RoomFile
    {
        public int Version { get; set; } = 1;
        public List<Room> Rooms { get; set; } = [];
    }

    /// <summary>새 방 ID (12자 소문자 16진).</summary>
    public static string NewId() => Guid.NewGuid().ToString("N")[..12];

    /// <summary>방 ID 모양 (12자 소문자 16진). 주소로 받은 값을 거를 때.</summary>
    public static bool IsRoomId(string? id) => id is { Length: 12 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
