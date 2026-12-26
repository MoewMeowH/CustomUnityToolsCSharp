namespace HB.Chat.Tests;

/// <summary>시험이 임시 폴더에 찌꺼기를 쌓지 않는다: 한 실행이 폴더 하나만 쓰고, 끝난 실행의 것은 다음 실행이 지운다.</summary>
public sealed class TestSetupTests
{
    [Fact]
    public void TempFolder_IsThisRunsOwn() =>
        Assert.Equal("hbchat-tests-" + Environment.ProcessId, Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetTempPath())));

    [Fact]
    public void Sweep_DeletesEndedRuns_KeepsRunningOnesAndOthers()
    {
        var root = Directory.CreateTempSubdirectory("hbchat-setup-").FullName;
        // 윈도우 프로세스 번호는 4의 배수라 이 번호로 도는 것은 없다
        var (ended, running, other) = (Path.Combine(root, "hbchat-tests-2147483647"), Path.Combine(root, "hbchat-tests-" + Environment.ProcessId), Path.Combine(root, "hbchat-tests-mine"));
        foreach (var dir in new[] { ended, running, other }) File.WriteAllText(Path.Combine(Directory.CreateDirectory(dir).FullName, "a.txt"), "x");

        TestSetup.SweepOldRuns(root);

        Assert.False(Directory.Exists(ended));
        Assert.True(File.Exists(Path.Combine(running, "a.txt")));
        Assert.True(File.Exists(Path.Combine(other, "a.txt")));
        Directory.Delete(root, recursive: true);
    }
}
