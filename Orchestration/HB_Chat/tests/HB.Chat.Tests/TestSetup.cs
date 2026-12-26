using System.Diagnostics;
using System.Runtime.CompilerServices;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>시험 어셈블리 전체 설정 — 시험이 시작되기 전에 한 번.</summary>
internal static class TestSetup
{
    /// <summary>
    /// 쉬는 실행: 작업 없는 턴은 result에서 바로 닫는다 (IdleGrace 0) — 말을 연달아 보내는 시험이 이어 쓰기 여부로 흔들리지 않게(예전 한 실행 한 턴과 같게).
    /// 쉬는 동작을 보는 시험은 방 허브 · 세션에 시간 값을 따로 넘긴다.
    /// </summary>
    [ModuleInitializer]
    internal static void Init()
    {
        ClaudeSession.DefaultTimings = new() { IdleGrace = TimeSpan.Zero };
        UseOneTempFolder();
    }

    private const string TempPrefix = "hbchat-tests-";

    /// <summary>
    /// 임시 폴더를 이 실행만의 폴더 하나로 돌린다 — 시험마다 지우는 것은 막 끝낸 프로세스가 잡고 있으면 남아서, 끝날 때 통째로 지운다.
    /// 시험 호스트가 먼저 꺼지거나 그때도 잡혀 있으면 남고, 다음 실행이 시작할 때 지운다.
    /// </summary>
    private static void UseOneTempFolder()
    {
        var temp = Path.GetTempPath();
        SweepOldRuns(temp);
        var mine = Directory.CreateDirectory(Path.Combine(temp, TempPrefix + Environment.ProcessId)).FullName;
        Environment.SetEnvironmentVariable("TEMP", mine);
        Environment.SetEnvironmentVariable("TMP", mine);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ChatApp.DeleteFolder(mine);
    }

    /// <summary>끝난 실행이 남긴 폴더를 지운다. 같이 도는 다른 시험 실행의 폴더는 둔다.</summary>
    internal static void SweepOldRuns(string temp)
    {
        foreach (var dir in Directory.GetDirectories(temp, TempPrefix + "*"))
            if (int.TryParse(Path.GetFileName(dir)[TempPrefix.Length..], out var id) && !IsRunning(id)) ChatApp.DeleteFolder(dir);
    }

    private static bool IsRunning(int processId)
    {
        try { using var _ = Process.GetProcessById(processId); return true; }
        catch (ArgumentException) { return false; }
    }
}
