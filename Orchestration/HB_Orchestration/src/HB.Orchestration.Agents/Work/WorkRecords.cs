using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HB.Orchestration.Agents.Work;

/// <summary>
/// 실행 폴더 <c>runs\&lt;대상키&gt;\&lt;runId&gt;\</c> (meta.json · index · work.diff · calls.json · revert.json) 읽기 · 쓰기 · 만료 정리.
/// WorkRun과 WorkReverter가 같이 쓴다.
/// </summary>
public static class WorkRecords
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>ref · 실행 폴더를 남기는 기간.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(14);

    public const int CleanupMaxRuns = 20;
    public static readonly TimeSpan CleanupBudget = TimeSpan.FromSeconds(5);

    public static string RunsDir(string dataRoot, string lockTargetReal) => Path.Combine(dataRoot, "runs", WorkPaths.TargetKey(lockTargetReal));

    public static string RunDir(string dataRoot, string lockTargetReal, string runId) => Path.Combine(RunsDir(dataRoot, lockTargetReal), runId);

    /// <summary>meta.json을 임시 파일 → 바꾸기로 쓴다 (읽는 쪽이 반쯤 쓴 파일을 보지 않게).</summary>
    public static void WriteMeta(string runDir, WorkMeta meta)
    {
        var path = Path.Combine(runDir, "meta.json");
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(meta, Json));
        File.Move(temp, path, overwrite: true);
    }

    public static WorkMeta? ReadMeta(string runDir)
    {
        try { return JsonSerializer.Deserialize<WorkMeta>(File.ReadAllBytes(Path.Combine(runDir, "meta.json")), Json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>runId의 실행 폴더 (대상키를 모르므로 <c>runs\*\&lt;runId&gt;</c> 하나). 없으면 null.</summary>
    public static string? FindRun(string dataRoot, string runId)
    {
        var runs = Path.Combine(dataRoot, "runs");
        if (!Directory.Exists(runs)) return null;
        return Directory.EnumerateDirectories(runs).Select(d => Path.Combine(d, runId)).FirstOrDefault(Directory.Exists);
    }

    /// <summary>
    /// 같은 잠금 대상의 만료 실행만 정리한다 (잠금을 잡은 뒤 부른다): Retention 지난 meta.json(running 포함) → hb-work ref 둘 지우고 그 폴더 지움.
    /// 한 번에 <see cref="CleanupMaxRuns"/>개 · <see cref="CleanupBudget"/>까지, 나머지는 다음 실행으로. 실패는 경고 문구로만.
    /// </summary>
    public static async Task<IReadOnlyList<string>> CleanupExpiredAsync(string dataRoot, string lockTargetReal, string? gitTop, string currentRunId, DateTimeOffset now, CancellationToken ct)
    {
        var warnings = new List<string>();
        var dir = RunsDir(dataRoot, lockTargetReal);
        if (!Directory.Exists(dir)) return warnings;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var done = 0;
        foreach (var runDir in Directory.EnumerateDirectories(dir))
        {
            if (done >= CleanupMaxRuns || watch.Elapsed > CleanupBudget) break;
            var id = Path.GetFileName(runDir);
            if (id == currentRunId) continue;
            var meta = ReadMeta(runDir);
            // running도 지운다: 이 대상의 잠금을 지금 잡고 있으니 다른 running은 서버가 죽어 남은 기록이다.
            if (meta is null || now - meta.CreatedAtUtc < Retention) continue;
            done++;
            if (meta.IsGit && gitTop is not null)
                foreach (var which in new[] { "before", "after" })
                {
                    var r = await GitRunner.RunAsync(gitTop, ["update-ref", "-d", $"refs/hb-work/{id}/{which}"], null, null, TimeSpan.FromSeconds(5), ct);
                    if (!r.Ok) warnings.Add($"만료 정리: {r.Describe($"ref {id}/{which} 지우기")}");
                }
            try { Directory.Delete(runDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warnings.Add($"만료 정리: 실행 폴더 {id} 지우기 실패 ({ex.Message})"); }
        }
        return warnings;
    }

    /// <summary>revert.json에 이번 시도 한 덩어리를 덧붙인다 (JSON 배열).</summary>
    public static void AppendRevert(string runDir, object attempt)
    {
        var path = Path.Combine(runDir, "revert.json");
        var list = new List<JsonElement>();
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<List<JsonElement>>(File.ReadAllBytes(path), Json) is { } old) list.AddRange(old);
        }
        catch (JsonException) { /* 깨진 기록은 새로 시작 — 앞 내용은 .bad로 남긴다 */ File.Copy(path, path + ".bad", overwrite: true); }
        list.Add(JsonSerializer.SerializeToElement(attempt, Json));
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(list, Json), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }
}
