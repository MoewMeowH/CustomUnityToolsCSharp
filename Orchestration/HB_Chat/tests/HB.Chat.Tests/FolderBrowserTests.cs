using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>폴더 고르기 창의 목록: 보이는 것 · 빼는 것 · 열지 않는 경로 · 이름 제안.</summary>
public sealed class FolderBrowserTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "hbchat-pick-" + Guid.NewGuid().ToString("N")[..12])).FullName;

    public void Dispose() => ChatApp.DeleteFolder(_dir);

    private string Make(string name) => Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;

    private static FoldersJson Open(string? path, Func<string, string?>? why = null)
    {
        var (folders, error) = FolderBrowser.List(path, why ?? (_ => null));
        Assert.Null(error);
        return folders!;
    }

    [Fact]
    public void List_ShowsPlainFoldersOnly()
    {
        Make("나");
        Make("B [x] & c");
        Make("a");
        File.WriteAllText(Path.Combine(_dir, "파일.txt"), "");
        File.SetAttributes(Make("숨김"), FileAttributes.Hidden);
        File.SetAttributes(Make("시스템"), FileAttributes.System);
        var link = Path.Combine(_dir, "링크");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, Path.Combine(_dir, "a")]) { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();
        Assert.True(Directory.Exists(link));

        var got = Open(_dir + "/", folder => "까닭 " + folder);
        Assert.Equal(new[] { "a", "B [x] & c", "나" }.Order(StringComparer.CurrentCultureIgnoreCase), got.Folders); // 탐색기처럼 이 PC의 언어 순서
        Assert.Equal((_dir, Path.GetDirectoryName(_dir), "까닭 " + _dir, false), (got.Path, got.Parent, got.Why, got.More));
        Assert.Contains("링크", FolderBrowser.List(link, _ => null).Error); // 이름을 적어도 링크는 거치지 않는다
        Directory.Delete(link);
    }

    /// <summary>실행 파일 고르기: .exe 이름도 · 숨김 폴더(AppData가 숨김이다)도 보인다. 폴더 고르기에는 파일이 없다.</summary>
    [Fact]
    public void List_Exes_ShowsExeFilesAndHiddenFolders()
    {
        File.SetAttributes(Make("숨김"), FileAttributes.Hidden);
        File.SetAttributes(Make("시스템"), FileAttributes.System);
        foreach (var name in new[] { "b.exe", "A.EXE", "a.exe.txt", "c.cmd" }) File.WriteAllText(Path.Combine(_dir, name), "");
        var got = FolderBrowser.List(_dir, _ => null, exes: true).Folders!;
        Assert.Equal(["숨김"], got.Folders);
        Assert.Equal(["A.EXE", "b.exe"], got.Files);
        Assert.Empty(Open(_dir).Files);
    }

    [Fact]
    public void List_StartsAtLocalDrives()
    {
        var drives = Open(null);
        Assert.Equal(("", null, true), (drives.Path, drives.Parent, drives.Why is not null));
        var root = Path.GetPathRoot(_dir)!;
        Assert.Contains(root, drives.Folders);
        Assert.All(drives.Folders, d => Assert.NotEqual(DriveType.Network, new DriveInfo(d).DriveType));
        Assert.Equal((root, ""), (Open(root).Path, Open(root).Parent)); // 드라이브 루트 위는 드라이브 목록
    }

    [Theory]
    [InlineData("상대/경로", "드라이브 문자")]
    [InlineData(@"\\localhost\c$", "드라이브 문자")]
    [InlineData(@"\\?\C:\", "드라이브 문자")]
    [InlineData(@"C:\hbchat-없는-폴더", "없는 폴더")]
    public void List_RefusesOtherPaths(string path, string expected) => Assert.Contains(expected, FolderBrowser.List(path, _ => null).Error);

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void List_FolderWithoutAccess_IsErrorNotEmpty()
    {
        var folder = new DirectoryInfo(Make("잠김"));
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = folder.GetAccessControl();
        security.AddAccessRule(deny);
        folder.SetAccessControl(security);
        try { Assert.Contains("열지 못했습니다", FolderBrowser.List(folder.FullName, _ => null).Error); }
        finally
        {
            security.RemoveAccessRule(deny);
            folder.SetAccessControl(security);
        }
    }

    [Fact]
    public void List_CutsLongFolders()
    {
        for (var i = 0; i <= FolderBrowser.MaxFolders; i++) Make($"d{i:0000}");
        var got = Open(_dir);
        Assert.Equal((FolderBrowser.MaxFolders, true), (got.Folders.Count, got.More));
    }

    [Theory]
    [InlineData(@"F:\AI\HB.Chat", "HB.Chat")]
    [InlineData(@"F:\한글 저장소 (1)", "한글 저장소 1")]
    [InlineData(@"F:\a[b] & c", "a b c")]
    [InlineData(@"F:\.dotfiles", "dotfiles")]
    [InlineData(@"F:\((", "")]
    [InlineData(@"F:\", "")]
    public void SuggestName_FitsNameShape(string folder, string expected) => Assert.Equal(expected, WorkspaceStore.SuggestName(folder));

    [Fact]
    public void SuggestName_CutsTo40() => Assert.Equal(40, WorkspaceStore.SuggestName(@"F:\" + new string('가', 60)).Length);
}
