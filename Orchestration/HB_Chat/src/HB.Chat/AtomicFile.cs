using System.Text;

namespace HB.Chat;

/// <summary>
/// 앱 설정 · 색인 파일 쓰기 · 읽기: 임시 파일(.tmp)에 쓰고 디스크까지 내린 뒤 덮어 옮긴다 — 쓰다 끊겨도 원래 파일이 남는다.
/// 백신 · 백업 · 색인 프로그램이 파일을 잠깐 잡으면 짧게 다시 해 본다.
/// </summary>
internal static class AtomicFile
{
    /// <summary>다시 해 보는 간격 (ms) — 합쳐 약 0.3초. 부르는 쪽이 잠금을 쥔 채 기다리므로 짧게 둔다.</summary>
    private static readonly int[] Delays = [10, 20, 40, 80, 150];

    /// <summary>켤 때 읽기가 기다리는 최대 시간 — 이때 못 읽으면 끌 때까지 저장을 거절하므로 길게 둔다.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    /// <summary>UTF-8로 쓴다 (BOM은 부르는 쪽이 고름, 기본 없음). 폴더가 없으면 만든다. 실패하면 예외 그대로 (IOException · UnauthorizedAccessException).</summary>
    public static void WriteAllText(string path, string text, bool bom = false)
    {
        var body = Encoding.UTF8.GetBytes(text);
        WriteAllBytes(path, bom ? [.. Encoding.UTF8.GetPreamble(), .. body] : body);
    }

    /// <summary>바이트 그대로 쓴다. 임시 파일 이름은 매번 달라 같은 파일을 동시에 써도 서로의 임시 파일을 건드리지 않는다.</summary>
    public static void WriteAllBytes(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true); // 전원이 끊겨도 이름만 바뀌고 내용이 비지 않게
            }
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < Delays.Length)
                {
                    Thread.Sleep(Delays[attempt]);
                }
            }
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// 전부 읽는다. 없으면 null, 막혀 있으면 다시 해 보고 끝내 못 읽으면 예외 그대로 (IOException · UnauthorizedAccessException).
    /// </summary>
    /// <param name="patient">켤 때 읽기 — <see cref="Patience"/>까지 기다린다.</param>
    public static string? ReadAllText(string path, bool patient = false)
    {
        var started = Environment.TickCount64;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // 읽는 동안에도 다른 쪽이 새 내용으로 바꿀 수 있게 Delete까지 나눈다
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       && (attempt < Delays.Length || patient && Environment.TickCount64 - started < Patience.TotalMilliseconds))
            {
                Thread.Sleep(Delays[Math.Min(attempt, Delays.Length - 1)]);
            }
        }
    }
}
