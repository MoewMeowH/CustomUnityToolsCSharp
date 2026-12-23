using System.Diagnostics;
using System.Text.Json.Nodes;
using HB.Orchestration.Agents.Work;
using HB.Orchestration.Shared;
using HB.Orchestration.Tests.Fakes;

namespace HB.Orchestration.Tests;

/// <summary>작업 잠금(7) · 잠금 · 승인 경계(18 일부) · 승인 파일(6). 이름 있는 뮤텍스를 쓰므로 병렬로 돌리지 않는다.</summary>
[Collection(WorkSerial.Name)]
public sealed class WorkLockTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("hb-work-data-").FullName;

    public void Dispose() => GitRepo.DeleteTree(_data);

    private string LockFile(string target) => Path.Combine(_data, "locks", WorkPaths.TargetKey(target) + ".lock");

    /// <summary>다른 프로세스가 잠금 파일을 잡고 있게 한다 (본 실행과 같은 공유 방식).</summary>
    private static Process HoldInOtherProcess(string path)
    {
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "-NoProfile", "-Command", $"$f=[IO.File]::Open('{path}','Open','ReadWrite','Read'); 'held'; Start-Sleep 60" })
            start.ArgumentList.Add(a);
        var p = Process.Start(start)!;
        Assert.Equal("held", p.StandardOutput.ReadLine());
        return p;
    }

    [Fact]
    public void Second_acquire_on_same_or_nested_target_is_refused_in_same_process()
    {
        var (first, error) = WorkLock.TryAcquire(@"C:\w\repo", "aaaaaaaaaa", "room1", _data);
        Assert.Null(error);
        using (first)
        {
            Assert.Contains("aaaaaaaaaa", WorkLock.TryAcquire(@"C:\w\repo", "bbbbbbbbbb", "room1", _data).Error);
            Assert.Contains("aaaaaaaaaa", WorkLock.TryAcquire(@"C:\W\Repo\sub", "bbbbbbbbbb", "room2", _data).Error);
            Assert.Contains("aaaaaaaaaa", WorkLock.TryAcquire(@"C:\w", "bbbbbbbbbb", "room2", _data).Error);
            var (sibling, siblingError) = WorkLock.TryAcquire(@"C:\w\repo2", "cccccccccc", "room3", _data);
            Assert.Null(siblingError);
            sibling!.Dispose();
        }
        var (again, againError) = WorkLock.TryAcquire(@"C:\w\repo", "dddddddddd", "room1", _data);
        Assert.Null(againError);
        again!.Dispose();
    }

    [Fact]
    public void Lock_held_by_other_process_is_refused_then_free_after_kill()
    {
        Directory.CreateDirectory(Path.Combine(_data, "locks"));
        File.WriteAllText(LockFile(@"C:\w\other"), """{"target":"C:\\w\\other","runId":"eeeeeeeeee","roomId":"room1","startedAtUtc":"2026-01-01T00:00:00Z"}""");
        using var holder = HoldInOtherProcess(LockFile(@"C:\w\other"));
        try
        {
            var refused = WorkLock.TryAcquire(@"C:\w\other", "ffffffffff", "room2", _data).Error;
            Assert.Contains("eeeeeeeeee", refused);
        }
        finally
        {
            holder.Kill();
            holder.WaitForExit();
        }
        var (next, nextError) = WorkLock.TryAcquire(@"C:\w\other", "ffffffffff", "room2", _data);
        Assert.Null(nextError);
        next!.Dispose();
    }

    [Fact]
    public void Leftover_file_without_handle_is_dead_and_unreadable_live_lock_is_refused()
    {
        Directory.CreateDirectory(Path.Combine(_data, "locks"));
        File.WriteAllText(LockFile(@"C:\w\left"), """{"target":"C:\\w\\left","runId":"1111111111","roomId":"r","startedAtUtc":"2026-01-01T00:00:00Z"}""");
        var (got, error) = WorkLock.TryAcquire(@"C:\w\left", "2222222222", "r", _data);
        Assert.Null(error);
        got!.Dispose();

        File.WriteAllText(LockFile(@"C:\w\garbage"), "not json");
        using var holder = HoldInOtherProcess(LockFile(@"C:\w\garbage"));
        try { Assert.Contains("읽지 못했습니다", WorkLock.TryAcquire(@"C:\w\unrelated", "3333333333", "r", _data).Error); }
        finally { holder.Kill(); holder.WaitForExit(); }
    }

    [Fact]
    public void Abandoned_coordinator_mutex_is_taken()
    {
        var thread = new Thread(() =>
        {
            var m = new Mutex(false, @"Local\HB_WorkLock_Coord");
            m.WaitOne(); // 놓지 않고 스레드를 끝낸다
        });
        thread.Start();
        thread.Join();
        var (got, error) = WorkLock.TryAcquire(@"C:\w\abandon", "4444444444", "r", _data);
        Assert.Null(error);
        got!.Dispose();
    }

    private void WriteApproval(string room, WorkApprovalFile file)
    {
        Directory.CreateDirectory(_data);
        File.WriteAllText(ChatContract.WorkApprovalPath(_data, room), System.Text.Json.JsonSerializer.Serialize(file, WorkApprovalFile.Json));
    }

    private static WorkApprovalFile Run(string room = "room1", string[]? servers = null, string? workdir = null, DateTimeOffset? at = null) =>
        new(WorkApprovalFile.RunKind, room, "work_main", servers ?? ["probe"], workdir, null, new JsonObject { ["probe"] = new JsonObject { ["command"] = "x" } }, at ?? DateTimeOffset.UtcNow);

    [Fact]
    public void Approval_is_consumed_once_and_must_match()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Contains("없습니다", WorkApproval.ConsumeRun(_data, "room1", "work_main", ["probe"], null, now).Error);

        WriteApproval("room1", Run(servers: ["Probe"], workdir: "./"));
        var (ok, error) = WorkApproval.ConsumeRun(_data, "room1", "work_main", ["probe"], ".", now);
        Assert.Null(error);
        Assert.NotNull(ok!.Servers);
        Assert.False(File.Exists(ChatContract.WorkApprovalPath(_data, "room1")));     // 읽으면 지워짐
        Assert.Contains("없습니다", WorkApproval.ConsumeRun(_data, "room1", "work_main", ["probe"], ".", now).Error);

        WriteApproval("room1", Run(room: "room2"));
        Assert.Contains("방", WorkApproval.ConsumeRun(_data, "room1", "work_main", ["probe"], null, now).Error);
        WriteApproval("room1", Run(servers: ["probe", "other"]));
        Assert.Contains("서버", WorkApproval.ConsumeRun(_data, "room1", "work_main", ["probe"], null, now).Error);
        WriteApproval("room1", Run(workdir: "sub"));
        Assert.Contains("workdir", WorkApproval.ConsumeRun(_data, "room1", "work_main", ["probe"], null, now).Error);
        WriteApproval("room1", Run(at: now - TimeSpan.FromMinutes(3)));
        Assert.Contains("2분", WorkApproval.ConsumeRun(_data, "room1", "work_main", ["probe"], null, now).Error);
        File.WriteAllText(ChatContract.WorkApprovalPath(_data, "room1"), "{ broken");
        Assert.Contains("형식", WorkApproval.ConsumeRun(_data, "room1", "work_main", ["probe"], null, now).Error);
        Assert.False(File.Exists(ChatContract.WorkApprovalPath(_data, "room1")));

        WriteApproval("room1", Run());
        Assert.Contains("종류", WorkApproval.ConsumeRevert(_data, "room1", "abcdefabcd", now).Error);
        WriteApproval("room1", new WorkApprovalFile(WorkApprovalFile.RevertKind, "room1", null, null, null, "abcdefabcd", null, now));
        Assert.Contains("runId", WorkApproval.ConsumeRevert(_data, "room1", "0000000000", now).Error);
        WriteApproval("room1", new WorkApprovalFile(WorkApprovalFile.RevertKind, "room1", null, null, null, "abcdefabcd", null, now));
        Assert.Null(WorkApproval.ConsumeRevert(_data, "room1", "abcdefabcd", now).Error);
    }
}

/// <summary>이름 있는 뮤텍스 · 프로세스 환경을 쓰는 작업 모드 시험은 서로 겹치지 않게 돌린다.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WorkSerial
{
    public const string Name = "work-serial";
}
