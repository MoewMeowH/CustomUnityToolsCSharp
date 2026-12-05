using System.Text;
using System.Text.Json;

namespace HB.Orchestration.Agents.Work;

/// <summary>
/// 작업 대상(git 최상위 또는 방 루트의 실제 경로) 하나에 work_main · work_revert 하나만 — 프로세스 사이 잠금.
/// 방마다 hb-orchestration 프로세스가 따로라 프로세스 안 잠금으로는 못 막는다.
/// 잠금 = <c>locks\&lt;대상키&gt;.lock</c> 핸들이 열려 있는 것 (FileShare.Read). 파일이 남아 있는 것은 잠금이 아니다 —
/// 프로세스가 죽으면 OS가 핸들을 닫아 풀린다. 검사 · 획득은 이름 있는 뮤텍스 안에서 한다 (죽은 잠금 파일 지우기와 겹치지 않게).
/// 같은 대상뿐 아니라 상 · 하위 대상도 거절한다. 같은 프로세스 안 두 호출도 같은 방법으로 막힌다.
/// </summary>
public sealed class WorkLock : IDisposable
{
    private const string CoordinatorName = @"Local\HB_WorkLock_Coord";
    private static readonly TimeSpan CoordinatorWait = TimeSpan.FromSeconds(10);

    private FileStream? _handle;
    private readonly string _path;

    private WorkLock(FileStream handle, string path) => (_handle, _path) = (handle, path);

    public sealed record Holder(string Target, string RunId, string RoomId, DateTimeOffset StartedAtUtc);

    /// <param name="dataRoot">작업 데이터 폴더 (기본 <see cref="WorkPaths.DataRoot"/>). 시험이 바꾼다.</param>
    public static (WorkLock? Lock, string? Error) TryAcquire(string lockTargetReal, string runId, string roomId, string? dataRoot = null)
    {
        var locks = Path.Combine(dataRoot ?? WorkPaths.DataRoot, "locks");
        Directory.CreateDirectory(locks);
        using var coordinator = new Mutex(false, CoordinatorName);
        try
        {
            if (!coordinator.WaitOne(CoordinatorWait)) return (null, "잠금 조정이 10초 안에 풀리지 않았습니다 — 잠시 뒤 다시 하세요.");
        }
        catch (AbandonedMutexException) { /* 앞 소유자가 죽음 — 잡은 것으로 본다 */ }
        try
        {
            foreach (var file in Directory.EnumerateFiles(locks, "*.lock"))
            {
                if (!IsLive(file)) continue;
                var holder = ReadHolder(file);
                if (holder is null)
                    return (null, $"다른 작업이 잠금을 잡고 있지만 내용을 읽지 못했습니다 ({Path.GetFileName(file)}) — 끝난 뒤 다시 하세요.");
                if (WorkPaths.IsSameOrUnder(holder.Target, lockTargetReal) || WorkPaths.IsSameOrUnder(lockTargetReal, holder.Target))
                    return (null, $"같은 대상에서 다른 작업이 실행 중입니다 — runId {holder.RunId} (시작 {holder.StartedAtUtc.ToLocalTime():MM-dd HH:mm:ss}, 대상 {holder.Target}).");
            }

            var path = Path.Combine(locks, WorkPaths.TargetKey(lockTargetReal) + ".lock");
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            try
            {
                stream.SetLength(0);
                var body = JsonSerializer.SerializeToUtf8Bytes(new Holder(lockTargetReal, runId, roomId, DateTimeOffset.UtcNow), Json);
                stream.Write(body);
                stream.Flush(flushToDisk: true);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
            return (new WorkLock(stream, path), null);
        }
        finally
        {
            coordinator.ReleaseMutex();
        }
    }

    /// <summary>핸들이 열려 있는 잠금인지. 열리면 죽은 잠금 파일 — 닫고 지운다 (뮤텍스 안이라 다른 획득과 겹치지 않음).</summary>
    private static bool IsLive(string file)
    {
        try
        {
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) { }
        }
        catch (FileNotFoundException) { return false; }
        catch (IOException) { return true; }               // 공유 위반 = 누가 잡고 있음
        catch (UnauthorizedAccessException) { return true; }
        try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 다음 획득 때 */ }
        return false;
    }

    /// <summary>살아 있는 잠금의 내용. 읽기 실패 · 형식 오류면 50ms 뒤 한 번 더, 그래도 실패면 null (호출자는 거절 — 안전 쪽).</summary>
    private static Holder? ReadHolder(string file)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) Thread.Sleep(50);
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                if (JsonSerializer.Deserialize<Holder>(reader.ReadToEnd(), Json) is { Target.Length: > 0, RunId.Length: > 0 } holder) return holder;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return null;
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>핸들을 닫고 파일 지우기를 시도한다 (다른 획득이 이미 열었으면 지워지지 않는다 — 그대로 둔다).</summary>
    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, null);
        if (handle is null) return;
        handle.Dispose();
        try { File.Delete(_path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
