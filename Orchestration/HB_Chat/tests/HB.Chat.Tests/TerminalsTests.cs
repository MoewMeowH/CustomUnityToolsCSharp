using System.Globalization;
using System.Text;
using HB.Chat;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>
/// 터미널 곁칸: 지휘자 프로세스(파이프 · 줄 글 · 읽기 전용)와 내 셸(ConPTY · 입력 · Ctrl+C),
/// 방 상한 · 종류 나누기, 실행 토큰 · 승인 표, 앱 MCP 도구 · 토큰 검사, 설정 · 인자 · 같은 출처 예외.
/// </summary>
public sealed class TerminalsTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-term-" + Guid.NewGuid().ToString("N"));
    private readonly Terminals _terminals = new();

    public TerminalsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _terminals.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task<TerminalSession> Ended(TerminalSession s)
    {
        var done = new TaskCompletionSource();
        _terminals.Ended += e => { if (e == s) done.TrySetResult(); };
        if (!s.Running) return s;
        await done.Task.WaitAsync(Wait);
        return s;
    }

    private TerminalSession Agent(string room, string name, string command)
    {
        Assert.Null(_terminals.Start(room, name, command, _dir, out var s));
        return s!;
    }

    private TerminalSession Shell(string room, string shell = "cmd")
    {
        Assert.Null(_terminals.OpenShell(room, shell, _dir, out var s));
        return s!;
    }

    private bool Type(string room, TerminalSession s, string text) => _terminals.Write(room, s.Id, Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task Agent_LinesInOrder_ExitCode_ReadOnly()
    {
        // 지휘자 프로세스는 파이프 — 줄이 순서대로 쌓여 terminal_read가 앞 출력을 잃지 않는다 (사용자 방 지휘자 보고: ConPTY는 화면 다시 그리기라 잃었다)
        var started = new List<string>();
        _terminals.Started += s => started.Add(s.Name);
        var s = Agent("r1", "tick", "(for /l %i in (1,1,5) do @echo line%i) & exit /b 3");
        Assert.False(Type("r1", s, "x")); // 읽기 전용
        Assert.False(_terminals.Resize("r1", s.Id, 100, 20));
        await Ended(s);
        Assert.Equal(3, s.ExitCode);
        Assert.Equal("line1\nline2\nline3\nline4\nline5", Terminals.ReadText(s, 50));
        Assert.Equal("line4\nline5", Terminals.ReadText(s, 2));
        Assert.Equal(["tick"], started);
        Assert.Contains("\r\n", Encoding.UTF8.GetString(s.Snapshot().Data)); // 화면(xterm)용 줄 끝
    }

    [Fact]
    public async Task Agent_AnsiCodePageOutput_Decoded()
    {
        // 파이프로 돌면 cmd는 시스템 코드 페이지로 쓴다 — UTF-8이 아니면 ANSI로 읽는다 (한국어 Windows에서만 확인)
        if (CultureInfo.CurrentCulture.TextInfo.ANSICodePage != 949) return;
        var s = await Ended(Agent("r1", "ko", "echo 한글 출력"));
        Assert.Contains("한글 출력", Terminals.ReadText(s, 5));
    }

    [Fact]
    public void Agent_Utf8SplitAcrossStderrChunk_StaysUtf8()
    {
        // stdout 한글(3바이트)이 조각 경계에서 잘린 자리에 stderr 조각이 끼어도 두 스트림 다 UTF-8로 읽는다 —
        // 디코더 하나였을 때는 예외로 ANSI로 넘어가 그 세션이 끝까지 깨졌다 (agy 리뷰 · 5291 지휘자 확인)
        var s = new TerminalSession("r1", TerminalKind.Agent, "mix", "x");
        var han = Encoding.UTF8.GetBytes("한");
        var text = new StringBuilder();
        text.Append(Encoding.UTF8.GetString(s.Normalize(0, han[..2])));
        text.Append(Encoding.UTF8.GetString(s.Normalize(1, Encoding.UTF8.GetBytes("err\n"))));
        text.Append(Encoding.UTF8.GetString(s.Normalize(0, [.. han[2..], .. Encoding.UTF8.GetBytes("글\n")])));
        Assert.Contains("한", text.ToString());
        Assert.Contains("글", text.ToString());
        Assert.Contains("err", text.ToString());
    }

    [Fact]
    public void Agent_AnsiSplitAcrossChunks_KeepsHeldByte()
    {
        // CP949 "한"(C7 D1)이 [C7] · [D1 \n]으로 나뉘면 첫 바이트는 UTF-8 디코더가 들고 있다 — ANSI로 바꿀 때 버리지 않는다 (/self-review feb02b1439 C2)
        if (CultureInfo.CurrentCulture.TextInfo.ANSICodePage != 949) return;
        var s = new TerminalSession("r1", TerminalKind.Agent, "ansi", "x");
        var text = Encoding.UTF8.GetString(s.Normalize(0, [0xC7])) + Encoding.UTF8.GetString(s.Normalize(0, [0xD1, 0x0A]));
        Assert.Equal("한\r\n", text);
    }

    /// <summary>터미널 탭과 '!' 명령이 같은 바이트를 같은 글로 — 두 곳을 한 자료로 본다. 조각마다 (스트림, 바이트).</summary>
    private static void SameText(string expected, params (int Stream, byte[] Chunk)[] chunks)
    {
        var term = new TerminalSession("r1", TerminalKind.Agent, "mix", "x");
        var shown = string.Concat(chunks.Select(c => Encoding.UTF8.GetString(term.Normalize(c.Stream, c.Chunk))));
        Assert.Equal(expected, shown.Replace("\r\n", "\n"));
        var streams = new[] { new ShellCommands.ShellStream(), new ShellCommands.ShellStream() };
        var bang = string.Concat(chunks.Select(c => streams[c.Stream].Feed(c.Chunk))) + streams[0].Finish() + streams[1].Finish();
        Assert.Equal(expected, bang);
    }

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
    private static byte[] Cp949(string s) => Terminals.AnsiEncoding.GetBytes(s);

    [Fact]
    public void Decoder_MixedEncodings_EachLineOnItsOwn()
    {
        // cmd 자체의 글은 cp949, 그 안에서 띄운 git · dotnet · node는 UTF-8 — 앞 줄이 cp949였다고 뒤 줄까지 깨지지 않는다
        if (CultureInfo.CurrentCulture.TextInfo.ANSICodePage != 949) return;
        SameText("한글 출력\n커밋 메시지\n다시 한글\n", (0, Cp949("한글 출력\r\n")), (0, Utf8("커밋 메시지\n")), (0, Cp949("다시 한글\r\n")));
        SameText("한글 출력\n커밋 메시지\n다시 한글\n", (0, [.. Cp949("한글 출력\r\n"), .. Utf8("커밋 메시지\n"), .. Cp949("다시 한글\r\n")])); // 한 조각에
        SameText("오류입니다\n커밋 메시지\n", (1, Cp949("오류입니다\n")), (0, Utf8("커밋 메시지\n"))); // 스트림은 따로
    }

    [Fact]
    public void Decoder_MixedEncodings_AnyChunkBoundary()
    {
        if (CultureInfo.CurrentCulture.TextInfo.ANSICodePage != 949) return;
        byte[] all = [.. Cp949("한글 출력\r\n"), .. Utf8("커밋 😀 글\n"), .. Cp949("똠방 끝\r\n"), .. Utf8("완료\n")];
        const string text = "한글 출력\n커밋 😀 글\n똠방 끝\n완료\n";
        SameText(text, [.. all.Select(b => (0, new[] { b }))]); // 한 바이트씩
        for (var cut = 1; cut < all.Length; cut++) SameText(text, (0, all[..cut]), (0, all[cut..]));
    }

    [Fact]
    public void Decoder_ProgressBarWithoutNewline_ShownAtOnce_ThenUtf8()
    {
        // 줄바꿈 없이 \r로 고쳐 쓰는 진행 막대: 조각을 받은 대로 바로 보이고, \r 뒤는 새로 가린다
        if (CultureInfo.CurrentCulture.TextInfo.ANSICodePage != 949) return;
        var s = new TerminalSession("r1", TerminalKind.Agent, "bar", "x");
        Assert.Equal("받는 중 10%", Encoding.UTF8.GetString(s.Normalize(0, Cp949("받는 중 10%"))));
        Assert.Equal("\r받는 중 20%", Encoding.UTF8.GetString(s.Normalize(0, Cp949("\r받는 중 20%"))));
        Assert.Equal("\r완료", Encoding.UTF8.GetString(s.Normalize(0, Utf8("\r완료"))));
    }

    [Fact]
    public void Decoder_LastCharHeldAsUtf8_NotLost()
    {
        // 3바이트 UTF-8 글자의 앞부분처럼 보이는 cp949 글자(E8 B0)로 줄바꿈 없이 끝나도 버리지 않는다
        if (CultureInfo.CurrentCulture.TextInfo.ANSICodePage != 949) return;
        var last = Terminals.AnsiEncoding.GetString([0xE8, 0xB0]);
        var s = new ShellCommands.ShellStream();
        Assert.Equal("ok " + last, s.Feed([.. Utf8("ok "), 0xE8, 0xB0]) + s.Finish());
    }

    [Fact]
    public async Task Agent_EndsWithHeldBytes_NotLost()
    {
        // 위와 같은 바이트로 줄바꿈 없이 끝난 지휘자 터미널
        if (CultureInfo.CurrentCulture.TextInfo.ANSICodePage != 949) return;
        File.WriteAllBytes(Path.Combine(_dir, "tail.txt"), [.. Utf8("ok "), 0xE8, 0xB0]);
        var s = await Ended(Agent("r1", "tail", "type tail.txt"));
        Assert.Equal("ok " + Terminals.AnsiEncoding.GetString([0xE8, 0xB0]), Terminals.ReadText(s, 5));
    }

    [Fact]
    public void Decoder_HalfAnsiCharBeforeNewline_KeepsNewline()
    {
        // 반쪽 cp949 글자(B0) 바로 뒤의 줄바꿈이 그 글자의 둘째 바이트로 먹히면 안 된다
        if (CultureInfo.CurrentCulture.TextInfo.ANSICodePage != 949) return;
        byte[] bytes = [0xB0, 0xA1, 0xB0, 0x0A, 0x41];
        var whole = new ShellCommands.ShellStream();
        var lines = (whole.Feed(bytes) + whole.Finish()).Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("가", lines[0]);
        Assert.Equal("A", lines[1]);
        var split = new ShellCommands.ShellStream();
        Assert.Equal(lines, (string.Concat(bytes.Select(b => split.Feed([b]))) + split.Finish()).Split('\n'));
    }

    [Fact]
    public void Decoder_ShortAnsiLineThatIsAlsoUtf8_OnlyThatLine()
    {
        // cp949 바이트가 우연히 바른 UTF-8이면 가릴 길이 없다 — 그 줄만 다르게 보이고 다음 줄은 제대로
        if (CultureInfo.CurrentCulture.TextInfo.ANSICodePage != 949) return;
        byte[] both = [0xC3, 0xAB];
        SameText("\u00EB\n한글\n", (0, [.. both, 0x0A]), (0, Cp949("한글\n")));
    }

    [Fact]
    public async Task Shell_Names_ReuseSmallestFreeNumber()
    {
        // 1 · 2를 열고 1을 닫은 뒤 새로 열면 — 예전에는 개수로 세어 "2"가 겹쳐 열리지 않았다
        var one = Shell("r1");
        var two = Shell("r1");
        Assert.Equal(["명령 프롬프트 1", "명령 프롬프트 2"], new[] { one.Name, two.Name });
        Assert.Null(_terminals.Stop("r1", one.Id, "사용자"));
        await Ended(one);
        _terminals.Remove("r1", one.Id);
        Assert.Equal("명령 프롬프트 1", Shell("r1").Name);
        Assert.Equal("명령 프롬프트 3", Shell("r1").Name);
    }

    [Fact]
    public async Task Shell_EndedButNotClosed_KeepsItsTabAndName()
    {
        // 끝난 셸의 탭은 닫을 때까지 출력을 볼 수 있어야 한다 — 새 셸이 그 이름을 쓰면 목록에서 밀려났다
        var one = Shell("r1");
        Assert.Null(_terminals.Stop("r1", one.Id, "사용자"));
        await Ended(one);
        Assert.Equal("명령 프롬프트 2", Shell("r1").Name);
        Assert.NotNull(_terminals.Get("r1", one.Id));
    }

    [Fact]
    public async Task Shell_OpenedTogether_GetDifferentNames()
    {
        var opened = await Task.WhenAll(Enumerable.Range(0, Terminals.MaxPerRoom).Select(_ => Task.Run(() =>
            (Error: _terminals.OpenShell("r1", "cmd", _dir, out var s), Session: s))));
        Assert.All(opened, o => Assert.Null(o.Error));
        Assert.Equal(Terminals.MaxPerRoom, opened.Select(o => o.Session!.Name).Distinct().Count());
    }

    [Fact]
    public async Task Agent_OrphanedGrandchild_EndsWithTerminal()
    {
        // 중간 부모가 먼저 끝난 손자는 Kill(entireProcessTree)가 찾지 못한다 (셸 → 중간 cmd(바로 끝남) → 손자). 손자는 1초마다 한 줄씩 적고,
        // 셸은 첫 줄이 적힌 뒤에 끝난다 — 끝난 뒤에도 파일이 늘면 손자가 남은 것
        var beat = Path.Combine(_dir, "beat.txt");
        var s = await Ended(Agent("r1", "orphan", $"start \"\" /b cmd /d /c start \"\" /b cmd /d /c \"for /l %i in (1,1,60) do @(echo x>>{beat}& ping -n 2 127.0.0.1 >nul)\" & for /l %i in (1,1,60) do @if not exist {beat} ping -n 2 127.0.0.1 >nul"));
        await Task.Delay(TimeSpan.FromSeconds(1)); // 끝내는 순간 ping이 먼저 죽으면 부모 cmd가 한 줄 더 적을 수 있다
        var size = new FileInfo(beat).Length;
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.Equal(size, new FileInfo(beat).Length);
        Assert.NotNull(s.EndedAt);
    }

    /// <summary>끝까지 돌려 (stdout, stderr, 종료 코드)를 준다.</summary>
    private async Task<(string Out, string Err, int Code)> Run(string command, IReadOnlyDictionary<string, string>? env = null)
    {
        using var p = PipedProcess.Start(command, _dir, env);
        var bytes = new[] { new MemoryStream(), new MemoryStream() };
        var pump = p.PumpAsync((stream, chunk) => bytes[stream].Write(chunk));
        var code = await p.WaitForExitAsync().WaitAsync(Wait);
        await pump.WaitAsync(Wait); // 자식이 끝나면 파이프도 끝난다 (쓰는 쪽을 앱이 들고 있지 않다)
        return (Terminals.AnsiEncoding.GetString(bytes[0].ToArray()), Terminals.AnsiEncoding.GetString(bytes[1].ToArray()), code);
    }

    [Fact]
    public async Task Piped_OutputErrorExitCode_WorkingDirectory()
    {
        var r = await Run("echo out& echo err>&2& cd& exit /b 7");
        Assert.Equal("out\r\n" + _dir + "\r\n", r.Out);
        Assert.Equal("err\r\n", r.Err);
        Assert.Equal(7, r.Code);
        Assert.Equal(-1073741510, (await Run("exit /b -1073741510")).Code); // 음수 (0xC000013A)
        if (CultureInfo.CurrentCulture.TextInfo.ANSICodePage == 949) Assert.Equal("한글 \"따옴표 글\" ^&\r\n", (await Run("echo 한글 \"따옴표 글\" ^^^&")).Out);
    }

    [Fact]
    public async Task Piped_LongOutput_AllArrives()
    {
        // 파이프 버퍼(4KB) · 읽기 조각(16KB)보다 훨씬 큰 출력
        var line = new string('x', 990);
        File.WriteAllLines(Path.Combine(_dir, "long.txt"), Enumerable.Range(0, 3000).Select(i => $"{i:0000} {line}"));
        var r = await Run("type long.txt");
        Assert.Equal(3000 * 997, r.Out.Length);
        Assert.StartsWith("0000 ", r.Out);
        Assert.EndsWith("2999 " + line + "\r\n", r.Out);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Output_ReadOffThePool(bool console)
    {
        // 스레드 풀이 바쁘면 풀에서 읽는 출력은 읽기 전에 명령이 끝나 통째로 빠졌다 — 풀을 막아 보면 다른 시험이 흔들리므로 읽는 스레드를 본다
        using ITerminalProcess p = console ? PseudoConsole.Start("cmd.exe /d /c echo hi", _dir, 80, 24) : PipedProcess.Start("echo hi", _dir);
        var fromPool = new System.Collections.Concurrent.ConcurrentBag<bool>();
        var pump = Task.Run(() => p.PumpAsync(_ => fromPool.Add(Thread.CurrentThread.IsThreadPoolThread))); // 시험의 동기화 문맥 밖에서
        await p.WaitForExitAsync().WaitAsync(Wait);
        p.Finish();
        await pump.WaitAsync(Wait);
        Assert.NotEmpty(fromPool);
        Assert.DoesNotContain(true, fromPool);
    }

    [Fact]
    public async Task Piped_InputIsClosed_NotWaiting()
    {
        // 입력을 읽는 명령은 바로 EOF를 받는다 — 기다리지 않는다
        var r = await Run("sort& echo done");
        Assert.Equal("done\r\n", r.Out);
    }

    [Fact]
    public async Task Piped_Environment_ExtraAndPython()
    {
        var r = await Run("echo %HBCHAT_X%/%PYTHONUNBUFFERED%/%PYTHONIOENCODING%/%SystemRoot%",
            new Dictionary<string, string> { ["HBCHAT_X"] = "값=1", ["PYTHONIOENCODING"] = "cp949" });
        Assert.Equal($"값=1/1/cp949/{Environment.GetEnvironmentVariable("SystemRoot")}\r\n", r.Out);
    }

    [Fact]
    public async Task Piped_ManyTogether_OutputsStaySeparate()
    {
        // 동시에 띄워도 서로의 파이프를 잡고 있지 않다 — 먼저 끝난 것의 읽기가 뒤의 것을 기다리지 않는다
        using var slow = PipedProcess.Start("ping -n 60 127.0.0.1 >nul", _dir);
        var runs = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() => Run($"echo {i}"))));
        Assert.Equal(Enumerable.Range(0, 12).Select(i => $"{i}\r\n"), runs.Select(r => r.Out));
    }

    [Fact]
    public void Piped_BadFolder_Win32Exception() =>
        Assert.Throws<System.ComponentModel.Win32Exception>(() => PipedProcess.Start("echo x", Path.Combine(_dir, "none")));

    [Fact]
    public async Task Piped_KillAndDisposeTogether_NoThrow_DisposeTwice()
    {
        // 중지의 Kill과 읽기 끝의 Dispose가 겹쳐도 예외 없이 (잠금), 두 번 해제해도 그대로
        using var p = PipedProcess.Start("waitfor /t 30 hbchatnever >nul 2>&1", _dir);
        var pump = p.PumpAsync((_, _) => { });
        await Task.WhenAll(Task.Run(p.Kill), Task.Run(p.Dispose), Task.Run(p.Finish));
        p.Dispose();
        await pump.WaitAsync(Wait);
    }

    [Fact]
    public async Task Shell_InputAndCtrlC()
    {
        // 내 셸: 친 키가 셸로 가고, Ctrl+C(0x03)가 그 안의 명령을 멈춘다 (멈추지 않으면 exit가 ping 60초 뒤에야 돌아 시간 초과)
        var s = Shell("r1");
        Assert.Equal(TerminalKind.Shell, s.Kind);
        await Task.Delay(800);
        Assert.True(Type("r1", s, "ping -n 60 127.0.0.1\r"));
        await Task.Delay(1500);
        Assert.True(Type("r1", s, "\u0003"));
        await Task.Delay(500);
        Assert.True(Type("r1", s, "exit 5\r"));
        await Ended(s);
        Assert.Equal(5, s.ExitCode);
        Assert.False(Type("r1", s, "x")); // 끝난 뒤는 받지 않음
    }

    [Fact]
    public async Task Kinds_AreSeparate_ShellHiddenFromConductor()
    {
        var shell = Shell("r1");
        var agent = Agent("r1", "web", "ping -n 60 127.0.0.1");
        Assert.Equal(["web"], _terminals.List("r1", TerminalKind.Agent).Select(t => t.Name));
        Assert.Equal(2, _terminals.List("r1").Count);
        Assert.Null(_terminals.GetAgent("r1", shell.Id));
        Assert.Null(_terminals.GetAgent("r1", shell.Name));
        Assert.Same(agent, _terminals.GetAgent("r1", "web"));
        // 권한 낮춤은 지휘자 프로세스만 끝낸다
        _terminals.StopRoom("r1", "권한 낮춤", TerminalKind.Agent);
        Assert.Equal("권한 낮춤", (await Ended(agent)).StoppedBy);
        Assert.True(shell.Running);
        Assert.Null(_terminals.Stop("r1", shell.Id, "사용자"));
        Assert.Equal("사용자", (await Ended(shell)).StoppedBy);
        Assert.NotNull(_terminals.Stop("r1", shell.Id, "사용자")); // 이미 끝남
        Assert.True(_terminals.Remove("r1", shell.Id));
        _terminals.Forget("r1");
        Assert.Empty(_terminals.List("r1"));
    }

    [Fact]
    public async Task Limits_NameCommandAndPerRoom()
    {
        Assert.NotNull(_terminals.Start("r1", "bad name", "echo x", _dir, out _));
        Assert.NotNull(_terminals.Start("r1", "x", "echo a\necho b", _dir, out _));
        Assert.NotNull(_terminals.Start("r1", "x", "", _dir, out _));
        Assert.NotNull(_terminals.Start("r1", "x", "echo safe\u202Etxt.exe", _dir, out _)); // 양방향 재배열 — 카드와 실행 글이 달라질 수 있다
        // 대리쌍으로 된 서식 문자 · 빈칸처럼 보이는 글자 · 폭 없는 글자. 그림 글자와 한글은 받는다
        foreach (var hidden in new[] { "\U000E0041", "\u3164", "\uFFA0", "\u2800", "\u034F", "\uFE00", "\U000E0100" })
            Assert.NotNull(Terminals.WhyBadCommand($"run{hidden}.bat"));
        Assert.Null(Terminals.WhyBadCommand("git commit -m \"한글 😀 ❤\uFE0F\""));
        Assert.NotNull(_terminals.Start("r1", "x", "echo a\u200Bb", _dir, out _)); // 폭 0
        Assert.NotNull(_terminals.OpenShell("r1", "bash", _dir, out _)); // 모르는 셸
        var running = Enumerable.Range(1, Terminals.MaxPerRoom).Select(i => Agent("r1", "p" + i, "ping -n 60 127.0.0.1")).ToList();
        Assert.NotNull(_terminals.Start("r1", "p9", "ping -n 60 127.0.0.1", _dir, out _)); // 방 상한
        Assert.NotNull(_terminals.Start("r1", "p1", "echo dup", _dir, out _)); // 같은 이름이 돌고 있음
        Assert.Null(_terminals.Start("r2", "p1", "echo other room", _dir, out var other)); // 다른 방은 따로
        _terminals.StopRoom("r1", "방 삭제");
        foreach (var s in running) Assert.Equal("방 삭제", (await Ended(s)).StoppedBy);
        await Ended(other!);
        Assert.Null(other!.StoppedBy);
    }

    [Fact]
    public void Tokens_AndApprovalTickets()
    {
        var token = _terminals.Tokens.Issue("r1");
        Assert.Equal("r1", _terminals.Tokens.RoomFor(token));
        Assert.Null(_terminals.Tokens.RoomFor(token[..^1] + (token[^1] == '0' ? '1' : '0')));
        Assert.Null(_terminals.Tokens.RoomFor(null));
        Assert.Null(_terminals.Tokens.RoomFor("short"));

        _terminals.Tokens.Approve("r1", "web", "npm run dev");
        Assert.False(_terminals.Tokens.TakeApproval("r2", "web", "npm run dev"));
        Assert.False(_terminals.Tokens.TakeApproval("r1", "web", "npm run dev --x"));
        Assert.True(_terminals.Tokens.TakeApproval("r1", "web", "npm run dev"));
        Assert.False(_terminals.Tokens.TakeApproval("r1", "web", "npm run dev"));

        // 실행이 끝나 토큰을 거두면 쓰지 않은 표도 버린다 (/self-review 57b59ef134 C10)
        _terminals.Tokens.Approve("r1", "web", "npm run dev");
        _terminals.Tokens.Revoke(token);
        Assert.Null(_terminals.Tokens.RoomFor(token));
        Assert.False(_terminals.Tokens.TakeApproval("r1", "web", "npm run dev"));

        // 허용하고 5분이 지나도 버린다
        var now = DateTimeOffset.Now;
        _terminals.Tokens.Clock = () => now;
        _terminals.Tokens.Approve("r1", "web", "npm run dev");
        _terminals.Tokens.Approve("r1", "web2", "npm run dev");
        now += TimeSpan.FromMinutes(5);
        Assert.True(_terminals.Tokens.TakeApproval("r1", "web", "npm run dev"));
        now += TimeSpan.FromSeconds(1);
        Assert.False(_terminals.Tokens.TakeApproval("r1", "web2", "npm run dev"));
    }

    [Fact]
    public void PlainText_StripsVtAndControl()
    {
        var vt = "\u001b[?25l\u001b[32mready\u001b[0m on :3000   \r\n\u001b]0;title\u0007line2\r\nbell\u0007\r\n";
        Assert.Equal("ready on :3000\nline2\nbell\n", Terminals.PlainText(vt));
    }

    [Fact]
    public void Environment_DropsAppUrls()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", "http://localhost:5290");
        Environment.SetEnvironmentVariable("DOTNET_HTTP_PORTS", "5290");
        try
        {
            var env = TerminalEnvironment.Current(new Dictionary<string, string> { ["X_EXTRA"] = "1" });
            Assert.False(env.ContainsKey("ASPNETCORE_URLS"));
            Assert.False(env.ContainsKey("DOTNET_HTTP_PORTS"));
            Assert.Equal("1", env["X_EXTRA"]);
            Assert.EndsWith("\0\0", TerminalEnvironment.Block(env));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", null);
            Environment.SetEnvironmentVariable("DOTNET_HTTP_PORTS", null);
        }
    }

    [Fact]
    public async Task McpTools_TokenRoomLevelAndTicket()
    {
        var store = new RoomStore(Path.Combine(_dir, "rooms.json"));
        var room = store.Create("ws", PermissionLevel.Command, "opus", null);
        var options = Options.Create(new ChatOptions { DataDir = Path.Combine(_dir, "data"), Workspaces = new(StringComparer.OrdinalIgnoreCase) { ["ws"] = _dir } });
        var ctx = new DefaultHttpContext();
        var tools = new TerminalTools(_terminals, store, options, new HttpContextAccessor { HttpContext = ctx });

        Assert.StartsWith("[거절]", tools.List()); // 토큰 없음
        Assert.False(TerminalMcp.TokenOk(_terminals.Tokens, ctx.Request));
        var token = _terminals.Tokens.Issue(room.Id);
        ctx.Request.Headers[TerminalMcp.TokenHeader] = token;
        Assert.True(TerminalMcp.TokenOk(_terminals.Tokens, ctx.Request));

        Assert.StartsWith("[거절]", tools.Start("web", "ping -n 60 127.0.0.1")); // 카드 표 없음
        _terminals.Tokens.Approve(room.Id, "web", "ping -n 60 127.0.0.1");
        Assert.StartsWith("시작함", tools.Start("web", "ping -n 60 127.0.0.1"));
        Assert.StartsWith("[거절]", tools.Start("web", "ping -n 60 127.0.0.1")); // 표는 한 번
        Shell(room.Id);
        Assert.DoesNotContain("명령 프롬프트", tools.List()); // 내 셸은 지휘자에게 안 보인다
        Assert.Contains("프로그램 출력", tools.Read("web"));

        store.Update(room.Id, r => r with { Level = PermissionLevel.Read }); // 단계를 내리면 도구 거절
        Assert.StartsWith("[거절]", tools.Stop("web"));
        store.Update(room.Id, r => r with { Level = PermissionLevel.Command });
        Assert.StartsWith("중지함", tools.Stop("web"));
        Assert.Equal("지휘자", (await Ended(_terminals.GetAgent(room.Id, "web")!)).StoppedBy);
        _terminals.StopRoom(room.Id, "방 삭제");
    }

    [Fact]
    public void McpConfig_StartInput_Args_Rules()
    {
        var path = TerminalMcp.Write(_dir, "abcdef123456", "http://127.0.0.1:5290", new string('a', 48));
        var json = File.ReadAllText(path, Encoding.UTF8);
        Assert.Contains("\"type\": \"http\"", json);
        Assert.Contains("\"url\": \"http://127.0.0.1:5290/mcp/terminal\"", json);
        Assert.Contains("\"X-HB-Token\": \"" + new string('a', 48) + "\"", json);
        TerminalMcp.Delete(path);
        Assert.False(File.Exists(path));

        Assert.Equal(("web", "npm run dev"), TerminalMcp.ParseStart("""{"name":"web","command":"npm run dev","extra":1}"""));
        Assert.Null(TerminalMcp.ParseStart("""{"name":"web","command":3}"""));
        Assert.Null(TerminalMcp.ParseStart("not json"));
        Assert.Equal("""{"name":"web","command":"npm run dev"}""", TerminalMcp.StartInput("web", "npm run dev"));

        // 명령 방만 두 번째 MCP 설정 + 묻지 않는 도구 셋 (시작은 카드)
        var spec = new RunSpec(PermissionLevel.Command, "opus", "15eb061e-7153-4c14-83ba-083385ed6945", false, "C:/data/mcp.json", "hb-orchestration", "규칙")
            { TerminalMcpConfigPath = "C:/data/mcp-terminal-r.json" };
        var args = string.Join(" | ", ClaudeArgs.Build(spec, ["opus"]));
        Assert.Contains("--mcp-config | C:/data/mcp.json | C:/data/mcp-terminal-r.json | --allowedTools | mcp__hb-orchestration__list_modes | mcp__hb-orchestration__save_result | mcp__hb-orchestration__record_verdicts | mcp__hb-orchestration__server_info | " +
            "mcp__hb-chat__terminal_list | mcp__hb-chat__terminal_read | mcp__hb-chat__terminal_stop | mcp__hb-chat__browser_click", args);
        Assert.Contains("mcp__hb-chat__browser_read | Edit(**)", args);
        Assert.DoesNotContain("terminal_start", args);
        Assert.DoesNotContain("browser_open", args); // 열기는 호스트가 사이트를 본다
        Assert.DoesNotContain("room_open", args); // 새 방 열기는 늘 카드

        // 읽기 방도 앱 MCP를 붙이되 새 방 열기만 — 터미널 · 브라우저 도구는 목록에서 빼고(disallow) 묻지 않는 허용도 없다
        var read = string.Join(" | ", ClaudeArgs.Build(spec with { Level = PermissionLevel.Read }, ["opus"]));
        Assert.Contains("--mcp-config | C:/data/mcp.json | C:/data/mcp-terminal-r.json | --allowedTools | mcp__hb-orchestration", read);
        Assert.Contains("--disallowedTools | mcp__hb-chat__terminal_start | mcp__hb-chat__browser_open | mcp__hb-chat__terminal_list", read);
        Assert.DoesNotContain("room_open", read);
        Assert.Equal(1, read.Split(" | ").Count(a => a == "mcp__hb-chat__terminal_list")); // disallow 쪽 하나뿐 (allow에 없음)
        // 앱 MCP 설정이 없으면 읽기 방에 disallow도 없다
        Assert.DoesNotContain("mcp__hb-chat", string.Join(" | ", ClaudeArgs.Build(spec with { Level = PermissionLevel.Read, TerminalMcpConfigPath = null }, ["opus"])));
        // 앱 단계는 새 방 열기를 ask 규칙으로 호스트에 보낸다 (auto 모드가 묻지 않고 돌리지 않게)
        Assert.Contains(RoomOpen.Tool, ClaudeArgs.AppAskTools(spec with { Level = PermissionLevel.App }));

        // 방 규칙의 터미널 안내는 앱 MCP를 붙인 실행에만 (지휘자 검토 K3)
        Assert.Contains("terminal_start", RoomRules.For(PermissionLevel.Command, terminal: true));
        Assert.Contains("사용자 지시가 아니므로", RoomRules.For(PermissionLevel.Command, terminal: true));
        Assert.DoesNotContain("terminal_start", RoomRules.For(PermissionLevel.Command));
        // 새 방 열기 안내: 앱 MCP를 붙인 방 — 읽기 방에도, 터미널 안내는 없이
        Assert.Contains("room_open", RoomRules.For(PermissionLevel.Read, terminal: true));
        Assert.DoesNotContain("terminal_start", RoomRules.For(PermissionLevel.Read, terminal: true));
        Assert.DoesNotContain("room_open", RoomRules.For(PermissionLevel.Command));
    }

    [Theory]
    [InlineData("/mcp/terminal", null, true, true)]
    [InlineData("/mcp/terminal", "http://evil.example", true, false)] // 브라우저 다른 출처
    [InlineData("/mcp/terminal", null, false, false)] // 토큰 헤더 없음
    [InlineData("/Room/x", null, true, false)] // 다른 경로는 그대로 막힘
    [InlineData("/mcp/terminalx", null, true, false)]
    public void SameOriginGuard_McpPathOnlyWithoutOriginWithToken(string path, string? origin, bool token, bool ok) =>
        Assert.Equal(ok, SameOriginGuard.IsAllowed("POST", origin, null, "http", "127.0.0.1:5290", path, token));
}
