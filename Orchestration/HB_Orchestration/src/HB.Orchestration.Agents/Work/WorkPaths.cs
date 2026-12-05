using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HB.Orchestration.Agents.Work;

/// <summary>작업 모드의 경로 규칙: 실제 경로 · 포함 검사 · workdir 해석 · 작업 데이터 폴더.</summary>
public static class WorkPaths
{
    /// <summary>
    /// 작업 데이터 폴더 (잠금 · 실행 기록). 모든 hb-orchestration 프로세스가 같이 쓴다.
    /// %TEMP% · 작업 폴더 밖이라 Codex 셸이 쓰지 못한다 (2026-12-05 관문 실측: unelevated workspace-write 셸은 %LOCALAPPDATA%\HB_Orchestration 아래 쓰기 거부).
    /// </summary>
    public static string DataRoot { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HB_Orchestration", "work");

    /// <summary>
    /// 있는 폴더의 실제 경로 (정션 · 심볼릭 링크 · subst · 8.3 이름을 푼 경로, 끝 구분자 없음 — 드라이브 루트는 "C:\").
    /// 없거나 열 수 없으면 IOException · UnauthorizedAccessException.
    /// </summary>
    public static string RealPath(string directory)
    {
        var full = Path.GetFullPath(directory);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"폴더가 없습니다: {full}");
        if (!OperatingSystem.IsWindows())
            return Trim(new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full);

        using var handle = CreateFileW(full, 0x80 /* FILE_READ_ATTRIBUTES */, 7 /* 읽기 · 쓰기 · 지우기 공유 */, IntPtr.Zero, 3 /* OPEN_EXISTING */,
            0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS — 폴더 열기 */, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException($"폴더를 열지 못했습니다 ({Marshal.GetLastPInvokeError()}): {full}");
        var buffer = new char[1024];
        while (true)
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0) throw new IOException($"실제 경로를 읽지 못했습니다 ({Marshal.GetLastPInvokeError()}): {full}");
            if (length < buffer.Length)
            {
                var path = new string(buffer, 0, (int)length);
                if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) path = @"\\" + path[8..];
                else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
                return Trim(path);
            }
            buffer = new char[length + 1];
        }
    }

    private static string Trim(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        // 드라이브 루트는 구분자를 남긴다 ("C:"는 그 드라이브의 현재 폴더라는 다른 뜻)
        return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + Path.DirectorySeparatorChar : trimmed;
    }

    /// <summary>child가 parent와 같거나 그 아래인지 (경로 요소 경계, 대소문자 무시). 둘 다 <see cref="RealPath"/> 결과여야 한다.</summary>
    public static bool IsSameOrUnder(string parentReal, string childReal)
    {
        var parent = Path.TrimEndingDirectorySeparator(parentReal);
        var child = Path.TrimEndingDirectorySeparator(childReal);
        if (child.Equals(parent, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = parent.EndsWith(Path.DirectorySeparatorChar) ? parent : parent + Path.DirectorySeparatorChar;
        return child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// workdir(방 루트 기준 상대 경로)를 실제 경로로. 비었거나 "."이면 방 루트.
    /// 절대 · 드라이브 상대(C:foo) · 루트 상대(\foo · "/") · '..' 요소 · 없는 폴더 · 실제 경로가 방 루트 밖(정션)이면 오류.
    /// </summary>
    public static (string? Full, string? Error) ResolveWorkdir(string roomRootReal, string? relative)
    {
        // "/" · "\"는 정규형이 ""(방 루트)가 되므로 정규화 전에 거절한다.
        if ((relative ?? "").Trim() is ['/' or '\\', ..]) return (null, $"workdir '{relative}'는 방 작업 폴더 기준 상대 경로여야 합니다.");
        var rel = NormalizeWorkdir(relative);
        if (rel.Length == 0) return (roomRootReal, null);
        if (Path.IsPathRooted(rel) || rel.Contains(':')) return (null, $"workdir '{relative}'는 방 작업 폴더 기준 상대 경로여야 합니다.");
        if (rel.Split('/', '\\').Any(part => part == ".."))
            return (null, $"workdir '{relative}'에 '..'을 쓸 수 없습니다.");
        if (rel.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || rel.Any(char.IsControl))
            return (null, $"workdir '{relative}'에 쓸 수 없는 글자가 있습니다.");
        var combined = Path.Combine(roomRootReal, rel);
        if (!Directory.Exists(combined)) return (null, $"workdir '{relative}' 폴더가 없습니다.");
        string real;
        try { real = RealPath(combined); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, $"workdir '{relative}'의 실제 경로를 읽지 못했습니다 ({ex.Message})."); }
        if (!IsSameOrUnder(roomRootReal, real)) return (null, $"workdir '{relative}'의 실제 경로가 방 작업 폴더 밖입니다 (링크 · 정션).");
        return (real, null);
    }

    /// <summary>workdir 비교용 정규형: null · "" · "." · "./"는 "", 구분자는 '/', 앞뒤 구분자 없음.</summary>
    public static string NormalizeWorkdir(string? relative)
    {
        var s = (relative ?? "").Trim().Replace('\\', '/');
        while (s.StartsWith("./", StringComparison.Ordinal)) s = s[2..];
        s = s.TrimEnd('/');
        return s == "." ? "" : s;
    }

    /// <summary>잠금 파일 · 실행 폴더 묶음 이름: SHA-256(실제 경로 소문자) 앞 16자.</summary>
    public static string TargetKey(string lockTargetReal) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lockTargetReal.ToLowerInvariant())))[..16];

    /// <summary>
    /// GitTop 아래 상대 경로(슬래시)의 상위 폴더 중 링크 · 정션(재분석 지점)이 있으면 그 요소(상대 경로), 없으면 null.
    /// 대상 자신은 보지 않는다 (호출자가 따로 본다). 없는 요소에서 멈춘다 (그 아래는 아직 없음).
    /// </summary>
    public static string? ReparseAncestor(string gitTopReal, string relativePath)
    {
        var parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = gitTopReal;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            current = Path.Combine(current, parts[i]);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) return string.Join('/', parts[..(i + 1)]);
        }
        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] buffer, uint length, uint flags);
}
