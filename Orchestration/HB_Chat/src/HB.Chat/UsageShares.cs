using System.Buffers;
using System.Text.Json;

namespace HB.Chat;

/// <summary>한 세션이 쓴 어림값. Sub는 그중 서브에이전트가 쓴 것.</summary>
public sealed record SessionUse(string Session, double Total, double Sub);

/// <summary>
/// 세션마다 쓴 토큰의 가중 합 (어느 방이 한도를 많이 썼는지 견주는 어림값 — 구독 한도가 실제로 세는 법은 알려져 있지 않다).
/// Claude 세션 기록(서브에이전트 기록 포함)과 Codex 기록의 사용량 줄을 5분 칸에 더한다. 파일마다 읽은 자리를 기억해 다음에는 늘어난 부분만 읽는다.
/// </summary>
public sealed class UsageShares(Func<string> claudeProjects, Func<string> codexHome)
{
    private const int SlotSeconds = 300, KeepDays = 7;
    /// <summary>이 시간 안에 다시 물으면 앞서 센 것을 쓴다 — 턴이 도는 동안 화면이 자주 묻는다.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(10);

    private sealed class FileState { public long At; public long CodexTotal; }

    private readonly Dictionary<string, FileState> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(bool Codex, string Session, bool Sub, long Slot), double> _slots = [];
    /// <summary>이미 센 Claude 답과 그 칸. 한 답이 여러 줄로 남고, 갈래 방의 기록에는 원래 방의 답이 그대로 들어 있다.</summary>
    private readonly Dictionary<string, long> _answers = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private Task? _running;
    private DateTimeOffset _countedAt;

    /// <summary>새로 센다 (한 번에 하나). 방금 셌으면 하지 않는다.</summary>
    public Task CountAsync(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_running is { IsCompleted: false }) return _running;
            if (_running is { IsCompletedSuccessfully: true } && now - _countedAt < Fresh && now >= _countedAt) return _running;
            _countedAt = now;
            return _running = Task.Run(() => Count(now));
        }
    }

    /// <summary>그 시각부터 거꾸로 hours 시간 동안 세션마다 쓴 것, 많은 차례로.</summary>
    public IReadOnlyList<SessionUse> Used(bool codex, int hours, DateTimeOffset now)
    {
        var from = now.AddHours(-hours).ToUnixTimeSeconds() / SlotSeconds;
        lock (_slots)
            return [.. _slots.Where(s => s.Key.Codex == codex && s.Key.Slot > from).GroupBy(s => s.Key.Session)
                .Select(g => new SessionUse(g.Key, g.Sum(s => s.Value), g.Where(s => s.Key.Sub).Sum(s => s.Value))).OrderByDescending(u => u.Total)];
    }

    private void Count(DateTimeOffset now)
    {
        var oldest = now.AddDays(-KeepDays).ToUnixTimeSeconds() / SlotSeconds;
        lock (_slots)
        {
            foreach (var key in _slots.Keys.Where(k => k.Slot < oldest).ToList()) _slots.Remove(key);
            foreach (var id in _answers.Where(a => a.Value < oldest).Select(a => a.Key).ToList()) _answers.Remove(id);
        }
        foreach (var file in Recent(claudeProjects(), now))
        {
            // <폴더>/<세션>.jsonl · <폴더>/<세션>/subagents/agent-….jsonl
            var parts = Path.GetRelativePath(claudeProjects(), file.FullName).Split(Path.DirectorySeparatorChar);
            if (parts.Length < 2) continue;
            var (session, sub) = (Path.GetFileNameWithoutExtension(parts[1]), parts.Length > 2);
            Read(file, (line, _) => Claude(line, session, sub, oldest));
        }
        foreach (var file in Recent(Path.Combine(codexHome(), "sessions"), now))
        {
            var name = Path.GetFileNameWithoutExtension(file.Name); // rollout-<시각>-<스레드 ID>
            if (name.Length < 36) continue;
            var thread = name[^36..];
            Read(file, (line, state) => Codex(line, thread, state, oldest));
        }
    }

    /// <summary>요즘 쓴 기록 파일, 만든 차례로 — 갈래 방이 베낀 답은 먼저 만든 원래 방의 것으로 센다.</summary>
    private static List<FileInfo> Recent(string root, DateTimeOffset now)
    {
        var dir = new DirectoryInfo(root);
        if (!dir.Exists) return [];
        try
        {
            return [.. dir.EnumerateFiles("*.jsonl", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(f => f.LastWriteTimeUtc > now.UtcDateTime.AddDays(-KeepDays)).OrderBy(f => f.CreationTimeUtc)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; } // 훑는 사이 폴더가 지워짐 — 다음에 다시
    }

    private void Read(FileInfo file, Action<ReadOnlyMemory<byte>, FileState> line)
    {
        if (!_files.TryGetValue(file.FullName, out var state)) _files[file.FullName] = state = new();
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            file.Refresh(); // 열려 있는 파일은 폴더에 적힌 크기가 옛것일 수 있다
            if (file.Length == state.At) return;
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            if (stream.Length < state.At) state.At = 0;
            stream.Position = state.At;
            var have = 0;
            for (int n; (n = stream.Read(buffer, have, buffer.Length - have)) > 0;)
            {
                have += n;
                var start = 0;
                for (int end; (end = buffer.AsSpan(start, have - start).IndexOf((byte)'\n')) >= 0; start += end + 1)
                    lock (_slots) line(buffer.AsMemory(start, end), state);
                state.At += start; // 덜 쓴 마지막 줄은 다음에
                buffer.AsSpan(start, have - start).CopyTo(buffer);
                have -= start;
                if (have < buffer.Length) continue;
                var bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                buffer.CopyTo(bigger, 0);
                ArrayPool<byte>.Shared.Return(buffer);
                buffer = bigger;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // 그 사이 지워짐 등 — 읽은 데까지만
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private void Claude(ReadOnlyMemory<byte> line, string session, bool sub, long oldest)
    {
        if (line.Span.IndexOf("\"usage\""u8) < 0 || line.Span.IndexOf("\"assistant\""u8) < 0) return;
        if (Parse(line) is not { } doc) return;
        using (doc)
        {
            if (Text(doc.RootElement, "type") != "assistant" || Object(doc.RootElement, "message") is not { } message || Object(message, "usage") is not { } use) return;
            var slot = Slot(doc.RootElement);
            if (slot < oldest || (Text(message, "id") is { } id && !_answers.TryAdd(id, slot))) return;
            var cached = Object(use, "cache_creation") is { } made
                ? 1.25 * Number(made, "ephemeral_5m_input_tokens") + 2 * Number(made, "ephemeral_1h_input_tokens")
                : 1.25 * Number(use, "cache_creation_input_tokens");
            Add((false, session, sub, slot), Number(use, "input_tokens") + cached + 0.1 * Number(use, "cache_read_input_tokens") + 5 * Number(use, "output_tokens"));
        }
    }

    private void Codex(ReadOnlyMemory<byte> line, string thread, FileState state, long oldest)
    {
        if (line.Span.IndexOf("\"token_count\""u8) < 0) return;
        if (Parse(line) is not { } doc) return;
        using (doc)
        {
            if (Object(doc.RootElement, "payload") is not { } payload || Object(payload, "info") is not { } info
                || Object(info, "total_token_usage") is not { } total || Object(info, "last_token_usage") is not { } last) return;
            var sum = (long)Number(total, "total_tokens");
            if (sum == state.CodexTotal) return; // 한도만 새로 적은 되풀이 줄
            state.CodexTotal = sum;
            var slot = Slot(doc.RootElement);
            if (slot < oldest) return;
            var read = Number(last, "cached_input_tokens");
            Add((true, thread, false, slot), Number(last, "input_tokens") - read + 0.1 * read + 5 * Number(last, "output_tokens"));
        }
    }

    private void Add((bool, string, bool, long) key, double use) => _slots[key] = _slots.GetValueOrDefault(key) + use;

    private static JsonDocument? Parse(ReadOnlyMemory<byte> line)
    {
        try { return JsonDocument.Parse(line); }
        catch (JsonException) { return null; } // 깨진 줄
    }

    private static JsonElement? Object(JsonElement at, string name) =>
        at.ValueKind == JsonValueKind.Object && at.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;
    private static string? Text(JsonElement at, string name) =>
        at.ValueKind == JsonValueKind.Object && at.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static double Number(JsonElement at, string name) =>
        at.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : 0;
    /// <summary>그 줄의 5분 칸. 시각이 없으면 0 (아주 옛것이라 세지 않는다).</summary>
    private static long Slot(JsonElement root) =>
        DateTimeOffset.TryParse(Text(root, "timestamp"), out var at) ? at.ToUnixTimeSeconds() / SlotSeconds : 0;
}
