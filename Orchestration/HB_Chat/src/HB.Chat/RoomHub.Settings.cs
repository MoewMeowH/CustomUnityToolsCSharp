using System.Security.Cryptography;
using System.Text;

namespace HB.Chat;

/// <summary>실행 설정 한 자리: 방 · 앱 설정에서 정해지는 실행 값을 한 번 계산해 규칙 재료 · CLI 인자 · 이어 쓰기 열쇠가 같은 값을 쓴다.</summary>
public sealed partial class RoomHub
{
    /// <summary>
    /// 띄울 때 정해져 도는 프로세스에는 바꿔 줄 수 없는 값들. 하나라도 바뀌면 <see cref="Key"/>가 달라져 다음 말에 새로 띄운다
    /// (인자에 쓰이는 단계에서만 값을 넣는다 — 상관없는 설정으로 백그라운드 작업이 끝나지 않게).
    /// <para>일부러 뺀 값:</para>
    /// <list type="bullet">
    /// <item>모델 · 강도 — 쉬는 프로세스에 바로 바꿔 준다.</item>
    /// <item>규칙 글 — 바뀌면 말 앞 안내로 전한다.</item>
    /// <item>방 제목(세션 이름) · 자동 압축 시점 — 바꿨다고 도는 작업을 끝낼 만한 값이 아니다. 다음에 새로 띄울 때 쓴다.</item>
    /// <item>claude 실행 파일 — 도는 세션이 하던 판으로 이어 가면 된다. 다음에 새로 띄울 때 쓴다.</item>
    /// <item>작업 폴더 .mcp.json 내용 — 읽기가 잠깐 실패해도 작업이 끝나지 않게 재료(<see cref="McpExtra"/> · <see cref="AlwaysOn"/>)만 본다.</item>
    /// <item>"계획 먼저" · + 요청 창 말 — 말마다 바뀐다. <see cref="RoomRun.Plan"/> · <see cref="RoomRun.AskRunMode"/>로 따로 본다.</item>
    /// </list>
    /// </summary>
    internal sealed record RunSettings
    {
        public required string SessionId { get; init; }
        public required PermissionLevel Level { get; init; }

        /// <summary>총괄 · 하위 관계의 자리 — 앱 도구(room_report · room_send …)를 붙이고 숨기는 인자가 이것으로 갈린다.</summary>
        public required RoomRole Role { get; init; }
        public required string Workspace { get; init; }
        public required string? UnityProject { get; init; }

        /// <summary>연결한 Unity 프로젝트의 경로 — 이름이 같아도 설정에서 경로를 바꾸면 다른 에디터에 붙는다. 명령 이상 단계에서만.</summary>
        public required string? UnityPath { get; init; }

        /// <summary>고른 Unity CLI — Unity에 연결한 방만. 파일이 있는지는 보지 않는다 (잠깐 못 봐도 작업이 끝나지 않게).</summary>
        public required string? UnityCli { get; init; }
        public required IReadOnlyList<string> McpOff { get; init; }
        public required IReadOnlyList<string> McpExtra { get; init; }

        /// <summary>모든 방 기본 켬 앱 서버.</summary>
        public required IReadOnlyList<string> AlwaysOn { get; init; }

        /// <summary>이 방이 쓰는 앱 서버의 내용 지문 (이름=지문) — 설정에서 주소 · 명령을 바꾸면 새로 붙게. 값에 키가 있을 수 있어 지문만 둔다.</summary>
        public required IReadOnlyList<string> AppServers { get; init; }

        /// <summary>agy 켬 — 명령 이상 단계에서만. 카나리 통과 여부는 넣지 않는다 (여러 파일을 읽어 정하는 값이라 잠깐 실패해도 작업이 끝난다).</summary>
        public required bool Agy { get; init; }

        /// <summary>고른 agy 실행 파일 · 중계 폴더 — agy를 켠 동안만. 외부 요청 서버가 띄울 때 받은 값을 계속 쓴다.</summary>
        public required string? AgyPaths { get; init; }
        public required bool AskRunMode { get; init; }

        /// <summary>Chrome · 다른 세션과 대화 · 폴더 밖 쓰기 묻기 — 앱 단계에서만 켜진다.</summary>
        public required bool Chrome { get; init; }
        public required bool Peers { get; init; }
        public required bool AskWrites { get; init; }

        /// <summary>서브에이전트를 쓰는 단계에서만.</summary>
        public required string? SubagentEffort { get; init; }

        /// <summary>첨부 폴더가 있는가 — 띄우기 전에 만들어 두어 첫 첨부로는 바뀌지 않는다.</summary>
        public required bool HasAttachFolder { get; init; }
        public required IReadOnlyList<string> AttachFrom { get; init; }

        /// <summary>앱 단계 편집 금지 규칙의 작업 폴더 · 워크트리 부모 폴더.</summary>
        public required IReadOnlyList<string> ProtectedWorkspaces { get; init; }
        public required IReadOnlyList<string> ProtectedWorktreeFolders { get; init; }

        /// <summary>워크트리 실행 폴더 · 지시 사본 지문 (실행 전에 다시 복사했으면 새로 띄워 새 지시 · 훅을 읽게).</summary>
        public required string? WorktreeRoot { get; init; }
        public required string? WorktreeRevision { get; init; }

        /// <summary>이어 쓰기 열쇠. 같으면 쉬는 프로세스에 이어 쓴다.</summary>
        public string Key => string.Join("\n",
            SessionId, Level, Role, Workspace, UnityProject ?? "",
            string.Join(",", McpOff), string.Join(",", McpExtra), string.Join(",", AlwaysOn),
            UnityPath ?? "", UnityCli ?? "", string.Join(",", AppServers), Agy, AgyPaths ?? "",
            AskRunMode, Chrome, Peers, AskWrites, SubagentEffort ?? "",
            HasAttachFolder, string.Join(",", AttachFrom),
            string.Join(",", ProtectedWorkspaces),
            WorktreeRoot ?? "", WorktreeRevision ?? "", string.Join(",", ProtectedWorktreeFolders));
    }

    /// <summary>지금 방 · 앱 설정으로 실행 설정을 계산한다.</summary>
    internal RunSettings SettingsOf(Room room)
    {
        var o = options.Value;
        var app = room.Level == PermissionLevel.App;
        var commands = ClaudeArgs.RunsCommands(room.Level);
        var alwaysOn = o.AppMcp?.AlwaysOn() ?? [];
        var agy = commands && AgyKnownOn();
        return new()
        {
            SessionId = room.SessionId,
            Level = room.Level,
            Role = room.Role,
            Workspace = room.Workspace,
            UnityProject = room.UnityProject,
            UnityPath = commands ? o.UnityProjectPath(room.UnityProject) : null,
            UnityCli = commands && room.UnityProject is not null ? o.PathSet(PathStore.Unity) : null,
            McpOff = [.. room.McpOff.Order(StringComparer.Ordinal)],
            McpExtra = [.. room.McpExtra.Order(StringComparer.Ordinal)],
            AlwaysOn = alwaysOn,
            // 작업 폴더 .mcp.json에 같은 이름이 있으면 그쪽을 쓰지만, 그 파일은 여기서 읽지 않는다 (읽기가 잠깐 실패해도 작업이 끝나지 않게)
            AppServers = [.. room.McpExtra.Concat(alwaysOn.Except(room.McpOff)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(n => o.AppMcp?.Get(n) is { } entry ? n + "=" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry.ToJsonString()))) : null).OfType<string>()],
            Agy = agy,
            AgyPaths = agy ? $"{o.PathSet(PathStore.Agy)}|{o.AgyRelayFolder}" : null,
            AskRunMode = room.AskRunMode,
            Chrome = app && room.Chrome,
            Peers = app && room.Peers,
            AskWrites = app && o.AskAppWrites,
            SubagentEffort = ClaudeArgs.AllowsAgents(room.Level) ? o.SubagentEffort : null,
            HasAttachFolder = Directory.Exists(Attachments.Folder(o.DataFolder, room.Id)),
            AttachFrom = room.AttachFrom,
            ProtectedWorkspaces = app ? [.. o.AllWorkspaces.Select(w => w.Path)] : [],
            ProtectedWorktreeFolders = app ? ProtectedWorktreeFolders() : [],
            WorktreeRoot = room.Worktree?.Root,
            WorktreeRevision = Worktrees?.Revision(room),
        };
    }

    private volatile bool _agyOn;

    /// <summary>agy를 켰는가. agy.json을 읽지 못하면 앞에 읽은 값 — 읽기가 잠깐 실패해도 도는 작업이 끝나지 않게.</summary>
    private bool AgyKnownOn()
    {
        if (Agy is null) return false;
        var on = Agy.ReadEnabled(out var error);
        if (error is null) _agyOn = on;
        return _agyOn;
    }

    /// <summary>
    /// 앱 단계 편집 금지 규칙에 넣을 워크트리 폴더들 (<see cref="RunSpec.ProtectedWorktreeFolders"/>): 지금 설정 폴더(규칙에 쓸 수 있을 때 — 아니면 그 폴더에는
    /// 워크트리를 만들지 않는다) + 남은 워크트리 방(휴지통 포함)의 부모 폴더 (부모만 — 방을 만들고 지울 때마다 열쇠가 바뀌지 않게). 정렬 · 중복 제거.
    /// </summary>
    private IReadOnlyList<string> ProtectedWorktreeFolders()
    {
        var folders = WorktreeParents(store.All());
        if (options.Value.WorktreeFolder is var now && ClaudeArgs.IsRuleSafePath(now)) folders = folders.Append(now);
        return [.. folders.Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f))).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>워크트리 방들의 워크트리가 있는 폴더 — 설정을 바꾸기 전 자리에 남은 것도.</summary>
    internal static IEnumerable<string> WorktreeParents(IEnumerable<Room> rooms) =>
        rooms.Select(r => r.Worktree?.Root).OfType<string>().Where(Path.IsPathFullyQualified).Select(Path.GetDirectoryName).OfType<string>();
}
