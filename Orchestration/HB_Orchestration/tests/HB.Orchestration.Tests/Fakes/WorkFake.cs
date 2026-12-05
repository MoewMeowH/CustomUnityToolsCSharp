using HB.Orchestration.Agents.Work;

namespace HB.Orchestration.Tests.Fakes;

/// <summary>
/// Codex 없이 작업 실행 한 번을 흉내 낸다: 판별 → before → (act가 파일을 바꿈) → after → diff → meta.json.
/// 스냅샷 · 되돌리기 시험용 (잠금 · 승인은 따로 시험한다).
/// </summary>
public sealed class WorkFake : IDisposable
{
    public GitRepo Repo { get; }
    public string Data { get; } = Directory.CreateTempSubdirectory("hb-work-data-").FullName;
    public string RoomId { get; } = "room-" + Guid.NewGuid().ToString("N")[..6];

    public WorkFake(GitRepo repo) => Repo = repo;

    /// <param name="roomRoot">방 루트 (기본 저장소 루트).</param>
    public async Task<(WorkMeta Meta, string RunDir, IReadOnlyList<string> Names)> RunAsync(Action act, string? roomRoot = null, string? workdir = null)
    {
        var root = WorkPaths.RealPath(roomRoot ?? Repo.Root);
        var (dir, dirError) = WorkPaths.ResolveWorkdir(root, workdir);
        Assert.Null(dirError);
        var detected = await WorkSnapshot.DetectAsync(root, dir!, CancellationToken.None);
        Assert.Null(detected.Error);
        var runId = Guid.NewGuid().ToString("N")[..10];
        var target = detected.GitTop ?? root;
        var runDir = WorkRecords.RunDir(Data, target, runId);
        Directory.CreateDirectory(runDir);
        var created = DateTimeOffset.UtcNow;
        await Task.Delay(20);
        if (!detected.IsGit)
        {
            act();
            var plain = new WorkMeta(runId, RoomId, root, dir!, target, false, null, null, null, null, false, false, false, null, [], null, null, 0, created, WorkMeta.Completed);
            WorkRecords.WriteMeta(runDir, plain);
            return (plain, runDir, []);
        }
        var snapshot = new WorkSnapshot(detected.GitTop!, detected.Scope!, runDir, runId);
        await snapshot.CaptureBeforeAsync(CancellationToken.None);
        act();
        await snapshot.CaptureAfterAsync(CancellationToken.None);
        var names = await snapshot.WriteDiffAsync(Path.Combine(runDir, "work.diff"), CancellationToken.None);
        snapshot.DeleteIndex();
        var meta = new WorkMeta(runId, RoomId, root, dir!, target, true, detected.GitTop, detected.Scope, snapshot.BeforeCommit, snapshot.AfterCommit,
            false, false, snapshot.GitTampered, snapshot.TamperDetail, [], snapshot.AfterRawSha256, snapshot.AddedCreatedUtc, snapshot.UntrackedBytesAdded,
            created, WorkMeta.Completed) { GitConfigSha256 = snapshot.ConfigFingerprint };
        WorkRecords.WriteMeta(runDir, meta);
        return (meta, runDir, names);
    }

    public Task<string> RevertAsync(WorkMeta meta, string? roomId = null) =>
        new WorkReverter(Data).RevertCoreAsync(roomId ?? RoomId, meta.RoomRoot, meta.RunId, CancellationToken.None);

    public void Dispose() => GitRepo.DeleteTree(Data);
}
