namespace HB.Chat;

/// <summary>
/// 워크트리 방의 워크트리 하나 (<see cref="Room.Worktree"/>). 갈래 · /clear 방이 같은 값을 이어받는다.
/// Id: 처음 만든 방 ID (폴더 · 브랜치 이름에 쓴다). Root: 워크트리 루트 전체 경로. SubPath: 원래 작업 폴더가 저장소 하위 폴더면 저장소 루트 기준 '/' 경로 (루트면 null).
/// Branch · BaseCommit: 만들 때 만든 브랜치 · 그때 원래 작업 폴더의 HEAD (40자). RepoRoot · RepoCommonDir: 원래 저장소 루트 · 공통 git 폴더 (정리 때 대조).
/// </summary>
public sealed record WorktreeRef(string Id, string Root, string? SubPath, string Branch, string BaseCommit, string RepoRoot, string RepoCommonDir);

/// <summary>
/// 방이 쓰는 폴더. 일반 방은 원래 작업 폴더 하나, 워크트리 방은 용도마다 다르다:
/// 설정(<see cref="ConfigDir"/> — 허용 목록 · .mcp.json · Codex 허용 · 복사 원본)은 원래 작업 폴더,
/// 실행(<see cref="WorkDir"/> — 지휘자 · 셸 · 터미널 · 변경 탭 · 문서)은 워크트리 안 같은 하위 폴더,
/// 자동 메모리(<see cref="MemoryBase"/>)는 원래 저장소 루트 (CLI가 같은 저장소 워크트리끼리 메모리를 함께 둔다 — claude 2.1.346 실측).
/// </summary>
public static class RoomPaths
{
    /// <summary>원래 작업 폴더 경로 (허용 목록에 없으면 null).</summary>
    public static string? ConfigDir(ChatOptions o, Room room) => o.WorkspacePath(room.Workspace);

    /// <summary>
    /// 실행 폴더. 원래 작업 폴더가 허용 목록에서 빠지면 워크트리 방도 null — 등록을 지운 저장소에서 계속 돌지 않게.
    /// 하위 폴더가 워크트리 밖으로 나가는 값(손으로 고친 rooms.json)이면 null.
    /// </summary>
    public static string? WorkDir(ChatOptions o, Room room)
    {
        if (ConfigDir(o, room) is not { } config) return null;
        if (room.Worktree is not { } wt) return config;
        if (string.IsNullOrWhiteSpace(wt.Root) || !Path.IsPathFullyQualified(wt.Root)) return null;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(wt.Root));
        if (string.IsNullOrEmpty(wt.SubPath)) return root;
        if (Path.IsPathRooted(wt.SubPath)) return null;
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, wt.SubPath)));
        return WorkspaceStore.SameOrInside(dir, root) ? dir : null;
    }

    /// <summary>
    /// 이 방을 지금 실행할 수 없는 까닭 (null이면 됨, <paramref name="workDir"/>에 실행 폴더). 지휘자 실행 · 셸 · 터미널이 같이 쓴다.
    /// 일반 방은 그 전 검사 그대로 (앱에서 더한 작업 폴더만 다시 검사). 워크트리 방은 등록 방식과 상관없이 워크트리 폴더를 검사하고
    /// (설정 파일 작업 폴더라고 건너뛰지 않음), Unity 연결과 같이 쓰지 않는다. 기록이 깨졌으면 원래 폴더로 대신 돌지 않고 거절한다.
    /// </summary>
    public static string? WhyNotRunnable(ChatOptions o, Room room, out string workDir)
    {
        workDir = "";
        if (ConfigDir(o, room) is not { } config || !Directory.Exists(config))
            return $"작업 폴더 '{room.Workspace}'가 허용 목록에 없거나 없는 폴더입니다.";
        if (room.Worktree is not { } wt)
        {
            if (!o.Workspaces.ContainsKey(room.Workspace) && o.AppWorkspaces?.WhyUnsafe(config) is { } unsafeWhy)
                return $"작업 폴더 '{room.Workspace}'를 지금은 쓸 수 없습니다: {unsafeWhy}";
            workDir = config;
            return null;
        }
        if (room.UnityProject is not null)
            return "워크트리 방과 Unity 연결을 함께 쓸 수 없습니다 — 연결 탭에서 Unity 연결을 해제하세요.";
        if (WorkDir(o, room) is not { } dir)
            return "워크트리 기록이 올바르지 않습니다 — 이 방은 실행하지 않습니다.";
        if (!Directory.Exists(wt.Root) || !File.Exists(Path.Combine(wt.Root, ".git")))
            return $"워크트리 폴더가 없거나 git 워크트리가 아닙니다: {wt.Root}";
        if (!Directory.Exists(dir))
            return $"워크트리 안 작업 폴더('{wt.SubPath}')가 지금 브랜치에 없습니다.";
        if (o.AppWorkspaces?.WhyUnsafe(dir) is { } why)
            return $"워크트리 폴더를 지금은 쓸 수 없습니다: {why}";
        workDir = dir;
        return null;
    }

    /// <summary>
    /// 자동 메모리 폴더를 정하는 폴더 (<c>&lt;세션 기록 폴더&gt;/&lt;이 폴더 인코딩&gt;/memory</c>). 일반 방은 실행 폴더 그대로(그 전과 같음),
    /// 워크트리 방은 원래 저장소 루트 — 공통 git 폴더가 <c>.git</c>이면 그 부모(원래 작업 폴더가 다른 워크트리였어도 본 저장소).
    /// </summary>
    public static string MemoryBase(Room room, string workDir) =>
        room.Worktree is not { } wt ? workDir
        : string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(wt.RepoCommonDir)), ".git", StringComparison.OrdinalIgnoreCase)
          && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(wt.RepoCommonDir)) is { Length: > 0 } main ? main
        : wt.RepoRoot;
}
