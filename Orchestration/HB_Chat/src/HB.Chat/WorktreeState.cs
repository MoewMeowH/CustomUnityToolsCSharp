using System.Text.Json;

namespace HB.Chat;

/// <summary>만들기 시작을 git보다 먼저 적은 기록 — 앱이 중간에 죽으면 켤 때 이번 시도가 만든 것만 되돌린다 (방이 저장됐으면 지우기만).</summary>
public sealed record PendingCreate(string Id, string Root, string Branch, string BaseCommit, string RepoRoot, string RepoCommonDir, DateTimeOffset At);

/// <summary>마지막 방이 지워져 정리를 기다리는 워크트리 — 백그라운드가 처리하고 지운다.</summary>
public sealed record PendingDelete(WorktreeRef Worktree, DateTimeOffset At);

/// <summary>정리하지 않고 남긴 워크트리 알림 (첫 화면에 보이고, 사용자가 확인하면 지운다).</summary>
public sealed record WorktreeNotice(string Id, string WorktreeId, string Path, string Text, DateTimeOffset At);

/// <summary>
/// 워크트리 방 상태 (데이터 폴더 worktrees/state.json — 만들기 · 정리 대기 · 남김 알림). 쓸 때마다 원자적으로 쓴다.
/// 읽지 못하면 덮어쓰지 않고 모든 쓰기를 거절한다 (<see cref="RoomStore"/>와 같은 방식).
/// </summary>
public sealed class WorktreeStateStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly Lock _lock = new();
    private readonly string _path;
    private StateFile _state = new();

    public string? LoadError { get; }

    public WorktreeStateStore(string dataFolder)
    {
        _path = Path.Combine(dataFolder, "worktrees", "state.json");
        try
        {
            if (File.Exists(_path)) _state = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(_path), Json) ?? new();
            _state.Creates ??= [];
            _state.Deletes ??= [];
            _state.Notices ??= [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            LoadError = $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    public IReadOnlyList<PendingCreate> Creates() { lock (_lock) return [.. _state.Creates]; }
    public IReadOnlyList<PendingDelete> Deletes() { lock (_lock) return [.. _state.Deletes]; }
    public IReadOnlyList<WorktreeNotice> Notices() { lock (_lock) return [.. _state.Notices]; }

    public bool IsPendingDelete(string worktreeId) { lock (_lock) return _state.Deletes.Any(d => d.Worktree.Id == worktreeId); }

    public void AddCreate(PendingCreate create) => Change(s => s.Creates.Add(create));
    public void RemoveCreate(string id) => Change(s => s.Creates.RemoveAll(c => c.Id == id));

    /// <summary>정리 대기에 더한다 (같은 워크트리는 한 번만).</summary>
    public void AddDeletes(IEnumerable<PendingDelete> deletes) => Change(s =>
    {
        foreach (var d in deletes)
            if (!s.Deletes.Any(x => x.Worktree.Id == d.Worktree.Id)) s.Deletes.Add(d);
    });

    public void RemoveDelete(string worktreeId) => Change(s => s.Deletes.RemoveAll(d => d.Worktree.Id == worktreeId));

    public void AddNotice(string worktreeId, string path, string text) =>
        Change(s => s.Notices.Add(new WorktreeNotice(Guid.NewGuid().ToString("N")[..12], worktreeId, path, text, DateTimeOffset.Now)));

    /// <summary>알림을 지운다. 없는 ID면 false.</summary>
    public bool DismissNotice(string id)
    {
        var found = false;
        Change(s => found = s.Notices.RemoveAll(n => n.Id == id) > 0);
        return found;
    }

    private void Change(Action<StateFile> change)
    {
        lock (_lock)
        {
            if (LoadError is not null) throw new InvalidOperationException($"워크트리 상태 파일을 읽지 못해 쓰지 않습니다 ({_path}): {LoadError}");
            var before = JsonSerializer.Serialize(_state, Json);
            change(_state);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(_state, Json));
            }
            catch
            {
                _state = JsonSerializer.Deserialize<StateFile>(before, Json)!; // 메모리와 디스크가 어긋나지 않게
                throw;
            }
        }
    }

    private sealed class StateFile
    {
        public int Version { get; set; } = 1;
        public List<PendingCreate> Creates { get; set; } = [];
        public List<PendingDelete> Deletes { get; set; } = [];
        public List<WorktreeNotice> Notices { get; set; } = [];
    }
}
