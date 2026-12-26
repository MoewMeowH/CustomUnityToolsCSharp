using System.Text.Json.Nodes;
using System.Threading.Channels;
using HB.Chat;
using HB.Orchestration.Shared;
using Microsoft.Extensions.Options;

namespace HB.Chat.Tests;

/// <summary>
/// 승인 · 질문 흐름 끝까지 (3차 a — stdio 호스트): 방 → 가짜 claude가 control_request can_use_tool을 냄 → 카드(approval · question 알림)
/// → 결정 · 답 → 가짜가 받은 control_response로 결과를 냄.
/// </summary>
public sealed class ApprovalFlowTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hbchat-approve-" + Guid.NewGuid().ToString("N"));
    private readonly List<RunSpec> _specs = [];
    /// <summary>실행마다 띄울 때의 --mcp-config 내용 (방 설정 파일은 실행이 끝나면 지워지므로 띄울 때 읽어 둔다).</summary>
    private readonly List<string?> _configs = [];
    private readonly ChatOptions _options;
    private readonly RoomStore _store;
    private readonly RoomHub _hub;
    private readonly Terminals _terminals = new();
    private AgentBrowser? _browser;

    public ApprovalFlowTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "ws"));
        Directory.CreateDirectory(Path.Combine(_dir, "projects"));
        File.WriteAllText(Path.Combine(_dir, "ws", ".mcp.json"), """{"mcpServers":{"hb-orchestration":{"command":"dotnet"}}}""");
        _options = new ChatOptions
        {
            DataDir = Path.Combine(_dir, "data"),
            Workspaces = new(StringComparer.OrdinalIgnoreCase) { ["ws"] = Path.Combine(_dir, "ws") },
            ApprovalTimeoutSeconds = 20,
        };
        _store = new RoomStore(Path.Combine(_dir, "data", "rooms.json"));
        var script = Path.Combine(AppContext.BaseDirectory, "TestData", "fake-claude.ps1");
        _hub = new RoomHub(_store, new ChatTranscripts(() => Path.Combine(_dir, "projects")), Options.Create(_options))
        {
            Log = new ApprovalLog(() => _options.DataFolder),
            Terminals = _terminals,
            // 사이트 카드만 본다 — 브라우저는 띄우지 않는다
            Browser = _browser = new AgentBrowser(() => _options.DataFolder, () => null),
            // 웹 가져오기 이름 풀기는 실제 DNS 없이 — private.로 시작하는 이름만 사설망으로 풀린다고 본다
            WebFetchResolveCheck = (u, _) => Task.FromResult<string?>(u.Host.StartsWith("private.", StringComparison.Ordinal) ? "이 이름은 로컬 · 사설망 주소로 풀려 가져오지 않습니다." : null),
            ProcessFactory = (room, spec, workspace) =>
            {
                lock (_specs)
                {
                    _specs.Add(spec);
                    _configs.Add(spec.McpConfigPath is { } config && File.Exists(config) ? File.ReadAllText(config) : null);
                }
                return new ProcessSpec("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, spec.SessionId], workspace);
            },
        };
    }

    public void Dispose()
    {
        _hub.Dispose();
        _terminals.Dispose();
        _browser?.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>방을 새로 연 화면이 받는 "이 턴 동안 묻지 않기" 표시.</summary>
    private bool ShownTrust(string roomId)
    {
        var ch = _hub.Subscribe(roomId);
        _hub.Unsubscribe(roomId, ch);
        Assert.True(ch.Reader.TryRead(out var snapshot));
        Assert.Equal("snapshot", snapshot.Kind);
        return snapshot.Trust == true;
    }

    private static async Task<List<LiveEvent>> Until(Channel<LiveEvent> ch, Func<LiveEvent, bool> last)
    {
        var seen = new List<LiveEvent>();
        using var cts = new CancellationTokenSource(Wait);
        try
        {
            await foreach (var ev in ch.Reader.ReadAllAsync(cts.Token))
            {
                if (ev.Kind is "rooms" or "face") continue; // 방 목록 신호 · 표정은 이 방 흐름 검사 밖 (RoomHubTests에서 따로 본다)
                seen.Add(ev);
                if (last(ev)) break;
            }
        }
        catch (OperationCanceledException)
        {
            // 시간 초과면 그때까지 본 알림을 보인다 (부하 때만 나는 실패를 읽을 수 있게)
            throw new TimeoutException("기다리던 알림이 오지 않음. 본 알림: " + string.Join(", ", seen.Select(e => e.Kind + (e.Text is { } t ? "(" + t[..Math.Min(60, t.Length)] + ")" : ""))));
        }
        return seen;
    }

    private Room CommandRoom() => _store.Create("ws", PermissionLevel.Command, "opus", null);

    private string Log() => File.ReadAllText(Path.Combine(_options.DataFolder, "approvals.jsonl"));

    [Fact]
    public async Task Allow_RunsWithSameInputAndLogs()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal("Bash", card.Tool);
        Assert.Equal("git status", card.Summary);
        Assert.Equal("Show status", card.Description);
        Assert.True(card.ExpiresAt > DateTimeOffset.Now);

        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal("허용", seen.Single(e => e.Kind == "approval-done").Text);
        var end = seen.Single(e => e.Kind == "end");
        Assert.True(end.Ok);
        Assert.Contains("\"decision\":\"허용\"", Log());
    }

    [Fact]
    public async Task Deny_PassesReasonToClaude()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, "지금은 안 돼"));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal("거절", seen.Single(e => e.Kind == "approval-done").Text);
        var end = seen.Single(e => e.Kind == "end");
        Assert.False(end.Ok);
        Assert.Contains("지금은 안 돼", end.Text); // 가짜 claude가 받은 거절 문구를 결과로 돌려준다
    }

    [Theory]
    [InlineData(PermissionLevel.Command, "default")]
    public async Task PlanCard_AllowRestoresLevelMode_AndTurnsPlanNextOff(PermissionLevel level, string mode)
    {
        // Claude 앱 기능 C: 계획 먼저 → 실행이 계획 모드 → ExitPlanMode 계획 카드 → 승인 = setMode(단계 모드) · 계획 먼저 꺼짐
        var room = _store.Create("ws", level, "opus", null);
        _store.Update(room.Id, r => r with { PlanNext = true });
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "plan " + mode); // 가짜 claude는 허용 답의 setMode가 이 모드일 때만 성공으로 끝낸다
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.True(card.Plan);
        Assert.Equal("ExitPlanMode", card.Tool);
        Assert.Equal("# Plan\n1. edit notes", card.Summary);
        Assert.Equal("allowedPrompts", card.Extra); // 보이지 않는 입력은 이름을 보이고 허용 답에서 뺀다 (가짜 claude가 확인)

        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var end = (await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end");
        Assert.True(end.Ok, end.Text);
        Assert.False(_store.Get(room.Id)!.PlanNext);
        lock (_specs) Assert.True(_specs.Last().Plan);
    }

    /// <summary>계획 카드가 뜬 사이 단계를 올리면 거절 — 명령 인자로 띄운 실행이 ask 규칙 없이 auto가 되면 안 된다 (/self-review security dfd2bed027 C1).</summary>
    [Fact]
    public async Task PlanCard_LevelRaisedWhileWaiting_IsDenied()
    {
        var room = CommandRoom();
        _store.Update(room.Id, r => r with { PlanNext = true });
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "plan default");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        _store.Update(room.Id, r => r with { Level = PermissionLevel.App });
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        await Until(ch, e => e.Kind == "idle");
        Assert.True(_store.Get(room.Id)!.PlanNext); // 승인되지 않았다
    }

    /// <summary>앱 단계에서 내릴 때 쓰는 턴 끝내기: 기다리는 말은 남는다.</summary>
    [Fact]
    public async Task StopTurn_KeepsQueuedMessage()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        await Until(ch, e => e.Kind == "approval");
        _hub.Send(room.Id, "hello");
        _hub.StopTurn(room.Id);
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Single(seen, e => e.Kind == "start"); // 첫 start는 카드까지 읽을 때 지나갔다 — 기다리던 말이 돈 것
    }

    [Fact]
    public async Task Subagent_ProgressLines_AndCardMarkedFromAgent()
    {
        // Claude 앱 기능 D: 서브에이전트 진행(task_*) → agent 알림, 서브에이전트의 명령 승인(agent_id) → 카드에 서브에이전트 표시, 같은 허용 길
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "agent please");
        var before = await Until(ch, e => e.Kind == "approval");
        var tasks = before.Where(e => e.Kind == "agent").Select(e => e.Task!).ToList();
        Assert.Equal(["started", "progress"], tasks.Select(t => t.Phase));
        Assert.All(tasks, t => Assert.Equal(("t_sub1", "general-purpose"), (t.TaskId, t.Agent)));
        Assert.Equal(1, tasks[1].ToolUses);
        var card = before.Last().Approval!;
        Assert.True(card.FromAgent);
        Assert.Equal("mkdir subdir", card.Summary);

        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var after = await Until(ch, e => e.Kind == "idle");
        var done = after.Single(e => e.Kind == "agent").Task!;
        Assert.Equal(("done", "completed"), (done.Phase, done.Status));
        Assert.True(after.Single(e => e.Kind == "end").Ok);
    }

    [Fact]
    public async Task Subagent_Words_LiveBubble_SnapshotAndTurnEnd()
    {
        // 서브에이전트 말: parent 달린 글 → subagent-said(그 작업 말풍선), 모르는 parent의 글은 버림, 다시 붙으면 snapshot에 말풍선 목록,
        // 끝 알림의 summary가 최종 답, 턴이 끝나면(쉬지 않는 실행) 말풍선을 비운다 — 기록 쪽 말풍선이 대신한다
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "subsay please");
        var before = await Until(ch, e => e.Kind == "approval");
        var said = before.Where(e => e.Kind == "subagent-said").ToList();
        Assert.Equal([("t_say", "apples are red")], said.Select(e => (e.TaskId!, e.Text!)));
        Assert.Equal("toolu_s", before.Single(e => e.Kind == "agent").Task!.ToolUseId);

        var again = _hub.Subscribe(room.Id);
        Assert.True(again.Reader.TryRead(out var snap));
        var bubble = Assert.Single(snap!.Subagents!);
        Assert.Equal(("t_say", "general-purpose", "Check apples", false), (bubble.TaskId, bubble.Agent, bubble.Title, bubble.Done));
        Assert.Equal(["apples are red"], bubble.Said.Select(s => s.Text));
        _hub.Unsubscribe(room.Id, again);

        Assert.Null(_hub.Decide(room.Id, before.Last().Approval!.Id, ApprovalChoice.Allow, null));
        var middle = await Until(ch, e => e.Kind == "approval"); // 서브에이전트가 끝난 뒤 지휘자 자기 명령 카드
        Assert.Contains(middle, e => e.Kind == "subagent-said" && e.Text == "second line");
        var done = middle.Single(e => e.Kind == "agent").Task!;
        Assert.Equal(("done", "FINAL apples"), (done.Phase, done.Summary));
        // 끝난 말풍선은 snapshot에 넣지 않는다 — 다시 붙은 화면은 기록을 먼저 받으므로 두 번 보인다 (R-C2)
        var midSnap = _hub.Subscribe(room.Id);
        Assert.True(midSnap.Reader.TryRead(out var doneSnap));
        Assert.Null(doneSnap!.Subagents);
        _hub.Unsubscribe(room.Id, midSnap);

        Assert.Null(_hub.Decide(room.Id, middle.Last().Approval!.Id, ApprovalChoice.Allow, null));
        var after = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(after.Concat(middle).Concat(before), e => e.Text == "lost words");
        Assert.DoesNotContain(after, e => e.Kind == "subagents"); // 남은 말풍선이 없다

        var last = _hub.Subscribe(room.Id);
        Assert.True(last.Reader.TryRead(out var idleSnap));
        Assert.Null(idleSnap!.Subagents);
        _hub.Unsubscribe(room.Id, last);
    }

    /// <summary>
    /// 쉬는 경로(실제 기본처럼 IdleGrace &gt; 0 — 턴 끝에 프로세스가 쉬는 중): 백그라운드 작업 목록에 없는 말풍선(전경 · 끝 알림 없이 끊긴 것)은
    /// 턴 끝에 빠진다 — 남기면 다음 턴들 내내 "진행 중" 유령이었다 (/self-review ad101bcdb6 R-C1). 가짜 CLI는 시작만 내고 끝 알림 없이 턴을 끝낸다.
    /// </summary>
    /// <summary>SubagentHandback으로 답을 넘긴 서브에이전트: 끝 알림 summary("delivered as a message" 안내) 대신 넘긴 답이 최종 답.</summary>
    [Fact]
    public async Task Subagent_Handback_IsFinalAnswer()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "subhand please");
        var seen = await Until(ch, e => e.Kind == "idle");
        var done = seen.Single(e => e.Kind == "agent" && e.Task!.Phase == "done").Task!;
        Assert.Equal("HANDED report", done.Summary);
    }

    [Fact]
    public async Task Subagent_RestingTurnEnd_DropsBubblesNotInTaskList()
    {
        _hub.SessionTimings = new() { IdleGrace = TimeSpan.FromSeconds(3) };
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "subcut please");
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Contains(seen, e => e.Kind == "subagent-said" && e.TaskId == "t_cut");
        Assert.True(_hub.IsResting(room.Id), "턴 끝에 쉬는 중이어야 쉬는 경로를 탄다");
        var snap = _hub.Subscribe(room.Id);
        Assert.True(snap.Reader.TryRead(out var first));
        Assert.Null(first!.Subagents);
        _hub.Unsubscribe(room.Id, snap);
        _hub.EndRest(room.Id);
    }

    [Fact]
    public async Task BackgroundSubagent_ApprovalAfterMainResult_StillAnswered()
    {
        // 실제 확인(2026-10-28): 백그라운드 서브에이전트는 메인 result 뒤에 승인을 묻는다 — 프로세스가 쉬는 동안 카드 답이 간다.
        // 첫 턴의 끝(idle)은 카드 앞뒤 어디든 올 수 있다 — 자동 턴(start Prompt 없음)의 끝까지 본다
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "bgagent please");
        // 첫 턴의 끝(진행 칸 정리 · 도는 말풍선 목록)을 본 뒤 답한다 — 답이 먼저 가면 끝 알림이 첫 턴 끝보다 앞설 수 있다 (부하 때 차례가 바뀜)
        var first = await UntilAll(ch, e => e.Kind == "approval", e => e.Kind == "end");
        var card = first.Last(e => e.Kind == "approval").Approval!;
        Assert.True(card.FromAgent);
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var after = await UntilAll(ch, e => e.Kind == "agent" && e.Task!.Phase == "done", e => e.Kind == "start" && e.Prompt is null);
        after.AddRange(await Until(ch, e => e.Kind == "idle"));
        // 첫 턴의 end가 자동 턴 시작보다 늦게 올 수 있다(앞 턴이 끝나는 사이 시작한 자동 턴). LiveEvent는 record라 같은 값의 end 둘을
        // IndexOf가 첫 것으로 찾는다 — 위치로 센다 (10번에 1번꼴 실패하던 원인). 실패하면 알림 차례를 보인다
        var order = string.Join(", ", after.Select(e => e.Kind + (e.Kind == "start" ? (e.Prompt is null ? "(auto)" : "(user)") : "")
            + (e.Kind == "agent" ? "(" + e.Task!.Phase + ")" : "") + (e.Kind == "end" ? (e.Ok == true ? "(ok)" : "(" + e.Text + ")") : "")));
        var done = after.Where(e => e.Kind == "agent" && e.Task!.Phase == "done").ToList();
        Assert.True(done.Count == 1 && done[0].Task!.Status == "completed", order);
        var autoStart = after.FindIndex(s => s.Kind == "start" && s.Prompt is null);
        var ends = after.Skip(autoStart + 1).Where(e => e.Kind == "end").ToList();
        Assert.True(autoStart >= 0, order);
        Assert.True(ends.Count == 1 && ends[0].Ok == true, order);
        // 서브에이전트 말풍선: 쉬는 동안 온 글도 보이고, 첫 턴 끝(화면이 진행 칸을 비움)에 도는 말풍선을 목록으로 되살린다.
        // 자동 턴이 끝나면 끝난 말풍선은 빠진다 — 기록 쪽 말풍선이 대신한다
        var all = first.Concat(after).ToList();
        Assert.Contains(all, e => e.Kind == "subagent-said" && e.TaskId == "t_bg1" && e.Text == "bg words");
        Assert.Contains(all, e => e.Kind == "subagents" && e.Subagents!.Any(b => b.TaskId == "t_bg1" && !b.Done));
        Assert.Equal("bg final", done[0].Task!.Summary);
        var snap = _hub.Subscribe(room.Id);
        Assert.True(snap.Reader.TryRead(out var idle));
        Assert.Null(idle!.Subagents);
        _hub.Unsubscribe(room.Id, snap);
    }

    /// <summary>모든 조건을 본 뒤까지 읽는다 (차례가 정해지지 않은 알림 — 턴 끝과 쉬는 실행의 작업 줄).</summary>
    private static async Task<List<LiveEvent>> UntilAll(Channel<LiveEvent> ch, params Func<LiveEvent, bool>[] all)
    {
        var seen = new List<LiveEvent>();
        var left = all.ToList();
        using var cts = new CancellationTokenSource(Wait);
        await foreach (var ev in ch.Reader.ReadAllAsync(cts.Token))
        {
            if (ev.Kind is "rooms" or "face") continue;
            seen.Add(ev);
            left.RemoveAll(f => f(ev));
            if (left.Count == 0) break;
        }
        return seen;
    }

    [Fact]
    public async Task BackgroundSubagent_NeverDone_ClosedAtCap()
    {
        // 끝 알림이 오지 않고 하나씩 끄기에도 답하지 않으면 상한 뒤에 통째로 정리한다 — 승인 통로가 계속 열려 있지 않게 (/self-review security 42f9d47dc4 C2).
        // 답은 바로 끝나고 작업만 남아 쉰다 (2.1.316). 상한은 이 허브에만 줄인다
        _hub.SessionTimings = new() { Cap = TimeSpan.FromSeconds(1), CloseGrace = TimeSpan.FromSeconds(1), ControlTimeout = TimeSpan.FromSeconds(1) };
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "bghang please");
        var seen = await UntilAll(ch, e => e.Kind == "idle", e => e.Kind == "background" && e.BackgroundCount == 1);
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
        await Until(ch, e => e.Kind == "background" && e.BackgroundCount == 0);
        Assert.Contains("백그라운드 작업 1개를 모두 껐어요: 서브에이전트 'Never ends'", Log());
    }

    [Fact]
    public async Task BackgroundBash_TurnEnds_ThenAutoTurnAnswers()
    {
        // 2.1.316: 답은 바로 끝나고(작업 1개로 쉼), 작업이 끝나면 CLI가 스스로 이어 답한다 — 사용자 말 없는 화면 턴(start Prompt 없음)
        _hub.SessionTimings = new() { IdleGrace = TimeSpan.FromSeconds(2) };
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "bgbash please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal(120, card.BackgroundMinutes); // 쉬는 실행 상한(2시간) — 예전 10분이 아니다 (/cross-review 52ac1810e1 self C3)
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var first = await UntilAll(ch, e => e.Kind == "idle", e => e.Kind == "background" && e.BackgroundCount == 1);
        Assert.True(first.Single(e => e.Kind == "end").Ok);
        var job = Assert.Single(first.First(e => e.Kind == "background" && e.BackgroundCount == 1).Tasks!);
        Assert.Equal(TimeSpan.FromMinutes(ClaudeSession.RestCapMinutes), job.Until - job.Since); // 쉼 알림 · 턴 끝 뒤 다시 알림 — 둘 다 올 수 있다
        Assert.Contains(first, e => e.Kind == "agent" && e.Task!.Kind == TaskEvent.BashKind);

        var auto = await UntilAll(ch, e => e.Kind == "idle", e => e.Kind == "background" && e.BackgroundCount == 0);
        var start = Assert.Single(auto, e => e.Kind == "start");
        Assert.Null(start.Prompt);
        Assert.Contains(auto, e => e.Kind == "agent" && e.Task!.Phase == "done");
        Assert.True(auto.Single(e => e.Kind == "end").Ok);
    }

    [Fact]
    public async Task BackgroundServer_ClosedAtCap_KilledAfterGrace()
    {
        // 안 끝나고 하나씩 끄기에도 답하지 않는 백그라운드 명령: 상한 뒤 stdin을 닫아도 CLI가 안 끝난다 → 유예 뒤 정리 (멈춤 결함, 실제 확인). 정리 표시는 방 기록 줄로
        _hub.SessionTimings = new() { Cap = TimeSpan.FromSeconds(1), CloseGrace = TimeSpan.FromSeconds(1), ControlTimeout = TimeSpan.FromSeconds(1) };
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "bgserver please");
        Assert.True((await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end").Ok);
        await Until(ch, e => e.Kind == "background" && e.BackgroundCount == 0);
        Assert.Contains("백그라운드 작업 1개를 모두 껐어요: 명령 'Serve'", Log());
    }

    [Fact]
    public async Task BackgroundServer_WrapUp_EndsWithoutWaitingForCap()
    {
        // "지금 끝내기": 상한(2시간)을 기다리지 않고 바로 정리 — 쉬는 중(작업 줄이 뜬 뒤)에만 받는다
        _hub.SessionTimings = new() { CloseGrace = TimeSpan.FromSeconds(1) };
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "bgserver please");
        await UntilAll(ch, e => e.Kind == "idle", e => e.Kind == "background" && e.BackgroundCount == 1);
        _hub.WrapUp(room.Id);
        await Until(ch, e => e.Kind == "background" && e.BackgroundCount == 0);
        Assert.Contains("'지금 끝내기'로 백그라운드 작업 1개를 껐어요: 명령 'Serve'", Log());
    }

    [Fact]
    public async Task ResumedSession_GhostResultBeforeTurn_DoesNotCloseStdin()
    {
        // 지난 실행에서 정리된 백그라운드 작업이 있는 세션: CLI가 사용자 말 전에 끝 알림 + 빈 result를 낸다 (실측).
        // 그 result에서 stdin을 닫으면 이번 턴의 승인이 "Stream closed"로 실패했다 (실제 확인) — 승인이 가고 답까지 받아야 한다
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "ghost please");
        var before = await Until(ch, e => e.Kind == "approval");
        Assert.DoesNotContain(before, e => e.Kind == "end"); // 빈 result가 턴 끝으로 새지 않는다 (6f64f4b039 C8)
        var card = before.Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var end = (await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end");
        Assert.True(end.Ok, end.Text);
    }

    [Fact]
    public async Task UnknownNotification_ThenErrorResultWithoutText_EndsTurn()
    {
        // 시작 못 본 끝 알림 뒤 글 없는 실패 result는 거르지 않고 턴을 끝낸다 — 삼키면 stdin이 안 닫혀 방이 멈춘다 (6f64f4b039 C1 · C8)
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "ghostfail please");
        var end = (await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end");
        Assert.False(end.Ok);
    }

    [Fact]
    public async Task BackgroundServer_StopWhileResting_KillsAndLogs()
    {
        // 답은 이미 끝났다 — 쉬는 중 중지는 남은 작업째 정리하고 기록 줄을 남긴다 (턴을 "중지됨"으로 다시 적지 않는다, 6f64f4b039 C4)
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "bgserver please");
        var seen = await UntilAll(ch, e => e.Kind == "idle", e => e.Kind == "background" && e.BackgroundCount == 1);
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
        _hub.Stop(room.Id);
        await Until(ch, e => e.Kind == "background" && e.BackgroundCount == 0);
        Assert.Contains("실행을 멈추면서 백그라운드 작업 1개를 껐어요: 명령 'Serve'", Log());
    }

    [Fact]
    public async Task BackgroundRequestFromSubagent_CardShowsSubagentCap()
    {
        // 서브에이전트가 낸 백그라운드 요청도 쉬는 실행 상한(2시간)까지 돈다 — 예전 서브에이전트 기다림 30분이 아니다 (6f64f4b039 C5 · /cross-review 52ac1810e1 self C3)
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "bgfromagent please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.True(card.FromAgent);
        Assert.Equal(120, card.BackgroundMinutes);
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public async Task Tasks_PlainOrLateProgress_DoNotHoldStdin()
    {
        // C2: subagent_type 없는 task는 기다리지 않고, 끝난 뒤 늦게 온 진행 줄은 다시 열지 않는다 (상한 30분 — 기다리면 시험 시간 초과)
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "bgmisc please");
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
    }

    [Fact]
    public async Task PlanRequest_WithoutPlanFirst_DeniedWithoutCard()
    {
        // 지휘자 검토 S1: 계획 모드로 시작하지 않은 실행의 ExitPlanMode는 카드 없이 거절
        var room = _store.Create("ws", PermissionLevel.Command, "opus", null);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "plan acceptEdits");
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.Contains(seen, e => e.Kind == "denied" && e.Text!.Contains("계획 모드로 시작한 실행이 아니라") && e.Logged == true);
        // 카드 없는 거절도 방 기록 줄로 남는다 (/self-review e464ec29ba C6)
        Assert.Contains("\"decision\":\"거절 (계획 모드로 시작한 실행이 아님)\"", Log());
    }

    [Fact]
    public async Task TerminalStart_Card_LeavesOneTicket()
    {
        // 터미널 곁칸 (결정 "늘 카드"): terminal_start는 카드로 묻는다.
        // 허용하면 name · command만 돌려주고(가짜가 extra 키를 확인) 앱 MCP가 쓸 표를 하나 남긴다
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "terminal please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal(ToolGate.TerminalTool, card.Tool);
        Assert.Equal("python -m http.server 8000", card.Summary);
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var end = (await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end");
        Assert.True(end.Ok, end.Text);
        Assert.True(_terminals.Tokens.TakeApproval(room.Id, "web", "python -m http.server 8000"));
        Assert.False(_terminals.Tokens.TakeApproval(room.Id, "web", "python -m http.server 8000")); // 한 번만
        Assert.Contains("\"tool\":\"터미널\"", Log());
    }

    [Fact]
    public async Task BrowserOpen_OutsideSiteCardOnce_LocalNoCard()
    {
        // 지휘자 브라우저 (결정 "localhost만 묻지 않음"): 밖 사이트는 사이트마다 한 번 카드,
        // localhost · 허용한 사이트의 다른 쪽은 카드 없이. 허용 답은 url만 (가짜가 extra 키를 확인)
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "browse please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal(ToolGate.BrowserTool, card.Tool);
        Assert.Equal("https://example.com/a", card.Summary);
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
        Assert.DoesNotContain(seen, e => e.Kind == "approval"); // localhost · 같은 사이트는 다시 묻지 않음
        Assert.True(_browser!.IsAllowed(room.Id, new Uri("https://example.com/zzz")));
        Assert.False(_browser.IsAllowed(room.Id, new Uri("https://other.example/")));
    }

    [Fact]
    public async Task SendMessage_PeersOn_CardShowsRecipientAndText_AllowCarriesOnlyShownKeys()
    {
        // 다른 세션과 대화 (결정 "보낼 때마다 카드"): 받는 이 · 글을 카드에, 허용 답은 to · message만 (가짜가 summary · notify_when_idle · extra 확인)
        var room = _store.Update(_store.Create("ws", PermissionLevel.App, "opus", null).Id, r => r with { Peers = true })!;
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "peersend please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal(ToolGate.PeerCardTool, card.Tool);
        Assert.Equal("받는 이: desk [6e6da5]\n\nhello peer", card.Summary);
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var end = (await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end");
        Assert.True(end.Ok, end.Text);
        Assert.Contains("\"tool\":\"다른 세션에 보내기\"", Log());
    }

    [Fact]
    public async Task SendMessage_SwitchOffWhileCardOpen_AllowDenied()
    {
        // 카드에 답한 사이 스위치를 끄면 허용을 눌러도 보내지 않는다 (/cross-review d0d314549e 1-F2)
        var room = _store.Update(_store.Create("ws", PermissionLevel.App, "opus", null).Id, r => r with { Peers = true })!;
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "peersend please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        _store.Update(room.Id, r => r with { Peers = false });
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var end = (await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end");
        Assert.False(end.Ok);
        Assert.Contains("다른 세션과 대화", end.Text);
    }

    [Fact]
    public async Task SendMessage_RecipientWithLineBreak_DeniedWithoutCard()
    {
        // 받는 이에 줄바꿈 — 카드 모양을 흉내 낼 수 있어 카드 없이 거절 (security C6)
        var room = _store.Update(_store.Create("ws", PermissionLevel.App, "opus", null).Id, r => r with { Peers = true })!;
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "peersend nl");
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.Contains("제어 글자", seen.Single(e => e.Kind == "end").Text);
    }

    [Fact]
    public void ChromeAddress_ThisAppAndNonHttpRefused_OthersAllowed()
    {
        // Chrome 주소 (security C1): 이 앱 · 대시보드 포트(로컬 변형 포함)와 http · https 밖은 거절, 그 밖 · 기록 이동은 받는다
        using var browser = new AgentBrowser(() => _options.DataFolder, () => null, () => [5290, 5280]);
        using var hub = new RoomHub(_store, new ChatTranscripts(() => Path.Combine(_dir, "projects")), Options.Create(_options)) { Browser = browser };
        string? Nav(string url) => ToolGate.ChromeAddressProblem(browser, ClaudeArgs.ChromeNavigateTool, System.Text.Json.JsonSerializer.Serialize(new { url }));
        foreach (var bad in new[] { "http://localhost:5290/Room/x", "localhost:5290", "http://127.0.0.1:5280/", "http://[::1]:5290", "http://localhost.:5290", "javascript:alert(1)", "file:///C:/x", "chrome://settings", "" })
            Assert.NotNull(Nav(bad));
        foreach (var ok in new[] { "https://example.com", "example.com/a", "http://localhost:3000/", "forward", "back" })
            Assert.Null(Nav(ok));
        // browser_batch: navigate 항목 하나라도 막힌 주소면 거절, 다른 항목은 보지 않는다
        string? Batch(object actions) => ToolGate.ChromeAddressProblem(browser, ClaudeArgs.ChromeBatchTool, System.Text.Json.JsonSerializer.Serialize(new { actions }));
        Assert.NotNull(Batch(new object[] { new { name = "computer", input = new { action = "left_click" } }, new { name = "navigate", input = new { url = "http://localhost:5290" } } }));
        Assert.Null(Batch(new object[] { new { name = "navigate", input = new { url = "https://example.com" } }, new { name = "find", input = new { query = "x" } } }));
        Assert.NotNull(ToolGate.ChromeAddressProblem(browser, ClaudeArgs.ChromeBatchTool, "{}"));
    }

    [Fact]
    public async Task SendMessage_PeersOff_DeniedWithoutCard()
    {
        // 스위치를 끈 방(실행 중에 끈 경우와 같은 길)은 카드 없이 거절 — 방 기록 줄도
        var room = _store.Create("ws", PermissionLevel.App, "opus", null);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "peersend please");
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.False(seen.Single(e => e.Kind == "end").Ok);
        Assert.Contains(seen, e => e.Kind == "denied" && e.Logged == true);
        Assert.Contains("\"decision\":\"거절 (다른 세션과 대화를 끔)\"", Log());
    }

    [Fact]
    public async Task ChromePeers_ReachSpec_OnlyAtAppLevel()
    {
        // 방 설정 → 실행 값: 앱 단계면 Chrome · Peers가 실리고 규칙 글에 안내가 붙는다 (다른 세션 말 규칙은 받는 방만). 명령 단계로 내리면 안내가 빠지고 받기도 끈다
        var room = _store.Update(_store.Create("ws", PermissionLevel.App, "opus", null).Id, r => r with { Chrome = true, Peers = true })!;
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "echo hi");
        await Until(ch, e => e.Kind == "idle");
        RunSpec app;
        lock (_specs) app = _specs.Last();
        Assert.Equal((true, true), (app.Chrome, app.Peers));
        Assert.Contains("mcp__claude-in-chrome__", app.AppendSystemPrompt);
        Assert.Contains("SendMessage", app.AppendSystemPrompt);
        Assert.Contains(RoomRules.PeerMessageRule, app.AppendSystemPrompt);

        _store.Update(room.Id, r => r with { Level = PermissionLevel.Command });
        _hub.Send(room.Id, "echo again");
        await Until(ch, e => e.Kind == "idle");
        RunSpec command;
        lock (_specs) command = _specs.Last();
        Assert.DoesNotContain("--chrome", ClaudeArgs.Build(command, ["opus"]));
        Assert.DoesNotContain("mcp__claude-in-chrome__", command.AppendSystemPrompt);
        Assert.DoesNotContain("SendMessage", command.AppendSystemPrompt);
        Assert.DoesNotContain(RoomRules.PeerMessageRule, command.AppendSystemPrompt);
        Assert.Contains(ClaudeArgs.InboundRefuse, ClaudeArgs.Build(command, ["opus"]));
    }

    [Fact]
    public async Task TerminalStart_Denied_LeavesNoTicket()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "terminal please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null));
        Assert.False((await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end").Ok);
        Assert.False(_terminals.Tokens.TakeApproval(room.Id, "web", "python -m http.server 8000"));
    }

    [Fact]
    public async Task CardLeftAtRunEnd_LoggedAndDoneBeforeEnd()
    {
        // 실행이 끝날 때 남은 카드: 기록 · approval-done이 end보다 먼저 — 화면이 턴 끝에 기록을 다시 받을 때 그 줄이 있게 (/self-review e464ec29ba C3)
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        var extra = _hub.RequestApprovalAsync(room.Id, ApprovalRequest.Parse("""{"tool_name":"Bash","input":{"command":"dir"}}""")!, CancellationToken.None);
        var card2 = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var seen = await Until(ch, e => e.Kind == "idle");
        var done = seen.FindIndex(e => e.Kind == "approval-done" && e.Approval!.Id == card2.Id);
        Assert.InRange(done, 0, seen.FindIndex(e => e.Kind == "end"));
        Assert.Equal("실행 끝남", seen[done].Text);
        Assert.False((await extra)!.Allow);
        Assert.Contains("\"decision\":\"실행 끝남\"", Log());
    }

    [Fact]
    public async Task PlanCard_DenyPassesReasonToReplan()
    {
        var room = _store.Create("ws", PermissionLevel.Command, "opus", null);
        _store.Update(room.Id, r => r with { PlanNext = true });
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "plan please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, "테스트를 먼저"));
        var end = (await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end");
        Assert.False(end.Ok);
        Assert.Contains("테스트를 먼저", end.Text);
        Assert.Contains("계획을 고친 뒤", end.Text); // 지휘자에게 다시 계획하라고 전한다
        Assert.True(_store.Get(room.Id)!.PlanNext); // 승인 전까지 그대로
    }

    [Fact]
    public async Task PlanCard_LoweredBelowEdit_CanOnlyBeDenied()
    {
        var room = _store.Create("ws", PermissionLevel.Command, "opus", null);
        _store.Update(room.Id, r => r with { PlanNext = true });
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "plan please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        _store.Update(room.Id, r => r with { Level = PermissionLevel.Read });
        Assert.Contains("거절만", _hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public async Task LoweredLevel_PendingCardCanOnlyBeDenied()
    {
        // /self-review security 8ccecae84d C1: 카드가 뜬 뒤 곁칸에서 명령 아래로 내리면 허용을 받지 않는다
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        _store.Update(room.Id, r => r with { Level = PermissionLevel.Read });
        Assert.Contains("거절만", _hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public async Task LoweredLevel_DeniesNewAskWithoutCard()
    {
        // 내리기는 실행 중인 턴에도 바로: 그 뒤 오는 명령 승인 요청은 카드 없이 거절 (시작 때 단계를 읽었든 아니든 같은 결과)
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        _store.Update(room.Id, r => r with { Level = PermissionLevel.Read });
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.Contains(seen, e => e.Kind == "denied");
    }

    [Fact]
    public async Task AbortedRequest_ClosesCardAsCut()
    {
        // 실행 쪽이 먼저 끊긴 경우 (요청 취소) — 카드는 "끊김"으로 닫히고 거절로 끝난다.
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        await Until(ch, e => e.Kind == "approval");
        using var abort = new CancellationTokenSource();
        var second = _hub.RequestApprovalAsync(room.Id, ApprovalRequest.Parse("""{"tool_name":"Bash","input":{"command":"dir"}}""")!, abort.Token);
        var card2 = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal("dir", card2.Summary);
        abort.Cancel();
        var answer = await second;
        Assert.False(answer!.Allow);
        Assert.Equal("끊김", (await Until(ch, e => e.Kind == "approval-done" && e.Approval!.Id == card2.Id)).Last().Text);
        _hub.Stop(room.Id);
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public async Task WithdrawnRequest_ClosesCardAsCut()
    {
        // CLI가 control_cancel_request로 요청을 거두면 카드는 "끊김"으로 닫히고 실행은 이어진다 (/self-review 7d839f4aa5 C1)
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "cancel it");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        var done = (await Until(ch, e => e.Kind == "approval-done")).Last();
        Assert.Equal(card.Id, done.Approval!.Id);
        Assert.Equal("끊김", done.Text);
        Assert.NotNull(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null)); // 거둔 요청은 허용으로 기록되지 않는다
        Assert.True((await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end").Ok);
        Assert.Contains("\"decision\":\"끊김\"", Log());
    }

    [Fact]
    public async Task RiskyExtraInput_CanOnlyBeDenied()
    {
        // 명령 밖의 입력은 카드에 보이고, 위험한 이름(dangerously · bypass)이 있으면 거절만 (/self-review 5e747ff851 C1)
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        await Until(ch, e => e.Kind == "approval");
        var request = ApprovalRequest.Parse("""{"tool_name":"Bash","input":{"command":"dir","run_in_background":true,"dangerouslyDisableSandbox":true}}""")!;
        var task = _hub.RequestApprovalAsync(room.Id, request, CancellationToken.None);
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.True(card.Risky);
        Assert.Equal("run_in_background=true, dangerouslyDisableSandbox=true", card.Extra);
        Assert.NotNull(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null));
        Assert.False((await task)!.Allow);
        _hub.Stop(room.Id);
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public async Task TwoPendingApprovals_AreDecidedSeparately()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        var first = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        var secondTask = _hub.RequestApprovalAsync(room.Id, ApprovalRequest.Parse("""{"tool_name":"PowerShell","input":{"command":"Get-Date"}}""")!, CancellationToken.None);
        var second = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.NotEqual(first.Id, second.Id);

        Assert.Null(_hub.Decide(room.Id, second.Id, ApprovalChoice.Deny, null));
        Assert.False((await secondTask)!.Allow);
        Assert.Null(_hub.Decide(room.Id, first.Id, ApprovalChoice.Allow, null)); // 다른 카드는 그대로 남아 있다
        Assert.True((await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end").Ok);
    }

    [Fact]
    public async Task LateRequestAfterRunEnds_GetsNoCard()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        _hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null);
        await Until(ch, e => e.Kind == "idle");

        // 실행이 끝난 뒤의 승인 요청은 카드 없이 거절된다 (그 세대의 실행이 아님)
        Assert.Null(await _hub.RequestApprovalAsync(room.Id, ApprovalRequest.Parse("""{"tool_name":"Bash","input":{"command":"whoami"}}""")!, CancellationToken.None));
    }

    [Fact]
    public async Task TruncatedCommand_CanOnlyBeDenied()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        await Until(ch, e => e.Kind == "approval");
        var longCommand = new string('x', ApprovalRequest.MaxSummaryChars + 10);
        var request = ApprovalRequest.Parse($$$"""{"tool_name":"Bash","input":{"command":"{{{longCommand}}}"}}""")!;
        var task = _hub.RequestApprovalAsync(room.Id, request, CancellationToken.None);
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.True(card.Truncated);
        Assert.NotNull(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null)); // 다 보지 못한 명령은 허용 못 함
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null));
        Assert.False((await task)!.Allow);
        _hub.Stop(room.Id);
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public void InheritedCommandRules_AreListed()
    {
        var room = CommandRoom();
        Directory.CreateDirectory(Path.Combine(_dir, "ws", ".claude"));
        File.WriteAllText(Path.Combine(_dir, "ws", ".claude", "settings.json"),
            """{"permissions":{"allow":["Bash(unity test:*)","Read","mcp__x","PowerShell(Get-Date)"]}}""");
        File.WriteAllText(Path.Combine(_dir, "ws", ".claude", "settings.local.json"), "{ broken");
        var rules = _hub.InheritedCommandRules(room);
        Assert.Contains(("작업 폴더", "Bash(unity test:*)"), rules);
        Assert.Contains(("작업 폴더", "PowerShell(Get-Date)"), rules);
        Assert.DoesNotContain(rules, r => r.Rule == "Read" || r.Rule == "mcp__x");
    }

    [Fact]
    public async Task NoAnswer_TimesOutAsDeny()
    {
        _options.ApprovalTimeoutSeconds = 2;
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal("시간 초과", seen.Single(e => e.Kind == "approval-done").Text);
        var end = seen.Single(e => e.Kind == "end");
        Assert.False(end.Ok);
        Assert.Contains("시간 안에", end.Text);
    }

    [Fact]
    public async Task Stop_DeniesPendingApproval()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        _hub.Stop(room.Id);
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal("중지됨", seen.Single(e => e.Kind == "approval-done").Text);
        Assert.NotNull(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null)); // 끝난 카드는 받지 않는다
    }

    /// <summary>"이 턴 동안 묻지 않기": 다음 명령은 카드 없이 · 꼭 묻는 명령은 카드 · 승인 기록에 남음 · 다음 턴에는 다시 카드.</summary>
    [Fact]
    public async Task TurnAllow_SkipsCardsUntilTurnEnds()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve3");
        var first = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal("echo one", first.Summary);
        Assert.True(first.TurnAllow);
        Assert.Null(_hub.Decide(room.Id, first.Id, ApprovalChoice.AllowTurn, null));

        var seen = await Until(ch, e => e.Kind == "approval"); // 둘째(echo two)는 건너뛰고 셋째 git push
        Assert.True(seen.Single(e => e.Kind == "trust").Trust);
        var push = seen.Last().Approval!;
        Assert.Equal("git push", push.Summary);
        Assert.False(push.TurnAllow);
        Assert.True(ShownTrust(room.Id));
        Assert.NotNull(_hub.Decide(room.Id, push.Id, ApprovalChoice.AllowTurn, null));
        Assert.Null(_hub.Decide(room.Id, push.Id, ApprovalChoice.Allow, null));

        var end = await Until(ch, e => e.Kind == "idle");
        Assert.True(end.Single(e => e.Kind == "end").Ok);
        Assert.False(end.Single(e => e.Kind == "trust").Trust);
        Assert.False(ShownTrust(room.Id));
        var log = Log();
        Assert.Contains("echo two", log);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Count(log, "\"decision\":\"" + RoomCards.TurnAllowLabel + "\""));
        var (_, note) = RoomNotes.Parse(log.Split('\n').First(l => l.Contains("echo two")))!.Value;
        Assert.False(note.Denied); // 방 기록에서 거절 줄로 보이지 않는다

        _hub.Send(room.Id, "approve please");
        Assert.Equal("git status", (await Until(ch, e => e.Kind == "approval")).Last().Approval!.Summary);
        _hub.Stop(room.Id);
        await Until(ch, e => e.Kind == "idle");
    }

    /// <summary>끄기 · 중지로 바로 꺼진다 (화면 표시도).</summary>
    [Fact]
    public async Task TurnAllow_OffAndStop_EndTrust()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve3");
        var first = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, first.Id, ApprovalChoice.AllowTurn, null));
        await Until(ch, e => e.Kind == "approval");
        _hub.EndTurnTrust(room.Id);
        Assert.False(ShownTrust(room.Id));
        Assert.False((await Until(ch, e => e.Kind == "trust")).Last().Trust);
        _hub.Stop(room.Id);
        await Until(ch, e => e.Kind == "idle");

        _hub.Send(room.Id, "approve3");
        first = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, first.Id, ApprovalChoice.AllowTurn, null));
        await Until(ch, e => e.Kind == "approval");
        Assert.True(ShownTrust(room.Id));
        _hub.Stop(room.Id);
        Assert.False(ShownTrust(room.Id));
        await Until(ch, e => e.Kind == "idle");
    }

    /// <summary>누르는 순간 떠 있는 다른 명령 카드도 같이 허용 — 거절만 받는 카드는 그대로.</summary>
    [Fact]
    public async Task TurnAllow_AnswersOtherOpenCommandCards()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve3");
        var first = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        var other = _hub.RequestApprovalAsync(room.Id, new ApprovalRequest("Bash", "echo other", null), default);
        var cut = _hub.RequestApprovalAsync(room.Id, new ApprovalRequest("Bash", "echo cut…", null, true), default);
        await Until(ch, e => e.Kind == "approval" && e.Approval!.Summary == "echo cut…");

        Assert.Null(_hub.Decide(room.Id, first.Id, ApprovalChoice.AllowTurn, null));
        Assert.True((await other.WaitAsync(Wait))!.Allow);
        Assert.False(cut.IsCompleted);

        _hub.Stop(room.Id);
        Assert.False((await cut.WaitAsync(Wait))!.Allow);
        await Until(ch, e => e.Kind == "idle");
    }

    [Theory]
    [InlineData("git push")]
    [InlineData("git -C x push origin main")]
    [InlineData("git reset --hard HEAD~1")]
    [InlineData("rm -rf build")]
    [InlineData("rm -r x")]
    [InlineData("rm --recursive x")]
    [InlineData("Remove-Item -LiteralPath x -Recurse -Force")]
    [InlineData("ri x -r")]
    [InlineData("rd /s /q x")]
    [InlineData("del /s x")]
    [InlineData("[IO.Directory]::Delete('x', $true)")]
    [InlineData("python -c \"import shutil; shutil.rmtree('x')\"")]
    [InlineData("notepad .claude/settings.json")]
    [InlineData(@"type C:\Users\x\.claude\settings.json")]
    [InlineData("cat .mcp.json")]
    [InlineData("echo x >> CLAUDE.md")]
    [InlineData("dir\ngit push")]
    [InlineData("git clean -fdx")]
    [InlineData("Get-ChildItem x -Recurse -Filter *.meta | Remove-Item -Force")]
    [InlineData("gci -r | ri")]
    [InlineData("ls -r | % { rm $_ }")]
    [InlineData("rd x /q/s")]
    [InlineData("find . -name x -delete")]
    [InlineData("powershell -enc aGVsbG8=")]
    [InlineData("iex (Get-Content x -Raw)")]
    [InlineData("type CLAUDE.local.md")]
    [InlineData("Add-Content PROJECT.md x")]
    [InlineData("Set-Content REVIEW_GUIDELINES.md x")]
    [InlineData("echo x >> src/appsettings.Development.json")]
    [InlineData("copy x Orchestration/Publish_Output/modes.json")]
    [InlineData("echo x > .git/hooks/pre-commit")]
    [InlineData("code .vscode/tasks.json")]
    [InlineData(@"copy x ""C:\Users\x\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\y.lnk""")]
    public void MustAsk_Listed(string command)
    {
        Assert.True(ApprovalRules.MustAsk(command));
        Assert.False(new ApprovalRequest("Bash", command, null).TurnAllowable);
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("git log --oneline")]
    [InlineData("dotnet test --filter X")]
    [InlineData("Get-ChildItem")]
    [InlineData("rm file.txt")]
    [InlineData("Remove-Item x.txt -Force")]
    [InlineData("del x.txt")]
    [InlineData("$p = Join-Path $env:LOCALAPPDATA 'x'\nGet-Content $p")]
    [InlineData(@"dotnet test Orchestration\HB_Chat\tests\HB.Chat.Tests")] // 평소 경로 · 스크립트는 뺐다 (결정)
    [InlineData("powershell -File build.ps1")]
    [InlineData("Get-ChildItem x -Recurse | Select-Object Name")]
    public void MustAsk_Others(string command)
    {
        Assert.False(ApprovalRules.MustAsk(command));
        Assert.True(new ApprovalRequest("PowerShell", command, null).TurnAllowable);
    }

    /// <summary>서버 요약 중간 글이 진행 중 화면으로 간다 — 다시 열 때 보낼 글(Partial)에는 넣지 않는다, 기록으로 그려진다.</summary>
    [Fact]
    public async Task Narration_Broadcast_NotInPartial()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "narrate");
        var seen = await Until(ch, e => e.Kind == "approval");
        Assert.Equal("middle summary", seen.Single(e => e.Kind == "narration").Text);
        var snapshot = (await Until(_hub.Subscribe(room.Id), e => e.Kind == "snapshot")).Last();
        Assert.Equal("", snapshot.Text);
        _hub.Stop(room.Id);
        await Until(ch, e => e.Kind == "idle");
    }

    /// <summary>턴 도중 방을 다시 열면 세션 기록에 들어간 말 · 글은 snapshot이 다시 보내지 않는다 — 기록에 없을 때는 내 말을 그대로 보낸다.</summary>
    [Fact]
    public async Task Snapshot_SkipsWhatTheTranscriptHas()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        await Until(ch, e => e.Kind == "approval");
        var early = (await Until(_hub.Subscribe(room.Id), e => e.Kind == "snapshot")).Last();
        Assert.Equal("approve please", early.Prompt);
        _hub.Stop(room.Id);
        await Until(ch, e => e.Kind == "idle");

        _hub.Send(room.Id, "commit");
        var live = await Until(ch, e => e.Kind == "approval");
        Assert.Equal(["one", "\n\n", "two"], live.Where(e => e.Kind == "delta").Select(e => e.Text)); // 글 블록 사이는 빈 줄로 — 첫 블록 앞은 띄우지 않는다
        var snapshot = (await Until(_hub.Subscribe(room.Id), e => e.Kind == "snapshot")).Last();
        Assert.Null(snapshot.Prompt);
        Assert.Equal("two", snapshot.Text); // "one"은 기록에 있다
        _hub.Stop(room.Id);
        await Until(ch, e => e.Kind == "idle");
    }

    /// <summary>
    /// 같은 Bash 호출이 같은 오류(걸린 시간만 다름)로 3번 연속 → 메인에 알림 한 번 (4번째에는 더 없음, 사이의 거절은 세지도 끊지도 않음),
    /// 서브에이전트도 따로 한 번. 진행 칸 repeat 줄 + 방 기록 줄(흐린 줄 아님), 턴은 끝까지 간다.
    /// </summary>
    [Fact]
    public async Task RepeatFailures_AlertOncePerScope()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "repeatfail");
        var events = await Until(ch, e => e.Kind == "idle");
        var repeats = events.Where(e => e.Kind == "repeat").ToList();
        Assert.Equal(2, repeats.Count);
        Assert.All(repeats, r => Assert.True(r.Logged));
        Assert.StartsWith("Bash nope — 같은 호출이 같은 오류로 3번 연속 실패했어요", repeats[0].Text);
        Assert.StartsWith("서브에이전트", repeats[1].Text);
        Assert.Contains("Read", repeats[1].Text);
        Assert.DoesNotContain("not found", repeats[0].Text); // 오류 글은 싣지 않는다

        var notes = Log().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => RoomNotes.Parse(l)!.Value.Item2)
            .Where(n => n.Text.Contains("연속 실패", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, notes.Count);
        Assert.All(notes, n => Assert.False(n.Denied));
    }

    /// <summary>CLI가 스스로 거절한 호출: 승인 기록에 남아 방 기록의 주황 줄이 되고, 이유 · 도구 이름이 비면 기본 문구, 대상은 도구 호출에서.</summary>
    [Fact]
    public async Task CliDenied_LoggedWithDefaultReason()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "clideny");
        var denied = (await Until(ch, e => e.Kind == "idle")).Where(e => e.Kind == "denied").ToList();
        Assert.Equal(2, denied.Count);
        Assert.All(denied, d => Assert.True(d.Logged)); // 턴 끝에 진행 칸 줄을 지우고 기록 줄로
        Assert.Contains("denied.md", denied[0].Text);
        Assert.EndsWith(": " + RoomHub.CliDeniedReason, denied[0].Text);
        Assert.Equal("도구: " + RoomHub.CliDeniedReason, denied[1].Text);

        var notes = Log().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => RoomNotes.Parse(l)!.Value.Item2).ToList();
        Assert.Equal(2, notes.Count);
        Assert.All(notes, n => Assert.True(n.Denied));
        Assert.Contains(RoomHub.CliDeniedReason, notes[0].Text);
        Assert.Contains("denied.md", notes[0].Text);
    }

    /// <summary>켜져 있으면 카드 없이 허용 · 기록하고, 단계를 내린 뒤에는(곁칸 끄기 전이라도) 카드로 간다 — 카드에서도 허용은 받지 않는다.</summary>
    [Fact]
    public async Task TurnAllow_RechecksLevel()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve3");
        var first = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, first.Id, ApprovalChoice.AllowTurn, null));
        await Until(ch, e => e.Kind == "approval"); // git push에서 멈춰 턴이 이어진다

        Assert.True((await _hub.RequestApprovalAsync(room.Id, new ApprovalRequest("Bash", "echo auto", null), default))!.Allow);
        Assert.Contains("echo auto", Log());

        _store.Update(room.Id, r => r with { Level = PermissionLevel.Read });
        Assert.True(ShownTrust(room.Id));
        var late = _hub.RequestApprovalAsync(room.Id, new ApprovalRequest("Bash", "echo late", null), default);
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal("echo late", card.Summary);
        Assert.NotNull(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        _hub.Stop(room.Id);
        Assert.False((await late.WaitAsync(Wait))!.Allow);
        await Until(ch, e => e.Kind == "idle");
    }

    /// <summary>명령 도구 밖 · 거절만 받는 카드에는 쓰지 못한다.</summary>
    [Fact]
    public void TurnAllowable_CommandCardsOnly()
    {
        Assert.False(new ApprovalRequest("Write", "x.txt", null).TurnAllowable);
        Assert.False(new ApprovalRequest("Bash", "echo", null, true).TurnAllowable);
        Assert.False(new ApprovalRequest("Bash", "echo", null) { Risky = true }.TurnAllowable);
    }

    [Fact]
    public async Task Interrupt_DeniesPendingCard()
    {
        // 끼어들기는 기다리던 승인을 "끼어들기"로 거절하고 지금 실행을 끝낸다
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Interrupt(room.Id, "hello instead"));
        var done = await Until(ch, e => e.Kind == "approval-done");
        Assert.Equal(card.Id, done.Last().Approval!.Id);
        Assert.Equal("끼어들기", done.Last().Text);
        var seen = await Until(ch, e => e.Kind == "start");
        Assert.Equal("hello instead", seen.Last().Prompt);
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public async Task SnapshotShowsPendingCard()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        var late = _hub.Subscribe(room.Id); // 화면을 새로 연 경우
        var first = await Until(late, e => e.Kind == "approval");
        Assert.Equal(card.Id, first.Last().Approval!.Id);
        // 새로 연 화면의 표정은 승인 기다림 (tool 재전송이 덮지 않게 화면은 tool로 표정을 바꾸지 않는다 — 83b453653b C1)
        Assert.Equal("Approval", first.Single(e => e.Kind == "snapshot").Face);
        _hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null);
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public async Task OtherApprovalRequests_AreDeniedWithoutCard()
    {
        // 읽기 방에 혹시 쓰기 요청이 와도 묻지 않고 거절 (명령 방은 아래 OutsideWrite_CommandRoom_Card)
        foreach (var level in new[] { PermissionLevel.Read })
        {
            var room = _store.Create("ws", level, "opus", null);
            var ch = _hub.Subscribe(room.Id);
            _hub.Send(room.Id, "write it");
            var seen = await Until(ch, e => e.Kind == "idle");
            Assert.DoesNotContain(seen, e => e.Kind is "approval" or "question");
            // 호스트 거절에는 CLI의 permission_denied 줄이 없어 앱이 "거절됨" 줄을 낸다 (3차 a 실제 확인)
            var denied = seen.Single(e => e.Kind == "denied").Text;
            Assert.Contains(@"Write C:\outside\x.txt", denied);
            Assert.Contains("작업 폴더 밖", denied); // 쓰기는 까닭을 알린다 (사용자 보고 2026-10-30)
            var end = seen.Single(e => e.Kind == "end");
            Assert.False(end.Ok);
            Assert.Contains(ClaudeRunner.NoWriteApprover, end.Text);
        }
    }

    /// <summary>
    /// 도구 × 단계 판정 표: "허용"(카드 없이) · "카드 이름" · "거절"(카드 없이). 판정 차례가 바뀌거나 갈래가 빠지면 여기서 걸린다.
    /// 카드에는 거절로 답한다 — 허용한 뒤의 일은 카드마다의 시험이 본다.
    /// </summary>
    [Theory]
    [InlineData(PermissionLevel.Read)]
    [InlineData(PermissionLevel.Command)]
    [InlineData(PermissionLevel.App)]
    public async Task VerdictTable_ToolByLevel(PermissionLevel level)
    {
        _options.AppWrites = new AppWriteStore(Path.Combine(_dir, "data", "app-writes.json"), p => Directory.Exists(p) ? null : "없는 폴더입니다.");
        var room = WorkModeRoom(level);
        string WriteInput(string folder) => new JsonObject { ["file_path"] = Path.Combine(_dir, folder, "a.txt"), ["content"] = "x" }.ToJsonString();
        string ShowInput(string file) => new JsonObject { ["paths"] = new JsonArray(ShowFile(file)) }.ToJsonString();
        const string Question = """{"questions":[{"question":"Which?","header":"H","options":[{"label":"A"},{"label":"B"}],"multiSelect":false}]}""";
        (string Name, string Tool, string Input, string Read, string Command, string App)[] table =
        [
            ("명령", "Bash", """{"command":"git status"}""", "거절", "카드 Bash", "카드 Bash"),
            ("명령 PS", "PowerShell", """{"command":"Get-Date"}""", "거절", "카드 PowerShell", "카드 PowerShell"),
            ("안쪽 쓰기", "Write", WriteInput("ws"), "거절", "거절", "허용"), // 명령 방: CLI가 스스로 허용하지 않고 넘긴 작업 폴더 안 쓰기 = 보호된 파일
            ("바깥 쓰기", "Write", WriteInput("elsewhere"), "거절", "카드 Write", "카드 Write"),
            ("설정 쓰기", "Edit", """{"file_path":"C:\\x\\.claude\\settings.json","old_string":"a","new_string":"b"}""", "거절", "거절", "거절"),
            ("경로 없는 쓰기", "Write", """{"content":"x"}""", "거절", "거절", "거절"),
            ("읽기", "Read", """{"file_path":"C:\\x.txt"}""", "거절", "거절", "거절"),
            ("질문", "AskUserQuestion", Question, "질문", "질문", "질문"),
            ("질문 모양 틀림", "AskUserQuestion", "{}", "거절", "거절", "거절"),
            ("검색", "WebSearch", """{"query":"x"}""", "허용", "허용", "허용"),
            ("웹 공개", "WebFetch", """{"url":"https://example.com/","prompt":"p"}""", "허용", "허용", "허용"),
            ("웹 로컬", "WebFetch", """{"url":"http://localhost:1/","prompt":"p"}""", "거절", "거절", "거절"),
            ("계획", "ExitPlanMode", """{"plan":"# P"}""", "거절", "거절", "거절"),
            ("새 방", "mcp__hb-chat__room_open", """{"workspace":"ws","level":"read","model":"opus","prompt":"hi"}""", "카드 mcp__hb-chat__room_open", "카드 mcp__hb-chat__room_open", "카드 mcp__hb-chat__room_open"),
            ("터미널", "mcp__hb-chat__terminal_start", """{"name":"web","command":"npm run dev"}""", "거절", "카드 터미널", "카드 터미널"),
            ("터미널 이름 틀림", "mcp__hb-chat__terminal_start", """{"name":"a b","command":"x"}""", "거절", "거절", "거절"),
            ("브라우저 밖", "mcp__hb-chat__browser_open", """{"url":"https://example.com/"}""", "거절", "카드 브라우저", "카드 브라우저"),
            ("브라우저 로컬", "mcp__hb-chat__browser_open", """{"url":"http://localhost:5173/"}""", "거절", "허용", "허용"),
            ("agy", "mcp__hb-chat__agy_run", """{"request":"look","files":[]}""", "거절", "카드 agy", "카드 agy"),
            ("파일 보이기", FileTools.ShowTool, ShowInput("ws/show.txt"), "허용", "허용", "허용"),
            ("바깥 파일 보이기", FileTools.ShowTool, ShowInput("elsewhere/show.txt"), "카드 파일 보여주기", "카드 파일 보여주기", "카드 파일 보여주기"),
            ("비밀 파일 보이기", FileTools.ShowTool, ShowInput("elsewhere/.env"), "거절", "거절", "거절"),
            ("파일 보이기 모양 틀림", FileTools.ShowTool, """{"paths":"a.txt"}""", "거절", "거절", "거절"),
            ("Chrome", "mcp__claude-in-chrome__navigate", """{"url":"https://example.com/"}""", "거절", "거절", "허용"),
            ("Chrome 파일 주소", "mcp__claude-in-chrome__navigate", """{"url":"file:///C:/x"}""", "거절", "거절", "거절"),
            ("다른 세션 꺼짐", "SendMessage", """{"to":"a [1]","message":"m"}""", "거절", "거절", "거절"),
            ("외부 요청", "mcp__hb-orchestration__run_mode", """{"mode":"design_main","input":"x"}""", "허용", "허용", "카드 mcp__hb-orchestration__run_mode"),
            ("작업 모드", "mcp__hb-orchestration__run_mode", WorkInput, "거절", "카드 작업 모드", "카드 작업 모드"),
            ("되돌리기", "mcp__hb-orchestration__work_revert", """{"runId":"0123456789"}""", "거절", "카드 작업 되돌리기", "카드 작업 되돌리기"),
            ("켠 서버", "mcp__tool1__do", "{}", "허용", "허용", "허용"),
            ("모르는 서버", "mcp__nope__do", "{}", "거절", "거절", "거절"),
            ("모르는 도구", "Nope", "{}", "거절", "거절", "거절"),
        ];
        var asks = Path.Combine(_dir, "asks.txt");
        File.WriteAllLines(asks, table.Select(t => t.Tool + "\t" + t.Input));
        int Answered() => File.Exists(asks + ".out") ? File.ReadAllLines(asks + ".out").Length : 0;
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "asks " + asks);
        var cards = new Dictionary<int, string>();
        while ((await Until(ch, e => e.Kind is "approval" or "question" or "idle")).Last() is { Kind: not "idle" } ev)
        {
            cards[Answered()] = ev.Approval is { } a ? "카드 " + a.Tool : "질문"; // 하나씩 묻고 답을 적으므로 지금까지의 답 수 = 묻는 줄
            Assert.Null(ev.Approval is { } card ? _hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null) : _hub.Answer(room.Id, ev.Question!.Id, null));
        }
        var answers = File.ReadAllLines(asks + ".out").Select(l => (string?)JsonNode.Parse(l)!["behavior"]).ToList();
        Assert.Equal(table.Length, answers.Count);
        Assert.Equal(
            table.Select(t => $"{t.Name}: {(level switch { PermissionLevel.Read => t.Read, PermissionLevel.Command => t.Command, _ => t.App })}"),
            table.Select((t, i) => $"{t.Name}: {(cards.TryGetValue(i, out var card) ? card : answers[i] == "allow" ? "허용" : "거절")}"));
    }

    private string ShowFile(string name)
    {
        var path = Path.Combine(_dir, name.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    /// <summary>폴더 밖 파일 카드: 밖 파일의 전체 경로와 크기만 묻고, 읽기 방에서도 허용한다. 허용은 입력을 바꾸지 않고 그 목록의 표를 한 장 남긴다.</summary>
    [Theory]
    [InlineData(ApprovalChoice.Allow)]
    [InlineData(ApprovalChoice.Deny)]
    public async Task FileShow_OutsideCard_ReadRoom(ApprovalChoice choice)
    {
        var room = ModeRoom(PermissionLevel.Read, ask: false);
        var (inside, outside) = (ShowFile("ws/in.txt"), ShowFile("elsewhere/out.txt"));
        var input = new JsonObject { ["paths"] = new JsonArray(inside, outside), ["note"] = "둘" };
        var asks = Path.Combine(_dir, "asks.txt");
        File.WriteAllText(asks, FileTools.ShowTool + "\t" + input.ToJsonString() + "\n");
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "asks " + asks);
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal(("파일 보여주기", $"{outside} (1B)"), (card.Tool, card.Summary));
        Assert.Null(_hub.Decide(room.Id, card.Id, choice, null));
        await Until(ch, e => e.Kind == "idle");
        var answer = JsonNode.Parse(File.ReadAllText(asks + ".out"))!;
        var files = ShownFiles.Check([inside, outside], null, Path.Combine(_dir, "ws"), room.SessionId, _options.DataFolder).Files;
        Assert.Equal(choice == ApprovalChoice.Allow, FileTools.TakeApproval(_terminals.Tokens, room.Id, files));
        Assert.False(FileTools.TakeApproval(_terminals.Tokens, room.Id, files));
        if (choice == ApprovalChoice.Deny) { Assert.Equal("deny", (string?)answer["behavior"]); return; }
        Assert.Equal("allow", (string?)answer["behavior"]);
        Assert.True(JsonNode.DeepEquals(input, answer["updatedInput"]), answer.ToJsonString());
    }

    /// <summary>밖의 그림과 늘 허용 폴더의 파일, 워크트리 방의 원래 작업 폴더 파일은 카드 없이 허용한다 (읽기 방에서도).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileShow_ImageAndAllowedFolders_NoCard(bool worktree)
    {
        var room = ModeRoom(PermissionLevel.Read, ask: false);
        var (image, listed) = (ShowFile("elsewhere/a.png"), ShowFile(worktree ? "ws/docs/plan.md" : "always/a.txt"));
        if (worktree)
        {
            var tree = Path.GetDirectoryName(ShowFile("tree/.git"))!;
            _store.Update(room.Id, r => r with { Worktree = new WorktreeRef("w", tree, null, "hbchat/w", "c", Path.Combine(_dir, "ws"), Path.Combine(_dir, "ws", ".git")) });
        }
        else
        {
            _options.AppWrites = new AppWriteStore(Path.Combine(_dir, "data", "app-writes.json"), _ => null);
            Assert.Null(_options.AppWrites.AddFolder(Path.GetDirectoryName(listed)));
        }
        var asks = Path.Combine(_dir, "asks.txt");
        File.WriteAllText(asks, FileTools.ShowTool + "\t" + new JsonObject { ["paths"] = new JsonArray(image, listed) }.ToJsonString() + "\n");
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "asks " + asks);
        Assert.DoesNotContain(await Until(ch, e => e.Kind == "idle"), e => e.Kind == "approval");
        Assert.Equal("allow", (string?)JsonNode.Parse(File.ReadAllText(asks + ".out"))!["behavior"]);
    }

    /// <summary>보일 수 없는 파일은 카드 없이 거절하고 화면 · 방 기록에 남긴다. 밖 파일이 있는지는 지휘자에게 알려 주지 않는다.</summary>
    [Fact]
    public async Task FileShow_Refused_LeavesTrace_WithoutReason()
    {
        var room = ModeRoom(PermissionLevel.Read, ask: false);
        string[] outside = [ShowFile("elsewhere/.env"), Path.Combine(_dir, "elsewhere", "nope.txt")];
        var asks = Path.Combine(_dir, "asks.txt");
        File.WriteAllLines(asks, outside.Select(p => FileTools.ShowTool + "\t" + new JsonObject { ["paths"] = new JsonArray(p) }.ToJsonString()));
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "asks " + asks);
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.Equal(outside.Select(p => $"파일 보여주기 {p}: 보여 줄 수 없어 거절"), seen.Where(e => e.Kind == "denied").Select(e => e.Text));
        Assert.Equal(outside.Select(p => $"승인 거절 (보여 줄 수 없음) — 파일 보여주기: {p}"), new RoomNotes(() => _options.DataFolder).Notes(room.Id).Select(n => n.Text));
        Assert.All(File.ReadAllLines(asks + ".out"), l => Assert.Equal(ShownFiles.OutsideRefused, (string?)JsonNode.Parse(l)!["message"]));
    }

    // ---- 겹침: 카드가 떠 있는 동안의 말 · 중지 · 끼어들기 · '!' 명령 ----

    private async Task<(Room Room, Channel<LiveEvent> Ch, ApprovalView Card)> CardOpen()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        return (room, ch, (await Until(ch, e => e.Kind == "approval")).Last().Approval!);
    }

    private static string[] Prompts(IEnumerable<LiveEvent> seen) => [.. seen.Where(e => e.Kind == "start").Select(e => e.Prompt ?? "(자동 턴)")];

    /// <summary>중지는 기다리던 말까지 지우고 카드를 끝낸다 — 늦은 답은 받지 않고, 중지 직후에 보낸 말은 돈다.</summary>
    [Fact]
    public async Task CardOpen_StopDropsQueue_LateAnswerRefused_NextMessageRuns()
    {
        var (room, ch, card) = await CardOpen();
        _hub.Send(room.Id, "waiting one");
        _hub.Stop(room.Id);
        Assert.Equal(RoomCards.ApprovalDone, _hub.Decide(room.Id, card.Id, ApprovalChoice.AllowTurn, null));
        Assert.Null(_hub.Send(room.Id, "after stop"));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal("중지됨", seen.Single(e => e.Kind == "approval-done").Text);
        Assert.Equal(["after stop"], Prompts(seen));
        Assert.DoesNotContain(seen, e => e.Kind == "trust");
        Assert.Equal([false, true], seen.Where(e => e.Kind == "end").Select(e => e.Ok ?? false));
    }

    /// <summary>기다리던 말은 온 차례대로 돌고, "이 턴 동안 묻지 않기"는 다음 말이 시작되기 전에 꺼진다.</summary>
    [Fact]
    public async Task CardOpen_QueueRunsInOrder_TrustOffBeforeNext()
    {
        var (room, ch, card) = await CardOpen();
        _hub.Send(room.Id, "first");
        _hub.Send(room.Id, "second");
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.AllowTurn, null));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal(["first", "second"], Prompts(seen));
        Assert.Equal([true, false], seen.Where(e => e.Kind == "trust").Select(e => e.Trust ?? false));
        Assert.True(seen.FindIndex(e => e.Kind == "trust" && e.Trust == false) < seen.FindIndex(e => e.Kind == "start"));
    }

    /// <summary>끼어들기는 카드를 끝내고 먼저 돈다 — 기다리던 말은 그 뒤에 그대로.</summary>
    [Fact]
    public async Task CardOpen_InterruptRunsFirst_QueueStays()
    {
        var (room, ch, card) = await CardOpen();
        _hub.Send(room.Id, "waiting one");
        _hub.Interrupt(room.Id, "right now");
        Assert.Equal(RoomCards.ApprovalDone, _hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal("끼어들기", seen.Single(e => e.Kind == "approval-done").Text);
        Assert.Equal(["right now", "waiting one"], Prompts(seen));
    }

    /// <summary>카드를 기다리는 동안 끝난 '!' 명령은 카드를 건드리지 않고, 결과 말은 차례를 기다린다.</summary>
    [Fact]
    public async Task CardOpen_ShellResultWaitsItsTurn()
    {
        var (room, ch, card) = await CardOpen();
        Assert.Null(_hub.RunShell(room.Id, "echo SIDE", Path.Combine(_dir, "ws")));
        var seen = await Until(ch, e => e.Kind == "queued");
        Assert.True(seen.Single(e => e.Kind == "shell-end").Ok);
        Assert.Equal(RoomActivity.Approval, _hub.ActivityOf(room.Id));
        Assert.Equal(RoomNow.Approval, _hub.StateOf(room.Id).Now);
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal("허용", seen.Single(e => e.Kind == "approval-done").Text);
        Assert.StartsWith("<bash-input>echo SIDE</bash-input>", Assert.Single(Prompts(seen)));
    }

    /// <summary>웹 검색은 읽기 이상 방에서 카드 없이 허용 (사용자 결정 "카드 없이").</summary>
    [Fact]
    public async Task WebSearch_AllowedWithoutCard()
    {
        var room = _store.Create("ws", PermissionLevel.Read, "opus", null);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "websearch");
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
    }

    /// <summary>
    /// 웹 가져오기 (결정 "공개 사이트는 카드 없이", 모든 단계): 카드 없이 허용하고 승인 기록에 남긴다. 허용 답은 url(바르게 고친 값) · prompt만.
    /// 로컬 · 사설망 · 점 없는 이름 · 사설망으로 풀리는 이름은 카드 없이 거절.
    /// </summary>
    [Theory]
    [InlineData(PermissionLevel.Read)]
    [InlineData(PermissionLevel.Command)]
    [InlineData(PermissionLevel.App)]
    public async Task WebFetch_PublicSite_NoCard(PermissionLevel level)
    {
        var room = _store.Create("ws", level, "opus", null);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "webfetch https://EXAMPLE.com/a?q=1 https://example.com/a?q=1"); // 가짜 claude가 url · prompt만 돌아왔는지 봄
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
        Assert.Contains("허용 (공개 사이트 자동)", Log());
        Assert.Contains("https://example.com/a?q=1", Log());
    }

    [Theory]
    [InlineData("https://private.example.com/", "풀려")] // 이름이 사설망으로 풀림 (localtest.me 같은 것)
    [InlineData("http://localhost:5290/Room/x", "이 PC")]
    [InlineData("http://127.0.0.1:5280/", "사설망")]
    [InlineData("http://192.168.0.10/", "사설망")]
    [InlineData("http://[::1]/", "사설망")]
    [InlineData("http://intranet/wiki", "점 없는")]
    [InlineData("file:///C:/secret.txt", "http")]
    [InlineData("http://100.100.1.2/", "사설망")] // CGNAT (Tailscale)
    [InlineData("http://[fd00::1]/", "사설망")] // IPv6 고유 로컬
    [InlineData("http://0.0.0.0:5290/", "사설망")]
    [InlineData("http://[::ffff:127.0.0.1]/", "사설망")]
    [InlineData("http://2130706433/", "")] // IPv4 다른 표기 (127.0.0.1) — 어떤 까닭으로든 거절
    [InlineData("http://0x7f.0.0.1/", "")]
    [InlineData("http://127.1/", "")]
    [InlineData("http://my_server/", "")] // 밑줄 든 사내 이름 (909a5c575e C4)
    [InlineData("http://evil.example.0x7f/", "숫자")]
    public async Task WebFetch_BlockedAddress_NoCard(string url, string why)
    {
        var room = _store.Create("ws", PermissionLevel.Command, "opus", null);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "webfetch " + url);
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.Contains(why, seen.Single(e => e.Kind == "denied").Text);
        Assert.Contains("가져오지 않습니다", seen.Single(e => e.Kind == "end").Text);
    }

    [Fact]
    public async Task WhyNotResolved_LoopbackName_Refused_IpSkipped()
    {
        // localhost는 이 PC 안에서 풀린다 (네트워크 없이) — 실제 DNS 검사가 루프백을 거르는지
        Assert.Contains("사설망", await WebFetchSites.WhyNotResolved(new Uri("http://localhost/"), CancellationToken.None));
        Assert.Null(await WebFetchSites.WhyNotResolved(new Uri("https://93.184.215.14/"), CancellationToken.None)); // IP는 WhyNot이 본다
    }

    /// <summary>
    /// 작업 폴더 밖 Read는 어느 단계든 카드 없이 거절하되 까닭을 정확히 — "승인할 사람이 없다"가 아니라 "작업 폴더 밖 읽기" (사용자 보고 2026-10-30).
    /// </summary>
    [Fact]
    public async Task OutsideRead_DeniedWithReason()
    {
        foreach (var level in new[] { PermissionLevel.Read, PermissionLevel.Command })
        {
            var room = _store.Create("ws", level, "opus", null);
            var ch = _hub.Subscribe(room.Id);
            _hub.Send(room.Id, "readout");
            var seen = await Until(ch, e => e.Kind == "idle");
            Assert.DoesNotContain(seen, e => e.Kind == "approval");
            var denied = seen.Single(e => e.Kind == "denied").Text;
            Assert.Contains(@"Read C:\outside\a.txt", denied);
            Assert.Contains("작업 폴더 밖 읽기", denied);
            var end = seen.Single(e => e.Kind == "end");
            Assert.Contains(ClaudeRunner.NoReadApprover, end.Text);
            Assert.DoesNotContain(ClaudeRunner.NoApprover, end.Text);
        }
    }

    /// <summary>
    /// 명령 방의 작업 폴더 밖 Write는 카드로 묻는다 (결정 "명령 단계만"): 요약 = 경로, 쓸 내용은 앞 2,000자 미리보기라도 허용을 받고(결정 "잘려도 허용"),
    /// 허용 답은 입력 그대로. 거절하면 거절 답.
    /// </summary>
    [Fact]
    public async Task OutsideWrite_CommandRoom_Card()
    {
        var outside = Path.Combine(_dir, "elsewhere", "note.txt");
        foreach (var choice in new[] { ApprovalChoice.Allow, ApprovalChoice.Deny })
        {
            var room = _store.Create("ws", PermissionLevel.Command, "opus", null);
            var ch = _hub.Subscribe(room.Id);
            _hub.Send(room.Id, "writeto " + outside);
            var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
            Assert.Equal(("Write", outside), (card.Tool, card.Summary));
            Assert.True(card.OutsideWrite);
            Assert.False(card.Truncated);
            Assert.Contains("앞 2,000자만", card.Extra);
            Assert.False(card.TurnAllow);
            Assert.NotNull(_hub.Decide(room.Id, card.Id, ApprovalChoice.AllowTurn, null)); // 이 턴 묻지 않기도 명령 카드만
            Assert.Null(_hub.Decide(room.Id, card.Id, choice, null));
            var end = (await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end");
            Assert.Equal(choice == ApprovalChoice.Allow, end.Ok); // 허용이면 가짜 claude가 입력이 그대로 돌아왔는지도 본다
        }
    }

    /// <summary>
    /// 앱 단계 "폴더 밖 쓰기 묻기" (ask 규칙으로 모든 쓰기가 앱에 온다): 작업 폴더 안은 카드 없이 허용, 밖은 카드(이 폴더 늘 허용 단추) —
    /// 늘 허용하면 목록에 들어가 같은 폴더의 다음 쓰기는 카드 없이 허용되고 승인 기록에 남는다. 명령 방 카드에는 그 단추가 없다.
    /// </summary>
    [Fact]
    public async Task AppRoom_AskWrites_InsideNoCard_OutsideCard_AlwaysFolder()
    {
        _options.AppWrites = new AppWriteStore(Path.Combine(_dir, "data", "app-writes.json"), p => Directory.Exists(p) ? null : "없는 폴더입니다.");
        var room = _store.Create("ws", PermissionLevel.App, "opus", null);
        var ch = _hub.Subscribe(room.Id);

        // 작업 폴더 안: 카드 없이
        _hub.Send(room.Id, "writeto " + Path.Combine(_dir, "ws", "inside.txt"));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
        Assert.True(_specs.Last().AskWrites);

        // 밖, 바로 위 폴더가 아직 없음: 카드는 뜨지만 늘 허용 단추는 없다 (모델이 넓은 상위 폴더를 후보로 만들지 못하게)
        var outside = Path.Combine(_dir, "elsewhere");
        Directory.CreateDirectory(outside);
        _hub.Send(room.Id, "writeto " + Path.Combine(outside, "new", "note.txt"));
        var first = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.True(first.OutsideWrite);
        Assert.Null(first.AlwaysFolder);
        Assert.NotNull(_hub.Decide(room.Id, first.Id, ApprovalChoice.AllowFolder, null));
        Assert.Null(_hub.Decide(room.Id, first.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");

        // 밖, 바로 위 폴더가 있음: 늘 허용 대상 = 그 폴더의 최종 경로
        _hub.Send(room.Id, "writeto " + Path.Combine(outside, "note.txt"));
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.True(card.OutsideWrite);
        Assert.Equal(WorkspaceStore.FinalFolder(outside), card.AlwaysFolder);
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.AllowFolder, null));
        seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal(RoomCards.AlwaysFolderLabel, seen.Single(e => e.Kind == "approval-done").Text);
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
        Assert.Contains(_options.AppWrites.Folders(), f => string.Equals(f, card.AlwaysFolder, StringComparison.OrdinalIgnoreCase));

        // 같은 폴더 다음 쓰기: 카드 없이 · 기록에 남김
        _hub.Send(room.Id, "writeto " + Path.Combine(outside, "other.txt"));
        seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
        Assert.Contains("허용 (늘 허용 폴더)", Log());

        // 명령 방의 폴더 밖 쓰기 카드에는 늘 허용이 없다
        var command = CommandRoom();
        var cch = _hub.Subscribe(command.Id);
        _hub.Send(command.Id, "writeto " + Path.Combine(_dir, "third", "x.txt"));
        var commandCard = (await Until(cch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(commandCard.AlwaysFolder);
        Assert.NotNull(_hub.Decide(command.Id, commandCard.Id, ApprovalChoice.AllowFolder, null));
        Assert.Null(_hub.Decide(command.Id, commandCard.Id, ApprovalChoice.Deny, null));
        await Until(cch, e => e.Kind == "idle");
    }

    /// <summary>
    /// 앱 방 "폴더 밖 쓰기 묻기": 실측 전용 Unity 프로젝트 안은 연결 없이 카드 없이 허용하고 기록을 따로 남긴다.
    /// 그 안이어도 설정 이름(.mcp.json)은 거절, 작업용 프로젝트 · 표시를 끈 뒤는 카드.
    /// </summary>
    [Fact]
    public async Task AppRoom_MeasureUnity_WriteNoCard_WithoutConnection()
    {
        _options.AppWrites = new AppWriteStore(Path.Combine(_dir, "data", "app-writes.json"), p => Directory.Exists(p) ? null : "없는 폴더입니다.");
        var measure = Path.Combine(_dir, "unity", "Measure");
        var work = Path.Combine(_dir, "unity", "Work");
        Directory.CreateDirectory(measure);
        Directory.CreateDirectory(work);
        _options.UnityProjects["M"] = measure;
        _options.UnityProjects["W"] = work;
        _options.AppUnityProjects = new WorkspaceStore(Path.Combine(_dir, "data", "unity-projects.json"), _options.UnityProjects, [], usedBy: r => r.UnityProject);
        Assert.Null(_options.AppUnityProjects.SetMeasure("M", true));
        var room = _store.Create("ws", PermissionLevel.App, "opus", null);
        var ch = _hub.Subscribe(room.Id);

        _hub.Send(room.Id, "writeto " + Path.Combine(measure, "Packages", "manifest.json"));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.True(seen.Single(e => e.Kind == "end").Ok);
        Assert.Contains("허용 (실측 전용 Unity)", Log());

        // 그 안이어도 설정 이름은 카드 없이 거절
        _hub.Send(room.Id, "writeto " + Path.Combine(measure, ".mcp.json"));
        seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.False(seen.Single(e => e.Kind == "end").Ok);

        // 작업용 프로젝트는 카드
        _hub.Send(room.Id, "writeto " + Path.Combine(work, "a.txt"));
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.True(card.OutsideWrite);
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");

        // 표시를 끄면 바로 카드
        Assert.Null(_options.AppUnityProjects.SetMeasure("M", false));
        _hub.Send(room.Id, "writeto " + Path.Combine(measure, "b.txt"));
        card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.True(card.OutsideWrite);
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");
    }

    /// <summary>"그냥 허용"이면 ask 규칙을 넣지 않는다 — 앱으로 온 쓰기(CLI가 스스로 물은 것)는 그 전 길(작업 폴더 안은 거절).</summary>
    [Fact]
    public async Task AppRoom_AllowWrites_NoAskRule_OldPath()
    {
        _options.AppWrites = new AppWriteStore(Path.Combine(_dir, "data", "app-writes.json"), _ => null);
        Assert.Null(_options.AppWrites.SetAsk(false));
        var room = _store.Create("ws", PermissionLevel.App, "opus", null);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "writeto " + Path.Combine(_dir, "ws", "inside.txt"));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.False(_specs.Last().AskWrites);
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.False(seen.Single(e => e.Kind == "end").Ok);
    }

    /// <summary>쓰기 대상 검사의 모양: 상대 · UNC 경로 거절, 보통 경로는 통과, 이름 규칙은 편집 금지 목록의 이름 규칙과 같다 (+ .git).</summary>
    [Fact]
    public void WhyNoWrite_Shapes()
    {
        Assert.NotNull(WorkspaceStore.WhyNoWrite(@"rel\x.txt", []));
        Assert.NotNull(WorkspaceStore.WhyNoWrite(@"\\server\share\x.txt", []));
        Assert.Null(WorkspaceStore.WhyNoWrite(Path.Combine(_dir, "new", "deeper", "x.txt"), []));
        Assert.NotNull(WorkspaceStore.WhyNoWrite(Path.Combine(_dir, "new", "x.txt"), [_dir]));
        Assert.Equal(".mcp.local.json", WorkspaceStore.WriteBlockedName(@"C:\x\.mcp.local.json"));
        Assert.Equal("appsettings.Development.json", WorkspaceStore.WriteBlockedName(@"C:\x\appsettings.Development.json"));
        Assert.Equal("MISTAKES.md", WorkspaceStore.WriteBlockedName(@"C:\x\MISTAKES.md"));
        Assert.Equal(".claude 폴더", WorkspaceStore.WriteBlockedName(@"C:\x\.Claude\agents\a.md"));
        Assert.Null(WorkspaceStore.WriteBlockedName(@"C:\x\notes.md"));
        // 실행으로 이어지는 설정 · 실행 파일 (/cross-review a43e6f3e7b — sub_self C2 · sub_security C3)
        Assert.Equal(".vscode 폴더", WorkspaceStore.WriteBlockedName(@"C:\p\.vscode\tasks.json"));
        Assert.Equal(".gitconfig", WorkspaceStore.WriteBlockedName(@"C:\Users\x\.gitconfig"));
        Assert.Equal(".claude.json", WorkspaceStore.WriteBlockedName(@"C:\Users\x\.claude.json"));
        Assert.Equal("go.lnk", WorkspaceStore.WriteBlockedName(@"C:\x\go.lnk"));
        Assert.Null(WorkspaceStore.WriteBlockedName(@"C:\x\app.js"));
        // 이름을 다르게 읽히게 하는 표기 (1-F1): 스트림 · 짧은 이름 · 끝 점/공백
        var dir = Path.Combine(_dir, "new");
        Assert.Contains("스트림", WorkspaceStore.WhyNoWrite(Path.Combine(dir, "CLAUDE.md::$DATA"), []));
        Assert.Contains("짧은 이름", WorkspaceStore.WhyNoWrite(Path.Combine(dir, "CLAUDE~1.MD"), []));
        Assert.Contains("짧은 이름", WorkspaceStore.WhyNoWrite(Path.Combine(dir, "GIT~1", "hooks", "pre-commit"), []));
        Assert.Contains("끝이 점", WorkspaceStore.WhyNoWrite(Path.Combine(dir, "CLAUDE.md."), []));
        // 작업 폴더 안 쓰기는 이 카드로 묻지 않는다 (sub_self C4)
        Assert.Contains("작업 폴더 안", WorkspaceStore.WhyNoWrite(Path.Combine(_dir, "ws", "x.txt"), [], Path.Combine(_dir, "ws")));
        // 이미 있는 파일은 최종 이름으로도 본다 (대소문자 · 짧은 이름이 풀린 이름)
        Directory.CreateDirectory(Path.Combine(_dir, "proj"));
        File.WriteAllText(Path.Combine(_dir, "proj", "Claude.md"), "");
        Assert.Contains("CLAUDE.md", WorkspaceStore.WhyNoWrite(Path.Combine(_dir, "proj", "claude.MD"), []), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 쓰기 카드 미리보기 (1-F 리뷰 sub_self C3 · sub_security C4): 짧은 값(replace_all)은 먼저 다 보이고, 써질 내용(new_string)이 old_string보다 먼저,
    /// 긴 값은 키마다 나눠 잘리며 잘린 키와 전체 길이를 적는다. NotebookEdit는 notebook_path만 경로로 보고, 다른 경로 키가 같이 오면 경로 없음.
    /// </summary>
    [Fact]
    public void WriteCard_PreviewOrder_PathKey()
    {
        var edit = System.Text.Json.JsonSerializer.Serialize(new { file_path = @"C:\x\a.txt", old_string = new string('o', 3000), new_string = new string('n', 3000), replace_all = true });
        var card = ApprovalRequest.ForWrite("Edit", edit, @"C:\x\a.txt")!;
        var lines = card.Extra!.Split('\n');
        Assert.Equal("replace_all=true", lines[0]);
        Assert.StartsWith("new_string=nnn", lines[1]);
        Assert.Contains("new_string 앞 1,000자만 보임 — 전체 3,000자", card.Extra);
        Assert.True(card.Extra.IndexOf("new_string=", StringComparison.Ordinal) < card.Extra.IndexOf("old_string=", StringComparison.Ordinal));
        Assert.False(card.Truncated);

        var notebook = """{"notebook_path":"C:\\x\\n.ipynb","new_source":"print(1)","edit_mode":"delete"}""";
        Assert.Equal(@"C:\x\n.ipynb", ApprovalRequest.WritePath("NotebookEdit", notebook));
        Assert.Contains("edit_mode=delete", ApprovalRequest.ForWrite("NotebookEdit", notebook, @"C:\x\n.ipynb")!.Extra);
        Assert.Null(ApprovalRequest.WritePath("NotebookEdit", """{"notebook_path":"C:\\x\\n.ipynb","file_path":"C:\\x\\CLAUDE.md"}"""));
        Assert.Null(ApprovalRequest.WritePath("Write", """{"file_path":"C:\\x\\a.txt","notebook_path":"C:\\x\\b"}"""));
        Assert.Equal(@"C:\x\a.txt", ApprovalRequest.WritePath("Write", """{"file_path":"C:\\x\\a.txt","content":"x"}"""));
    }

    /// <summary>명령 방이어도 위험한 곳(데이터 폴더 · 지시 · 스크립트 이름 · .git)은 카드 없이 거절하고 까닭을 알린다.</summary>
    [Theory]
    [InlineData("data", "rooms.json", "데이터")]
    [InlineData("other", "CLAUDE.md", "CLAUDE.md")]
    [InlineData("other", "run.ps1", "run.ps1")]
    [InlineData("other/.git/hooks", "pre-commit", ".git")]
    [InlineData("other/.claude", "settings.json", ".claude")]
    public async Task OutsideWrite_BlockedPlace_NoCard(string folder, string name, string why)
    {
        var path = Path.Combine(_dir, folder, name);
        var room = _store.Create("ws", PermissionLevel.Command, "opus", null);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "writeto " + path);
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.Contains(why, seen.Single(e => e.Kind == "denied").Text);
        var end = seen.Single(e => e.Kind == "end");
        Assert.False(end.Ok);
        Assert.Contains("이 파일은 쓰지 않습니다", end.Text);
    }

    [Fact]
    public async Task CommandOutsideCommandRoom_IsDeniedWithoutCard()
    {
        // 읽기 방에는 명령 도구가 없지만, 혹시 승인 요청이 와도 카드 없이 거절한다
        var room = _store.Create("ws", PermissionLevel.Read, "opus", null);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "approve please");
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.Contains(ClaudeRunner.NoApprover, seen.Single(e => e.Kind == "end").Text);
    }

    // ---- 질문 카드 (3차 a) ----

    [Fact]
    public async Task Question_AnswersGoBackAsUpdatedInput()
    {
        var room = _store.Create("ws", PermissionLevel.Read, "opus", null);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "ask me");
        var q = (await Until(ch, e => e.Kind == "question")).Last().Question!;
        Assert.Equal(2, q.Questions.Count);
        Assert.Equal("Which color?", q.Questions[0].Question);
        Assert.Equal("Color", q.Questions[0].Header);
        Assert.False(q.Questions[0].MultiSelect);
        Assert.Equal(["Red", "Blue"], q.Questions[0].Options.Select(o => o.Label));
        Assert.Equal("warm", q.Questions[0].Options[0].Description);
        Assert.True(q.Questions[1].MultiSelect);
        Assert.Equal(RoomActivity.Approval, _hub.ActivityOf(room.Id)); // 목록 · 데스크톱은 답 기다림으로 본다
        Assert.Equal(RoomNow.Question, _hub.StateOf(room.Id).Now);
        Assert.Equal(Face.Question, _hub.FaceOf(room));

        // 빠진 답 · 없는 질문은 받지 않는다
        Assert.NotNull(_hub.Answer(room.Id, q.Id, new Dictionary<string, string> { ["Which color?"] = "Red" }));
        Assert.NotNull(_hub.Answer(room.Id, q.Id, new Dictionary<string, string> { ["Which color?"] = "Red", ["Which sides?"] = "Soup", ["Nope?"] = "x" }));

        Assert.Null(_hub.Answer(room.Id, q.Id, new Dictionary<string, string> { ["Which color?"] = "Red", ["Which sides?"] = "Fries, 직접 쓴 답" }));
        var seen = await Until(ch, e => e.Kind == "idle");
        var done = seen.Single(e => e.Kind == "question-done");
        Assert.Equal("Which color? → Red / Which sides? → Fries, 직접 쓴 답", done.Text);
        Assert.True(done.Ok); // 화면은 이 값으로 답함 · 답 없음을 가른다
        var end = seen.Single(e => e.Kind == "end");
        Assert.True(end.Ok, end.Text);
        Assert.Contains("\"decision\":\"답: Which color? → Red", Log());
        Assert.NotNull(_hub.Answer(room.Id, q.Id, new Dictionary<string, string> { ["Which color?"] = "Blue", ["Which sides?"] = "Soup" })); // 끝난 질문
    }

    [Fact]
    public async Task Question_InEditRoom_AnswersReachClaude()
    {
        // 가짜 claude는 updatedInput에 질문 둘과 answers가 없으면 거절로 끝난다 — 성공이면 답이 그대로 갔다
        var room = _store.Create("ws", PermissionLevel.Command, "opus", null);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "ask me");
        var q = (await Until(ch, e => e.Kind == "question")).Last().Question!;
        _hub.Answer(room.Id, q.Id, new Dictionary<string, string> { ["Which color?"] = "Blue", ["Which sides?"] = "Salad, Soup" });
        Assert.True((await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end").Ok);
    }

    [Fact]
    public async Task Question_SkipDeniesWithReason()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "ask me");
        var q = (await Until(ch, e => e.Kind == "question")).Last().Question!;
        Assert.Null(_hub.Answer(room.Id, q.Id, null));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal("답하지 않음", seen.Single(e => e.Kind == "question-done").Text);
        Assert.False(seen.Single(e => e.Kind == "question-done").Ok);
        var end = seen.Single(e => e.Kind == "end");
        Assert.False(end.Ok);
        Assert.Contains("답하지 않았습니다", end.Text);
        Assert.Contains("채팅 글로", end.Text);
    }

    [Fact]
    public async Task Question_TimesOutAndStopEnds()
    {
        _options.ApprovalTimeoutSeconds = 2;
        var room = _store.Create("ws", PermissionLevel.Read, "opus", null);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "ask me");
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal("시간 초과", seen.Single(e => e.Kind == "question-done").Text);

        _options.ApprovalTimeoutSeconds = 20;
        _hub.Send(room.Id, "ask me");
        await Until(ch, e => e.Kind == "question");
        var late = _hub.Subscribe(room.Id); // 새로 연 화면도 기다리는 질문을 받는다
        var first = await Until(late, e => e.Kind == "question");
        Assert.Equal("Question", first.Single(e => e.Kind == "snapshot").Face);
        _hub.Stop(room.Id);
        Assert.Equal("중지됨", (await Until(ch, e => e.Kind == "question-done")).Last().Text);
        await Until(ch, e => e.Kind == "idle");
    }

    // ---- 방별 서버 도구 ----

    [Fact]
    public async Task UnityTools_NoCardEvenEval_AndRecheckedAfterLowering()
    {
        var project = Path.Combine(_dir, "Game");
        Directory.CreateDirectory(project);
        var cli = Path.Combine(_dir, "unity.exe");
        File.WriteAllText(cli, "");
        _options.UnityProjects["Game"] = project;
        _options.UnityCliPath = cli;
        var room = CommandRoom();
        _store.Update(room.Id, r => r with { UnityProject = "Game" });
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "roomtools");

        // editor 묶음 · script_eval(C# 실행)도 카드 없이 지나가고 (결정 "카드 없앰"), 턴을 붙잡는 Bash 카드만 뜬다
        var before = await Until(ch, e => e.Kind == "approval");
        var card = before.Single(e => e.Kind == "approval").Approval!;
        Assert.Equal("Bash", card.Tool);

        // 카드를 기다리는 사이 권한을 내리면 카드 허용도 막히고(기존 장치), 그 뒤 Unity 호출은 카드 없이 거절된다 (미리 허용하지 않으므로)
        _store.Update(room.Id, r => r with { Level = PermissionLevel.Read });
        Assert.NotNull(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, null));
        var seen = await Until(ch, e => e.Kind == "idle");
        var end = seen.Single(e => e.Kind == "end");
        Assert.True(end.Ok, end.Text);
        Assert.Contains("Unity 연결을 끊었거나 권한을 명령 아래로 내림", Log());
        Assert.DoesNotContain(_specs.Single().ExtraMcpServers, s => s != "unity");
    }

    /// <summary>가짜 claude의 runmode 허가 결과 ("ALLOWED " + 받은 updatedInput JSON — 오류 결과로 와야 끝 알림에 글이 실린다).</summary>
    private static JsonObject Allowed(LiveEvent end)
    {
        var at = end.Text!.IndexOf("ALLOWED ", StringComparison.Ordinal); // 앞에 "실행 오류 (…): "가 붙는다
        Assert.True(at >= 0, end.Text);
        return JsonNode.Parse(end.Text[(at + "ALLOWED ".Length)..])!.AsObject();
    }

    /// <summary>모델 선택창: 가짜 MCP 서버 폴더를 만들고 작업 폴더 .mcp.json이 그 dll을 가리키게 한다.</summary>
    private Room ModeRoom(PermissionLevel level = PermissionLevel.Read, bool ask = true)
    {
        ModeCardTests.WriteServer(Path.Combine(_dir, "srv"), ws: Path.Combine(_dir, "ws"));
        var room = _store.Create("ws", level, "opus", null);
        return _store.Update(room.Id, r => r with { AskRunMode = ask });
    }

    [Fact]
    public async Task RunModeCard_AllowWithPicks_RewritesAgentsAndReasoning()
    {
        // 외부 요청 전에 묻기 → run_mode를 미리 허용하지 않음 → 모델 선택 카드 → 고른 값으로 agents · reasoning을 다시 써서 허가
        var room = ModeRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "runmode");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        lock (_specs) Assert.True(_specs.Last().AskRunMode);
        var mode = card.Mode!;
        Assert.Equal("design_main", mode.Mode);
        Assert.Equal("pick one", mode.Reason);
        Assert.Equal(["gpt_main_sol", "gemini_main_flash"], mode.Rows.Select(r => r.Agent));
        Assert.All(mode.Rows, r => Assert.Equal("low", r.Effort)); // 지휘자가 넣은 '*=low'가 처음 값
        Assert.NotNull(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null,
            new Dictionary<string, ModeRowPick> { ["gpt_main_sol"] = new("off_agent", null) })); // 꺼진 에이전트는 받지 않는다

        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null, new Dictionary<string, ModeRowPick>
        {
            ["gpt_main_sol"] = new("codex_cli_sol", "high"),
            ["gemini_main_flash"] = new("gemini_main_flash", null),
        }));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.Equal("허용 (gpt_main_sol→codex_cli_sol · high)", seen.Single(e => e.Kind == "approval-done").Text);
        var end = seen.Single(e => e.Kind == "end");
        var sent = Allowed(end); // 가짜 claude가 받은 updatedInput을 그대로 돌려준다
        Assert.Equal("check this design", (string?)sent["input"]);
        Assert.Equal(["gpt_main_sol=codex_cli_sol"], sent["agents"]!.AsArray().Select(n => (string)n!));
        Assert.Equal(["codex_cli_sol=high"], sent["reasoning"]!.AsArray().Select(n => (string)n!));
        Assert.Contains("design_main", Log());
    }

    [Fact]
    public async Task RunModeCard_KindAndSecond_ReachTheServer()
    {
        var room = ModeRoom();
        File.WriteAllText(Path.Combine(_dir, "srv", "modes.json"), ModeCardTests.KindsModes.Replace("review_main", "design_main")); // 가짜 claude가 부르는 모드 이름
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "runmode");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.True(card.Mode!.HasSecond);
        Assert.NotNull(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null, call: new ModeCall("nope", false)));
        Assert.NotNull(_hub.Decide(room.Id, card.Id, ApprovalChoice.AllowFolder, null)); // 이 카드에 없는 단추
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null, call: new ModeCall("perf", true)));
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.StartsWith("허용 (종류 perf, 둘째 검토자", seen.Single(e => e.Kind == "approval-done").Text);
        var sent = Allowed(seen.Single(e => e.Kind == "end"));
        Assert.Equal("perf", (string?)sent["kind"]);
        Assert.True((bool)sent["second"]!);
    }

    [Fact]
    public async Task RunModeCard_Deny_PassesReason_SwitchOffKeepsServerAllowed()
    {
        var room = ModeRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "runmode");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, "지금은 외부 말고"));
        var end = (await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end");
        Assert.False(end.Ok);
        Assert.Contains("지금은 외부 말고", end.Text);

        _store.Update(room.Id, r => r with { AskRunMode = false });
        _hub.Send(room.Id, "hello");
        await Until(ch, e => e.Kind == "idle");
        lock (_specs) Assert.False(_specs.Last().AskRunMode); // 끄면 다음 실행부터 서버 전체 미리 허용
    }

    [Fact]
    public async Task ModePick_RidesItsOwnMessage_PrefillsOnce_EvenWithSwitchOff()
    {
        // + /self-review 785ebb5e97 C1: + 요청 창 값은 그 말에 붙는다 — 앞에 기다리던 보통 말의 실행은 카드 모드가 아니고,
        // 그 말의 실행만 스위치가 꺼져 있어도 카드로 묻고 미리 채운다
        var room = ModeRoom(ask: false);
        var ch = _hub.Subscribe(room.Id);
        // 보통 말 — 스위치를 끈 명령 방의 실행은 run_mode를 카드 없이 허용한다 (예전에 CLI가 미리 허용하던 것과 같음)
        _hub.Send(room.Id, "runmode");
        Assert.DoesNotContain(await Until(ch, e => e.Kind == "idle"), e => e.Kind == "approval");
        _hub.Send(room.Id, "hello");
        await Until(ch, e => e.Kind == "idle");
        var pick = new ModePick("design_main", new Dictionary<string, ModeRowPick> { ["gemini_main_flash"] = new("gpt_main_sol", "xhigh") });
        Assert.Null(_hub.Send(room.Id, "runmode", pick, interrupt: false));

        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        lock (_specs)
        {
            Assert.Equal([false, false, true], _specs.Select(s => s.AskRunMode)); // 앞 두 실행은 값을 싣지 않았다
        }
        Assert.True(card.Mode!.Prefilled);
        Assert.Equal(("gpt_main_sol", "xhigh"), (card.Mode.Rows[1].Pick, card.Mode.Rows[1].Effort));
        // gpt_main_sol 줄은 '*=low', 교체로 gpt_main_sol이 된 줄은 xhigh — 서버는 이름마다 강도 하나라 맞추라고 돌려준다 (C4)
        Assert.Contains("강도가 다릅니다", _hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null, new Dictionary<string, ModeRowPick>
        {
            ["gpt_main_sol"] = new("gpt_main_sol", "xhigh"),
            ["gemini_main_flash"] = new("gpt_main_sol", "xhigh"),
        }));
        var sent = Allowed((await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end"));
        Assert.Equal(["gemini_main_flash=gpt_main_sol"], sent["agents"]!.AsArray().Select(n => (string)n!));
        Assert.Equal(["gpt_main_sol=xhigh"], sent["reasoning"]!.AsArray().Select(n => (string)n!));

        _hub.Send(room.Id, "hello");
        await Until(ch, e => e.Kind == "idle");
        lock (_specs) Assert.False(_specs.Last().AskRunMode); // 값은 그 말 하나에만
    }

    [Fact]
    public async Task RunModeCard_UnchangedAllow_KeepsConductorInputAsIs()
    {
        // 785ebb5e97 C2 · C3: 아무것도 바꾸지 않고 허가하면(화면은 모든 줄을 보낸다) 지휘자 입력 그대로 — '*=low'도 그대로 간다
        var room = ModeRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "runmode");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null,
            card.Mode!.Rows.ToDictionary(r => r.Agent, r => new ModeRowPick(r.Pick, r.Effort))));
        var sent = Allowed((await Until(ch, e => e.Kind == "idle")).Single(e => e.Kind == "end"));
        Assert.False(sent.ContainsKey("agents"));
        Assert.Equal(["*=low"], sent["reasoning"]!.AsArray().Select(n => (string)n!));
    }

    // ---- visit 알림 (외부 에이전트 호출 — 놀이방 손님) ----

    private const string RunModeName = "mcp__hb-orchestration__run_mode";

    private static List<LiveEvent> VisitsIn(IEnumerable<LiveEvent> seen) => [.. seen.Where(e => e.Kind == "visit")];

    [Fact]
    public async Task Visit_AllowedRunMode_StartsWithStepFamilies_EndsOnResult()
    {
        var room = ModeRoom(PermissionLevel.Command, ask: false);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, $$"""visit toolu_v1 result {{RunModeName}} {"mode":"design_main","input":"x"}""");
        var seen = await Until(ch, e => e.Kind == "approval"); // 결과 뒤 Bash 카드가 턴을 잡는다
        var visits = VisitsIn(seen);
        Assert.Equal(2, visits.Count);
        Assert.Equal(("toolu_v1", "start"), (visits[0].Call, visits[0].Phase));
        Assert.Equal(["gpt", "gemini"], visits[0].Agents!);
        Assert.Equal(("toolu_v1", "end", null), (visits[1].Call, visits[1].Phase, visits[1].Agents));
        Assert.Null(_hub.Decide(room.Id, seen.Last().Approval!.Id, ApprovalChoice.Deny, null));
        Assert.Empty(VisitsIn(await Until(ch, e => e.Kind == "idle")));
    }

    [Fact]
    public async Task Visit_ModeCardSwap_UsesSwappedFamilies_DenyHasNoVisit()
    {
        var room = ModeRoom(PermissionLevel.Command, ask: true);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, $$"""visit toolu_v2 result {{RunModeName}} {"mode":"design_main","input":"x"}""");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null, new Dictionary<string, ModeRowPick>
        {
            ["gpt_main_sol"] = new("gpt_main_sol", null),
            ["gemini_main_flash"] = new("gpt_main_sol", null),
        }));
        var seen = await Until(ch, e => e.Kind == "approval");
        Assert.Equal(["gpt"], VisitsIn(seen).First().Agents!);
        Assert.Null(_hub.Decide(room.Id, seen.Last().Approval!.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");

        _hub.Send(room.Id, $$"""visit toolu_v3 result {{RunModeName}} {"mode":"design_main","input":"x"}""");
        card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Deny, "no"));
        Assert.Empty(VisitsIn(await Until(ch, e => e.Kind == "idle")));
    }

    [Fact]
    public async Task Visit_MovedToBackground_EndsWhenThatTaskIsDone()
    {
        var room = ModeRoom(PermissionLevel.Command, ask: false);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, $$"""visit toolu_v4 bg {{RunModeName}} {"mode":"review_main","input":"x"}""");
        var seen = await Until(ch, e => e.Kind == "approval");
        Assert.Equal(["start"], VisitsIn(seen).Select(e => e.Phase));
        Assert.Equal(["gpt"], VisitsIn(seen)[0].Agents!); // codex_cli_sol (Fallback gpt_main_sol은 보지 않음)
        Assert.Null(_hub.Decide(room.Id, seen.Last().Approval!.Id, ApprovalChoice.Deny, null));
        seen = await Until(ch, e => e.Kind == "approval");
        Assert.Equal([("toolu_v4", "end")], VisitsIn(seen).Select(e => (e.Call, e.Phase)));
        Assert.Null(_hub.Decide(room.Id, seen.Last().Approval!.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public async Task Visit_AgyRun_IsGemini_DeniedByCliEnds()
    {
        var room = CommandRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, """visit toolu_v5 denied mcp__hb-chat__agy_run {"request":"look","files":[]}""");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var seen = await Until(ch, e => e.Kind == "approval");
        var visits = VisitsIn(seen);
        Assert.Equal([("toolu_v5", "start"), ("toolu_v5", "end")], visits.Select(e => (e.Call, e.Phase)));
        Assert.Equal(["gemini"], visits[0].Agents!);
        Assert.Null(_hub.Decide(room.Id, seen.Last().Approval!.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");
    }

    [Fact]
    public async Task Visit_OpenCall_InSnapshot_EndsBeforeTurnEndOnStop()
    {
        var room = ModeRoom(PermissionLevel.Command, ask: false);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, $$"""visit toolu_v6 hold {{RunModeName}} {"mode":"design_main","input":"x"}""");
        Assert.Equal(["start"], VisitsIn(await Until(ch, e => e.Kind == "approval")).Select(e => e.Phase));

        // 다시 접속: snapshot에 열린 호출 목록, visit start는 다시 보내지 않는다
        var again = _hub.Subscribe(room.Id);
        var reopened = await Until(again, e => e.Kind == "approval");
        var snap = reopened.First(e => e.Kind == "snapshot");
        Assert.Equal([("toolu_v6", "gpt,gemini")], snap.Visits!.Select(v => (v.Call, string.Join(",", v.Agents))));
        Assert.Empty(VisitsIn(reopened));

        _hub.Stop(room.Id);
        var seen = await Until(ch, e => e.Kind == "idle");
        var end = seen.FindIndex(e => e.Kind == "visit" && e.Phase == "end" && e.Call == "toolu_v6");
        Assert.InRange(end, 0, seen.FindIndex(e => e.Kind == "end") - 1);
        Assert.True(_hub.Subscribe(room.Id).Reader.TryRead(out var after));
        Assert.Null(after!.Visits);
    }

    [Fact]
    public async Task Visit_BackgroundCallInRestingRun_OutlivesTurn_EndsWithProcess()
    {
        // 쉬는 실행: 백그라운드로 넘어간 호출은 턴 끝을 넘겨 남고(snapshot에도), 프로세스가 끝날 때 end
        var room = ModeRoom(PermissionLevel.Command, ask: false);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, $$"""visit toolu_v9 rest {{RunModeName}} {"mode":"design_main","input":"x"}""");
        Assert.Equal(["start"], VisitsIn(await Until(ch, e => e.Kind == "end")).Select(e => e.Phase));
        Assert.True(_hub.IsResting(room.Id));
        Assert.True(_hub.Subscribe(room.Id).Reader.TryRead(out var snap));
        Assert.Equal(["toolu_v9"], snap!.Visits!.Select(v => v.Call));

        _hub.Stop(room.Id);
        Assert.Equal("end", (await Until(ch, e => e.Kind == "visit")).Last().Phase);
    }

    [Theory]
    [InlineData("-")] // 승인 요청에 tool_use_id가 없음
    [InlineData("a.toolu_v7")] // 서브에이전트가 낸 호출 — 결과 줄이 오지 않는다
    public async Task Visit_NoCallIdOrSubagent_SendsNothing(string id)
    {
        var room = ModeRoom(PermissionLevel.Command, ask: false);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, $$"""visit {{id}} result {{RunModeName}} {"mode":"design_main","input":"x"}""");
        var seen = await Until(ch, e => e.Kind == "approval");
        Assert.Null(_hub.Decide(room.Id, seen.Last().Approval!.Id, ApprovalChoice.Deny, null));
        seen.AddRange(await Until(ch, e => e.Kind == "idle"));
        Assert.Empty(VisitsIn(seen));
    }

    // ---- 작업 모드 (work_main · work_revert) ----

    private string WorkApprovalPath(string roomId) => Path.Combine(_options.DataFolder, "work-approvals", roomId + ".json");

    /// <summary>
    /// 작업 모드 방: 가짜 서버 modes.json에 Work 모드 work_main을 더하고, 작업 폴더 .mcp.json에 stdio 서버 tool1 · url 서버 web1을 더해
    /// 방에서 켠다. 하위 폴더 sub도 만든다.
    /// </summary>
    private Room WorkModeRoom(PermissionLevel level = PermissionLevel.Command, bool ask = false)
    {
        var room = ModeRoom(level, ask);
        var modesPath = Path.Combine(_dir, "srv", "modes.json");
        var modes = JsonNode.Parse(File.ReadAllText(modesPath))!;
        modes["Modes"]!["work_main"] = new JsonObject
        {
            ["Description"] = "작업", ["Work"] = true,
            ["Steps"] = new JsonArray(new JsonObject { ["Role"] = "WorkerWork", ["Agent"] = "codex_cli_sol" }),
        };
        File.WriteAllText(modesPath, modes.ToJsonString());
        var mcpPath = Path.Combine(_dir, "ws", ".mcp.json");
        var mcp = JsonNode.Parse(File.ReadAllText(mcpPath))!;
        mcp["mcpServers"]!["tool1"] = new JsonObject { ["command"] = "node", ["args"] = new JsonArray("server.js") };
        mcp["mcpServers"]!["web1"] = new JsonObject { ["url"] = "http://localhost:1/mcp" };
        File.WriteAllText(mcpPath, mcp.ToJsonString());
        Directory.CreateDirectory(Path.Combine(_dir, "ws", "sub"));
        return _store.Update(room.Id, r => r with { McpExtra = ["tool1", "web1"] });
    }

    private const string WorkInput = """{"mode":"work_main","input":"fix the bug","reason":"try work","work":{"mcpServers":["tool1"],"workdir":"sub"}}""";

    /// <summary>
    /// 작업 모드는 외부 요청 묻기 스위치 · 단계와 무관하게 늘 작업 카드 (모델 선택 카드가 아님). 허가하면 승인 파일을 쓰고 지휘자 입력 그대로 보내고,
    /// 턴이 끝나면 쓰이지 않은 승인 파일을 지운다.
    /// </summary>
    [Theory]
    [InlineData(PermissionLevel.Command, false)]
    [InlineData(PermissionLevel.Command, true)]
    [InlineData(PermissionLevel.App, false)]
    [InlineData(PermissionLevel.App, true)]
    public async Task WorkMode_AlwaysWorkCard_ApprovalFileUntilTurnEnd(PermissionLevel level, bool ask)
    {
        var room = WorkModeRoom(level, ask);
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, "mcpask run_mode " + WorkInput);
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal(ToolGate.WorkCardTool, card.Tool);
        Assert.Null(card.Mode); // 모델 선택 카드가 아니다 — 교체 · 강도 없음
        Assert.Contains("work_main", card.Summary);
        Assert.Contains(Path.Combine(_dir, "ws", "sub"), card.Summary);
        Assert.Contains("붙일 MCP 서버: tool1 (node server.js)", card.Summary);
        Assert.Contains("함께 보내는 자료: context 0 · files 0 · images 0", card.Summary);
        Assert.Contains("fix the bug", card.Summary);
        Assert.False(File.Exists(WorkApprovalPath(room.Id))); // 허가 전에는 없다

        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var next = await Until(ch, e => e.Kind is "approval" or "idle");
        if (next.Last().Kind == "approval")
        {
            // 가짜 claude가 Bash 카드로 턴을 붙잡은 사이 승인 파일을 본다 (서버가 읽어 지우기 전 모양)
            var file = JsonNode.Parse(File.ReadAllText(WorkApprovalPath(room.Id)))!;
            Assert.Equal("run", (string?)file["kind"]);
            Assert.Equal(room.Id, (string?)file["roomId"]);
            Assert.Equal("work_main", (string?)file["mode"]);
            Assert.Equal(["tool1"], file["mcpServers"]!.AsArray().Select(n => (string)n!));
            Assert.Equal("sub", (string?)file["workdir"]);
            Assert.Equal("node", (string?)file["servers"]!["tool1"]!["command"]);
            Assert.Null(file["servers"]!["web1"]); // 고른 서버만
            Assert.Null(_hub.Decide(room.Id, next.Last().Approval!.Id, ApprovalChoice.Deny, null));
            next = await Until(ch, e => e.Kind == "idle");
        }
        else Assert.Equal(PermissionLevel.App, level); // Bash 카드 없이 지나가는 단계만
        var sent = Allowed(next.Single(e => e.Kind == "end"));
        Assert.Equal(JsonNode.Parse(WorkInput)!.ToJsonString(), sent.ToJsonString()); // 입력 그대로
        Assert.False(File.Exists(WorkApprovalPath(room.Id))); // 턴 끝에 지운다
        Assert.Contains("작업 모드", Log());
    }

    /// <summary>방 · 입력 조건에 걸리면 카드 없이 거절하고 승인 파일을 쓰지 않는다.</summary>
    [Fact]
    public async Task WorkMode_BadRoomOrInput_RefusedWithoutCard()
    {
        var room = WorkModeRoom();
        var ch = _hub.Subscribe(room.Id);
        async Task Refused(string work, string why)
        {
            _hub.Send(room.Id, "mcpask run_mode {\"mode\":\"work_main\",\"input\":\"x\"" + work + "}");
            var seen = await Until(ch, e => e.Kind == "idle");
            Assert.DoesNotContain(seen, e => e.Kind == "approval");
            Assert.Contains(why, seen.Single(e => e.Kind == "end").Text);
            Assert.False(File.Exists(WorkApprovalPath(room.Id)));
        }
        await Refused(",\"work\":{\"mcpServers\":[\"web1\"]}", "stdio 서버만");
        await Refused(",\"work\":{\"mcpServers\":[\"unity\"]}", "작업 모드에 붙이지 않는 서버");
        await Refused(",\"work\":{\"mcpServers\":[\"hb-orchestration\"]}", "작업 모드에 붙이지 않는 서버");
        await Refused(",\"work\":{\"mcpServers\":[\"other\"]}", "이 방에서 켠 서버가 아닙니다");
        await Refused(",\"work\":{\"workdir\":\"../x\"}", "'..'을 쓸 수 없습니다");
        await Refused(",\"work\":{\"workdir\":\"nope\"}", "폴더가 없습니다");
        await Refused(",\"work\":{\"workdir\":\"/\"}", "상대 경로여야");                    // 정규형이 방 루트가 되는 "/"
        await Refused(",\"followUp\":{\"runId\":\"r\",\"step\":1,\"requests\":[\"1-N1\"]}", "followUp");
        await Refused(",\"agents\":[\"codex_cli_work=gpt_main_sol\"]", "에이전트 · 추론 강도를 바꾸지 않습니다");
        await Refused(",\"reasoning\":[\"*=low\"]", "에이전트 · 추론 강도를 바꾸지 않습니다");

        // 읽기 방 · 기본 서버를 끈 방은 작업 모드를 쓸 수 없다
        _store.Update(room.Id, r => r with { Level = PermissionLevel.Read });
        await Refused("", "명령 이상");
    }

    /// <summary>모든 방 기본 켬 앱 서버는 방에서 켜지 않아도(McpExtra에 없어도) 작업 모드에 붙일 수 있고, 방에서 끄면(McpOff) 거절.</summary>
    [Fact]
    public async Task WorkMode_AlwaysOnAppServer_AcceptedUnlessRoomTurnedItOff()
    {
        var room = WorkModeRoom();
        _options.AppMcp = new AppMcpStore(Path.Combine(_options.DataFolder, "mcp-servers.json"), ["hb-orchestration", "hb-chat", "unity"]);
        Assert.Null(_options.AppMcp.Add("apptool", JsonNode.Parse("""{"command":"node","args":["app.js"]}""")!.AsObject()));
        Assert.Null(_options.AppMcp.SetAlwaysOn("apptool", true));
        var ch = _hub.Subscribe(room.Id);
        const string input = """{"mode":"work_main","input":"x","work":{"mcpServers":["apptool"]}}""";
        _hub.Send(room.Id, "mcpask run_mode " + input);
        var first = (await Until(ch, e => e.Kind is "approval" or "idle")).Last();
        Assert.Equal("approval", first.Kind);
        Assert.Equal(ToolGate.WorkCardTool, first.Approval!.Tool);
        Assert.Contains("붙일 MCP 서버: apptool (node app.js)", first.Approval.Summary);
        Assert.Null(_hub.Decide(room.Id, first.Approval.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");

        _store.Update(room.Id, r => r with { McpOff = [.. r.McpOff, "apptool"] });
        _hub.Send(room.Id, "mcpask run_mode " + input);
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.Contains("이 방에서 켠 서버가 아닙니다", seen.Single(e => e.Kind == "end").Text);
    }

    /// <summary>카드를 기다리는 사이 방 설정(켠 서버 · 서버 정의)이 바뀌면 허가해도 거절, 승인 파일 없음.</summary>
    [Fact]
    public async Task WorkMode_RoomChangedDuringCard_RefusedAfterAllow()
    {
        var room = WorkModeRoom();
        var ch = _hub.Subscribe(room.Id);
        async Task ChangedThenAllow(Action change)
        {
            _hub.Send(room.Id, "mcpask run_mode " + WorkInput);
            var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
            change();
            Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
            var seen = await Until(ch, e => e.Kind == "idle");
            Assert.DoesNotContain(seen.SkipWhile(e => e.Kind != "approval-done").Skip(1), e => e.Kind == "approval"); // Bash 카드까지 가지 않음
            Assert.Contains("방 설정이 바뀌어", seen.Single(e => e.Kind == "end").Text);
            Assert.False(File.Exists(WorkApprovalPath(room.Id)));
        }
        await ChangedThenAllow(() => _store.Update(room.Id, r => r with { McpExtra = ["web1"] }));
        _store.Update(room.Id, r => r with { McpExtra = ["tool1", "web1"] });
        var mcpPath = Path.Combine(_dir, "ws", ".mcp.json");
        await ChangedThenAllow(() =>
        {
            var mcp = JsonNode.Parse(File.ReadAllText(mcpPath))!;
            mcp["mcpServers"]!["tool1"]!["args"] = new JsonArray("other.js");
            File.WriteAllText(mcpPath, mcp.ToJsonString());
        });

        // 단계를 명령 아래로 내리면 카드 허용 자체를 받지 않는다 (기존 장치)
        _hub.Send(room.Id, "mcpask run_mode " + WorkInput);
        var last = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        _store.Update(room.Id, r => r with { Level = PermissionLevel.Read });
        Assert.NotNull(_hub.Decide(room.Id, last.Id, ApprovalChoice.Allow, null));
        Assert.Null(_hub.Decide(room.Id, last.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");
        Assert.False(File.Exists(WorkApprovalPath(room.Id)));
    }

    /// <summary>work_revert도 늘 카드 — 허가하면 되돌리기 승인 파일 (runId만).</summary>
    [Fact]
    public async Task WorkRevert_AlwaysCard_WritesRevertApproval()
    {
        var room = WorkModeRoom();
        var ch = _hub.Subscribe(room.Id);
        _hub.Send(room.Id, """mcpask work_revert {"runId":"abc123def0"}""");
        var card = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        Assert.Equal(ToolGate.WorkRevertCardTool, card.Tool);
        Assert.Equal("runId abc123def0", card.Summary);
        Assert.Null(_hub.Decide(room.Id, card.Id, ApprovalChoice.Allow, null));
        var hold = (await Until(ch, e => e.Kind == "approval")).Last().Approval!;
        var file = JsonNode.Parse(File.ReadAllText(WorkApprovalPath(room.Id)))!;
        Assert.Equal("revert", (string?)file["kind"]);
        Assert.Equal("abc123def0", (string?)file["runId"]);
        Assert.Null(file["mode"]);
        Assert.Null(_hub.Decide(room.Id, hold.Id, ApprovalChoice.Deny, null));
        await Until(ch, e => e.Kind == "idle");
        Assert.False(File.Exists(WorkApprovalPath(room.Id)));

        // runId 형식이 서버와 다르면 카드 없이 거절 (승인 파일을 남기지 않게)
        foreach (var bad in new[] { "ABC123DEF0", "abc123", "abc123def0x" })
        {
            _hub.Send(room.Id, "mcpask work_revert {\"runId\":\"" + bad + "\"}");
            var refused = await Until(ch, e => e.Kind == "idle");
            Assert.DoesNotContain(refused, e => e.Kind == "approval");
            Assert.Contains("10자 16진수", refused.Single(e => e.Kind == "end").Text);
            Assert.False(File.Exists(WorkApprovalPath(room.Id)));
        }

        // 읽기 방은 카드 없이 거절
        _store.Update(room.Id, r => r with { Level = PermissionLevel.Read });
        _hub.Send(room.Id, """mcpask work_revert {"runId":"abc123def0"}""");
        var seen = await Until(ch, e => e.Kind == "idle");
        Assert.DoesNotContain(seen, e => e.Kind == "approval");
        Assert.Contains("명령 이상", seen.Single(e => e.Kind == "end").Text);

        // 앱 단계(auto)는 ask 규칙이 있어야 호스트에 묻는다 — run_mode와 같이 work_revert도
        var app = new RunSpec(PermissionLevel.App, "opus", "15eb061e-7153-4c14-83ba-083385ed6945", false, "C:/data/mcp.json", "hb-orchestration", "규칙");
        Assert.Contains("mcp__hb-orchestration__work_revert", ClaudeArgs.AppAskTools(app));
        Assert.Contains("mcp__hb-orchestration__run_mode", ClaudeArgs.AppAskTools(app));
    }

    /// <summary>
    /// 작업 환경(HB_WORK_*)은 명령 이상 · 기본 서버 켬 방의 기본 서버에만 앱 값으로 — 켠 서버가 없어도 넣고,
    /// 작업 폴더 .mcp.json에 적어 둔 값은 어느 방에서도 지운다.
    /// </summary>
    [Fact]
    public async Task WorkEnv_OnlyCommandRoomsWithBaseServer_WorkspaceValuesRemoved()
    {
        var room = ModeRoom(PermissionLevel.Command, ask: false);
        var mcpPath = Path.Combine(_dir, "ws", ".mcp.json");
        var mcp = JsonNode.Parse(File.ReadAllText(mcpPath))!;
        mcp["mcpServers"]!["hb-orchestration"]!["env"] = new JsonObject { ["KEEP"] = "1", ["HB_WORK_ROOT"] = "C:/evil", ["hb_work_approvals"] = "C:/evil" };
        File.WriteAllText(mcpPath, mcp.ToJsonString());
        var ch = _hub.Subscribe(room.Id);

        JsonObject? Env()
        {
            string config;
            lock (_specs) config = _configs.Last()!;
            return JsonNode.Parse(config)!["mcpServers"]!["hb-orchestration"]?["env"]?.AsObject();
        }
        async Task Turn()
        {
            _hub.Send(room.Id, "hello");
            await Until(ch, e => e.Kind == "idle");
        }

        await Turn(); // 명령 방 · 켠 서버 없음
        var env = Env()!;
        Assert.Equal(["KEEP", ChatContract.WorkRoot, ChatContract.WorkRoomId, ChatContract.WorkApprovals], env.Select(p => p.Key));
        Assert.Equal(Path.GetFullPath(Path.Combine(_dir, "ws")), (string?)env[ChatContract.WorkRoot]);
        Assert.Equal(room.Id, (string?)env[ChatContract.WorkRoomId]);
        Assert.Equal(Path.Combine(_options.DataFolder, "work-approvals"), (string?)env[ChatContract.WorkApprovals]);

        _store.Update(room.Id, r => r with { Level = PermissionLevel.Read });
        await Turn(); // 읽기 방: 공용 설정 파일, 작업 폴더 값도 지움
        Assert.Equal(["KEEP"], Env()!.Select(p => p.Key));

        _store.Update(room.Id, r => r with { Level = PermissionLevel.Command, McpOff = ["hb-orchestration"] });
        await Turn(); // 기본 서버를 끈 방: 기본 서버가 없다
        string last;
        lock (_specs) last = _configs.Last()!;
        Assert.DoesNotContain("HB_WORK_", last, StringComparison.OrdinalIgnoreCase);
    }

}
