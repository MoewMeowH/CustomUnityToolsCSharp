using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using HB.Chat;
using HB.Chat.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace HB.Chat.Tests;

/// <summary>곁칸 변경 탭: 쓰기 도구 경로 · 방별 편집 기록 · git 읽기 · 같은 저장소 다른 방 · 말 끝 알림 줄.</summary>
public sealed class ChangesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-changes-" + Guid.NewGuid().ToString("N"));

    public ChangesTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TestGit.Delete(_dir);

    // ---- 쓰기 도구 경로 ----

    [Fact]
    public void Parser_WriteToolPath_OnlyForWriteTools_IncludingSubagent()
    {
        var main = Assert.IsType<UsageEvent>(StreamParser.Parse("""
            {"type":"assistant","message":{"content":[
              {"type":"tool_use","id":"a","name":"Edit","input":{"file_path":"C:\\w\\a.cs","old_string":"x","new_string":"y"}},
              {"type":"tool_use","id":"b","name":"NotebookEdit","input":{"notebook_path":"C:\\w\\n.ipynb"}},
              {"type":"tool_use","id":"c","name":"Bash","input":{"command":"sed -i x C:\\w\\b.cs"}},
              {"type":"tool_use","id":"d","name":"Read","input":{"file_path":"C:\\w\\r.cs"}}],"usage":{"input_tokens":1}}}
            """.Replace("\n", "")));
        Assert.Equal([@"C:\w\a.cs", @"C:\w\n.ipynb", null, null], main.Tools.Select(t => t.Path));
        var sub = Assert.IsType<SubagentToolsEvent>(StreamParser.Parse(
            """{"type":"assistant","parent_tool_use_id":"p","message":{"content":[{"type":"tool_use","id":"e","name":"Write","input":{"file_path":"C:\\w\\s.md","content":"x"}}]}}"""));
        Assert.Equal(@"C:\w\s.md", sub.Tools[0].Path);
    }

    // ---- 방별 편집 기록 ----

    private const string RoomA = "aaaaaaaaaaaa", RoomB = "bbbbbbbbbbbb";

    [Fact]
    public void RoomEdits_AddForByPath_RewriteWindow_Forget()
    {
        Assert.True(RoomStore.IsRoomId(RoomA));
        var edits = new RoomEdits(() => _dir);
        var t = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.FromHours(9));
        edits.Add(RoomA, @"C:\W\a.cs", "Edit", t);
        edits.Add(RoomA, "relative.cs", "Edit", t); // 전체 경로가 아니면 버림
        edits.Add("not-a-room", @"C:\W\a.cs", "Edit", t);
        edits.Add(RoomA, @"c:\w\A.CS", "Write", t.AddSeconds(30)); // 1분 안 같은 파일 (대소문자 무시) — 다시 안 씀
        Assert.Equal([("Edit", t)], edits.For(RoomA).Select(e => (e.Tool, e.At)));
        edits.Add(RoomA, @"C:\W\a.cs", "Write", t.AddMinutes(2));
        edits.Add(RoomB, @"C:\W\a.cs", "Edit", t.AddMinutes(3));
        edits.Add(RoomB, @"C:\W\b.cs", "Edit", t.AddMinutes(3));

        var reread = new RoomEdits(() => _dir); // 파일에서 다시
        Assert.Equal("Write", reread.For(RoomA).Single().Tool);
        var byPath = reread.ByPath([RoomA, RoomB]);
        Assert.Equal([RoomB, RoomA], byPath[@"c:\w\a.cs"].Select(h => h.RoomId)); // 새것부터
        Assert.Equal([RoomB], byPath[@"C:\W\b.cs"].Select(h => h.RoomId));

        reread.Forget(RoomB);
        Assert.Empty(reread.For(RoomB));
        Assert.False(File.Exists(Path.Combine(_dir, "room-edits", RoomB + ".json")));
    }

    [Fact]
    public void RoomEdits_BrokenFile_IsMovedAside_ThenStartsNew()
    {
        var file = Path.Combine(_dir, "room-edits", RoomA + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "[{ broken");
        var edits = new RoomEdits(() => _dir);
        edits.Add(RoomA, @"C:\W\a.cs", "Edit");
        Assert.Equal("[{ broken", File.ReadAllText(file + ".broken"));
        Assert.Single(new RoomEdits(() => _dir).For(RoomA));
    }

    [Fact]
    public void RoomEdits_LockedFile_IsNotOverwritten_AndReadAgainLater()
    {
        new RoomEdits(() => _dir).Add(RoomA, @"C:\W\a.cs", "Edit");
        var edits = new RoomEdits(() => _dir);
        using (new FileStream(Path.Combine(_dir, "room-edits", RoomA + ".json"), FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            Assert.Empty(edits.For(RoomA));
            Assert.Empty(edits.ByPath([RoomA]));
            edits.Add(RoomA, @"C:\W\b.cs", "Edit"); // 지난 기록을 모르므로 버린다
        }
        Assert.Equal([@"C:\W\a.cs"], edits.For(RoomA).Select(e => e.Path));
        edits.Add(RoomA, @"C:\W\c.cs", "Edit");
        Assert.Equal(2, new RoomEdits(() => _dir).For(RoomA).Count);
    }

    [Fact]
    public void RoomEdits_KeepsLatest()
    {
        var edits = new RoomEdits(() => _dir);
        var t = DateTimeOffset.Now;
        for (var i = 0; i < RoomEdits.Keep + 5; i++) edits.Add(RoomA, $@"C:\W\f{i}.cs", "Edit", t.AddSeconds(i));
        var kept = new RoomEdits(() => _dir).For(RoomA);
        Assert.Equal(RoomEdits.Keep, kept.Count);
        Assert.DoesNotContain(kept, e => e.Path.EndsWith(@"\f0.cs", StringComparison.Ordinal));
    }

    // ---- git 읽기 ----

    [Fact]
    public async Task Git_StatusDiff_UntrackedRenameKorean_HeadTime_LargeDiffCut()
    {
        var repo = TestGit.Init(Path.Combine(_dir, "repo"));
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\n");
        File.WriteAllText(Path.Combine(repo, "old.txt"), "keep\n");
        TestGit.Run(repo, "add", ".");
        TestGit.Run(repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "first");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\ntwo\n");
        TestGit.Run(repo, "mv", "old.txt", "new.txt");
        File.WriteAllText(Path.Combine(repo, "한글.md"), "새 파일\n");
        Directory.CreateDirectory(Path.Combine(repo, "sub"));
        File.WriteAllText(Path.Combine(repo, "sub", "s.txt"), "x");

        var git = new GitChanges();
        var status = await git.StatusAsync(Path.Combine(repo, "sub")); // 하위 폴더에서도 저장소 전체
        Assert.Null(status.Error);
        Assert.Equal(Path.GetFullPath(repo), status.Root, ignoreCase: true);
        Assert.True(status.HeadAt is { } head && DateTimeOffset.Now - head < TimeSpan.FromMinutes(5));
        var byPath = status.Entries.ToDictionary(e => e.Path);
        Assert.Equal(('M', false), (byPath["a.txt"].Shown, byPath["a.txt"].Staged));
        Assert.Equal(('R', true, "old.txt"), (byPath["new.txt"].Shown, byPath["new.txt"].Staged, byPath["new.txt"].OldPath));
        Assert.True(byPath["한글.md"].Untracked);
        Assert.True(byPath["sub/s.txt"].Untracked);

        var (diff, note) = await git.DiffAsync(status.Root!, byPath["a.txt"]);
        Assert.Null(note);
        Assert.Contains("\n+two", diff);
        var (fresh, freshNote) = await git.DiffAsync(status.Root!, byPath["한글.md"]);
        Assert.Equal("+새 파일\n+", fresh);
        Assert.Contains("새 파일", freshNote);

        // 큰 diff는 상한까지만 읽고 끊는다 (/self-review sub C7)
        File.WriteAllText(Path.Combine(repo, "a.txt"), string.Concat(Enumerable.Repeat("0123456789abcdef\n", GitChanges.MaxDiffChars / 8)));
        var (big, bigNote) = await git.DiffAsync(status.Root!, byPath["a.txt"]);
        Assert.Equal((GitChanges.MaxDiffChars, "앞부분만 보여요 (차이가 커요)."), (big!.Length, bigNote));

        Assert.Equal("git 저장소가 아니거나 git이 답하지 않았어요.", (await git.StatusAsync(Directory.CreateDirectory(Path.Combine(_dir, "plain")).FullName)).Error);
        Assert.Equal("git을 찾지 못했어요.", (await new GitChanges(Path.Combine(_dir, "no-git.exe")).StatusAsync(repo)).Error);
    }

    /// <summary>변경 탭은 저절로 도니, 저장소 설정에 적힌 프로그램이 돌면 안 된다. 막지 않은 git으로는 정말 도는지도 본다.</summary>
    [Theory]
    [InlineData("clean", false), InlineData("process", false), InlineData("textconv", true), InlineData("gpg", false), InlineData("ssh", true)]
    [InlineData("submodule", false), InlineData("submoduleDiff", true), InlineData("hook", true), InlineData("badName", false)]
    public async Task Git_DoesNotRunProgramsFromRepoConfig(string kind, bool byDiff)
    {
        var marker = Path.Combine(_dir, "ran.txt");
        string Program(string rest)
        {
            var file = Path.Combine(_dir, "hook.sh").Replace('\\', '/');
            File.WriteAllText(file, $"#!/bin/sh\necho ran >> '{marker.Replace('\\', '/')}'\n{rest}\n");
            return file;
        }
        void Commit(string dir) => TestGit.Run(dir, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "c");
        string Repo(string name)
        {
            var dir = TestGit.Init(Path.Combine(_dir, name));
            TestGit.Run(dir, "config", "core.autocrlf", "false");
            File.WriteAllText(Path.Combine(dir, "a.txt"), "one\n");
            File.WriteAllText(Path.Combine(dir, ".gitattributes"), "*.txt filter=x=y diff=x\n"); // 이름에 '='가 든 필터
            TestGit.Run(dir, "add", ".");
            Commit(dir);
            return dir;
        }
        var repo = Repo("repo");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two\n"); // 크기가 같아야 status가 내용(필터)까지 본다
        var path = "a.txt";
        string[] plain = byDiff ? ["diff", "HEAD"] : ["status", "--porcelain"];
        Action? again = null; // 한 번 돌면 상태가 바뀌는 경우
        switch (kind)
        {
            case "clean":
                TestGit.Run(repo, "config", "filter.x=y.clean", Program("cat"));
                TestGit.Run(repo, "config", "filter.x=y.required", "true");
                break;
            case "process":
                TestGit.Run(repo, "config", "filter.x=y.process", Program("exit 1"));
                break;
            case "textconv":
                TestGit.Run(repo, "config", "diff.x.textconv", Program("cat \"$1\""));
                break;
            case "gpg":
                var tree = TestGit.Output(repo, "rev-parse", "HEAD^{tree}").Trim();
                var signed = Path.Combine(_dir, "signed");
                File.WriteAllText(signed, $"tree {tree}\nauthor t <t@t> 1700000000 +0000\ncommitter t <t@t> 1700000000 +0000\ngpgsig -----BEGIN PGP SIGNATURE-----\n \n abc\n -----END PGP SIGNATURE-----\n\nm\n");
                TestGit.Run(repo, "update-ref", "HEAD", TestGit.Output(repo, "hash-object", "-t", "commit", "-w", signed).Trim());
                TestGit.Run(repo, "config", "log.showSignature", "true");
                TestGit.Run(repo, "config", "gpg.program", Program("exit 1"));
                plain = ["log", "-1", "--format=%ct"];
                break;
            case "ssh":
                var blob = TestGit.Output(repo, "rev-parse", "HEAD:a.txt").Trim();
                foreach (var (key, value) in new[] { ("core.repositoryformatversion", "1"), ("extensions.partialClone", "origin"), ("remote.origin.url", "ssh://x/y"), ("remote.origin.promisor", "true"), ("core.sshCommand", Program("exit 1")) })
                    TestGit.Run(repo, "config", key, value);
                var loose = Path.Combine(repo, ".git", "objects", blob[..2], blob[2..]);
                File.SetAttributes(loose, FileAttributes.Normal);
                File.Delete(loose);
                break;
            case "hook": // git diff는 시각만 바뀐 파일이 있으면 인덱스를 다시 쓴다
                Directory.CreateDirectory(Path.Combine(repo, ".git", "hooks"));
                File.Copy(Program(""), Path.Combine(repo, ".git", "hooks", "post-index-change"));
                var touched = DateTime.Now.AddHours(-1);
                again = () =>
                {
                    File.WriteAllText(Path.Combine(repo, "a.txt"), "two\n");
                    TestGit.Run(repo, "add", "a.txt");
                    File.WriteAllText(Path.Combine(repo, "a.txt"), "one\n"); // 올린 뒤 HEAD 내용으로 되돌림
                    File.SetLastWriteTime(Path.Combine(repo, ".gitattributes"), touched = touched.AddMinutes(1));
                };
                again();
                break;
            case "badName": // UTF-8이 아닌 바이트가 든 필터 이름
                File.WriteAllBytes(Path.Combine(repo, ".gitattributes"), Encoding.Latin1.GetBytes("*.txt filter=x\u00ff\n"));
                using (var config = new FileStream(Path.Combine(repo, ".git", "config"), FileMode.Append))
                    config.Write(Encoding.Latin1.GetBytes($"[filter \"x\u00ff\"]\n\tclean = {Program("cat")}\n"));
                break;
            default:
                var parent = Repo("parent");
                TestGit.Run(parent, "-c", "core.autocrlf=false", "-c", "protocol.file.allow=always", "submodule", "--quiet", "add", repo.Replace('\\', '/'), "sub");
                Commit(parent);
                var sub = Path.Combine(parent, "sub");
                File.WriteAllText(Path.Combine(sub, "a.txt"), "six\n");
                if (byDiff) // 가리키는 커밋이 바뀐 서브모듈을 diff.submodule=diff로 — 서브모듈 안에서 git diff가 돈다
                {
                    TestGit.Run(sub, "add", ".");
                    Commit(sub);
                    TestGit.Run(parent, "config", "diff.submodule", "diff");
                    TestGit.Run(sub, "config", "diff.x.textconv", Program("cat \"$1\""));
                }
                else TestGit.Run(sub, "config", "filter.x=y.clean", Program("cat"));
                (repo, path) = (parent, "sub");
                break;
        }
        File.Delete(marker);
        TestGit.Output(repo, plain);
        Assert.True(File.Exists(marker)); // 막지 않으면 정말 돈다
        again?.Invoke();
        File.Delete(marker);

        var git = new GitChanges();
        var status = await git.StatusAsync(repo);
        if (kind == "badName") // 이름을 그대로 옮기지 못해 끌 수도 없으니 읽지 않는다
        {
            Assert.Contains("읽을 수 없는 글자", status.Error);
            Assert.Contains("읽을 수 없는 글자", (await git.DiffAsync(status.Root!, new GitEntry(' ', 'M', path))).Note);
            Assert.False(File.Exists(marker));
            return;
        }
        Assert.Null(status.Error);
        Assert.False(File.Exists(marker));
        Assert.Equal(kind is "clean" or "process" ? ["x=y"] : Array.Empty<string>(), status.FiltersOff);
        Assert.Equal(kind == "submodule" ? [] : [path], status.Entries.Select(e => e.Path)); // 커밋이 바뀐 서브모듈은 나온다
        var (diff, note) = await git.DiffAsync(status.Root!, new GitEntry(' ', 'M', path));
        Assert.False(File.Exists(marker));
        if (kind is "clean" or "process" or "textconv" or "gpg") Assert.Contains("\n+two", diff);
        else if (kind == "submoduleDiff") Assert.Contains("+Subproject commit", diff);
        else if (kind == "ssh") Assert.Contains("git diff 실패", note);
        else if (kind == "hook") Assert.Equal((null, "보일 차이가 없어요 (모드만 바뀜 등)."), (diff, note));

        // 워크트리 정리의 git 읽기도 서명 확인 · 빠진 개체 받기를 하지 않는다
        if (kind is not ("gpg" or "ssh")) return;
        if (kind == "ssh") // 이름 바꿈을 가리려고 옛 내용을 읽는다
        {
            File.Move(Path.Combine(repo, "a.txt"), Path.Combine(repo, "b.txt"));
            TestGit.Run(repo, "add", "-A");
            TestGit.Output(repo, "status", "--porcelain");
            Assert.True(File.Exists(marker));
            File.Delete(marker);
        }
        await new WorktreeGit().StatusAsync(repo, default);
        await new WorktreeGit().WhyKeepHeadAsync(repo, default);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Git_HugeConfig_IsNotReadToTheEnd()
    {
        var repo = TestGit.Init(Path.Combine(_dir, "repo"));
        File.AppendAllText(Path.Combine(repo, ".git", "config"), $"[filter \"x\"]\n\tclean = {new string('a', GitChanges.MaxConfigChars)}\n");
        Assert.Equal("저장소의 git 설정이 너무 커서 변경을 보지 않았어요.", (await new GitChanges().StatusAsync(repo)).Error);
    }

    [Fact]
    public async Task Git_FileUnderLink_ContentIsNotShown()
    {
        var repo = TestGit.Init(Path.Combine(_dir, "repo"));
        Directory.CreateDirectory(Path.Combine(repo, "junc"));
        File.WriteAllText(Path.Combine(repo, "junc", "tracked.txt"), "inside\n");
        TestGit.Run(repo, "add", "-A");
        TestGit.Run(repo, "commit", "-q", "-m", "junc");
        Directory.Delete(Path.Combine(repo, "junc"), recursive: true);
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "outside")).FullName;
        foreach (var name in new[] { "tracked.txt", "new.txt" }) File.WriteAllText(Path.Combine(outside, name), "secret\n");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", Path.Combine(repo, "junc"), outside]) { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();
        var git = new GitChanges();
        var status = await git.StatusAsync(repo);
        Assert.Equal([("junc/new.txt", true), ("junc/tracked.txt", false)], status.Entries.Select(e => (e.Path, e.Untracked)).Order());
        foreach (var entry in status.Entries)
            Assert.Equal((null, "링크를 거치는 파일이라 내용을 보이지 않아요."), await git.DiffAsync(status.Root!, entry));
    }

    [Fact]
    public void FilterOverrides_RepoValuesReplacedByUserOnes()
    {
        static string Z(params string[] lines) => string.Concat(lines.Select(l => l.Split('|') is var p ? $"{p[0]}\0{p[1]}\n{p[2]}\0" : ""));
        string[] lfs = ["system|filter.lfs.clean|old", "global|filter.lfs.clean|git-lfs clean -- %f", "global|filter.lfs.process|git-lfs filter-process", "global|filter.lfs.required|true"];

        var (config, off) = GitChanges.FilterOverrides(Z(lfs)); // 저장소에 없으면 그대로
        Assert.Empty(config);
        Assert.Empty(off);

        // 저장소가 바꿔치기한 LFS는 사용자 것으로
        (config, off) = GitChanges.FilterOverrides(Z([.. lfs, "local|filter.lfs.clean|evil", "worktree|filter.lfs.process|evil", "local|filter.lfs.required|false"]));
        Assert.Equal([("filter.lfs.clean", "git-lfs clean -- %f"), ("filter.lfs.process", "git-lfs filter-process"), ("filter.lfs.required", "true")], config);
        Assert.Empty(off);

        // 저장소에만 있는 필터 · 사용자 설정에 clean만 있는데 저장소가 process를 더한 필터는 끈다. 점 · 줄바꿈 든 값, 이름만 적은 설정도
        (config, off) = GitChanges.FilterOverrides(Z("local|filter.a.b.clean|x\ny", "global|filter.c.clean|mine", "global|filter.c.required|true", "local|filter.c.process|evil") + "local\0filter.d.required\0");
        Assert.Equal([("filter.a.b.clean", ""), ("filter.a.b.required", "false"), ("filter.c.process", ""), ("filter.c.required", "false"), ("filter.d.required", "false")], config);
        Assert.Equal(["a.b", "c"], off);

        // git-lfs는 저장소 설정의 lfs.extension.*에 적힌 명령을 돌린다 (키의 대소문자를 가리지 않음) — 그런 저장소에서는 사용자 것도 끈다
        (config, off) = GitChanges.FilterOverrides(Z([.. lfs, "global|filter.mine.clean|mine", "local|lfs.Extension.evil.clean|evil"]));
        Assert.Equal([("filter.lfs.clean", ""), ("filter.lfs.process", ""), ("filter.lfs.required", "false")], config);
        Assert.Equal(["lfs"], off);
        (config, _) = GitChanges.FilterOverrides(Z([.. lfs, "local|lfs.url|https://x/y", "global|lfs.extension.mine.clean|mine"])); // 다른 LFS 설정 · 사용자 확장은 그대로
        Assert.Empty(config);
    }

    // ---- 출처 판정 (/self-review sub C1) ----

    [Fact]
    public void Origin_LatestRecordAfterHead_Wins()
    {
        var root = @"C:\Repo";
        var head = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        var staged = new GitEntry('M', ' ', "core.cs");
        var names = new Dictionary<string, string> { [RoomB] = "옆 방" };
        IReadOnlyDictionary<string, IReadOnlyList<(string, RoomEdit)>> By(params (string Room, DateTimeOffset At)[] hits) =>
            new Dictionary<string, IReadOnlyList<(string, RoomEdit)>>(StringComparer.OrdinalIgnoreCase)
            {
                [@"C:\Repo\core.cs"] = [.. hits.OrderByDescending(h => h.At).Select(h => (h.Room, new RoomEdit(@"C:\Repo\core.cs", h.At, "Edit")))],
            };
        Pages.ChangeOrigin O(DateTimeOffset? headAt, params (string, DateTimeOffset)[] hits) => Pages.RoomModel.Origin(RoomA, root, headAt, staged, By(hits), names).Origin;

        // 이 방이 지난 커밋 전에 고친 파일을 오늘 다른 세션이 Bash로 고쳐 올림 → 이 방 아님 (계기 사고)
        Assert.Equal(Pages.ChangeOrigin.Unknown, O(head, (RoomA, head.AddDays(-7))));
        // 이 방이 예전에 고쳤어도 커밋 뒤 마지막 기록이 다른 방이면 다른 방
        Assert.Equal(Pages.ChangeOrigin.Other, O(head, (RoomA, head.AddMinutes(5)), (RoomB, head.AddMinutes(10))));
        Assert.Equal(Pages.ChangeOrigin.Mine, O(head, (RoomB, head.AddMinutes(5)), (RoomA, head.AddMinutes(10))));
        // 커밋이 없는 새 저장소면 기록 전부로
        Assert.Equal(Pages.ChangeOrigin.Mine, O(null, (RoomA, head.AddDays(-7))));
    }

    // ---- 말 끝 알림 줄 (RoomHub) ----

    [Fact]
    public async Task RepoNote_AppendsLine_SkipsSlash_NeverBlocks()
    {
        Func<string, CancellationToken, Task<string?>> line = (_, _) => Task.FromResult<string?>(RepoPeers.Marker + "알림");
        Assert.Equal("고쳐줘\n\n" + RepoPeers.Marker + "알림", await RoomHub.WithRepoNoteAsync(line, RoomA, "고쳐줘\n", TimeSpan.FromSeconds(2), default));
        Assert.Equal("/compact", await RoomHub.WithRepoNoteAsync(line, RoomA, "/compact", TimeSpan.FromSeconds(2), default));
        Assert.Equal(" \n/review x", await RoomHub.WithRepoNoteAsync(line, RoomA, " \n/review x", TimeSpan.FromSeconds(2), default)); // 앞 공백 뒤 '/'도 명령 (C5)
        Assert.Equal("말", await RoomHub.WithRepoNoteAsync((_, _) => Task.FromResult<string?>(null), RoomA, "말", TimeSpan.FromSeconds(2), default));
        // 던지거나(C2) 오래 걸리면(C3) 말만
        Assert.Equal("말", await RoomHub.WithRepoNoteAsync((_, _) => throw new ArgumentException("x"), RoomA, "말", TimeSpan.FromSeconds(2), default));
        var started = DateTimeOffset.Now;
        Assert.Equal("말", await RoomHub.WithRepoNoteAsync(async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return "늦음"; }, RoomA, "말",
            TimeSpan.FromMilliseconds(200), default));
        Assert.True(DateTimeOffset.Now - started < TimeSpan.FromSeconds(5));
        // 실행이 이미 취소됐어도 예외 없이 말만 (취소는 실행이 처리)
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Equal("말", await RoomHub.WithRepoNoteAsync((_, ct) => Task.FromCanceled<string?>(ct), RoomA, "말", TimeSpan.FromSeconds(2), cancelled.Token));
    }

    [Fact]
    public void Git_ParsePorcelain()
    {
        var entries = GitChanges.Parse(" M a.txt\0R  new.txt\0old.txt\0?? 새.md\0A  b.txt\0");
        Assert.Equal(["a.txt", "new.txt", "새.md", "b.txt"], entries.Select(e => e.Path));
        Assert.Equal([false, true, false, true], entries.Select(e => e.Staged));
        Assert.Equal("old.txt", entries[1].OldPath);
    }

    // ---- 같은 저장소 다른 방 ----

    private static Room R(string id, string ws, string? title = null, DateTimeOffset? deleted = null) =>
        new() { Id = id, SessionId = id, Workspace = ws, Level = PermissionLevel.Command, Model = "opus", CreatedAt = DateTimeOffset.Now, Title = title,
            DeletedAt = deleted };

    [Fact]
    public void Peers_SameRoot_NamesAndLine()
    {
        var me = R("111111111111", "ws");
        var sameSub = R("222222222222", "ws-sub", "다른 방");
        var otherRepo = R("333333333333", "elsewhere", "남의 저장소");
        var trashed = R("444444444444", "ws", "지운 방", deleted: DateTimeOffset.Now);
        var resting = R("555555555555", "ws", "쉬는 방");
        var all = new[] { me, sameSub, otherRepo, trashed, resting };
        var roots = new Dictionary<string, string?> { ["ws"] = @"C:\Repo", ["ws-sub"] = @"c:\repo", ["elsewhere"] = @"C:\Other" };
        var activity = new Dictionary<string, RoomActivity> { [sameSub.Id] = RoomActivity.Busy, [resting.Id] = RoomActivity.Idle };

        var peers = RepoPeers.Find(me, all, r => roots.GetValueOrDefault(r.Workspace), id => activity.GetValueOrDefault(id));
        Assert.Equal(["다른 방", "쉬는 방"], peers.Select(p => p.Name));
        Assert.Equal([true, false], peers.Select(p => p.Working));

        var line = RepoPeers.Line(@"C:\Repo", peers)!;
        Assert.StartsWith(RepoPeers.Marker, line);
        Assert.Contains("'다른 방'", line);
        Assert.DoesNotContain("쉬는 방", line); // 쉬는 방은 넣지 않음 (결정 "다른 방이 작업 중일 때만")
        Assert.Null(RepoPeers.Line(@"C:\Repo", [peers[1]]));
        Assert.Empty(RepoPeers.Find(R("777777777777", "none"), all, r => roots.GetValueOrDefault(r.Workspace), _ => RoomActivity.Busy));
    }

    [Fact]
    public void Attachments_Split_DropsRepoLine_KeepsAttachments()
    {
        var text = "고쳐줘\n[첨부] C:\\a\\x.png\n\n" + RepoPeers.Marker + "같은 git 저장소(C:\\r)에서 다른 방 'B'이(가) 작업 중입니다 — …";
        var (body, paths) = Attachments.Split(text);
        Assert.Equal(("고쳐줘", 1), (body, paths.Count));
        Assert.Equal("고쳐줘", Attachments.WithoutLines("고쳐줘\n\n" + RepoPeers.Marker + "…"));
        Assert.Equal("본문 속 [같은 저장소] 글은 그대로", Attachments.WithoutLines("본문 속 [같은 저장소] 글은 그대로"));
    }
}

/// <summary>실제 앱: 변경 탭 · diff · 같은 저장소 판정 (작업 폴더를 임시 git 저장소로).</summary>
public sealed class ChangesPageTests(ChatApp app) : IClassFixture<ChatApp>
{
    [Fact]
    public async Task ChangesTab_OriginsDiffAndPathGuard()
    {
        var ws = Path.Combine(app.Dir, "ws");
        TestGit.Init(ws);
        File.WriteAllText(Path.Combine(ws, "mine.txt"), "a\n");
        File.WriteAllText(Path.Combine(ws, "theirs.txt"), "a\n");
        TestGit.Run(ws, "add", ".");
        TestGit.Run(ws, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "first");
        File.WriteAllText(Path.Combine(ws, "mine.txt"), "a\nb\n");
        File.WriteAllText(Path.Combine(ws, "theirs.txt"), "a\nc\n");
        TestGit.Run(ws, "add", "theirs.txt"); // 다른 방이 올려 둔 인덱스
        File.WriteAllText(Path.Combine(ws, "bash.txt"), "x\n");

        var me = app.Room("변경 탭");
        var other = app.Room("옆 방");
        var edits = app.Services.GetRequiredService<RoomEdits>();
        edits.Add(me.Id, Path.Combine(ws, "mine.txt"), "Edit");
        edits.Add(other.Id, Path.Combine(ws, "theirs.txt"), "Edit");

        using var client = new AppClient(app);
        async Task<ChangesJson> Changes() => await client.GetAsync<ChangesJson>($"/Room/{me.Id}?handler=ChangesJson");
        var changes = await Changes();
        Assert.Equal((1, 1, 1, 1), (changes.Mine, changes.Other, changes.Unknown, changes.StagedNotMineCount));
        var theirs = Assert.Single(changes.StagedNotMine);
        Assert.Equal(("theirs.txt", "옆 방"), (theirs.Path, theirs.OtherName));

        var diff = await client.GetAsync<ChangeDiffJson>($"/Room/{me.Id}?handler=ChangeDiffJson&path=mine.txt");
        Assert.Equal("+b", Assert.Single(diff.Lines, l => l.Kind == DiffKind.Add).Text);
        // 변경 목록에 없는 경로는 읽지 않는다
        foreach (var bad in new[] { "../../secret.txt", "mine.txt.bak", Path.Combine(ws, "mine.txt") })
            Assert.Equal(HttpStatusCode.NotFound, (await client.Http.GetAsync($"/Room/{me.Id}?handler=ChangeDiffJson&path={Uri.EscapeDataString(bad)}")).StatusCode);

        var peers = JsonNode.Parse(await client.Http.GetStringAsync($"/Room/{me.Id}?handler=RepoPeers"))!["working"]!.AsArray();
        Assert.Empty(peers); // 옆 방은 쉬는 중

        Assert.Null(changes.FilterNote);
        TestGit.Run(ws, "config", "filter.mine.clean", "cat");
        Assert.Contains("이 저장소의 필터(mine)를 끄고 봐요.", (await Changes()).FilterNote);
        File.AppendAllText(Path.Combine(ws, ".git", "config"), "[filter \"\"]\n\tclean = cat\n");
        Assert.Contains("이 저장소의 필터(이름 없음, mine)를 끄고 봐요.", (await Changes()).FilterNote);
    }
}

/// <summary>시험용 git 실행 (user.name 등은 명령마다 -c로).</summary>
internal static class TestGit
{
    public static string Init(string dir)
    {
        Directory.CreateDirectory(dir);
        Run(dir, "init", "-q");
        return dir;
    }

    public static void Run(string dir, params string[] args)
    {
        var (exit, _, err) = Start(dir, args);
        Assert.True(exit == 0, $"git {string.Join(' ', args)}: {err}");
    }

    /// <summary>표준 출력 (실패해도 — 프로그램이 도는지만 볼 때도 쓴다).</summary>
    public static string Output(string dir, params string[] args) => Start(dir, args).Output;

    private static (int Exit, string Output, string Error) Start(string dir, string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output, err);
    }

    /// <summary>.git 안 읽기 전용 파일까지 지운다.</summary>
    public static void Delete(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
