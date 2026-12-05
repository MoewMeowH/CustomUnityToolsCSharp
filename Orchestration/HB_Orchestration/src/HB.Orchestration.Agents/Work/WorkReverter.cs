using System.Text;
using System.Text.RegularExpressions;

namespace HB.Orchestration.Agents.Work;

/// <summary>
/// work_revert: 한 work_main 실행이 바꾼 파일을 실행 전(before)으로 되돌린다. 그 뒤 누가 고친 파일 · 확인할 수 없는 파일은 덮거나 지우지 않고 충돌로 남긴다.
/// 사용자 인덱스(staged) · HEAD는 바꾸지 않는다. 충돌이 없으면 ref 둘을 지우고 reverted, 있으면 ref를 남기고 partially-reverted (다시 부를 수 있다).
/// </summary>
public sealed partial class WorkReverter(string? dataRoot = null)
{
    private string DataRoot => dataRoot ?? WorkPaths.DataRoot;
    private const string Fail = "[work_revert 불가] ";

    [GeneratedRegex("^[0-9a-f]{10}$")]
    private static partial Regex RunIdPattern();

    public async Task<string> RevertAsync(string runId, CancellationToken ct)
    {
        if (WorkHost.Read() is not { } host) return Fail + "HB_Chat 방(명령 이상 · 기본 서버 켬)에서만 돕니다.";
        // 승인 파일을 먼저 소비한다 (형식 검사에서 걸려도 남지 않게).
        var (_, approvalError) = WorkApproval.ConsumeRevert(host.Approvals, host.RoomId, runId ?? "", DateTimeOffset.UtcNow);
        if (approvalError is not null) return Fail + approvalError;
        if (!RunIdPattern().IsMatch(runId ?? "")) return Fail + "runId는 work_main 결과 첫 줄의 10자 16진수입니다.";
        string roomRoot;
        try { roomRoot = WorkPaths.RealPath(host.Root); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Fail + $"방 작업 폴더를 열지 못했습니다 ({ex.Message})."; }
        return await RevertCoreAsync(host.RoomId, roomRoot, runId!, ct);
    }

    /// <summary>환경 · 승인 검사 뒤의 본체 (시험이 직접 부른다).</summary>
    internal async Task<string> RevertCoreAsync(string roomId, string roomRootReal, string runId, CancellationToken ct)
    {
        if (!RunIdPattern().IsMatch(runId)) return Fail + "runId 형식이 잘못됐습니다.";
        if (WorkRecords.FindRun(DataRoot, runId) is not { } runDir || WorkRecords.ReadMeta(runDir) is not { } meta)
            return Fail + $"runId {runId}의 실행 기록이 없습니다 (14일이 지나 정리됐을 수 있음).";
        if (meta.RoomId != roomId) return Fail + "다른 방의 실행입니다 — 그 work_main을 돌린 방에서만 되돌립니다.";
        if (!meta.RoomRoot.Equals(roomRootReal, StringComparison.OrdinalIgnoreCase)) return Fail + "방 작업 폴더가 실행 때와 다릅니다.";
        if (!meta.IsGit) return Fail + "git 밖 폴더의 실행이라 되돌릴 스냅샷이 없습니다.";
        if (meta.GitTampered) return Fail + $"실행 중 HEAD · 인덱스 · hb-work ref가 바뀐 실행입니다 ({meta.TamperDetail}) — 자동으로 되돌리지 않습니다.";
        if (meta.AfterIncomplete) return Fail + $"after 스냅샷이 불완전한 실행입니다{(meta.IncompleteReason is { } why ? $" ({why})" : "")}.";
        if (meta.BeforeCommit is not { } before || meta.AfterCommit is not { } after || meta.GitTop is not { } gitTop)
            return Fail + "스냅샷 기록이 없습니다.";
        if (!WorkMeta.RevertableStates.Contains(meta.State))
            return Fail + (meta.State == WorkMeta.Reverted ? "이미 되돌린 실행입니다." : $"상태가 '{meta.State}'입니다 (실행 중이면 끝난 뒤에).");

        var (held, lockError) = WorkLock.TryAcquire(meta.LockTarget, runId, roomId, DataRoot);
        if (lockError is not null) return Fail + lockError;
        using var _ = held;

        foreach (var (which, oid) in new[] { ("before", before), ("after", after) })
        {
            var r = await GitRunner.RunAsync(gitTop, ["rev-parse", "--verify", "-q", $"refs/hb-work/{runId}/{which}"], null, null, TimeSpan.FromSeconds(15), ct);
            if (!r.Ok || r.Text != oid) return Fail + $"refs/hb-work/{runId}/{which}가 기록의 커밋과 다릅니다 (지워졌거나 바뀜).";
        }
        // 되돌리기의 cat-file --filters · hash-object는 필터를 돌린다 — 설정 · 훅이 실행 전과 다르면 돌리지 않는다.
        try
        {
            if (await WorkSnapshot.ConfigFingerprintAsync(gitTop, ct) != meta.GitConfigSha256) return Fail + WorkSnapshot.ConfigChanged + ".";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { return Fail + ex.Message; }

        IReadOnlyList<WorkSnapshot.TreeChange> changes;
        try { changes = await WorkSnapshot.DiffTreeAsync(gitTop, before, after, ct); }
        catch (InvalidOperationException ex) { return Fail + ex.Message; }
        Dictionary<string, string>? eol;
        try { eol = WorkSnapshot.ReadEol(runDir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Fail + $"줄 끝 기록을 읽지 못했습니다 ({ex.Message})."; }

        var run = new Pass(gitTop, meta, eol, ct);
        await run.ExecuteAsync(changes);

        var clean = run.Results.All(r => r.Outcome is Outcome.Reverted or Outcome.Already or Outcome.OutOfScope);
        var refNotes = new List<string>();
        if (clean)
            foreach (var which in new[] { "before", "after" })
                if (!await WorkSnapshot.DeleteRefAsync(gitTop, runId, which, CancellationToken.None))
                    refNotes.Add($"refs/hb-work/{runId}/{which}를 지우지 못함");
        var state = clean ? WorkMeta.Reverted : WorkMeta.PartiallyReverted;
        WorkRecords.AppendRevert(runDir, new
        {
            attemptAtUtc = DateTimeOffset.UtcNow,
            state,
            results = run.Results.Select(r => new { path = r.Path, outcome = r.Outcome.ToString(), reason = r.Reason }),
        });
        WorkRecords.WriteMeta(runDir, meta with { State = state });
        return Format(runId, state, run.Results, refNotes);
    }

    public enum Outcome { Reverted, Already, Conflict, OutOfScope, Failed }

    public sealed record PathResult(string Path, Outcome Outcome, string? Reason);

    /// <summary>경로 하나의 지금 상태.</summary>
    private enum Current { Missing, File, EmptyDir, Dir, Link }

    /// <summary>되돌리기 한 번 (경로별 판단 · 실행). eol = before 때 작업 트리 줄 끝 (없으면 checkout 모양 그대로).</summary>
    private sealed class Pass(string gitTop, WorkMeta meta, IReadOnlyDictionary<string, string>? eol, CancellationToken ct)
    {
        public List<PathResult> Results { get; } = [];

        public async Task ExecuteAsync(IReadOnlyList<WorkSnapshot.TreeChange> changes)
        {
            var work = new List<WorkSnapshot.TreeChange>();
            foreach (var c in changes)
            {
                if (c.OldMode is "160000" or "120000" || c.NewMode is "160000" or "120000")
                    Results.Add(new PathResult(c.Path, Outcome.OutOfScope, c.OldMode == "160000" || c.NewMode == "160000" ? "서브모듈" : "링크"));
                else work.Add(c);
            }

            // 대소문자만 다른 경로 묶음: before에만 있는 이름과 after에만 있는 이름 한 쌍이면 이름 바꾸기로 한 항목 처리.
            var pairs = new List<(WorkSnapshot.TreeChange Before, WorkSnapshot.TreeChange After)>();
            foreach (var group in work.GroupBy(c => c.Path, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
            {
                var items = group.ToList();
                if (items is [var x, var y] && (Gone(x) && New(y) || Gone(y) && New(x)))
                    pairs.Add(Gone(x) ? (x, y) : (y, x));
                else
                    foreach (var item in items) Results.Add(new PathResult(item.Path, Outcome.Conflict, "대소문자만 다른 경로가 여럿 — 사용자 확인"));
                foreach (var item in items) work.Remove(item);
            }

            // 순서: .gitattributes 먼저 (필터가 읽음) → before에 없던 경로 지우기 (깊은 것부터) → 나머지 복원.
            static bool IsAttributes(WorkSnapshot.TreeChange c) => c.Path == ".gitattributes" || c.Path.EndsWith("/.gitattributes", StringComparison.Ordinal);
            var first = work.Where(IsAttributes).ToList();
            var deletes = work.Except(first).Where(New).OrderByDescending(c => c.Path.Count(ch => ch == '/')).ToList();
            var rest = work.Except(first).Except(deletes).ToList();
            foreach (var c in first.Concat(deletes).Concat(rest)) Results.Add(await OneAsync(c));
            foreach (var (b, a) in pairs) Results.Add(await PairAsync(b, a));
        }

        private static bool Gone(WorkSnapshot.TreeChange c) => c.NewMode == "000000";
        private static bool New(WorkSnapshot.TreeChange c) => c.OldMode == "000000";

        private string Full(string rel) => Path.Combine(gitTop, rel.Replace('/', Path.DirectorySeparatorChar));

        private async Task<PathResult> OneAsync(WorkSnapshot.TreeChange c)
        {
            try
            {
                var (state, problem) = Inspect(c.Path);
                if (problem is not null) return new PathResult(c.Path, Outcome.Conflict, problem);

                if (Gone(c))
                {
                    // 실행이 지운 파일
                    if (state == Current.Missing || state == Current.EmptyDir) return await RestoreAsync(c.Path, c.OldOid, state);
                    if (state == Current.File)
                        return await HashObjectAsync(c.Path, Full(c.Path)) == c.OldOid
                            ? new PathResult(c.Path, Outcome.Already, null)
                            : new PathResult(c.Path, Outcome.Conflict, "실행 뒤 다시 생긴 파일 — 내용이 실행 전과 다름");
                    return new PathResult(c.Path, Outcome.Conflict, "지금 폴더가 있음");
                }

                // after에 있던 경로
                if (state == Current.File && meta.AfterRawSha256?.GetValueOrDefault(c.Path) is { } afterHash
                    && await WorkSnapshot.RawSha256Async(Full(c.Path), ct) == afterHash)
                {
                    if (!New(c)) return await RestoreAsync(c.Path, c.OldOid, state, afterHash);
                    // 실행이 만든 파일: 만든 시각이 기록과 같고 실행 시작 뒤일 때만 지운다 (실행 전부터 있던 무시 파일이 .gitignore 변경으로 새로 잡힌 경우를 지우지 않게).
                    var created = File.GetCreationTimeUtc(Full(c.Path));
                    if (meta.AddedCreatedUtc?.GetValueOrDefault(c.Path) is not { } recorded || created != recorded.UtcDateTime || created <= meta.CreatedAtUtc.UtcDateTime)
                        return new PathResult(c.Path, Outcome.Conflict, "실행 전부터 있던 파일일 수 있음 — 무시 규칙이 바뀌었을 수 있음");
                    if (Inspect(c.Path) is not (Current.File, null)) return new PathResult(c.Path, Outcome.Conflict, "쓰기 직전 상태가 바뀜");
                    File.Delete(Full(c.Path));
                    return new PathResult(c.Path, Outcome.Reverted, "실행이 만든 파일 지움");
                }
                if (!New(c) && state == Current.File && await HashObjectAsync(c.Path, Full(c.Path)) == c.OldOid)
                    return new PathResult(c.Path, Outcome.Already, null);
                if (New(c) && state == Current.Missing) return new PathResult(c.Path, Outcome.Already, null);
                return new PathResult(c.Path, Outcome.Conflict, state == Current.File ? "실행 뒤 다른 내용으로 바뀜" : $"지금 {Describe(state)}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return new PathResult(c.Path, Outcome.Failed, ex.Message);
            }
        }

        /// <summary>대소문자만 바꾼 이름 쌍: 지금 이름(실제 대소문자)이 after 이름이고 내용이 after와 같으면 before 이름 · 내용으로.</summary>
        private async Task<PathResult> PairAsync(WorkSnapshot.TreeChange before, WorkSnapshot.TreeChange after)
        {
            var label = $"{after.Path} → {before.Path}";
            string? temp = null;
            try
            {
                var (state, problem) = Inspect(before.Path);
                if (problem is not null) return new PathResult(label, Outcome.Conflict, problem);
                if (state == Current.File && ActualName(Full(before.Path)) == Path.GetFileName(before.Path) && await HashObjectAsync(before.Path, Full(before.Path)) == before.OldOid)
                    return new PathResult(label, Outcome.Already, null);
                if (!await MatchesAfterAsync()) return new PathResult(label, Outcome.Conflict, "이름 · 내용이 실행 직후와 다름");
                var written = await WriteBeforeAsync(before.Path, before.OldOid);
                if (written.Error is not null) return new PathResult(label, Outcome.Conflict, written.Error);
                temp = written.Path;
                // 쓰는 동안 바뀌었을 수 있다 — 바꾸기 직전에 다시 본다.
                if (!await MatchesAfterAsync()) return new PathResult(label, Outcome.Conflict, "쓰기 직전 상태가 바뀜");
                // 지우고 옮기다 실패하면 둘 다 잃는다 — after를 옆 이름으로 옮겨 두고, 실패하면 되돌린다.
                var aside = Path.Combine(Path.GetDirectoryName(Full(after.Path))!, $".{Path.GetFileName(after.Path)}.hb-revert-old-{Guid.NewGuid():N}");
                File.Move(Full(after.Path), aside);
                try { File.Move(temp!, Full(before.Path)); }
                catch (Exception) { File.Move(aside, Full(after.Path)); throw; }
                temp = null;
                TryDelete(aside);
                return new PathResult(label, Outcome.Reverted, "이름 · 내용 되돌림" + (written.Note is { } note ? " · " + note : ""));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return new PathResult(label, Outcome.Failed, ex.Message);
            }
            finally
            {
                if (temp is not null) TryDelete(temp);
            }

            async Task<bool> MatchesAfterAsync()
            {
                var (now, issue) = Inspect(after.Path);
                return issue is null && now == Current.File && ActualName(Full(after.Path)) == Path.GetFileName(after.Path)
                    && meta.AfterRawSha256?.GetValueOrDefault(after.Path) is { } afterHash
                    && await WorkSnapshot.RawSha256Async(Full(after.Path), ct) == afterHash;
            }
        }

        /// <summary>before 내용으로 쓴다: 같은 폴더 임시 파일 → 필터 왕복 확인 → 쓰기 직전 상태 다시 확인 → 바꾸기.</summary>
        private async Task<PathResult> RestoreAsync(string rel, string beforeOid, Current decided, string? afterHash = null)
        {
            var temp = await WriteBeforeAsync(rel, beforeOid);
            if (temp.Error is not null) return new PathResult(rel, Outcome.Conflict, temp.Error);
            try
            {
                var (state, problem) = Inspect(rel);
                var unchanged = problem is null && state == decided
                    && (afterHash is null || await WorkSnapshot.RawSha256Async(Full(rel), ct) == afterHash);
                if (!unchanged) return new PathResult(rel, Outcome.Conflict, "쓰기 직전 상태가 바뀜");
                if (state == Current.EmptyDir) Directory.Delete(Full(rel), recursive: false);
                File.Move(temp.Path!, Full(rel), overwrite: true);
                var note = temp.Note;
                temp = default;
                return new PathResult(rel, Outcome.Reverted, note);
            }
            finally
            {
                if (temp.Path is not null) TryDelete(temp.Path);
            }
        }

        /// <summary>
        /// before blob을 필터(CRLF 등)를 거쳐 같은 폴더 임시 파일로 → 기록된 실행 전 줄 끝으로 맞춤 → hash-object가 다시 같은 blob이 아니면 지우고 오류.
        /// 줄 끝을 맞출 수 없으면(섞임 · 맞추면 다른 blob) checkout 모양 그대로 쓰고 Note에 적는다.
        /// </summary>
        private async Task<(string? Path, string? Error, string? Note)> WriteBeforeAsync(string rel, string beforeOid)
        {
            var full = Full(rel);
            // 없는 상위 폴더를 만들기 전에 본다 — 정션을 따라 바깥에 폴더를 만들지 않게.
            if (WorkPaths.ReparseAncestor(gitTop, rel) is { } link) return (null, $"상위 폴더 '{link}'가 링크 · 정션", null);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var temp = Path.Combine(Path.GetDirectoryName(full)!, $".{Path.GetFileName(full)}.hb-revert-{Guid.NewGuid():N}");
            var keep = false;
            try
            {
                await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var r = await GitRunner.RunAsync(gitTop, ["cat-file", "--filters", "--path=" + rel, beforeOid], null, file, TimeSpan.FromMinutes(2), ct);
                    if (!r.Ok) return (null, r.Describe("cat-file --filters"), null);
                }
                string? note = null;
                if (eol?.GetValueOrDefault(rel) is { } want)
                {
                    var checkout = await File.ReadAllBytesAsync(temp, ct);
                    var (converted, fits) = ToEol(checkout, want);
                    if (converted is not null)
                    {
                        await File.WriteAllBytesAsync(temp, converted, ct);
                        if (await HashObjectAsync(rel, temp) == beforeOid)
                        {
                            keep = true;
                            return (temp, null, null);
                        }
                        await File.WriteAllBytesAsync(temp, checkout, ct);
                        note = $"실행 전 줄 끝({want})으로 맞추면 git이 다른 내용으로 봄 — git checkout 모양으로 씀";
                    }
                    else if (!fits)
                        note = want == "mixed" ? "실행 전 줄 끝이 섞여 있던 파일 — git checkout 모양으로 씀" : $"실행 전 줄 끝({want})으로 맞추지 못함 — git checkout 모양으로 씀";
                }
                if (await HashObjectAsync(rel, temp) != beforeOid) return (null, "필터 왕복 불일치 (내용을 되살린 뒤 git이 같은 내용으로 보지 않음)", null);
                keep = true;
                return (temp, null, note);
            }
            finally
            {
                // 실패 · 예외 · 취소 모두 임시 파일을 남기지 않는다.
                if (!keep) TryDelete(temp);
            }
        }

        /// <summary>
        /// checkout 모양을 기록된 줄 끝(lf · crlf)으로. Converted = 바꾼 바이트 (바꿀 것 없으면 null), Fits = 이미 맞음.
        /// mixed이거나 checkout 모양이 이미 섞여 있으면 맞추지 않는다.
        /// </summary>
        private static (byte[]? Converted, bool Fits) ToEol(byte[] data, string want)
        {
            int crlf = 0, lone = 0;
            for (var i = 0; i < data.Length; i++)
                if (data[i] == (byte)'\n') { if (i > 0 && data[i - 1] == (byte)'\r') crlf++; else lone++; }
            if (want == "lf" && crlf == 0 || want == "crlf" && lone == 0) return (null, true);
            if (want == "lf" && lone == 0)
            {
                var output = new byte[data.Length - crlf];
                var o = 0;
                for (var i = 0; i < data.Length; i++)
                    if (!(data[i] == (byte)'\r' && i + 1 < data.Length && data[i + 1] == (byte)'\n')) output[o++] = data[i];
                return (output, false);
            }
            if (want == "crlf" && crlf == 0)
            {
                var output = new byte[data.Length + lone];
                var o = 0;
                foreach (var b in data)
                {
                    if (b == (byte)'\n') output[o++] = (byte)'\r';
                    output[o++] = b;
                }
                return (output, false);
            }
            return (null, false);
        }

        /// <summary>지금 상태 + 충돌 사유 (상위 폴더 링크 · 대상 링크 · 내용 있는 폴더 · 읽기 전용).</summary>
        private (Current State, string? Problem) Inspect(string rel)
        {
            if (WorkPaths.ReparseAncestor(gitTop, rel) is { } link) return (Current.Link, $"상위 폴더 '{link}'가 링크 · 정션");
            var full = Full(rel);
            FileAttributes a;
            try { a = File.GetAttributes(full); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return (Current.Missing, null); }
            if ((a & FileAttributes.ReparsePoint) != 0) return (Current.Link, "대상이 링크 · 정션");
            if ((a & FileAttributes.Directory) != 0)
                return Directory.EnumerateFileSystemEntries(full).Any() ? (Current.Dir, "지금 내용이 있는 폴더") : (Current.EmptyDir, null);
            if ((a & FileAttributes.ReadOnly) != 0) return (Current.File, "읽기 전용 — 사용자 확인");
            return (Current.File, null);
        }

        private async Task<string> HashObjectAsync(string rel, string file)
        {
            var r = await GitRunner.RunAsync(gitTop, ["hash-object", "--path=" + rel, "--", file], null, null, TimeSpan.FromMinutes(2), ct);
            if (!r.Ok) throw new InvalidOperationException(r.Describe("hash-object"));
            return r.Text;
        }

        private static string? ActualName(string full)
        {
            var dir = Path.GetDirectoryName(full)!;
            var name = Path.GetFileName(full);
            return Directory.Exists(dir)
                ? Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                : null;
        }

        private static string Describe(Current state) => state switch
        {
            Current.Missing => "없음",
            Current.EmptyDir => "빈 폴더",
            Current.Dir => "폴더",
            Current.Link => "링크",
            _ => "파일",
        };

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string Format(string runId, string state, IReadOnlyList<PathResult> results, IReadOnlyList<string> refNotes)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"runId: {runId} · work_revert → {(state == WorkMeta.Reverted ? "모두 되돌림 (ref 지움)" : "일부만 되돌림 (ref 남김 — 충돌을 풀고 다시 부르면 나머지만 되돌린다)")}");
        void Section(string title, Outcome outcome)
        {
            var list = results.Where(r => r.Outcome == outcome).ToList();
            if (list.Count == 0) return;
            sb.AppendLine($"## {title} ({list.Count})");
            foreach (var r in list.Take(200)) sb.AppendLine($"- {r.Path}{(r.Reason is { } why ? $" — {why}" : "")}");
            if (list.Count > 200) sb.AppendLine($"- … 외 {list.Count - 200}개");
        }
        Section("되돌림", Outcome.Reverted);
        Section("이미 원래대로", Outcome.Already);
        Section("충돌 (덮거나 지우지 않음)", Outcome.Conflict);
        Section("실패", Outcome.Failed);
        Section("보장 밖 (건너뜀)", Outcome.OutOfScope);
        if (results.Count == 0) sb.AppendLine("바뀐 파일이 없습니다.");
        foreach (var note in refNotes) sb.AppendLine($"[경고] {note}");
        sb.AppendLine("사용자 인덱스(staged)는 바꾸지 않았습니다.");
        return sb.ToString().TrimEnd();
    }
}
