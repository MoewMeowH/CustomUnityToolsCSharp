using System.Diagnostics;

namespace HB.Chat.Tests;

/// <summary>시험이 만든 폴더 지우기: git이 만든 읽기 전용 파일도 지우고, 폴더 밖으로 이어진 연결은 연결만 뗀다.</summary>
public sealed class DeleteFolderTests
{
    [Fact]
    public void DeletesReadOnlyFiles_LeavesLinkedFolderAlone()
    {
        var root = Path.Combine(Path.GetTempPath(), "hbchat-delete-" + Guid.NewGuid().ToString("N"));
        var (dir, outside) = (Path.Combine(root, "app"), Path.Combine(root, "outside"));
        var (mine, theirs) = (Path.Combine(dir, "ws", ".git", "objects", "ab"), Path.Combine(outside, "keep.txt"));
        Directory.CreateDirectory(Path.GetDirectoryName(mine)!);
        Directory.CreateDirectory(outside);
        foreach (var file in new[] { mine, theirs })
        {
            File.WriteAllText(file, "x");
            File.SetAttributes(file, FileAttributes.ReadOnly);
        }
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", Path.Combine(dir, "link"), outside]) { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();
        Assert.True(File.Exists(Path.Combine(dir, "link", "keep.txt")));
        try
        {
            ChatApp.DeleteFolder(dir);
            Assert.False(Directory.Exists(dir));
            Assert.True(File.GetAttributes(theirs).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            foreach (var file in new[] { mine, theirs }) if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }
}
