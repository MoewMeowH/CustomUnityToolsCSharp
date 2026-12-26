using System.Text.Json.Nodes;

namespace HB.Chat;

/// <summary>도구 판정이 보는 한 실행의 값 — 띄울 때 정해지고 실행 중에 설정을 바꿔도 그대로다.</summary>
/// <param name="Attached">이 실행에 붙인 방별 서버 (더한 .mcp.json 서버 · unity) — 미리 허용하지 않고 여기서 받는다.</param>
/// <param name="Unity">이 실행에 붙인 Unity 프로젝트 이름.</param>
/// <param name="Workspace">작업 폴더 — run_mode 모델 선택 카드가 모드 목록을 읽는다 (<see cref="ModeCatalog"/>).</param>
/// <param name="AskWrites">이 실행을 앱 단계 "폴더 밖 쓰기 묻기"(ask 규칙)로 띄웠는지.</param>
/// <param name="AskRunMode">이 실행을 "외부 요청 전에 묻기" · + 요청 창 값으로 띄웠는지 — 일반 run_mode의 모델 선택 카드 여부.</param>
internal sealed record GateRun(Room Room, int Generation, string? Workspace = null, IReadOnlyCollection<string>? Attached = null, string? Unity = null,
    bool AskWrites = false, bool AskRunMode = false);

/// <summary>하위 방으로 넣거나 뺄 방. Title은 목록에 보이는 제목(한 줄로), WhyNot은 지금 할 수 없는 까닭 (되면 null), Exact는 id나 전체 제목으로 짚었는지.</summary>
internal sealed record LinkTarget(Room Room, string Title, string? WhyNot, bool Exact);

/// <summary>도구 판정이 방 · 앱에 바라는 것 (<see cref="RoomHub"/>가 실행마다 준다).</summary>
internal interface IGateHost
{
    ChatOptions Options { get; }
    RoomStore Store { get; }
    Terminals? Terminals { get; }
    AgentBrowser? Browser { get; }
    ApprovalLog? Log { get; }
    RoomCards Cards { get; }
    Func<Uri, CancellationToken, Task<string?>> WebFetchResolveCheck { get; }

    /// <summary>카드 없이 거절한 것을 기록 · 화면에 남긴다.</summary>
    void Denied(string tool, string summary, string why, string line);
    void Notice(string text);

    /// <summary>방 목록 · 화면의 방 값이 바뀌었다고 알린다.</summary>
    void Touch();

    /// <summary>계획 카드를 허용했다 — 이 실행은 이제 계획 모드가 아니다.</summary>
    void ApprovePlan();
    bool PlanApproved { get; }

    /// <summary>이 말에 붙은 + 요청 창 값. 이미 썼거나 다른 실행이면 null.</summary>
    ModePick? Pick { get; }
    void UsePick();

    /// <summary>새 방 카드에서 허용한 값의 표를 남긴다.</summary>
    void ApproveRoomOpen(RoomOpenSpec pick);

    /// <summary>이 방의 하위 방으로 넣거나 뺄 방을 이름 · id로 찾는다. 하나로 찾지 못하면 null.</summary>
    LinkTarget? FindLink(string name, bool add);
}

/// <summary>
/// 한 실행의 도구 호출 판정: 단계 · 도구 이름으로 가르고, 물을 것은 카드로 묻고, 답을 받은 뒤 지금 방 값을 다시 본다.
/// 실행 상태는 들지 않는다 — 카드는 <see cref="RoomCards"/>, 방 값은 저장소에서 그때 읽는다.
/// </summary>
internal sealed partial class ToolGate(GateRun run, IGateHost host)
{
    private readonly Room room = run.Room;

    /// <summary>터미널 시작 카드 · 기록 줄의 도구 이름 (방 기록 줄: "승인 허용 — 터미널: 명령").</summary>
    public const string TerminalTool = "터미널";

    /// <summary>지휘자 브라우저 사이트 카드의 도구 이름 (방 기록 줄: "승인 허용 — 브라우저: 주소").</summary>
    public const string BrowserTool = "브라우저";

    /// <summary>웹 가져오기(WebFetch) 승인 기록의 도구 이름 (승인 기록 줄: "웹 가져오기: 주소").</summary>
    public const string WebFetchCardTool = "웹 가져오기";

    /// <summary>agy_run 카드의 도구 이름 (방 기록 줄: "승인 허용 — agy: 파일 · 요청").</summary>
    public const string AgyCardTool = "agy";

    /// <summary>agy_run 카드 본문: 보낼 파일 목록 + 요청 글 (길면 앞부분 — 잘라도 허용을 막지 않게 상한 안으로).</summary>
    internal static string AgyCardSummary(string request, IReadOnlyList<string> files)
    {
        const int head = 4000;
        var text = request.Length <= head ? request : request[..head] + $"\n… (요청 글 {request.Length:N0}자 중 앞 {head:N0}자)";
        return $"보낼 파일 {files.Count}개{(files.Count > 0 ? ":\n" + string.Join("\n", files.Select(f => "- " + f)) : "")}\n\n요청 글:\n{text}";
    }

    /// <summary>SendMessage 카드의 도구 이름 (방 기록 줄: "승인 허용 — 다른 세션에 보내기: 받는 이 · 글").</summary>
    public const string PeerCardTool = "다른 세션에 보내기";

    /// <summary>
    /// SendMessage 입력 → (받는 이, 글). to · message가 문자열이 아니면 null. summary · notify_when_idle 같은 다른 키는 돌려주지 않는다 —
    /// 허용 답은 카드에 보인 값만 다시 담는다 (claude 2.1.332 스키마: to · message 필수, 나머지 선택 — /cross-review d0d314549e self C3).
    /// </summary>
    internal static (string To, string Message)? ParsePeerMessage(string inputJson) =>
        TerminalMcp.ParseString(inputJson, "to") is { } to && TerminalMcp.ParseString(inputJson, "message") is { } message ? (to, message) : null;

    /// <summary>지금 그 방이 다른 세션과 대화를 쓸 수 있는지 (앱 단계 + 스위치 켬) — 카드 앞뒤로 본다.</summary>
    private bool PeersOn => host.Store.Get(room.Id) is { Level: PermissionLevel.App, Peers: true };

    /// <summary>
    /// Chrome 주소 도구(navigate · browser_batch의 navigate 항목) 입력의 문제 — 없으면 null. 열지 않는 것: 이 앱 · 대시보드 주소(지휘자 브라우저와 같은
    /// <see cref="AgentBrowser.IsForbidden"/>, 브라우저가 없으면 로컬 전부), http · https 밖 주소. "forward" · "back"(기록 이동)은 받는다.
    /// 프로토콜 없는 주소는 확장처럼 https로 본다 (2.1.332 스키마 설명).
    /// </summary>
    internal static string? ChromeAddressProblem(AgentBrowser? browser, string tool, string inputJson)
    {
        JsonNode? input;
        try { input = JsonNode.Parse(inputJson); }
        catch (System.Text.Json.JsonException) { return "입력을 읽지 못함"; }
        var urls = new List<string?>();
        if (tool == ClaudeArgs.ChromeNavigateTool) urls.Add(TerminalMcp.ParseString(inputJson, "url"));
        else if (input?["actions"] is JsonArray actions)
        {
            foreach (var action in actions)
                if (action?["name"] is JsonValue name && name.TryGetValue<string>(out var n) && n.EndsWith("navigate", StringComparison.Ordinal))
                    urls.Add(action["input"]?["url"] is JsonValue u && u.TryGetValue<string>(out var s) ? s : null);
        }
        else return "browser_batch 입력에 actions 목록이 없음";
        foreach (var raw in urls)
        {
            var url = raw?.Trim();
            if (string.IsNullOrEmpty(url)) return "주소가 비었음";
            if (url.Equals("forward", StringComparison.OrdinalIgnoreCase) || url.Equals("back", StringComparison.OrdinalIgnoreCase)) continue;
            // 'javascript:' · 'file:' · 'chrome:'처럼 프로토콜만 있는 주소는 거절, 'localhost:5290'처럼 포트가 붙은 이름은 https로
            if (!url.Contains("://", StringComparison.Ordinal) && ChromeSchemeOnly().IsMatch(url)) return $"http · https 주소가 아님 ({Short(url)})";
            var full = url.Contains("://", StringComparison.Ordinal) ? url : "https://" + url;
            if (AgentBrowser.ParseUrl(full) is not { } uri) return $"http · https 주소가 아님 ({Short(url)})";
            if (browser?.IsForbidden(uri) ?? AgentBrowser.IsLocalHost(uri.Host)) return $"이 앱 · 대시보드 주소 ({Short(url)})";
        }
        return null;

        static string Short(string s) => s.Length > 120 ? s[..120] + "…" : s;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.\-]*:(?!\d)")]
    private static partial System.Text.RegularExpressions.Regex ChromeSchemeOnly();

    /// <summary>
    /// 실행 중인 claude가 묻는 승인 하나 (stdio 호스트). 답(<see cref="PermissionDecision"/> JSON)을 돌려준다. 위에서부터 처음 맞는 것이 정한다:
    /// 도구마다 카드를 띄우거나 카드 없이 허용 · 거절하고, 어디에도 맞지 않으면 거절. 그 실행(세대)이 이미 끝났거나 중지됐으면 거절.
    /// </summary>
    public async Task<string> DecideAsync(ToolPermission ask, CancellationToken aborted)
    {
        var commands = ClaudeArgs.RunsCommands(room.Level);
        var app = room.Level == PermissionLevel.App;
        if (run.Attached is { Count: > 0 } attached && McpServerOf(ask.Tool) is { } server && attached.Contains(server))
            return DecideRoomServer(ask, server);
        if (ask.Tool == ApprovalRequest.PlanTool) return await DecidePlanAsync(ask, aborted);
        // 새 방 열기: 모든 단계에서 늘 카드 (사용자가 값을 고쳐 허용)
        if (ask.Tool == RoomOpen.Tool && host.Terminals is not null) return await DecideRoomOpenAsync(ask, aborted);
        // 하위 방에 글 보내기: 모든 단계에서 늘 카드
        if (ask.Tool == RoomRelay.SendToolFull && host.Terminals is { } relay) return await DecideRoomSendAsync(ask, relay.Tokens, aborted);
        // 있는 방을 하위 방으로 넣고 빼기: 모든 단계에서 늘 카드
        if (ask.Tool == RoomRelay.LinkToolFull && host.Terminals is { } links) return await DecideRoomLinkAsync(ask, links.Tokens, aborted);
        // 파일 보여주기: 모든 단계에서. 그림이 아니고 작업 폴더 · 이 방 임시 폴더 · 늘 허용 폴더 밖인 파일만 카드
        if (ask.Tool == FileTools.ShowTool && host.Terminals is { } shown) return await DecideFileShowAsync(ask, shown.Tokens, aborted);
        // 웹 도구: 검색은 카드 없이 — 검색어만, 받는 곳은 이미 대화를 보는 Anthropic. 가져오기도 공개 사이트면 카드 없이 (사용자 결정, 모든 단계)
        if (ask.Tool == ClaudeArgs.WebSearchTool) return PermissionDecision.Allow(ask.InputJson);
        if (ask.Tool == ClaudeArgs.WebFetchTool) return await DecideWebFetchAsync(ask, "공개 사이트 자동", aborted);
        if (commands && ask.Tool == TerminalMcp.BrowserOpenTool && host.Browser is { } browser) return await DecideBrowserAsync(ask, browser, aborted);
        if (commands && ask.Tool == TerminalMcp.StartTool && host.Terminals is { } terminals) return await DecideTerminalAsync(ask, terminals, aborted);
        if (commands && ask.Tool == AgyTools.RunTool) return await DecideAgyAsync(ask, aborted);
        if (app && ask.Tool is ClaudeArgs.ChromeNavigateTool or ClaudeArgs.ChromeBatchTool) return DecideChrome(ask);
        if (app && ask.Tool == ClaudeArgs.SendMessageTool) return await DecidePeerMessageAsync(ask, aborted);
        if (commands && ClaudeArgs.CommandTools.Contains(ask.Tool)) return await DecideCommandAsync(ask, aborted);
        if (ask.Tool == ClaudeArgs.AskTool) return await DecideQuestionAsync(ask, aborted);
        // run_mode: 작업 모드면 늘 작업 카드, 아니면 모델 선택 카드(묻기를 켰거나 앱 단계일 때만). work_revert는 늘 카드
        if (run.Workspace is { } workspace && ask.Tool == $"mcp__{host.Options.McpServer}__{ClaudeArgs.RunModeTool}")
            return ModeCatalog.Read(workspace, host.Options.McpServer).Find(ModeNameOf(ask.InputJson)) is { Work: true } workMode
                ? await DecideWorkModeAsync(ask, aborted, workspace, workMode)
                : await DecideRunModeAsync(ask, aborted, workspace);
        if (run.Workspace is not null && ask.Tool == $"mcp__{host.Options.McpServer}__{ClaudeArgs.WorkRevertTool}")
            return await DecideWorkRevertAsync(ask, aborted);
        // 호스트가 거절하면 CLI는 system/permission_denied를 내지 않는다 (3차 a 실제 확인) — 그 전처럼 "거절됨" 줄을 화면에 남긴다.
        var summary = ApprovalRequest.Parse(ask.RequestJson)?.Summary ?? "";
        var target = summary is { Length: > 0 } s ? $" {(s.Length > 120 ? s[..120] + "…" : s)}" : "";
        if (ClaudeRunner.WriteTools.Contains(ask.Tool)) return await DecideWriteAsync(ask, aborted, summary, target);
        if (ClaudeRunner.ReadTools.Contains(ask.Tool))
        {
            // 작업 폴더 · 첨부 폴더 밖 읽기 — 막는 것은 그대로, 까닭을 정확히 (사용자 보고 2026-10-30: "승인할 사람이 없다"가 화면 앞 사용자와 지휘자를 헷갈리게 함)
            host.Denied(ask.Tool, summary, "작업 폴더 밖 읽기", $"{ask.Tool}{target}: 작업 폴더 밖 읽기는 받지 않아 자동 거절");
            return PermissionDecision.Deny(ClaudeRunner.NoReadApprover);
        }
        host.Denied(ask.Tool, summary, "승인할 곳 없음", $"{ask.Tool}{target}: 승인할 곳이 없어 자동 거절");
        return PermissionDecision.Deny(ClaudeRunner.NoApprover);
    }

    private Task<ApprovalAnswer?> AskAsync(ApprovalRequest card, CancellationToken aborted) => host.Cards.RequestApprovalAsync(run.Generation, card, aborted);

    /// <summary>카드의 답을 그대로 (입력을 바꾸지 않는다). 답이 없으면 실행이 이미 끝난 것이라 거절.</summary>
    private static string Reply(ApprovalAnswer? answer, ToolPermission ask) =>
        (answer ?? new ApprovalAnswer(false, "실행이 이미 끝나 거절했습니다.")).ToDecisionJson(ask.InputJson);

    private async Task<string> DecidePlanAsync(ToolPermission ask, CancellationToken aborted)
    {
        // 계획 승인 (Claude 앱 기능 C): 계획 모드로 돈 명령 방의 ExitPlanMode → 계획 카드. 허용이면 그 방 단계의 원래 모드로 돌려
        // 같은 턴에서 진행하고 "계획 먼저"를 끈다. 거절이면 이유가 지휘자에게 가서 계획을 고쳐 다시 묻는다 (결정 "이유 적어 다시 계획").
        // 계획 모드로 시작한 실행(시작 때 "계획 먼저")에서만 — 그 밖에서 온 ExitPlanMode는 카드 없이 거절 (지휘자 검토 S1, 겹 방어)
        if (!room.PlanNext || ClaudeArgs.PlanMode(room.Level) is null)
        {
            host.Denied(ask.Tool, "", "계획 모드로 시작한 실행이 아님", "ExitPlanMode: 계획 모드로 시작한 실행이 아니라 거절");
            return PermissionDecision.Deny("이 실행은 계획 모드로 시작하지 않았습니다 — 계획 승인을 받을 수 없습니다.");
        }
        if (ApprovalRequest.Parse(ask.RequestJson) is not { IsPlan: true } plan) return PermissionDecision.Deny("계획 승인 요청 모양을 읽지 못해 거절했습니다.");
        var answer = await AskAsync(plan, aborted);
        if (answer is { Allow: true })
        {
            // 허용 직전에 지금 단계를 다시 본다 — 카드에 답한 뒤 단계를 내렸으면 거절, 돌아갈 모드도 지금 단계 기준
            // 단계를 바꿨으면 거절 — 명령 인자로 띄운 실행을 앱 단계로 올리면 ask 규칙 없이 auto가 된다
            if (host.Store.Get(room.Id) is not { } now || now.Level != room.Level || ClaudeArgs.PlanMode(now.Level) is not { } mode)
                return PermissionDecision.Deny("사용자가 이 방 권한을 바꿨습니다 — 계획대로 진행하지 않습니다.");
            try
            {
                host.Store.Update(room.Id, r => r with { PlanNext = false });
                host.Touch(); // 화면의 "계획 먼저" 표시가 꺼지게
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                // 못 꺼도 이번 승인은 그대로 — 다음 말이 다시 계획부터 시작할 뿐
            }
            host.ApprovePlan();
            // 입력은 계획 글 · 파일 경로만 다시 담아 돌려준다 — 카드에 보이지 않는 키는 승인하지 않는다
            return PermissionDecision.AllowPlan(ApprovalRequest.PlanInput(ask.InputJson), mode);
        }
        var why = answer?.Message ?? "실행이 이미 끝나 거절했습니다.";
        return PermissionDecision.Deny($"{why} — 이 내용을 반영해 계획을 고친 뒤 다시 승인을 요청하세요.");
    }

    private async Task<string> DecideBrowserAsync(ToolPermission ask, AgentBrowser browser, CancellationToken aborted)
    {
        // 지휘자 브라우저 열기 (결정 "localhost만 묻지 않음"): 로컬 · 이 방에서 허용한 사이트는 카드 없이, 그 밖은 사이트마다 한 번 카드.
        // 허용 답은 url만 다시 담는다(보이지 않는 키는 승인하지 않는다). 도구 쪽도 허용된 사이트인지 다시 본다.
        var urlText = TerminalMcp.ParseString(ask.InputJson, "url");
        if (AgentBrowser.ParseUrl(urlText) is not { } url) return PermissionDecision.Deny("browser_open은 http · https 주소만 받습니다.");
        // 이 앱 · 대시보드는 카드로도 열지 않는다 — 열면 자기 승인 카드를 누를 수 있다
        if (browser.IsForbidden(url)) return PermissionDecision.Deny("이 앱 · 대시보드 주소는 지휘자 브라우저로 열 수 없습니다.");
        var input = TerminalMcp.UrlInput(url.AbsoluteUri);
        if (browser.IsAllowed(room.Id, url)) return PermissionDecision.Allow(input);
        if (host.Store.Get(room.Id) is not { Level: PermissionLevel.Command or PermissionLevel.App })
            return PermissionDecision.Deny("사용자가 이 방 권한을 명령 단계 아래로 내렸습니다 — 브라우저를 열지 않습니다.");
        var card = new ApprovalRequest(BrowserTool, url.AbsoluteUri,
            $"지휘자 브라우저(사용자 브라우저와 따로)에서 {url.Host}를 엽니다. 허용하면 이 방 브라우저가 닫힐 때까지 같은 사이트는 다시 묻지 않습니다. " +
            "지휘자는 그 사이트에서 클릭 · 입력을 카드 없이 할 수 있습니다. 막는 것은 다른 사이트로의 페이지 이동뿐이고, 페이지 스크립트의 요청(fetch · 그림)은 막지 않습니다.");
        var answer = await AskAsync(card, aborted);
        if (answer is not { Allow: true }) return Reply(answer, ask);
        browser.ApproveHost(room.Id, url.Host);
        return PermissionDecision.Allow(input);
    }

    private async Task<string> DecideTerminalAsync(ToolPermission ask, Terminals terminals, CancellationToken aborted)
    {
        // 터미널 시작 (결정 "늘 카드"): 카드로 묻는다. 허용하면 표를 남겨 앱 MCP가 그 하나만 띄운다.
        if (TerminalMcp.ParseStart(ask.InputJson) is not var (name, command))
            return PermissionDecision.Deny("terminal_start 입력은 name · command 문자열이어야 합니다.");
        if (!Terminals.IsValidName(name)) return PermissionDecision.Deny("터미널 이름은 글자 · 숫자 · . _ - 만 32자까지입니다.");
        if (Terminals.WhyBadCommand(command) is { } bad) return PermissionDecision.Deny(bad);
        if (host.Store.Get(room.Id) is not { Level: PermissionLevel.Command or PermissionLevel.App })
        {
            host.Denied(TerminalTool, command, "권한을 명령 아래로 내림", $"터미널 {name}: 이 방 권한을 명령 아래로 내려 거절");
            return PermissionDecision.Deny("사용자가 이 방 권한을 명령 단계 아래로 내렸습니다 — 터미널을 띄우지 않습니다.");
        }
        // 감시형 명령(dev 서버 · watch)이면 이후 지휘자가 묻지 않고 고친 파일을 그대로 다시 실행한다 — 카드에 적는다
        var card = new ApprovalRequest(TerminalTool, command,
            $"터미널 '{name}' — 턴이 끝나도 계속 돌고, 곁칸 터미널 탭에서 보고 중지합니다. 파일을 감시해 다시 실행하는 명령이면 " +
            "이후 지휘자가 고친 파일(명령 방은 작업 폴더 편집을 묻지 않음)이 카드 없이 다시 실행됩니다.");
        var answer = await AskAsync(card, aborted);
        if (answer is not { Allow: true }) return Reply(answer, ask);
        terminals.Tokens.Approve(room.Id, name, command);
        return PermissionDecision.Allow(TerminalMcp.StartInput(name, command));
    }

    private async Task<string> DecideAgyAsync(ToolPermission ask, CancellationToken aborted)
    {
        // agy_run (사용자 결정 "카드로 묻기"): 보낼 파일 · 요청 글을 카드에 보이고, 허용하면 그 request · files만 돌려준다
        if (AgyTools.ParseRun(ask.InputJson) is not var (request, files))
            return PermissionDecision.Deny("agy_run 입력은 request 문자열 · files 문자열 배열이어야 합니다.");
        if (files.Count > AgyRelay.MaxFiles) return PermissionDecision.Deny($"agy_run 파일은 {AgyRelay.MaxFiles}개까지입니다.");
        if (host.Store.Get(room.Id) is not { Level: PermissionLevel.Command or PermissionLevel.App })
        {
            host.Denied(AgyCardTool, "", "권한을 명령 아래로 내림", "agy: 이 방 권한을 명령 아래로 내려 거절");
            return PermissionDecision.Deny("사용자가 이 방 권한을 명령 단계 아래로 내렸습니다 — agy를 띄우지 않습니다.");
        }
        var card = new ApprovalRequest(AgyCardTool, AgyCardSummary(request, files),
            "agy(Antigravity CLI)에게 요청 글과 작업 폴더 파일 사본을 보내고 agy -p를 띄웁니다 — 보내는 글 · 코드는 Google로 갑니다. " +
            "끝날 때까지(최대 15분) 이 턴이 기다리고, 답은 외부 에이전트 글로 돌아옵니다.");
        var answer = await AskAsync(card, aborted);
        if (answer is not { Allow: true }) return Reply(answer, ask);
        return PermissionDecision.Allow(AgyTools.RunInput(request, files));
    }

    private string DecideChrome(ToolPermission ask)
    {
        // Chrome 주소 (결정 "auto 판정에 맡김" + /cross-review d0d314549e security C1): 카드는 없다 — 이 앱 · 대시보드 주소와 http · https 밖 주소만 거절.
        // 이 앱을 열면 같은 출처라 자기 승인 카드를 누를 수 있다 (지휘자 브라우저의 IsForbidden과 같은 막음). 입력은 그대로 돌려준다
        if (ChromeAddressProblem(host.Browser, ask.Tool, ask.InputJson) is { } why)
        {
            host.Denied("Chrome", "", "열지 않는 주소", $"Chrome {why} — 거절");
            return PermissionDecision.Deny($"{why} — 이 주소는 Chrome으로 열지 않습니다. 같은 요청을 다시 하지 마세요.");
        }
        return PermissionDecision.Allow(ask.InputJson);
    }

    private async Task<string> DecidePeerMessageAsync(ToolPermission ask, CancellationToken aborted)
    {
        // 다른 세션에 보내기 (결정 "보낼 때마다 카드"): 받는 이 · 글을 카드에 보이고, 허용하면 그 to · message만 돌려준다
        if (ParsePeerMessage(ask.InputJson) is not var (to, message))
            return PermissionDecision.Deny("SendMessage 입력은 to · message 문자열이어야 합니다.");
        // 받는 이에 줄바꿈 · 제어 글자가 있으면 카드 모양을 흉내 낼 수 있다 (security C6) — 카드 없이 거절
        if (to.Any(char.IsControl)) return PermissionDecision.Deny("받는 이(to)에 줄바꿈 · 제어 글자가 있어 거절했습니다 — ListAgents의 '이름 [짧은 id]'를 그대로 쓰세요.");
        // 실행 중에 스위치를 끄거나 단계를 내렸으면 카드 없이 거절 (도구는 띄울 때 인자로 붙었다)
        if (!PeersOn)
        {
            host.Denied(PeerCardTool, to, "다른 세션과 대화를 끔", $"다른 세션에 보내기 {to}: 이 방의 '다른 세션과 대화'를 끄거나 단계를 내려 거절");
            return PermissionDecision.Deny("사용자가 이 방의 '다른 세션과 대화'를 끄거나 권한을 내렸습니다 — 보내지 않습니다.");
        }
        var text = $"받는 이: {to}\n\n{message}";
        var cut = text.Length > ApprovalRequest.MaxSummaryChars;
        var card = new ApprovalRequest(PeerCardTool, cut ? text[..ApprovalRequest.MaxSummaryChars] : text,
            "이 PC의 다른 Claude 세션에 이 글을 보냅니다 — 받은 세션은 자기 권한으로 처리합니다(그 세션이 묻지 않고 명령을 돌리는 모드면 그대로 돌 수 있음). " +
            "보낸 뒤에는 되돌릴 수 없고, 답장은 이 방이 도는 동안(답하는 중 · 백그라운드 작업이 남은 동안)에만 받습니다.", Truncated: cut);
        var answer = await AskAsync(card, aborted);
        if (answer is not { Allow: true }) return Reply(answer, ask);
        // 카드에 답한 사이 스위치를 끄거나 단계를 내렸으면 거절 (계획 카드와 같음 — /cross-review d0d314549e 1-F2)
        if (!PeersOn) return PermissionDecision.Deny("사용자가 이 방의 '다른 세션과 대화'를 끄거나 권한을 내렸습니다 — 보내지 않습니다.");
        return PermissionDecision.Allow(System.Text.Json.JsonSerializer.Serialize(new { to, message }));
    }

    private async Task<string> DecideCommandAsync(ToolPermission ask, CancellationToken aborted)
    {
        // 실행 중에 곁칸에서 단계를 내렸으면(명령 → 그 아래) 이 턴의 명령도 카드 없이 거절한다 — 내리기는 바로 막힌다
        //. 올리기는 다음 실행부터.
        if (host.Store.Get(room.Id) is not { Level: PermissionLevel.Command or PermissionLevel.App })
        {
            host.Denied(ask.Tool, ApprovalRequest.Parse(ask.RequestJson)?.Summary ?? "", "권한을 명령 아래로 내림",
                $"{ask.Tool}: 이 방 권한을 명령 아래로 내려 거절");
            return PermissionDecision.Deny("사용자가 이 방 권한을 명령 단계 아래로 내렸습니다 — 명령을 실행하지 않습니다.");
        }
        if (ApprovalRequest.Parse(ask.RequestJson) is not { } request) return PermissionDecision.Deny("승인 요청 모양을 읽지 못해 거절했습니다.");
        var answer = await AskAsync(request, aborted);
        return Reply(answer, ask);
    }

    private async Task<string> DecideQuestionAsync(ToolPermission ask, CancellationToken aborted)
    {
        if (QuestionRequest.Parse(ask.InputJson) is not { } question)
            return PermissionDecision.Deny("질문 카드로 보일 수 없는 모양이라 거절했습니다 — 같은 질문을 채팅 글로 물어 주세요.");
        var answers = await host.Cards.RequestQuestionAsync(run.Generation, question, aborted);
        return answers.Answers is { } given
            ? PermissionDecision.Allow(question.WithAnswers(given))
            : PermissionDecision.Deny($"사용자가 질문 카드에 답하지 않았습니다 ({answers.Label}). 필요하면 채팅 글로 다시 물어 주세요.");
    }

    /// <summary>CLI가 스스로 허용하지 않은 쓰기 — 단계에 따라 앱 단계 길 · 명령 방 카드 · 거절.</summary>
    private async Task<string> DecideWriteAsync(ToolPermission ask, CancellationToken aborted, string summary, string target)
    {
        var workspace = run.Workspace;
        // 앱 단계 "폴더 밖 쓰기 묻기" (ask 규칙으로 모든 쓰기가 온다): 작업 폴더 안 · 메모리 · 늘 허용 폴더는 카드 없이, 그 밖은 카드.
        // 계획 모드 중(계획 먼저로 시작해 아직 허용 전)이면 그 전처럼 아래 길 — 작업 폴더 안 쓰기는 거절된다
        var planning = room.PlanNext && !host.PlanApproved;
        if (run.AskWrites && room.Level == PermissionLevel.App && workspace is not null && !planning && host.Store.Get(room.Id) is { Level: PermissionLevel.App })
            return await DecideAppWriteAsync(ask, aborted, workspace, summary, target);
        // CLI가 스스로 허용하지 않은 파일 쓰기(작업 폴더 밖 등). 명령 방은 카드로 묻는다 (결정 "명령 단계만" — 명령으로 이미 카드를 거쳐 폴더 밖에
        // 쓸 수 있는 단계라 권한이 넓어지지 않는다). 위험한 곳(앱 · 설정 폴더 · 지시 · 스크립트 이름 · 링크)은 카드 없이 거절
        if (ClaudeArgs.RunsCommands(room.Level) && host.Store.Get(room.Id) is { Level: PermissionLevel.Command or PermissionLevel.App })
            return await DecideOutsideWriteAsync(ask, aborted, workspace, summary, target);
        // 명령 단계가 아니면 쓰기 카드가 없다. 화면 줄 · 지휘자에게 까닭을 알린다
        host.Denied(ask.Tool, summary, "작업 폴더 밖 쓰기", $"{ask.Tool}{target}: 작업 폴더 밖 · 보호된 파일 쓰기는 카드가 없어 자동 거절");
        return PermissionDecision.Deny(ClaudeRunner.NoWriteApprover);
    }

    private async Task<string> DecideOutsideWriteAsync(ToolPermission ask, CancellationToken aborted, string? workspace, string summary, string target)
    {
        var o = host.Options;
        var path = ApprovalRequest.WritePath(ask.Tool, ask.InputJson);
        // 앱 보호 목록이 없을 때(시험)도 Program과 같은 보호 폴더로
        string? Why() => path is null ? "쓸 파일 경로를 읽지 못했습니다 (경로 키가 없거나 둘 이상)."
            : o.AppWorkspaces is { } guard ? guard.WhyNoWrite(path, workspace)
            : WorkspaceStore.WhyNoWrite(path, WorkspaceStore.GuardedFolders(o, AppContext.BaseDirectory), workspace);
        var why = Why();
        if (why is null && ApprovalRequest.ForWrite(ask.Tool, ask.InputJson, path!) is { } card)
        {
            var answer = await AskAsync(card, aborted);
            // 카드를 기다리는 사이 경로가 바뀌었으면(정션 · 링크로 바꿈) 허용하지 않는다. 쓰는 순간의 경쟁은 CLI 쪽이라 남는다
            if (answer is { Allow: true } && Why() is { } changed)
            {
                host.Denied(ask.Tool, summary, "허용 뒤 경로 바뀜", $"{ask.Tool}{target}: 허용 뒤 다시 보니 {changed} — 거절");
                return PermissionDecision.Deny($"허용한 뒤 다시 확인해 보니 쓰지 않는 곳입니다: {changed} 같은 쓰기를 다시 시도하지 말고 사용자에게 말하세요.");
            }
            return Reply(answer, ask);
        }
        why ??= "쓰기 입력을 읽지 못했습니다.";
        host.Denied(ask.Tool, summary, "쓰지 않는 곳", $"{ask.Tool}{target}: {why} — 카드 없이 거절");
        return PermissionDecision.Deny($"{why} 이 파일은 쓰지 않습니다. 같은 쓰기를 다시 시도하지 말고, 무엇이 필요한지 사용자에게 말하세요.");
    }

    /// <summary>
    /// 앱 단계 "폴더 밖 쓰기 묻기"의 쓰기 요청 (<see cref="WorkspaceStore.AppWrite(string?, string, string?, IEnumerable{string})"/>):
    /// 작업 폴더 안 · 그 작업 폴더의 자동 메모리 → 카드 없이 허용, 늘 허용 폴더 · 실측 전용 Unity 프로젝트 → 카드 없이 허용하고 승인 기록에 남김, 보호된 곳 → 카드 없이 거절,
    /// 그 밖 → 폴더 밖 쓰기 카드 (허용 · 이 폴더 늘 허용 · 거절). 허용한 뒤 다시 갈라 거절로 바뀌었으면(링크로 바꿈) 허용하지 않는다.
    /// </summary>
    private async Task<string> DecideAppWriteAsync(ToolPermission ask, CancellationToken aborted,
        string workspace, string summary, string target)
    {
        var o = host.Options;
        var path = ApprovalRequest.WritePath(ask.Tool, ask.InputJson);
        // CLI가 자동 메모리를 두는 곳: <세션 기록 폴더>/<작업 폴더 인코딩>/memory (비공식 규칙). 인코딩은 claude의 작업 디렉터리 모양 — 전체 경로 · 끝 구분자 없음.
        // 어긋나면 메모리 폴더는 Claude 설정 폴더(보호) 안이라 카드 없이 거절된다. 워크트리 방은 원래 저장소 루트 기준 (RoomPaths.MemoryBase)
        var memory = Path.Combine(o.ProjectsRoot,
            HB.Orchestration.Shared.ClaudeTranscriptReader.EncodeProjectDir(Path.TrimEndingDirectorySeparator(Path.GetFullPath(RoomPaths.MemoryBase(room, workspace)))), "memory");
        (WorkspaceStore.AppWriteRoute Route, string? Why) RouteWith(IEnumerable<string> allowed) =>
            path is null ? (WorkspaceStore.AppWriteRoute.Deny, "쓸 파일 경로를 읽지 못했습니다 (경로 키가 없거나 둘 이상).")
            : o.AppWorkspaces is { } guard ? guard.AppWrite(path, workspace, memory, allowed)
            : WorkspaceStore.AppWrite(path, WorkspaceStore.GuardedFolders(o, AppContext.BaseDirectory), workspace, memory, allowed);
        (WorkspaceStore.AppWriteRoute Route, string? Why) Route() => RouteWith(o.AppWrites?.Folders() ?? []);
        var (route, why) = Route();
        // 실측 전용 Unity 프로젝트 안 (앱 방 규칙 목록과 같은 목록) — 늘 허용 폴더가 아니면 묻지 않고 허용하고 기록을 따로 남긴다
        if (route == WorkspaceStore.AppWriteRoute.Card && RouteWith(o.MeasureUnityProjects().Select(m => m.Path)).Route == WorkspaceStore.AppWriteRoute.AllowFolder)
        {
            host.Log?.Write(room.Id, new ApprovalRequest(ask.Tool, summary, null), "허용 (실측 전용 Unity)");
            return PermissionDecision.Allow(ask.InputJson);
        }
        switch (route)
        {
            case WorkspaceStore.AppWriteRoute.Allow:
                return PermissionDecision.Allow(ask.InputJson);
            case WorkspaceStore.AppWriteRoute.AllowMemory:
                // 다음 세션 문맥에 실리는 파일이라 기록에 남긴다 (sub_security 16f49d6897 C4 — 권한은 그 전 auto와 같음)
                host.Log?.Write(room.Id, new ApprovalRequest(ask.Tool, summary, null), "허용 (자동 메모리)");
                return PermissionDecision.Allow(ask.InputJson);
            case WorkspaceStore.AppWriteRoute.AllowFolder:
                host.Log?.Write(room.Id, new ApprovalRequest(ask.Tool, summary, null), "허용 (늘 허용 폴더)");
                return PermissionDecision.Allow(ask.InputJson);
            case WorkspaceStore.AppWriteRoute.Deny:
                why ??= "쓰지 않는 곳입니다.";
                host.Denied(ask.Tool, summary, "쓰지 않는 곳", $"{ask.Tool}{target}: {why} — 카드 없이 거절");
                return PermissionDecision.Deny($"{why} 이 파일은 쓰지 않습니다. 같은 쓰기를 다시 시도하거나 명령으로 우회하지 말고, 무엇이 필요한지 사용자에게 말하세요.");
        }
        if (ApprovalRequest.ForWrite(ask.Tool, ask.InputJson, path!) is not { } card)
        {
            host.Denied(ask.Tool, summary, "쓰지 않는 곳", $"{ask.Tool}{target}: 쓰기 입력을 읽지 못했습니다 — 카드 없이 거절");
            return PermissionDecision.Deny("쓰기 입력을 읽지 못했습니다. 같은 쓰기를 다시 시도하지 말고, 무엇이 필요한지 사용자에게 말하세요.");
        }
        // 늘 허용 대상: 쓸 파일의 바로 위 폴더가 이미 있고 늘 허용할 수 있을 때만, 그 최종 경로 (보인 것 = 저장되는 것).
        // 새 폴더를 만들며 쓰면 단추가 없다 — 모델이 없는 하위 경로로 넓은 상위 폴더를 후보로 만들지 못하게 (sub_security 16f49d6897 C1 · C2, sub_self C3)
        var parentDir = Path.GetDirectoryName(Path.GetFullPath(path!));
        var folder = o.AppWrites is { } writes && parentDir is not null && Directory.Exists(parentDir) && writes.WhyNotFolder(parentDir) is null
            ? AppWriteStore.FinalOf(parentDir) : null;
        var answer = await AskAsync(card with { AlwaysFolder = folder }, aborted);
        if (answer is { Allow: true } && Route() is { Route: WorkspaceStore.AppWriteRoute.Deny } again)
        {
            var changed = again.Why ?? "쓰지 않는 곳입니다.";
            host.Denied(ask.Tool, summary, "허용 뒤 경로 바뀜", $"{ask.Tool}{target}: 허용 뒤 다시 보니 {changed} — 거절");
            return PermissionDecision.Deny($"허용한 뒤 다시 확인해 보니 쓰지 않는 곳입니다: {changed} 같은 쓰기를 다시 시도하지 말고 사용자에게 말하세요.");
        }
        if (answer is { Allow: true, RememberFolder: true } && folder is not null && o.AppWrites?.AddFolder(folder) is { } addError)
            host.Notice($"'{folder}'를 늘 허용 목록에 넣지 못했습니다 ({addError}) — 이번 쓰기만 허용합니다.");
        return Reply(answer, ask);
    }

    /// <summary>
    /// 웹 가져오기(WebFetch): 로컬 · 사설망 주소(이름 모양 + 실제로 풀리는 주소)는 거절, 그 밖은 카드 없이 허용하고 승인 기록에 남긴다
    /// (사용자 결정 "공개 사이트는 카드 없이" — 사람이 이름을 보지 않으므로 풀리는 주소도 본다, 5928f1753b).
    /// 허용 답은 url · prompt만 다시 담는다 — 보지 않은 키는 승인하지 않는다.
    /// </summary>
    /// <param name="how">승인 기록에 남길 허용 까닭.</param>
    private async Task<string> DecideWebFetchAsync(ToolPermission ask, string how, CancellationToken aborted)
    {
        var urlText = TerminalMcp.ParseString(ask.InputJson, "url");
        if ((WebFetchSites.WhyNot(urlText, out var url) ?? await host.WebFetchResolveCheck(url!, aborted)) is { } why)
        {
            var shown = urlText is { Length: > 120 } ? urlText[..120] + "…" : urlText;
            host.Denied(ask.Tool, urlText ?? "", "가져오지 않는 주소", $"WebFetch {shown}: {why} — 카드 없이 거절");
            return PermissionDecision.Deny($"{why} 이 주소는 가져오지 않습니다. 같은 요청을 다시 하지 말고, 필요하면 사용자에게 말하세요.");
        }
        host.Log?.Write(room.Id, new ApprovalRequest(WebFetchCardTool, url!.AbsoluteUri, null), $"허용 ({how})");
        return PermissionDecision.Allow(System.Text.Json.JsonSerializer.Serialize(new { url = url!.AbsoluteUri, prompt = TerminalMcp.ParseString(ask.InputJson, "prompt") ?? "" }));
    }

    /// <summary>
    /// run_mode 모델 선택 카드 (작업 모드가 아닌 모드): 외부 요청 전에 묻기를 켰거나 + 요청 창 값을 싣고 시작한 실행 · 앱 단계에서만 카드,
    /// 그 밖은 카드 없이 허용 (예전에 CLI가 미리 허용하던 경우 그대로).
    /// 허가하면 고른 교체 · 강도를 agents · reasoning에 다시 써서 돌려준다. + 요청 창 값은 같은 모드의 첫 카드 한 번만 미리 채운다.
    /// </summary>
    private async Task<string> DecideRunModeAsync(ToolPermission ask, CancellationToken aborted, string workspace)
    {
        if (!run.AskRunMode && room.Level != PermissionLevel.App) return PermissionDecision.Allow(ask.InputJson);
        var list = ModeCatalog.Read(workspace, host.Options.McpServer);
        if (ModeCard.Build(ask.InputJson, list, host.Pick) is not { } card) return PermissionDecision.Deny("run_mode 입력을 읽지 못해 거절했습니다.");
        if (card.Prefilled) host.UsePick();
        // 기록(approvals.jsonl)에 모드 이름이 남게 요약 첫 줄로
        var request = new ApprovalRequest(ask.Tool, $"{card.Mode}\n{card.InputHead}", card.Reason) { Mode = card };
        var answer = await AskAsync(request, aborted);
        if (answer is not { Allow: true }) return Reply(answer, ask);
        if (host.Store.Get(room.Id) is null) return PermissionDecision.Deny("이 방이 없어졌습니다 — 외부 에이전트를 부르지 않습니다.");
        return PermissionDecision.Allow(card.Apply(ask.InputJson, answer.Picks, answer.Call));
    }

    /// <summary>mcp__서버__도구 → 서버 이름. MCP 도구가 아니면 null.</summary>
    public static string? McpServerOf(string tool)
    {
        if (!tool.StartsWith("mcp__", StringComparison.Ordinal)) return null;
        var end = tool.IndexOf("__", 5, StringComparison.Ordinal);
        return end > 5 ? tool[5..end] : null;
    }

    /// <summary>
    /// 방별 서버 도구: 지금 방을 다시 보고 — 단계를 내렸거나 · 연결을 끊었거나 · 다른 Unity 프로젝트로 바꿨으면 거절(내리기는 바로 막힌다),
    /// 그 밖은 카드 없이 허용(결정 "묻지 않음" · "연결하면 편집", Unity C# 실행도 — 2026-11-14 결정 "카드 없앰").
    /// </summary>
    public string DecideRoomServer(ToolPermission ask, string server)
    {
        var unity = run.Unity;
        var now = host.Store.Get(room.Id);
        var isUnity = server == McpConfigFile.UnityServer;
        var still = isUnity
            ? now is { Level: PermissionLevel.Command or PermissionLevel.App } && unity is not null && string.Equals(now.UnityProject, unity, StringComparison.OrdinalIgnoreCase)
            : now is { } n && RoomServers(host.Options, n).Contains(server);
        if (!still)
        {
            var why = isUnity ? "Unity 연결을 끊었거나 권한을 명령 아래로 내림" : "연결을 껐거나 권한을 내림";
            host.Denied(ask.Tool, ApprovalRequest.Parse(ask.RequestJson)?.Summary ?? "", why, $"{ask.Tool}: {why} — 거절");
            return PermissionDecision.Deny($"사용자가 이 방의 {(isUnity ? "Unity 연결 · 권한" : "연결 · 권한")}을 바꿨습니다 — 이 도구를 쓰지 않습니다.");
        }
        return PermissionDecision.Allow(ask.InputJson);
    }

    /// <summary>하위 방에 글 보내기 카드의 도구 이름 (방 기록 줄: "승인 허용 — 하위 방에 전달: …").</summary>
    public const string RoomSendCardTool = "하위 방에 전달";

    /// <summary>room_send 승인: 받는 방 · 글 전문을 카드에 보이고, 허용하면 그 글의 표를 남기고 본 것과 같은 입력만 돌려준다.</summary>
    private async Task<string> DecideRoomSendAsync(ToolPermission ask, RunTokens tokens, CancellationToken aborted)
    {
        string? to, raw;
        try
        {
            var input = System.Text.Json.Nodes.JsonNode.Parse(ask.InputJson) as System.Text.Json.Nodes.JsonObject;
            string? S(string key) => input?[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            (to, raw) = (S("room")?.Trim(), S("text"));
        }
        catch (System.Text.Json.JsonException) { (to, raw) = (null, null); }
        if (to is null || raw is null) return PermissionDecision.Deny("room_send 입력은 room · text 문자열이어야 합니다.");
        if (RoomRelay.WhyNotSend(host.Store.Get(room.Id), host.Store.Get(to)) is { } not) return PermissionDecision.Deny(not);
        var (text, bad) = RoomRelay.CleanSend(raw);
        if (bad is not null) return PermissionDecision.Deny(bad);
        var target = host.Store.Get(to)!;
        var card = new ApprovalRequest(RoomSendCardTool, $"받는 하위 방: {RoomRelay.OneLine(target.Title ?? "제목 없음")} ({to})\n\n{text}",
            "이 글이 하위 방에 말로 들어가고, 그 방 지휘자가 그 방의 권한으로 이어서 일합니다. 그 방의 승인 카드는 여전히 사용자가 답합니다."
            + (RoomRelay.OnlyIn(target, host.Store.Get(room.Id)!) is { } more ? $" 이 방에는 없고 그 방에만 켜진 것: {more}." : "")) { AppAction = true };
        var answer = await AskAsync(card, aborted);
        if (answer is not { Allow: true }) return Reply(answer, ask);
        // 카드에 답하는 사이 관계 · 단계가 바뀌었으면 거절
        if (RoomRelay.WhyNotSend(host.Store.Get(room.Id), host.Store.Get(to)) is { } changed) return PermissionDecision.Deny(changed);
        tokens.Approve(room.Id, RoomRelay.SendTicket(to), text);
        return PermissionDecision.Allow(System.Text.Json.JsonSerializer.Serialize(new { room = to, text }));
    }

    /// <summary>하위 방 넣기 · 빼기 카드의 도구 이름 (방 기록 줄: "승인 허용 — 하위 방으로 넣기: …").</summary>
    public const string RoomLinkCardTool = "하위 방으로 넣기", RoomUnlinkCardTool = "하위 방에서 빼기";

    /// <summary>room_link 승인: 찾은 방의 제목 · 폴더 · 권한을 카드에 보이고, 허용하면 그 방 id로 바꾼 입력과 표를 남긴다.</summary>
    private async Task<string> DecideRoomLinkAsync(ToolPermission ask, RunTokens tokens, CancellationToken aborted)
    {
        if (RoomRelay.LinkAdds(TerminalMcp.ParseString(ask.InputJson, "action")) is not { } add || TerminalMcp.ParseString(ask.InputJson, "room") is not { } name)
            return PermissionDecision.Deny("room_link 입력은 action(add · remove) · room 문자열이어야 합니다.");
        if (host.FindLink(name, add) is not { } target) return PermissionDecision.Deny(RoomRelay.LinkNotFound(add));
        if (target.WhyNot is { } not)
        {
            if (!add || target.Exact) return PermissionDecision.Deny(not);
            // 제목 일부로 짚은 방의 까닭을 주면 못 찾은 것과 갈려, 이름을 조금씩 늘려 가며 관계없는 방의 제목을 알아낼 수 있다 — 까닭은 사용자에게만
            var asked = $"{target.Title} ({target.Room.Id})";
            host.Denied(RoomLinkCardTool, asked, not, $"{RoomLinkCardTool} {asked}: {not}");
            return PermissionDecision.Deny(RoomRelay.LinkNotFound(add));
        }
        var (to, lead) = (target.Room, host.Store.Get(room.Id)!);
        var about = add
            ? "이 방의 하위 방으로 넣습니다. 방과 대화는 그대로이고, 그 방이 끝나거나 막히면 이 방에 보고가 옵니다. 뺄 때까지 그 방은 새 방을 열거나 하위 방을 둘 수 없습니다."
              + (lead.AskRunMode && !to.AskRunMode ? " 이 방처럼 그 방도 외부 요청 전에 묻게 되고, 빼도 그대로입니다." : "")
              + (RoomRelay.OnlyIn(to, lead) is { } more ? $" 이 방에는 없고 그 방에만 켜진 것: {more}." : "")
            : "이 방에서 빼서 보통 방으로 되돌립니다. 방과 대화는 그대로 남고, 더는 이 방에 보고하지 않습니다."
              + (to.Report is { DeliveredAt: null } ? " 아직 전하지 않은 보고가 있습니다 — 빼면 전해지지 않습니다." : "");
        var card = new ApprovalRequest(add ? RoomLinkCardTool : RoomUnlinkCardTool,
            $"{target.Title} ({to.Id})\n작업 폴더 {to.Workspace} · 권한 {RoomRules.LevelName(to.Level)}" + (to.Worktree is { } wt ? $" · 브랜치 {wt.Branch}" : ""), about) { AppAction = true };
        var answer = await AskAsync(card, aborted);
        if (answer is not { Allow: true }) return Reply(answer, ask);
        // 관계 · 상태는 도구가 저장하면서 다시 본다
        tokens.Approve(room.Id, RoomRelay.LinkTicket(add), to.Id);
        return PermissionDecision.Allow(System.Text.Json.JsonSerializer.Serialize(new { action = add ? "add" : "remove", room = to.Id }));
    }

    /// <summary>파일 보여주기 카드의 도구 이름 (방 기록 줄: "승인 허용 — 파일 보여주기: …").</summary>
    public const string FileShowCardTool = "파일 보여주기";

    /// <summary>file_show 승인: 보일 수 없는 파일이 있으면 거절하고 무엇을 보이려 했는지 화면 · 방 기록에 남긴다. 물을 파일(<see cref="ShownFiles.Source"/>의 Ask)이 있으면 그 경로를 카드에 보이고 허용한 목록의 표를 남긴다.</summary>
    private async Task<string> DecideFileShowAsync(ToolPermission ask, RunTokens tokens, CancellationToken aborted)
    {
        if (FileTools.Parse(ask.InputJson) is not var (paths, note)) return PermissionDecision.Deny("file_show 입력은 paths(글 배열) · note(글)여야 합니다.");
        if (host.Store.Get(room.Id) is not { } current || RoomPaths.WorkDir(host.Options, current) is not { } workspace)
            return PermissionDecision.Deny("이 방의 작업 폴더를 쓸 수 없습니다.");
        var (files, bad) = ShownFiles.Check(paths, note, workspace, current.SessionId, host.Options.DataFolder, ShownFiles.AllowedFolders(host.Options, current));
        if (bad is not null)
        {
            var asked = RoomRelay.Printable(string.Join('\n', paths));
            host.Denied(FileShowCardTool, asked, "보여 줄 수 없음", $"{FileShowCardTool} {(asked.Length > 120 ? asked[..120] + "…" : asked)}: 보여 줄 수 없어 거절");
            return PermissionDecision.Deny(bad);
        }
        if (files.Where(f => f.Ask).ToList() is { Count: > 0 } outside)
        {
            var card = new ApprovalRequest(FileShowCardTool, string.Join('\n', outside.Select(f => $"{f.Path} ({ShownFiles.Size(f.Bytes)})")),
                "작업 폴더 밖 파일을 이 대화에 보여요. 지금 내용의 사본이 이 방에 남아요.") { AppAction = true };
            var answer = await AskAsync(card, aborted);
            if (answer is not { Allow: true }) return Reply(answer, ask);
            FileTools.Approve(tokens, room.Id, files);
        }
        return PermissionDecision.Allow(ask.InputJson);
    }

    /// <summary>room_open 승인 (호스트): 미리 채운 카드 → 사용자가 고친 값을 다시 검사해 표를 남기고, 고친 값으로 입력을 다시 써서 허용한다.</summary>
    private async Task<string> DecideRoomOpenAsync(ToolPermission ask, CancellationToken aborted)
    {
        if (host.Store.Get(room.Id) is not { } current) return PermissionDecision.Deny("이 방이 없어졌습니다 — 새 방을 열지 않습니다.");
        if (current.IsSub) return PermissionDecision.Deny(RoomOpen.SubRefused);
        if (RoomOpen.Build(ask.InputJson, current, host.Options) is not { } card)
            return PermissionDecision.Deny("room_open 입력을 읽지 못해 거절했습니다.");
        var head = card.Prompt.Length > 120 ? card.Prompt[..120] + "…" : card.Prompt;
        var request = new ApprovalRequest(ask.Tool, $"{card.Title ?? card.Workspace}\n{head}", null) { RoomOpen = card };
        var answer = await AskAsync(request, aborted);
        if (answer is not { Allow: true, RoomPick: { } pick })
            return Reply(answer, ask);
        if ((RoomOpen.Check(pick, host.Options) ?? RoomOpen.WhyNot(pick, host.Store.Get(room.Id))) is { } bad) return PermissionDecision.Deny("카드 값이 맞지 않습니다: " + bad);
        host.ApproveRoomOpen(pick);
        return PermissionDecision.Allow(RoomOpen.Input(pick));
    }
}
