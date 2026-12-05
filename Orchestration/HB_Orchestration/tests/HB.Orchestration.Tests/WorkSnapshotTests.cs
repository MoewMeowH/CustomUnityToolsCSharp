using System.Security.Cryptography;
using System.Text;
using HB.Orchestration.Agents.Work;
using HB.Orchestration.Tests.Fakes;

namespace HB.Orchestration.Tests;

/// <summary>스냅샷(8) · 메타데이터 감시(9) · 되돌리기(12 · 16) · 만료 정리(13) · git 격리(17).</summary>
[Collection(WorkSerial.Name)]
public sealed class WorkSnapshotTests
{
    private static string IndexHash(GitRepo repo) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(repo.Path(".git/index"))));

    private static GitRepo Base()
    {
        var repo = new GitRepo();
        repo.Put("keep.txt", "keep\n");
        repo.Put("mod.txt", "before\n");
        repo.Put("del.txt", "delete me\n");
        repo.Put(".gitignore", "ignored/\n*.log\n");
        repo.Commit();
        return repo;
    }

    [Fact]
    public async Task Snapshot_captures_changes_without_touching_user_index_or_head()
    {
        using var repo = Base();
        using var fake = new WorkFake(repo);
        var head = repo.Git("rev-parse", "HEAD");
        var index = IndexHash(repo);
        var (meta, runDir, names) = await fake.RunAsync(() =>
        {
            repo.Put("mod.txt", "after\n");
            File.Delete(repo.Path("del.txt"));
            repo.Put("new/added.txt", "new\n");
            repo.Put("ignored/x.txt", "secret\n");
            repo.Put("a.log", "log\n");
        });
        Assert.Equal(["A new/added.txt", "D del.txt", "M mod.txt"], names.Order());
        Assert.Equal(head, repo.Git("rev-parse", "HEAD"));
        Assert.Equal(index, IndexHash(repo));
        Assert.False(meta.GitTampered);
        Assert.Contains("+after", File.ReadAllText(Path.Combine(runDir, "work.diff")));
        Assert.True(meta.AddedCreatedUtc!.ContainsKey("new/added.txt"));
        Assert.Equal(["mod.txt", "new/added.txt"], meta.AfterRawSha256!.Keys.Order());
        Assert.Equal("", repo.Git("for-each-ref", "refs/heads", "--format=%(refname)").Replace("refs/heads/master", "").Replace("refs/heads/main", "").Trim());
        Assert.NotEmpty(repo.Git("for-each-ref", $"refs/hb-work/{meta.RunId}"));
    }

    [Fact]
    public async Task Untracked_files_before_run_are_counted_and_unchanged_untracked_stays_out_of_diff()
    {
        using var repo = Base();
        repo.Put("untracked.bin", new string('x', 5000));
        using var fake = new WorkFake(repo);
        var (meta, _, names) = await fake.RunAsync(() => repo.Put("mod.txt", "after\n"));
        Assert.Equal(["M mod.txt"], names);
        Assert.True(meta.UntrackedBytesAdded >= 5000);
    }

    [Fact]
    public async Task Sub_workdir_still_snapshots_whole_room_root()
    {
        using var repo = Base();
        Directory.CreateDirectory(repo.Path("sub"));
        using var fake = new WorkFake(repo);
        var (_, _, names) = await fake.RunAsync(() => { repo.Put("sub/x.txt", "x\n"); repo.Put("keep.txt", "other edit\n"); }, workdir: "sub");
        Assert.Equal(["A sub/x.txt", "M keep.txt"], names.Order());
    }

    [Fact]
    public async Task Repo_without_head_and_room_root_inside_repo()
    {
        using var empty = new GitRepo();
        using (var fake = new WorkFake(empty))
        {
            var (meta, _, names) = await fake.RunAsync(() => empty.Put("first.txt", "1\n"));
            Assert.True(meta.IsGit);
            Assert.Equal(["A first.txt"], names);
            Assert.Contains("되돌림", await fake.RevertAsync(meta));
            Assert.False(File.Exists(empty.Path("first.txt")));
        }

        using var repo = Base();
        repo.Put("room/in.txt", "in\n");
        repo.Commit("room");
        using var roomFake = new WorkFake(repo);
        var (roomMeta, _, roomNames) = await roomFake.RunAsync(() => { repo.Put("room/in.txt", "changed\n"); repo.Put("keep.txt", "outside room\n"); }, roomRoot: repo.Path("room"));
        Assert.Equal("room", roomMeta.Scope);
        Assert.Equal(["M room/in.txt"], roomNames);   // 방 루트 밖 변경은 범위 밖
    }

    [Fact]
    public async Task Non_repo_runs_without_snapshot_and_workdir_repo_is_detected()
    {
        using var plain = new GitRepo(init: false);
        Directory.CreateDirectory(plain.Path("inner"));
        var root = WorkPaths.RealPath(plain.Root);
        var none = await WorkSnapshot.DetectAsync(root, root, CancellationToken.None);
        Assert.False(none.IsGit);
        Assert.Null(none.Error);

        GitRepo.GitIn(plain.Path("inner"), "init", "-q");
        var inner = await WorkSnapshot.DetectAsync(root, WorkPaths.RealPath(plain.Path("inner")), CancellationToken.None);
        Assert.True(inner.IsGit);
        Assert.Equal("", inner.Scope);
        Assert.Contains("workdir 저장소만", inner.Note);
    }

    [Fact]
    public async Task Same_size_edit_within_a_second_is_caught()
    {
        using var repo = Base();
        using var fake = new WorkFake(repo);
        var (_, _, names) = await fake.RunAsync(() => repo.Put("mod.txt", "BEFORE\n"));
        Assert.Equal(["M mod.txt"], names);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("index")]
    [InlineData("ref")]
    public async Task Tampering_is_detected_and_blocks_revert(string what)
    {
        using var repo = Base();
        using var fake = new WorkFake(repo);
        var (meta, _, _) = await fake.RunAsync(() =>
        {
            repo.Put("mod.txt", "after\n");
            switch (what)
            {
                case "head": repo.Put("keep.txt", "c\n"); repo.Commit("sneak"); break;
                case "index": repo.Git("add", "mod.txt"); break;
                case "ref":
                    var refs = repo.Git("for-each-ref", "refs/hb-work", "--format=%(refname)");
                    repo.Git("update-ref", refs.Split('\n')[0].Trim(), repo.Git("rev-parse", "HEAD"));
                    break;
            }
        });
        Assert.True(meta.GitTampered);
        Assert.Contains("work_revert 불가", await fake.RevertAsync(meta));
        Assert.Equal("after\n", repo.Read("mod.txt"));   // 자동 복구 없음
    }

    [Fact]
    public async Task Revert_restores_and_keeps_conflicts_until_resolved()
    {
        using var repo = Base();
        var index = IndexHash(repo);
        using var fake = new WorkFake(repo);
        var (meta, runDir, _) = await fake.RunAsync(() =>
        {
            repo.Put("mod.txt", "after\n");
            File.Delete(repo.Path("del.txt"));
            repo.Put("new.txt", "new\n");
            repo.Put("keep.txt", "run edit\n");
        });
        repo.Put("keep.txt", "user edit after run\n");   // 그 뒤 고친 파일

        var first = await fake.RevertAsync(meta);
        Assert.Contains("일부만", first);
        Assert.Contains("keep.txt", first);
        Assert.Equal("before\n", repo.Read("mod.txt"));
        Assert.Equal("delete me\n", repo.Read("del.txt"));
        Assert.False(File.Exists(repo.Path("new.txt")));
        Assert.Equal("user edit after run\n", repo.Read("keep.txt"));
        Assert.NotEmpty(repo.Git("for-each-ref", $"refs/hb-work/{meta.RunId}"));
        Assert.Equal(index, IndexHash(repo));

        repo.Put("keep.txt", "keep\n");                   // 사용자가 충돌을 풀었다 (원래대로)
        var meta2 = WorkRecords.ReadMeta(runDir)!;
        Assert.Equal(WorkMeta.PartiallyReverted, meta2.State);
        var second = await fake.RevertAsync(meta2);
        Assert.Contains("모두 되돌림", second);
        Assert.Contains("이미 원래대로", second);
        Assert.Empty(repo.Git("for-each-ref", $"refs/hb-work/{meta.RunId}"));
        Assert.Equal(2, System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(runDir, "revert.json"))).RootElement.GetArrayLength());
        Assert.Contains("이미 되돌린", await fake.RevertAsync(WorkRecords.ReadMeta(runDir)!));
    }

    [Fact]
    public async Task Revert_keeps_crlf_bytes_with_autocrlf()
    {
        using var repo = new GitRepo();
        repo.Git("config", "core.autocrlf", "true");
        repo.PutBytes("crlf.txt", Encoding.UTF8.GetBytes("a\r\nb\r\n"));
        repo.Commit();
        var original = File.ReadAllBytes(repo.Path("crlf.txt"));
        using var fake = new WorkFake(repo);
        var (meta, _, _) = await fake.RunAsync(() => repo.PutBytes("crlf.txt", Encoding.UTF8.GetBytes("a\r\nchanged\r\n")));
        Assert.Contains("모두 되돌림", await fake.RevertAsync(meta));
        Assert.Equal(original, File.ReadAllBytes(repo.Path("crlf.txt")));
    }

    [Fact]
    public async Task Revert_restores_worktree_eol_recorded_before_run()
    {
        using var repo = new GitRepo();
        repo.Git("config", "core.autocrlf", "true");   // checkout 모양은 CRLF — 작업 트리 LF 파일이 CRLF로 돌아오면 안 됨
        repo.PutBytes("lf.txt", "a\nb\n"u8.ToArray());
        repo.PutBytes("gone.txt", "g\nh\n"u8.ToArray());
        repo.PutBytes("crlf.txt", "c\r\nd\r\n"u8.ToArray());
        repo.Commit();
        repo.PutBytes("untracked.txt", "u\nv\n"u8.ToArray());
        using var fake = new WorkFake(repo);
        var (meta, _, _) = await fake.RunAsync(() =>
        {
            repo.PutBytes("lf.txt", "a\nchanged\n"u8.ToArray());
            File.Delete(repo.Path("gone.txt"));
            repo.PutBytes("crlf.txt", "c\r\nchanged\r\n"u8.ToArray());
            repo.PutBytes("untracked.txt", "u\nchanged\n"u8.ToArray());
        });
        var result = await fake.RevertAsync(meta);
        Assert.Contains("모두 되돌림", result);
        Assert.DoesNotContain("checkout 모양", result);
        Assert.Equal("a\nb\n"u8.ToArray(), File.ReadAllBytes(repo.Path("lf.txt")));
        Assert.Equal("g\nh\n"u8.ToArray(), File.ReadAllBytes(repo.Path("gone.txt")));
        Assert.Equal("c\r\nd\r\n"u8.ToArray(), File.ReadAllBytes(repo.Path("crlf.txt")));
        Assert.Equal("u\nv\n"u8.ToArray(), File.ReadAllBytes(repo.Path("untracked.txt")));
    }

    [Fact]
    public async Task Revert_restores_crlf_worktree_when_checkout_is_lf()
    {
        using var repo = new GitRepo();
        repo.Git("config", "core.autocrlf", "input");   // checkout 모양은 LF — 작업 트리 CRLF 파일이 LF로 돌아오면 안 됨
        repo.PutBytes("crlf.txt", "c\r\nd\r\n"u8.ToArray());
        repo.Commit();
        using var fake = new WorkFake(repo);
        var (meta, _, _) = await fake.RunAsync(() => repo.PutBytes("crlf.txt", "c\r\nchanged\r\n"u8.ToArray()));
        var result = await fake.RevertAsync(meta);
        Assert.Contains("모두 되돌림", result);
        Assert.DoesNotContain("checkout 모양", result);
        Assert.Equal("c\r\nd\r\n"u8.ToArray(), File.ReadAllBytes(repo.Path("crlf.txt")));
    }

    [Fact]
    public async Task Revert_reports_mixed_eol_and_runs_without_eol_record()
    {
        using var repo = new GitRepo();
        repo.Git("config", "core.autocrlf", "false");
        repo.PutBytes("mixed.txt", "a\r\nb\n"u8.ToArray());
        repo.PutBytes("lf.txt", "x\n"u8.ToArray());
        repo.Commit();
        using var fake = new WorkFake(repo);
        var (meta, _, _) = await fake.RunAsync(() => repo.PutBytes("mixed.txt", "a\r\nchanged\n"u8.ToArray()));
        var result = await fake.RevertAsync(meta);
        Assert.Contains("모두 되돌림", result);
        Assert.Contains("- mixed.txt — 실행 전 줄 끝이 섞여 있던 파일 — git checkout 모양으로 씀", result);
        Assert.Equal("a\r\nb\n"u8.ToArray(), File.ReadAllBytes(repo.Path("mixed.txt")));

        // 줄 끝 기록이 없는 실행(이 기능 전 기록)도 checkout 모양으로 되돌린다.
        var (old, oldDir, _) = await fake.RunAsync(() => repo.PutBytes("lf.txt", "y\n"u8.ToArray()));
        File.Delete(Path.Combine(oldDir, WorkSnapshot.EolFileName));
        Assert.Contains("모두 되돌림", await fake.RevertAsync(old));
        Assert.Equal("x\n"u8.ToArray(), File.ReadAllBytes(repo.Path("lf.txt")));
    }

    [Fact]
    public async Task Revert_rejects_other_room_bad_id_and_ref_mismatch()
    {
        using var repo = Base();
        using var fake = new WorkFake(repo);
        var (meta, runDir, _) = await fake.RunAsync(() => repo.Put("mod.txt", "after\n"));
        Assert.Contains("다른 방", await fake.RevertAsync(meta, roomId: "someone-else"));
        Assert.Contains("형식", await new WorkReverter(fake.Data).RevertCoreAsync(fake.RoomId, meta.RoomRoot, "../x", CancellationToken.None));

        WorkRecords.WriteMeta(runDir, meta with { State = WorkMeta.Running });
        Assert.Contains("running", await fake.RevertAsync(meta));
        WorkRecords.WriteMeta(runDir, meta);

        repo.Git("update-ref", $"refs/hb-work/{meta.RunId}/after", repo.Git("rev-parse", "HEAD"));
        Assert.Contains("기록의 커밋과 다릅니다", await fake.RevertAsync(meta));
        Assert.Equal("after\n", repo.Read("mod.txt"));
    }

    [Fact]
    public async Task Revert_skips_submodule_and_handles_file_to_folder()
    {
        using var repo = Base();
        using var fake = new WorkFake(repo);
        var (meta, _, _) = await fake.RunAsync(() =>
        {
            Directory.CreateDirectory(repo.Path("nested"));
            GitRepo.GitIn(repo.Path("nested"), "init", "-q");
            File.WriteAllText(repo.Path("nested/n.txt"), "n");
            GitRepo.GitIn(repo.Path("nested"), "add", "-A");
            GitRepo.GitIn(repo.Path("nested"), "-c", "commit.gpgSign=false", "commit", "-qm", "n");
            File.Delete(repo.Path("mod.txt"));
            repo.Put("mod.txt/inside.txt", "now a folder\n");   // 파일 → 폴더
        });
        var text = await fake.RevertAsync(meta);
        Assert.Contains("서브모듈", text);
        Assert.Equal("before\n", repo.Read("mod.txt"));
        Assert.Contains("모두 되돌림", text);                  // 보장 밖은 충돌로 세지 않는다
    }

    [Fact]
    public async Task Revert_edge_cases_case_rename_readonly_gitignore_and_junction()
    {
        using var repo = Base();
        repo.Put("Foo.cs", "class Foo {}\n");
        repo.Put("ro.txt", "ro\n");
        repo.Put("dir/inner.txt", "inner\n");
        repo.Commit("more");
        repo.Put("was-ignored.log", "user's old log\n");     // 실행 전부터 있던 무시 파일
        var outside = Directory.CreateTempSubdirectory("hb-work-outside-").FullName;
        try
        {
            using var fake = new WorkFake(repo);
            var (meta, _, _) = await fake.RunAsync(() =>
            {
                File.Move(repo.Path("Foo.cs"), repo.Path("foo.cs.tmp"));
                File.Move(repo.Path("foo.cs.tmp"), repo.Path("foo.cs"));
                File.WriteAllText(repo.Path("foo.cs"), "class foo {}\n");
                repo.Put("ro.txt", "ro changed\n");
                repo.Put(".gitignore", "ignored/\n");           // *.log 무시를 풀어 옛 파일이 새로 잡힌다
                repo.Put("dir/inner.txt", "changed inner\n");
            });
            File.SetAttributes(repo.Path("ro.txt"), FileAttributes.ReadOnly);
            // 실행 뒤 dir를 바깥을 가리키는 정션으로 바꿔치기
            Directory.Delete(repo.Path("dir"), recursive: true);
            File.WriteAllText(Path.Combine(outside, "inner.txt"), "outside\n");
            GitRepo.Junction(repo.Path("dir"), outside);

            var text = await fake.RevertAsync(meta);
            Assert.Contains("Foo.cs", text);
            Assert.Equal("class Foo {}\n", repo.Read("Foo.cs"));
            Assert.Equal("Foo.cs", Path.GetFileName(Directory.GetFiles(repo.Root, "foo.cs").Single()));
            Assert.Contains("읽기 전용", text);
            Assert.Equal("ro changed\n", repo.Read("ro.txt"));
            Assert.Contains("실행 전부터 있던 파일일 수 있음", text);
            Assert.Equal("user's old log\n", repo.Read("was-ignored.log"));
            Assert.Contains("링크 · 정션", text);
            Assert.Equal("outside\n", File.ReadAllText(Path.Combine(outside, "inner.txt")));
            Assert.Equal("ignored/\n*.log\n", repo.Read(".gitignore"));
            Assert.Contains("일부만", text);
        }
        finally
        {
            File.SetAttributes(repo.Path("ro.txt"), FileAttributes.Normal);
            GitRepo.DeleteTree(outside);
        }
    }

    /// <summary>
    /// 폴더 이름의 대소문자만 바꾼 실행: git은 지움+새 파일 쌍으로 보지 않는다 — ignorecase=true(Windows 기본)면 같은 경로의 수정(내용만 되돌림),
    /// false면 수정+새 파일이라 '대소문자만 다른 경로가 여럿' 충돌로 남긴다. 어느 쪽도 덮어 잃지 않는다.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Folder_case_rename_never_loses_content(bool ignoreCase)
    {
        using var repo = Base();
        repo.Git("config", "core.ignorecase", ignoreCase ? "true" : "false");
        repo.Put("Dir/a.txt", "a\n");
        repo.Commit("dir");
        using var fake = new WorkFake(repo);
        var (meta, _, _) = await fake.RunAsync(() =>
        {
            Directory.Move(repo.Path("Dir"), repo.Path("dir-tmp"));
            Directory.Move(repo.Path("dir-tmp"), repo.Path("dir"));
            File.WriteAllText(repo.Path("dir/a.txt"), "changed\n");
        });
        var text = await fake.RevertAsync(meta);
        if (ignoreCase)
        {
            Assert.Contains("모두 되돌림", text);
            Assert.Equal("a\n", repo.Read("dir/a.txt"));
        }
        else
        {
            Assert.Contains("대소문자만 다른 경로가 여럿", text);
            Assert.Equal("changed\n", repo.Read("dir/a.txt"));
        }
        Assert.Empty(Directory.GetFiles(repo.Path("dir"), "*.hb-revert-*"));
    }

    [Fact]
    public async Task Git_config_or_hook_change_stops_filtered_git()
    {
        using var repo = Base();
        using var fake = new WorkFake(repo);
        var config = await Assert.ThrowsAsync<InvalidOperationException>(() => fake.RunAsync(() => repo.Git("config", "filter.evil.clean", "evil-command")));
        Assert.Contains("git 설정 · 훅", config.Message);
        var hook = await Assert.ThrowsAsync<InvalidOperationException>(() => fake.RunAsync(() => repo.Put(".git/hooks/pre-commit", "#!/bin/sh\n")));
        Assert.Contains("git 설정 · 훅", hook.Message);

        // 실행 뒤 설정이 바뀌어도 되돌리기(cat-file --filters)를 돌리지 않는다
        repo.Git("config", "--unset", "filter.evil.clean");
        File.Delete(repo.Path(".git/hooks/pre-commit"));
        var (meta, _, _) = await fake.RunAsync(() => repo.Put("mod.txt", "after\n"));
        repo.Git("config", "filter.evil.smudge", "evil-command");
        Assert.Contains("git 설정 · 훅이 실행 전과 다름", await fake.RevertAsync(meta));
        Assert.Equal("after\n", repo.Read("mod.txt"));
    }

    [Fact]
    public async Task Git_runner_reports_stdout_sink_failure()
    {
        using var repo = Base();
        var r = await GitRunner.RunAsync(repo.Root, ["cat-file", "-p", "HEAD"], null, new FailingStream(), TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Contains("stdout 복사 실패", r.StderrTail);
    }

    private sealed class FailingStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("disk full");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new IOException("disk full");
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("disk full");
    }

    [Fact]
    public async Task Gitattributes_change_is_restored_first()
    {
        using var repo = new GitRepo();
        repo.Put(".gitattributes", "*.txt text eol=crlf\n");
        repo.Put("a.txt", "x\n");
        repo.Commit();
        File.Delete(repo.Path("a.txt"));
        repo.Git("checkout", "--", "a.txt");                       // 작업 트리를 checkout 모양(CRLF)으로
        var original = File.ReadAllBytes(repo.Path("a.txt"));
        Assert.Equal("x\r\n"u8.ToArray(), original);
        using var fake = new WorkFake(repo);
        var (meta, _, _) = await fake.RunAsync(() =>
        {
            repo.Put(".gitattributes", "*.txt -text\n");
            repo.PutBytes("a.txt", Encoding.UTF8.GetBytes("y\n"));
        });
        Assert.Contains("모두 되돌림", await fake.RevertAsync(meta));
        Assert.Equal(original, File.ReadAllBytes(repo.Path("a.txt")));
    }

    [Fact]
    public async Task Cleanup_removes_only_expired_runs_of_same_target()
    {
        using var repo = Base();
        using var fake = new WorkFake(repo);
        var (old, oldDir, _) = await fake.RunAsync(() => repo.Put("mod.txt", "a\n"));
        var (fresh, freshDir, _) = await fake.RunAsync(() => repo.Put("mod.txt", "b\n"));
        // 서버가 죽어 running으로 남은 기록도 지운다 (잠금을 잡고 정리하므로 다른 running은 살아 있지 않다)
        WorkRecords.WriteMeta(oldDir, old with { CreatedAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromDays(15), State = WorkMeta.Running });
        var otherDir = WorkRecords.RunDir(fake.Data, @"C:\elsewhere", "9999999999");
        Directory.CreateDirectory(otherDir);
        WorkRecords.WriteMeta(otherDir, old with { RunId = "9999999999", LockTarget = @"C:\elsewhere", CreatedAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromDays(30) });
        repo.Git("update-ref", "refs/hb-work/user-made/before", repo.Git("rev-parse", "HEAD"));

        var warnings = await WorkRecords.CleanupExpiredAsync(fake.Data, old.LockTarget, old.GitTop, "zzzzzzzzzz", DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Empty(warnings);
        Assert.False(Directory.Exists(oldDir));
        Assert.Empty(repo.Git("for-each-ref", $"refs/hb-work/{old.RunId}"));
        Assert.True(Directory.Exists(freshDir));
        Assert.NotEmpty(repo.Git("for-each-ref", $"refs/hb-work/{fresh.RunId}"));
        Assert.True(Directory.Exists(otherDir));
        Assert.NotEmpty(repo.Git("for-each-ref", "refs/hb-work/user-made"));
    }

    [Fact]
    public async Task Git_runner_ignores_parent_git_variables_and_locale()
    {
        using var repo = Base();
        using var decoy = new GitRepo();
        var saved = new[] { "GIT_DIR", "GIT_WORK_TREE", "LANG", "LC_ALL" }.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("GIT_DIR", decoy.Path(".git"));
            Environment.SetEnvironmentVariable("GIT_WORK_TREE", decoy.Root);
            Environment.SetEnvironmentVariable("LANG", "ko_KR.UTF-8");
            Environment.SetEnvironmentVariable("LC_ALL", "ko_KR.UTF-8");
            var root = WorkPaths.RealPath(repo.Root);
            var found = await WorkSnapshot.DetectAsync(root, root, CancellationToken.None);
            Assert.Equal(root, found.GitTop);
            using var plain = new GitRepo(init: false);
            var plainRoot = WorkPaths.RealPath(plain.Root);
            var none = await WorkSnapshot.DetectAsync(plainRoot, plainRoot, CancellationToken.None);
            Assert.False(none.IsGit);
            Assert.Null(none.Error);
        }
        finally
        {
            foreach (var (k, v) in saved) Environment.SetEnvironmentVariable(k, v);
        }
    }

    [Fact]
    public async Task Odd_file_names_safecrlf_and_large_diff()
    {
        using var repo = new GitRepo();
        repo.Git("config", "core.autocrlf", "true");
        repo.Put("[sub]/a.txt", "a\n");
        repo.Put("-dash.txt", "d\n");
        repo.Commit();
        repo.Git("config", "core.safecrlf", "true");   // LF 파일 add가 막히는 설정 — 스냅샷은 safecrlf=false로 돈다
        using var fake = new WorkFake(repo);
        var big = string.Join("\n", Enumerable.Range(0, 200_000).Select(i => $"line {i}"));
        var (meta, runDir, names) = await fake.RunAsync(() =>
        {
            repo.Put("[sub]/a.txt", "a2\n");
            repo.Put("-dash.txt", "d2\n");
            repo.Put("big.txt", big);
        });
        Assert.Equal(["A big.txt", "M -dash.txt", "M [sub]/a.txt"], names.Order(StringComparer.Ordinal));
        Assert.True(new FileInfo(Path.Combine(runDir, "work.diff")).Length > 2_000_000);
        Assert.Contains("모두 되돌림", await fake.RevertAsync(meta));
        Assert.Equal("a\n", repo.Read("[sub]/a.txt").Replace("\r\n", "\n"));
        Assert.False(File.Exists(repo.Path("big.txt")));
    }

    [Fact]
    public async Task Scope_pathspec_is_literal()
    {
        using var repo = new GitRepo();
        repo.Put("[room]/in.txt", "in\n");
        repo.Put("r/sibling.txt", "s\n");   // glob이면 [room]이 한 글자 폴더 r과도 맞는다
        repo.Commit();
        using var fake = new WorkFake(repo);
        var (_, _, names) = await fake.RunAsync(() => { repo.Put("[room]/in.txt", "in2\n"); repo.Put("r/sibling.txt", "s2\n"); }, roomRoot: repo.Path("[room]"));
        Assert.Equal(["M [room]/in.txt"], names);
    }
}
