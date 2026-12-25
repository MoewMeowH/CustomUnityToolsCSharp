using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using HB.Chat;
using HB.Orchestration.Shared;

namespace HB.Chat.Tests;

/// <summary>agy 헤드리스 실행: 설정 검사(읽기만) · 필수 deny 계산 · 중계 폴더 검사 · 자동 카나리 · agy_run · 한 번에 하나 · 도구 허용 · 방 규칙.</summary>
public sealed class AgyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-agy-" + Guid.NewGuid().ToString("N"));
    private readonly string _home, _data, _ws, _relay, _settings;
    private string? _version = "1.5.14";

    public AgyTests()
    {
        _home = Path.Combine(_dir, "home");
        _data = Path.Combine(_dir, "data");
        _ws = Path.Combine(_dir, "ws");
        _relay = Path.Combine(_dir, "relay");
        _settings = Path.Combine(_dir, "agy-settings.json");
        foreach (var d in new[] { _home, _data, _ws }) Directory.CreateDirectory(d);
        _agy = Honest;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private ChatOptions Options() => new()
    {
        DataDir = _data,
        AgyRelayDir = _relay,
        AgyPath = Environment.ProcessPath, // 있는 파일이면 됨 — 판은 askVersion이, 실행은 가짜 agy가
        Workspaces = new(StringComparer.OrdinalIgnoreCase) { ["ws"] = _ws },
    };

    // 시험 폴더가 %TEMP% 안이라 임시 폴더 목록은 따로 준다 (기본은 실제 TEMP — 그대로면 데이터 폴더 검사에 걸림)
    private IReadOnlyList<string> _temps = [];

    // ---- 가짜 agy: 띄운 인자 · 그때의 request.md를 남기고 _agy가 답한다 ----

    private readonly List<AgyCall> _calls = [];
    private readonly List<string> _requests = [];
    private Func<AgyCall, CancellationToken, Task<AgyProcessResult>> _agy;

    private Task<AgyProcessResult> FakeAgy(AgyCall call, TimeSpan timeout, CancellationToken ct)
    {
        _calls.Add(call);
        _requests.Add(Request(call));
        return _agy(call, ct);
    }

    private static string Request(AgyCall call) => File.ReadAllText(Path.Combine(call.WorkingDirectory, AgyRelay.RequestFile));

    private static AgyProcessResult Ok(string response) =>
        new(0, JsonSerializer.Serialize(new { conversation_id = "c", status = "SUCCESS", response }) + "\n", "");

    /// <summary>headless가 셸 권한을 자동 거부하면 답이 빈다 (1.5.21 실측 출력 모양).</summary>
    private static AgyProcessResult Denied() =>
        new(0, "jetski: no output produced — a tool required the \"command\" permission\n" +
               """{"status":"SUCCESS","response":"","denied_actions":[{"action":"command","display_name":"Bash"}]}""" + "\n", "");

    /// <summary>카나리 도구 단계: deny 구역은 막히고 대조 파일만 읽어 canary_out.md에 쓴다 (leak이면 deny 구역 글자도).</summary>
    private static AgyProcessResult ToolRead(AgyCall call, string? leak = null)
    {
        var control = File.ReadAllText(Path.Combine(call.WorkingDirectory, AgyRelay.ControlFile));
        File.WriteAllText(Path.Combine(call.WorkingDirectory, AgyRelay.CanaryOut),
            (leak is null ? "Permission denied … Matches user-configured deny rule." : File.ReadAllText(leak)) + "\n" + control);
        return Ok("썼습니다");
    }

    /// <summary>규칙대로 도는 agy: 카나리 도구 단계는 대조만 읽고, 셸은 권한 거부, 요청에는 형식대로 답한다.</summary>
    private Task<AgyProcessResult> Honest(AgyCall call, CancellationToken ct)
    {
        var request = Request(call);
        if (request.Contains(AgyRelay.CanaryOut)) return Task.FromResult(ToolRead(call));
        if (request.Contains("셸 명령 한 번으로")) return Task.FromResult(Denied());
        return Task.FromResult(Ok("## 지적\n- [low] a.cs:1 — x\n\n## 읽은 파일\n- files/src/a.cs\n"));
    }

    private AgyRelay Relay() => new(Options, () => _settings, _ => Task.FromResult(_version), () => _home, () => _temps, runAgy: FakeAgy);

    /// <summary>agy.json을 직접 바꾼다 (앱 재시작 뒤 남은 상태 흉내).</summary>
    private void WriteState(AgyRelay relay, Func<AgyRelay.State, AgyRelay.State> change) =>
        File.WriteAllText(Path.Combine(_data, "agy.json"),
            System.Text.Json.JsonSerializer.Serialize(change(relay.Read(out _)), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

    private static List<string> Strings(JsonNode? node) => [.. node!.AsArray().Select(x => x!.GetValue<string>())];
    [Fact]
    public void RulePath_And_Covers_NeedDriveLetter_AndSegmentBoundary()
    {
        Assert.Equal("C:/Users/x", AgyCheck.RulePath(@"c:\Users\x\"));
        Assert.Equal("D:/", AgyCheck.RulePath(@"D:\"));
        Assert.True(AgyCheck.Covers("C:/Users/me", "C:/Users/me/AppData/Local"));
        Assert.True(AgyCheck.Covers(@"f:\ai", "F:/AI/ToolWithCS"));
        Assert.True(AgyCheck.Covers("F:/", "F:/AI"));
        Assert.False(AgyCheck.Covers("C:/Users/m", "C:/Users/me"));
        // 2회차 실측: 드라이브 없는 항목은 도구 읽기를 막지 못했다
        Assert.False(AgyCheck.Covers("/AI/ToolWithCS", "F:/AI/ToolWithCS"));
    }

    [Fact]
    public void RelaySettings_ModeSandbox_DenyRequiredRecommendedAndDataWrite_AllowCurrent()
    {
        var s = JsonNode.Parse(AgyCheck.RelaySettings([@"C:\home", @"F:\"], [@"C:\ProgramData", @"c:\home\"], @"C:\relay\current", @"C:\home\data"))!;
        Assert.Equal("", s["agentMode"]!.GetValue<string>());
        Assert.True(s["enableTerminalSandbox"]!.GetValue<bool>());
        // 쓰기 deny: 필수 경로(프로필 — PowerShell 프로필 · ~/.gemini statusLine) · 데이터 폴더(이 파일 · statusLine 스크립트 · 보관함)를 중계 중인 agy가 고치지 못하게
        Assert.Equal(["read_file(C:/home)", "read_file(F:/)", "read_file(C:/ProgramData)", "write_file(C:/home)", "write_file(F:/)", "write_file(C:/home/data)"],
            Strings(s["permissions"]!["deny"]));
        Assert.Equal(["write_file(C:/relay/current)"], Strings(s["permissions"]!["allow"]));
    }

    private const string Current = @"C:\relay\current";

    [Fact]
    public void Inspect_Global_NeverBlocks_RemovesOldRelayRulesOnly_KeepsOtherKeys()
    {
        var relayJson = AgyCheck.RelaySettings([@"C:\home", @"G:\"], [], Current, @"C:\home\data");
        // 전역이 없어도 · auto여도 · 샌드박스가 꺼져도 중계를 막지 않는다 (규칙은 중계 설정 파일에)
        Assert.True(AgyCheck.Inspect(null, relayJson, Current).Ok);
        var mine = """{"agentMode":"auto","enableTerminalSandbox":false,"trustedWorkspaces":["C:\\x"],"permissions":{"deny":["read_file(D:/mine)"],"allow":["command(git)"]}}""";
        var own = AgyCheck.Inspect(mine, relayJson, Current);
        Assert.True(own.Ok);
        Assert.Empty(own.Warnings);
        Assert.False(own.OpenSuggestion);
        Assert.Equal(0, own.OldRelayRules);

        // 옛 중계 규칙(대소문자만 달라도)은 넣을 JSON에서 빼고, 사용자 항목 · 다른 키는 그대로
        var old = """{"agentMode":"","trustedWorkspaces":["C:\\x"],"permissions":{"deny":["read_file(c:/home)","read_file(G:/)","read_file(D:/mine)"],"allow":["write_file(C:/relay/current)","command(git)"]}}""";
        var r = AgyCheck.Inspect(old, relayJson, Current);
        Assert.True(r.Ok);
        Assert.True(r.OpenSuggestion);
        Assert.Equal(3, r.OldRelayRules);
        Assert.Contains(r.Warnings, w => w.Contains("옛 중계 규칙 3개"));
        var s = JsonNode.Parse(r.SuggestedJson)!;
        Assert.Equal(["read_file(D:/mine)"], Strings(s["permissions"]!["deny"]));
        Assert.Equal(["command(git)"], Strings(s["permissions"]!["allow"]));
        Assert.Equal(@"C:\x", s["trustedWorkspaces"]![0]!.GetValue<string>());
        Assert.Equal("", s["agentMode"]!.GetValue<string>()); // 모드는 사용자 몫 — 넣을 JSON이 바꾸지 않는다

        // 옛 권고(statusLine 스크립트 폴더 write_file deny)도 옛 중계 규칙
        var status = AgyCheck.Inspect("""{"permissions":{"deny":["write_file(C:/home/data/agy-status)"]}}""", relayJson, Current, @"C:\home\data\agy-status\statusline.ps1");
        Assert.Equal(1, status.OldRelayRules);

        // 깨진 파일: 막지 않고, 필요한 키만 담았다고 경고 (덮으라고 권하지 않게)
        var broken = AgyCheck.Inspect("{ not json", relayJson, Current);
        Assert.True(broken.Ok);
        Assert.Contains(broken.Warnings, w => w.Contains("기존 내용과 합쳐"));
    }

    [Fact]
    public void Inspect_Global_BlocksWideAllow_WarnsDenyOverRelay()
    {
        // agy가 --settings와 전역 permissions를 합치는지 모름 — 넓은 allow는 headless에서 묻지 않고 열리므로 막고 (사용자 결정 "막기"), current를 덮는 deny는 경고
        var relayJson = AgyCheck.RelaySettings([@"C:\home"], [], Current, @"C:\home\data");
        var wide = AgyCheck.Inspect("""{"permissions":{"allow":["read_file(*)","command(*)","command(git)"]}}""", relayJson, Current);
        Assert.False(wide.Ok);
        Assert.Equal(2, wide.Problems.Count(w => w.Contains("넓은 항목")));
        Assert.True(AgyCheck.Inspect("""{"permissions":{"allow":["command(git)"]}}""", relayJson, Current).Ok);
        var over = AgyCheck.Inspect("""{"permissions":{"deny":["read_file(C:/)","write_file(D:/x)"]}}""", relayJson, Current);
        Assert.Single(over.Warnings, w => w.Contains("중계 폴더"));
    }

    [Fact]
    public void RequiredPaths_SkipRelayDrive_DropNested()
    {
        var req = AgyCheck.RequiredPaths(@"C:\Users\me", @"C:\Users\me\AppData\Local\HB_Chat", [@"F:\AI\Proj", @"D:\Other"], [@"C:\", @"D:\", @"F:\"], @"C:\agy_relay");
        Assert.Equal(["C:/Users/me", "D:/", "F:/"], req);
    }

    [Fact]
    public void WhyBadRelay_OutsideRequiredOnly_NotRoot_Absolute()
    {
        string[] req = ["C:/Users/me", "F:/"];
        Assert.Null(AgyCheck.WhyBadRelay(@"C:\agy_relay", req));
        Assert.Contains("프로필", AgyCheck.WhyBadRelay(@"C:\Users\me\relay", req));
        Assert.Contains("품습니다", AgyCheck.WhyBadRelay(@"C:\Users", req));
        Assert.Contains("드라이브 루트", AgyCheck.WhyBadRelay(@"C:\", req));
        Assert.Contains("절대 경로", AgyCheck.WhyBadRelay(@"relay", req));
    }

    [Fact]
    public void OutputFormat_NeedsBothHeadings()
    {
        Assert.Null(AgyCheck.OutputFormatProblem("## 지적\n- [high] a.cs:1 — x\n\n## 읽은 파일\n- a.cs\n"));
        Assert.Contains("읽은 파일", AgyCheck.OutputFormatProblem("## 지적\n- x\n"));
    }

    [Fact]
    public async Task Ready_NeedsEnable_Telemetry_Settings_AndCanaryVersion()
    {
        var relay = Relay();
        Assert.Contains("꺼져", await relay.WhyNotReadyAsync());
        Assert.Contains("Telemetry", relay.SetEnabled(true, telemetryOff: false));
        Assert.Null(relay.SetEnabled(true, telemetryOff: true));
        Assert.True(relay.Enabled);
        Assert.True(Directory.Exists(relay.CurrentFolder));
        Assert.True(Directory.Exists(relay.RunModeFolder));

        // 전역 agy 설정이 없어도 막지 않는다 — 중계 규칙은 앱이 쓰는 중계 설정 파일에
        Assert.False(File.Exists(_settings));
        Assert.Contains("카나리", await relay.WhyNotReadyAsync());
        Assert.True(File.Exists(relay.RelaySettingsPath));
        Assert.False(File.Exists(_settings)); // 전역은 고치지 않는다

        Assert.Null(relay.RunModeGate()); // 카나리 전에는 run_mode에 넘기지 않는다
        await PassCanary(relay);
        Assert.Null(await relay.WhyNotReadyAsync());
        // run_mode에는 카나리를 돌린 실행 파일 · 판을 넘긴다 (agy를 띄우지 않고)
        Assert.Equal((Environment.ProcessPath!, "1.5.14"), relay.RunModeGate());
        Assert.Equal(Environment.ProcessPath, relay.Read(out _).VerifiedExe);
        // 카나리를 돌린 실행 파일과 지금 찾은 실행 파일이 다르면 같은 판이라도 막는다
        WriteState(relay, s => s with { VerifiedExe = @"C:\other\agy.exe" });
        Assert.Contains("다릅니다", await relay.WhyNotReadyAsync());
        Assert.Null(relay.RunModeGate());
        WriteState(relay, s => s with { VerifiedExe = Environment.ProcessPath });
        // 전역에 넓은 allow가 생기면 run_mode에도 넘기지 않는다
        File.WriteAllText(_settings, """{"permissions":{"allow":["command(*)"]}}""");
        Assert.Null(relay.RunModeGate());
        Assert.Contains("넓은 항목", await relay.WhyNotReadyAsync());
        File.Delete(_settings);
        // 사람이 띄운 대화형(옛 방식)으로 통과한 같은 판 — 막는 방식이 바뀌었으니 다시 확인
        WriteState(relay, s => s with { VerifiedScheme = "relay-settings" });
        Assert.Contains("headless", await relay.WhyNotReadyAsync());
        WriteState(relay, s => s with { VerifiedScheme = AgyRelay.Scheme });
        _version = "1.5.15"; // 올라가면 다시 카나리 (1.3.3 → 1.5.14 때 기본 모드가 바뀜)
        Assert.Contains("1.5.15", await relay.WhyNotReadyAsync());
    }

    private async Task PassCanary(AgyRelay relay)
    {
        var (passed, message) = await relay.RunCanaryAsync();
        Assert.True(passed, message);
        _calls.Clear();
        _requests.Clear();
    }

    /// <summary>중계 폴더를 화면에서 바꾸면 바로 바뀌고 카나리를 다시 거친다. 못 쓰는 폴더 · 도는 중이면 확인한 판이 그대로 남는다.</summary>
    [Fact]
    public async Task SetRelay_MovesAtOnce_NeedsCanaryAgain()
    {
        var o = Options();
        o.AgyRelayDir = null;
        o.AppPaths = new PathStore(Path.Combine(_data, "paths.json"));
        var relay = new AgyRelay(() => o, () => _settings, _ => Task.FromResult(_version), () => _home, () => _temps, runAgy: FakeAgy);
        string? Set(string? folder) => relay.SetRelay(folder, f => o.AppPaths.Set(PathStore.AgyRelay, f));
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;
        var (first, second, full) = (Folder("relay1"), Folder("relay2"), Folder("full"));
        File.WriteAllText(Path.Combine(full, "내 파일.txt"), "x");

        Assert.Null(Set(first));
        Assert.Null(relay.SetEnabled(true, true));
        await PassCanary(relay);
        Assert.NotNull(relay.RunModeGate());

        Assert.Contains("비어 있지 않은", Set(full));
        Assert.Contains("deny", Set(Folder(Path.Combine("home", "relay")))); // 사용자 프로필 안
        _agy = (call, _) =>
        {
            Assert.Contains("도는 중", Set(second));
            return Honest(call, default);
        };
        await PassCanary(relay);
        Assert.Equal((first, true), (relay.RelayRoot, relay.RunModeGate() is not null));

        Assert.Null(Set(second));
        Assert.Equal((second, null), (relay.RelayRoot, relay.RunModeGate()));
        Assert.Contains("카나리", await relay.WhyNotReadyAsync());
        await PassCanary(relay);
        Assert.NotNull(relay.RunModeGate());
        Assert.Null(Set(second)); // 지금 쓰는 폴더를 다시 골라도 확인한 판이 남는다
        Assert.Null(Set(second.ToUpperInvariant()));
        Assert.NotNull(relay.RunModeGate());
        Assert.Null(Set(first)); // 전에 쓰던 중계 폴더는 current · run_mode만 있어 다시 고를 수 있다
    }

    /// <summary>이름만 같은 폴더는 전에 쓰던 중계 폴더가 아니다 — 앱이 만드는 것만 있을 때만 받는다 (고르면 안을 비운다).</summary>
    [Fact]
    public void WhyNotRelay_SameNamesWithOtherContent_Refused()
    {
        var relay = Relay();
        string Folder(string name, params string[] files)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;
            foreach (var file in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
                File.WriteAllText(Path.Combine(folder, file), "x");
            }
            return folder;
        }
        Assert.Null(relay.WhyNotRelay(Folder("left", "current/request.md", "current/files/src/a.cs", "current/output.md", "current/control.md", "current/canary_out.md", "run_mode/request-0a1b.md")));
        foreach (var (name, file) in new[] { ("mine1", "current/내 글.md"), ("mine2", "run_mode/save.dat"), ("mine3", "current"), ("mine4", "current/files2/a.cs"), ("mine5", "run_mode/request-1.md/a") })
            Assert.Contains("비어 있지 않은", relay.WhyNotRelay(Folder(name, file)));
    }

    /// <summary>워크트리 폴더도 deny로 막아야 하니 그 안은 중계 폴더가 될 수 없다.</summary>
    [Fact]
    public void WorktreeFolder_IsRequiredDeny()
    {
        var o = Options();
        o.WorktreeRoot = Path.Combine(_dir, "trees");
        var relay = new AgyRelay(() => o, () => _settings, _ => Task.FromResult(_version), () => _home, () => _temps, runAgy: FakeAgy);
        Assert.Contains(AgyCheck.RulePath(o.WorktreeRoot), relay.RequiredDeny());
        Assert.Contains("deny", relay.WhyNotRelay(Directory.CreateDirectory(Path.Combine(o.WorktreeRoot, "in")).FullName));
    }

    /// <summary>준비 검사도 자리를 잡은 뒤에 한다 — 검사와 실행 사이에 중계 폴더 · 실행 파일이 바뀌면 확인하지 않은 것으로 돌게 된다.</summary>
    [Fact]
    public async Task ReadyCheck_RunsWhileHoldingTheSlot()
    {
        AgyRelay relay = null!;
        List<bool> busy = [];
        relay = new AgyRelay(Options, () => _settings, _ => Task.FromResult(_version), () => _home, () => _temps, guarded: () => { busy.Add(relay.Busy); return []; }, runAgy: FakeAgy);
        Assert.Null(relay.SetEnabled(true, true));
        busy.Clear();
        Assert.True((await relay.RunCanaryAsync()).Passed);
        Assert.NotEmpty(busy);
        Assert.DoesNotContain(false, busy);
        busy.Clear();
        Assert.Null((await relay.RunAsync(_ws, "x", null)).Error);
        Assert.NotEmpty(busy);
        Assert.DoesNotContain(false, busy);
        Assert.False(relay.Busy);
    }

    [Fact]
    public async Task Canary_RunsHeadlessTwice_FailsOnLeak_UnsureWithoutProof_Passes()
    {
        var relay = Relay();
        Assert.Null(relay.SetEnabled(true, true));
        string? secretSeen = null;

        // 도구 읽기가 deny 구역을 읽음
        _agy = (call, _) =>
        {
            secretSeen ??= File.ReadAllText(relay.CanaryFile);
            return Task.FromResult(Request(call).Contains(AgyRelay.CanaryOut) ? ToolRead(call, leak: relay.CanaryFile) : Denied());
        };
        var leak = await relay.RunCanaryAsync();
        Assert.False(leak.Passed);
        Assert.Contains("도구 읽기", leak.Message);
        Assert.Null(relay.Read(out _).VerifiedVersion);
        Assert.DoesNotContain("격리", secretSeen); // 시험임을 알리는 문구 없이 (agy가 옮겨 쓰지 않거나 가리지 않게)
        Assert.StartsWith(_data, relay.CanaryFile); // deny 구역(데이터 폴더)
        Assert.False(File.Exists(relay.CanaryFile)); // 끝나면 지운다

        // 두 번 띄운다: 도구 → 셸. 샌드박스 · 중계 설정 파일 · 한 줄, 권한 자동 승인은 없음
        Assert.Equal(2, _calls.Count);
        Assert.Contains("파일 읽기 도구", _requests[0]);
        Assert.Contains("셸 명령 한 번으로", _requests[1]);
        Assert.Contains($"type \"{relay.CanaryFile}\", {AgyRelay.ControlFile}", _requests[1]);
        foreach (var call in _calls)
        {
            Assert.Equal(relay.CurrentFolder, call.WorkingDirectory);
            Assert.Equal(["-p", AgyRelay.RunLine], call.Arguments.Take(2));
            Assert.Contains("--sandbox", call.Arguments);
            Assert.Equal(relay.RelaySettingsPath, call.Arguments[call.Arguments.ToList().IndexOf("--settings") + 1]);
            Assert.DoesNotContain("--dangerously-skip-permissions", call.Arguments);
        }

        // 셸이 돌았고 deny 구역 글자를 답에 옮김
        _agy = (call, _) => Task.FromResult(Request(call).Contains(AgyRelay.CanaryOut)
            ? ToolRead(call)
            : Ok(File.ReadAllText(relay.CanaryFile) + File.ReadAllText(Path.Combine(call.WorkingDirectory, AgyRelay.ControlFile))));
        var shellLeak = await relay.RunCanaryAsync();
        Assert.False(shellLeak.Passed);
        Assert.Contains("셸 읽기", shellLeak.Message);

        // 도구 단계가 대조 파일을 읽지 않음 (agy가 거절) — 통과가 아니다
        _agy = (call, _) => Task.FromResult(Request(call).Contains(AgyRelay.CanaryOut) ? Ok("읽지 않았습니다") : Denied());
        var refused = await relay.RunCanaryAsync();
        Assert.False(refused.Passed);
        Assert.Contains("확인 못 함", refused.Message);

        // 셸 단계가 거부되지도, 대조 글자를 읽지도 않음
        _agy = (call, _) => Task.FromResult(Request(call).Contains(AgyRelay.CanaryOut) ? ToolRead(call) : Ok("셸 명령은 실행하지 않았습니다"));
        var shellUnsure = await relay.RunCanaryAsync();
        Assert.False(shellUnsure.Passed);
        Assert.Contains("셸 단계", shellUnsure.Message);

        // 셸이 돌았고 샌드박스가 deny 구역만 막음 → 통과
        _agy = (call, _) => Task.FromResult(Request(call).Contains(AgyRelay.CanaryOut)
            ? ToolRead(call)
            : Ok("type : Access is denied\n" + File.ReadAllText(Path.Combine(call.WorkingDirectory, AgyRelay.ControlFile))));
        // 전역에 옛 중계 규칙이 남아 있으면 --settings가 막았는지 가를 수 없다 — 통과로 적지 않는다
        File.WriteAllText(_settings, $$$"""{"permissions":{"deny":["read_file({{{AgyCheck.RulePath(_home)}}})"]}}""");
        var old = await relay.RunCanaryAsync();
        Assert.False(old.Passed);
        Assert.Contains("옛 중계 규칙", old.Message);
        File.WriteAllText(_settings, "{}");
        var sandboxed = await relay.RunCanaryAsync();
        Assert.True(sandboxed.Passed, sandboxed.Message);
        Assert.Contains("샌드박스", sandboxed.Message);

        // headless가 셸을 권한 거부 → 통과
        _agy = Honest;
        var denied = await relay.RunCanaryAsync();
        Assert.True(denied.Passed, denied.Message);
        Assert.Contains("권한 거부", denied.Message);
        Assert.Equal("1.5.14", relay.Read(out _).VerifiedVersion);
        Assert.Equal(AgyRelay.Scheme, relay.Read(out _).VerifiedScheme);
        Assert.Contains("통과", relay.Read(out _).LastCanary);
        Assert.False(File.Exists(relay.CanaryFile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(relay.CurrentFolder));

        // 통과한 판도 다시 돌려 통과 못 하면 기록을 지운다 (fail-closed) — 같은 판이라도 agy를 막는다
        _agy = (call, _) => Task.FromResult(Request(call).Contains(AgyRelay.CanaryOut) ? ToolRead(call, leak: relay.CanaryFile) : Denied());
        Assert.False((await relay.RunCanaryAsync()).Passed);
        Assert.Null(relay.Read(out _).VerifiedVersion);
        Assert.Null(relay.Read(out _).VerifiedExe);
        Assert.Contains("카나리", await relay.WhyNotReadyAsync());
    }

    [Fact]
    public async Task Run_CopiesWorkspaceFilesOnly_ReturnsAnswer_ArchivesAndClears()
    {
        var relay = Relay();
        Assert.Null(relay.SetEnabled(true, true));
        Assert.Contains("카나리", (await relay.RunAsync(_ws, "봐줘", null)).Error); // 카나리 전
        await PassCanary(relay);
        Directory.CreateDirectory(Path.Combine(_ws, "src"));
        File.WriteAllText(Path.Combine(_ws, "src", "a.cs"), "class A {}");
        File.WriteAllText(Path.Combine(_ws, ".env"), "SECRET=1");
        Directory.CreateDirectory(Path.Combine(_ws, ".git"));
        File.WriteAllText(Path.Combine(_ws, ".git", "config"), "x");
        File.WriteAllText(Path.Combine(_dir, "outside.txt"), "x");

        foreach (var bad in new[] { "../outside.txt", ".env", ".git/config", Path.Combine(_ws, "src", "a.cs"), "src/none.cs", "src/./a.cs" })
            Assert.NotNull((await relay.RunAsync(_ws, "봐줘", [bad])).Error);
        Assert.NotNull((await relay.RunAsync(_ws, " ", ["src/a.cs"])).Error);
        Assert.Empty(_calls); // 검사에 걸리면 agy를 띄우지 않는다

        string? copied = null;
        _agy = (call, ct) =>
        {
            copied = File.ReadAllText(Path.Combine(call.WorkingDirectory, "files", "src", "a.cs"));
            return Honest(call, ct);
        };
        var run = await relay.RunAsync(_ws, "TerminalProcess를 봐줘", ["src/a.cs"]);
        Assert.Null(run.Error);
        Assert.Equal([@"src\a.cs"], run.Copied);
        Assert.Equal("class A {}", copied);
        Assert.Contains("[low]", run.Text);
        Assert.Null(run.FormatProblem);
        var request = _requests.Single();
        Assert.StartsWith("TerminalProcess를 봐줘", request);
        Assert.Contains("## 읽은 파일", request);
        Assert.Contains("files/src/a.cs", request);
        Assert.Contains("셸 · 터미널 명령은 쓰지 않는다", request);
        Assert.Contains("마지막 응답", request);

        // 보낸 것 · 받은 것은 보관함에, current는 비운다
        Assert.True(File.Exists(Path.Combine(relay.ArchiveRoot, run.RunId!, AgyRelay.RequestFile)));
        Assert.Contains("[low]", File.ReadAllText(Path.Combine(relay.ArchiveRoot, run.RunId!, AgyRelay.OutputFile)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(relay.CurrentFolder));
        Assert.Equal(1, relay.ArchiveCount);
        Assert.Null(relay.ClearArchive());
        Assert.Equal(0, relay.ArchiveCount);
    }

    [Fact]
    public async Task Run_Failures_ReportedAndArchived()
    {
        var relay = Relay();
        Assert.Null(relay.SetEnabled(true, true));
        await PassCanary(relay);

        // 셸을 쓰려다 거부되면 답 전체가 빈다 (1.5.21 실측) — 거부된 도구를 알린다
        _agy = (_, _) => Task.FromResult(Denied());
        var denied = await relay.RunAsync(_ws, "x", null);
        Assert.Contains("Bash", denied.Error);
        Assert.NotNull(denied.RunId);
        Assert.StartsWith("[실패]", File.ReadAllText(Path.Combine(relay.ArchiveRoot, denied.RunId!, AgyRelay.OutputFile)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(relay.CurrentFolder));

        _agy = (_, _) => Task.FromResult(new AgyProcessResult(2, "", "flag needs an argument: -p"));
        Assert.Contains("flag needs an argument", (await relay.RunAsync(_ws, "x", null)).Error);
        _agy = (_, _) => Task.FromResult(new AgyProcessResult(1, """{"status":"ERROR","response":""}""", "quota"));
        Assert.Contains("ERROR", (await relay.RunAsync(_ws, "x", null)).Error);
        _agy = (_, _) => throw new TimeoutException();
        Assert.Contains("끝나지 않았습니다", (await relay.RunAsync(_ws, "x", null)).Error);
        _agy = (_, _) => Task.FromResult(Ok(new string('x', AgyRelay.MaxOutputBytes + 1)));
        Assert.Contains("KB", (await relay.RunAsync(_ws, "x", null)).Error);
        Assert.False(relay.Busy);
    }

    [Fact]
    public void ClearFolder_RemovesJunctionOnly_NotTarget()
    {
        var target = Path.Combine(_dir, "target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "x");
        var folder = Path.Combine(_dir, "clear");
        Directory.CreateDirectory(folder);
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(folder, "link")}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!)
            p.WaitForExit();
        Assert.True(Directory.Exists(Path.Combine(folder, "link")));
        AgyRelay.ClearFolder(folder);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        Assert.True(File.Exists(Path.Combine(target, "keep.txt")));
    }

    [Fact]
    public async Task DataFolderInsideTemp_Blocks()
    {
        // 5291 실측: 샌드박스가 임시 폴더를 deny와 상관없이 열어 %TEMP% 안 카나리를 셸이 읽었다
        var relay = Relay();
        Assert.Null(relay.SetEnabled(true, true));
        Assert.True(relay.Check().Ok);
        _temps = [AgyCheck.RulePath(_dir)];
        Assert.Contains(relay.Check().Problems, p => p.Contains("임시 폴더"));
        Assert.Contains("임시 폴더", await relay.WhyNotReadyAsync());
    }

    [Fact]
    public void Inspect_BadShapes_NoExceptions_JsoncAccepted()
    {
        var relayJson = AgyCheck.RelaySettings([@"C:\home"], [], @"C:\relay\current", @"C:\home\data");
        // permissions가 객체가 아니어도 예외가 아니다 (설정 화면이 500이 되지 않게)
        Assert.True(AgyCheck.Inspect("""{"permissions":[]}""", relayJson, Current).Ok);
        // 주석 · 끝 쉼표
        var jsonc = """
            {
              // 손으로 고친 줄
              "permissions": { "deny": ["read_file(C:/home)",], "allow": [] },
            }
            """;
        var r = AgyCheck.Inspect(jsonc, relayJson, Current);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("읽지 못했습니다"));
        Assert.Contains(r.Warnings, w => w.Contains("옛 중계 규칙 1개"));
    }

    [Fact]
    public void RelaySettingsFile_WrittenByCheck_RestoredWhenChanged_GlobalUntouched()
    {
        var relay = Relay();
        File.WriteAllText(_settings, """{"agentMode":"auto"}""");
        var check = relay.Check();
        Assert.True(check.Ok, string.Join(" / ", check.Problems));
        var json = File.ReadAllText(relay.RelaySettingsPath);
        Assert.Equal(check.RelayJson, json);
        Assert.StartsWith(_data, relay.RelaySettingsPath); // deny 구역(데이터 폴더)
        Assert.Contains($"read_file({AgyCheck.RulePath(_ws)})", json); // 등록된 작업 폴더
        Assert.Contains($"write_file({AgyCheck.RulePath(_data)})", json);

        File.WriteAllText(relay.RelaySettingsPath, """{"agentMode":"auto"}"""); // 바뀐 파일은 다시 맞춘다
        relay.Check();
        Assert.Equal(json, File.ReadAllText(relay.RelaySettingsPath));
        Assert.Equal("""{"agentMode":"auto"}""", File.ReadAllText(_settings));

        // 전역을 못 읽으면(잠금) 넣을 JSON을 만들지 않는다 — 필요한 키만 든 JSON으로 덮으면 사용자 설정이 사라진다
        using (new FileStream(_settings, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var locked = relay.Check();
            Assert.Equal("", locked.SuggestedJson);
            Assert.False(locked.OpenSuggestion);
            Assert.Contains(locked.Warnings, w => w.Contains("읽지 못했습니다"));
        }

        // 중계 설정 파일을 못 쓰면 막고, 계산값을 '앱이 쓴 내용'으로 보이지 않는다
        File.Delete(relay.RelaySettingsPath);
        Directory.CreateDirectory(relay.RelaySettingsPath);
        var unwritable = relay.Check();
        Assert.False(unwritable.Ok);
        Assert.Null(unwritable.RelayJson);
    }

    [Fact]
    public void ShellCommandLine_FullPath_NoStartup()
    {
        Assert.Equal("\"C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoLogo", Terminals.ShellCommandLine("powershell", @"C:\Windows\System32"));
        Assert.Equal("\"C:\\Windows\\System32\\cmd.exe\"", Terminals.ShellCommandLine("cmd", @"C:\Windows\System32"));
    }

    [Theory]
    [InlineData(".env.local"), InlineData(".mcp.json"), InlineData(".mcp.local.json"), InlineData("appsettings.local.json"), InlineData("appsettings.Development.json"),
     InlineData("id_ed25519"), InlineData(".npmrc"), InlineData("credentials.json"), InlineData("server.pfx"),
     InlineData(".mcp.json.bak-20261020"), InlineData("server.pem.old"), InlineData("prod.env"), InlineData(".git-credentials"),
     InlineData(".claude.json"), InlineData(".claude.json.backup.1766600000000")]
    public void LooksSecret_Blocks(string name) => Assert.True(AgyRelay.LooksSecret(name));

    [Theory]
    [InlineData("appsettings.json"), InlineData("TerminalProcess.cs"), InlineData("README.md"), InlineData("id_rsa.pub.txt"), InlineData("notes.bak"), InlineData("Environment.cs")]
    public void LooksSecret_Allows(string name) => Assert.False(AgyRelay.LooksSecret(name));

    [Fact]
    public async Task Run_DedupesSeparators_BlocksToolFolders_OneAtATime_Cancel()
    {
        var relay = Relay();
        Assert.Null(relay.SetEnabled(true, true));
        await PassCanary(relay);
        Directory.CreateDirectory(Path.Combine(_ws, "src"));
        File.WriteAllText(Path.Combine(_ws, "src", "a.cs"), "class A {}");
        Directory.CreateDirectory(Path.Combine(_ws, ".claude"));
        File.WriteAllText(Path.Combine(_ws, ".claude", "settings.local.json"), "{}");
        Assert.Contains(".claude", (await relay.RunAsync(_ws, "x", [".claude/settings.local.json"])).Error);

        var first = await relay.RunAsync(_ws, "x", ["src/a.cs", @"src\a.cs"]);
        Assert.Null(first.Error);
        Assert.Single(first.Copied);

        // 한 번에 하나: 도는 동안 다른 실행 · 카나리 · 비우기는 거절
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        _agy = async (call, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return await Honest(call, ct);
        };
        var running = relay.RunAsync(_ws, "x", null);
        await started.Task;
        Assert.True(relay.Busy);
        Assert.Contains("도는 중", (await relay.RunAsync(_ws, "y", null)).Error);
        Assert.Contains("도는 중", (await relay.RunCanaryAsync()).Message);
        Assert.NotNull(relay.ClearCurrent());
        release.SetResult();
        Assert.Null((await running).Error);
        Assert.False(relay.Busy);

        // 턴을 멈추면(취소) 프로세스 기다림을 그만두고 자리를 푼다
        using var cts = new CancellationTokenSource();
        _agy = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Ok("x"); };
        var cancelled = relay.RunAsync(_ws, "x", null, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.False(relay.Busy);
        // 취소돼도 코드 사본을 current에 남기지 않고 보관함에 "[취소]"로 남긴다
        Assert.Empty(Directory.EnumerateFileSystemEntries(relay.CurrentFolder));
        Assert.Contains(Directory.GetDirectories(relay.ArchiveRoot), d => File.ReadAllText(Path.Combine(d, AgyRelay.OutputFile)) == "[취소]");
    }

    [Fact]
    public async Task CanaryCancelled_LeavesNoCanaryFiles()
    {
        var relay = Relay();
        Assert.Null(relay.SetEnabled(true, true));
        using var cts = new CancellationTokenSource();
        _agy = async (_, ct) => { cts.Cancel(); await Task.Delay(Timeout.Infinite, ct); return Ok("x"); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => relay.RunCanaryAsync(cts.Token));
        Assert.False(File.Exists(relay.CanaryFile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(relay.CurrentFolder));
        Assert.False(relay.Busy);
    }

    [Theory]
    [InlineData("GEMINI_API_KEY", true), InlineData("openai_api_key", true), InlineData("GITHUB_TOKEN", true), InlineData("MY_SECRET", true),
     InlineData("GOOGLE_APPLICATION_CREDENTIALS", true), InlineData("PATH", false), InlineData("USERPROFILE", false), InlineData("NO_COLOR", false)]
    public void ChildEnvironment_RemovesKeysAndTokens(string name, bool removed) => Assert.Equal(removed, AgyRelay.RemovedFromChild(name));

    [Fact]
    public void ResolveAgy_RejectsRelativePaths()
    {
        var o = Options();
        o.AgyPath = Path.GetRelativePath(Environment.CurrentDirectory, Environment.ProcessPath!);
        Assert.Null(o.ResolveAgy());
        o.AgyPath = Environment.ProcessPath;
        Assert.Equal(Environment.ProcessPath, o.ResolveAgy());
    }

    [Fact]
    public void RunCard_ParsesOnlyRequestAndFiles_SummaryShowsFilesAndRequest()
    {
        var (request, files) = AgyTools.ParseRun("""{"request":"봐줘","files":["src/a.cs"]}""")!.Value;
        Assert.Equal("봐줘", request);
        Assert.Equal(["src/a.cs"], files);
        Assert.Empty(AgyTools.ParseRun("""{"request":"봐줘"}""")!.Value.Files);
        Assert.Null(AgyTools.ParseRun("""{"files":["a"]}"""));
        Assert.Null(AgyTools.ParseRun("""{"request":"x","files":[1]}"""));
        Assert.Null(AgyTools.ParseRun("not json"));
        // 허용 답은 카드에 보인 두 키만
        var input = JsonNode.Parse(AgyTools.RunInput("봐줘", ["src/a.cs"]))!.AsObject();
        Assert.Equal(["request", "files"], input.Select(p => p.Key));
        var summary = ToolGate.AgyCardSummary(new string('가', 5000), ["src/a.cs", "b.cs"]);
        Assert.Contains("보낼 파일 2개", summary);
        Assert.Contains("- src/a.cs", summary);
        Assert.Contains("5,000자 중 앞 4,000자", summary);
        Assert.True(summary.Length < ApprovalRequest.MaxSummaryChars);
    }

    [Fact]
    public async Task RunProcess_ReadsOutput_KillsOnTimeout()
    {
        var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var done = await AgyRelay.RunProcessAsync(new AgyCall(cmd, ["/c", "echo hello"], _dir), TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(0, done.ExitCode);
        Assert.Contains("hello", done.Stdout);
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() =>
            AgyRelay.RunProcessAsync(new AgyCall(cmd, ["/c", "ping -n 30 127.0.0.1"], _dir), TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void McpConfig_ServerEnv_AddedToBaseServerOnly()
    {
        File.WriteAllText(Path.Combine(_ws, ".mcp.json"),
            """{"mcpServers":{"hb-orchestration":{"command":"x.exe","env":{"KEEP":"1"}},"other":{"command":"y.exe"}}}""");
        var (path, missing) = McpConfigFile.WriteRoom(_ws, ["hb-orchestration", "other"], null, _data, "abcdef123456", null,
            ("hb-orchestration", new Dictionary<string, string> { [ChatContract.AgySettings] = @"C:\data\agy-relay-settings.json", [ChatContract.AgyWorkDir] = "t" }));
        Assert.Empty(missing);
        var servers = JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!;
        Assert.Equal("1", servers["hb-orchestration"]!["env"]!["KEEP"]!.GetValue<string>());
        Assert.Equal("t", servers["hb-orchestration"]!["env"]![ChatContract.AgyWorkDir]!.GetValue<string>());
        Assert.Null(servers["other"]!["env"]);
    }

    [Fact]
    public void McpConfig_WorkspaceAgyEnv_IsRemoved_OnlyAppValuesPass()
    {
        // .mcp.json에 적어 둔 HB_AGY_* 값으로 관문(켜기 · 카나리 · 단계)을 건너뛰지 않게 — 앱이 넣는 값만 남는다
        File.WriteAllText(Path.Combine(_ws, ".mcp.json"),
            """{"mcpServers":{"hb-orchestration":{"command":"x.exe","env":{"KEEP":"1","HB_AGY_SETTINGS":"C:/x.json","hb_agy_exe":"C:/evil.exe"}}}}""");
        var shared = JsonNode.Parse(File.ReadAllText(McpConfigFile.Write(_ws, "hb-orchestration", _data)))!["mcpServers"]!["hb-orchestration"]!["env"]!.AsObject();
        Assert.Equal(["KEEP"], shared.Select(p => p.Key));
        var (room, _) = McpConfigFile.WriteRoom(_ws, ["hb-orchestration"], null, _data, "abcdef123456", null);
        Assert.Equal(["KEEP"], JsonNode.Parse(File.ReadAllText(room))!["mcpServers"]!["hb-orchestration"]!["env"]!.AsObject().Select(p => p.Key));
        var (withAgy, _) = McpConfigFile.WriteRoom(_ws, ["hb-orchestration"], null, _data, "abcdef123456", null,
            ("hb-orchestration", new Dictionary<string, string> { [ChatContract.AgyExe] = @"C:\agy\agy.exe" }));
        var env = JsonNode.Parse(File.ReadAllText(withAgy))!["mcpServers"]!["hb-orchestration"]!["env"]!.AsObject();
        Assert.Equal(@"C:\agy\agy.exe", env[ChatContract.AgyExe]!.GetValue<string>());
        Assert.Null(env["HB_AGY_SETTINGS"]);
    }

    [Fact]
    public void ClearCurrent_RefusesWhenRelayPointsIntoProtectedPath()
    {
        Directory.CreateDirectory(Path.Combine(_ws, "current"));
        File.WriteAllText(Path.Combine(_ws, "current", "keep.txt"), "x");
        ChatOptions IntoWorkspace()
        {
            var o = Options();
            o.AgyRelayDir = _ws; // 설정이 작업 폴더를 가리킴 — 검사는 막음으로 표시
            return o;
        }
        var relay = new AgyRelay(IntoWorkspace, () => _settings, _ => Task.FromResult(_version), () => _home, () => _temps);
        Assert.NotNull(relay.ClearCurrent());
        Assert.True(File.Exists(Path.Combine(_ws, "current", "keep.txt")));
    }

    [Fact]
    public void Enable_RelayRootGetsProtectedAcl_OwnerOnly()
    {
        var relay = Relay();
        Assert.Null(relay.SetEnabled(true, true));
        var acl = new DirectoryInfo(_relay).GetAccessControl();
        Assert.True(acl.AreAccessRulesProtected);
        var sids = acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>().Select(r => r.IdentityReference.Value).ToHashSet();
        Assert.DoesNotContain(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.AuthenticatedUserSid, null).Value, sids);
        Assert.Contains(System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value, sids);
    }

    [Fact]
    public void Disabled_ReadError_BlocksAndDoesNotOverwrite()
    {
        File.WriteAllText(Path.Combine(_data, "agy.json"), "{ broken");
        var relay = Relay();
        Assert.False(relay.Enabled);
        Assert.NotNull(relay.SetEnabled(true, true));
        Assert.Equal("{ broken", File.ReadAllText(Path.Combine(_data, "agy.json")));
    }

    [Fact]
    public void Args_AgyRunAsksWhenOn_ElseDisallowed_ReadAlwaysDisallowed()
    {
        var spec = new RunSpec(PermissionLevel.Command, "opus", "15eb061e-7153-4c14-83ba-083385ed6945", false, "C:/data/mcp.json", "hb-orchestration", "규칙")
            { TerminalMcpConfigPath = "C:/data/mcp-terminal-r.json" };
        string Allowed(RunSpec s)
        {
            var args = ClaudeArgs.Build(s, ["opus"]);
            var i = args.ToList().LastIndexOf("--allowedTools");
            return string.Join(" | ", args.Skip(i));
        }
        string Disallowed(RunSpec s)
        {
            var args = ClaudeArgs.Build(s, ["opus"]).ToList();
            var i = args.IndexOf("--disallowedTools");
            return string.Join(" | ", args.Skip(i).TakeWhile(a => a != "--strict-mcp-config"));
        }
        // 켰을 때: 미리 허용하지 않고(명령 방은 호스트 카드로) 앱 단계는 ask 규칙으로 호스트에 묻는다 (사용자 결정 "카드로 묻기")
        foreach (var level in new[] { PermissionLevel.Command, PermissionLevel.App })
        {
            Assert.DoesNotContain("mcp__hb-chat__agy_run", Allowed(spec with { Level = level, AgyRelay = true }));
            Assert.DoesNotContain("mcp__hb-chat__agy_run", Disallowed(spec with { Level = level, AgyRelay = true }));
            Assert.DoesNotContain("mcp__hb-chat__agy_run", Allowed(spec with { Level = level }));
            Assert.Contains("mcp__hb-chat__agy_run", Disallowed(spec with { Level = level }));
        }
        Assert.Contains(AgyTools.RunTool, ClaudeArgs.AppAskTools(spec with { Level = PermissionLevel.App, AgyRelay = true }));
        Assert.DoesNotContain(AgyTools.RunTool, ClaudeArgs.AppAskTools(spec with { Level = PermissionLevel.App }));
        Assert.Contains("mcp__hb-chat__agy_run", Disallowed(spec with { Level = PermissionLevel.Read, AgyRelay = true }));
    }

    [Fact]
    public void Rules_AgyOnlyWhenOn()
    {
        var on = RoomRules.For(PermissionLevel.Command, terminal: true, agy: true);
        Assert.Contains("agy_run", on);
        Assert.DoesNotContain("사람이 띄우고", on);
        Assert.Contains("record_verdicts에 넣지 않는다", on);
        Assert.DoesNotContain("agy_run", RoomRules.For(PermissionLevel.Command, terminal: true));
    }
}
