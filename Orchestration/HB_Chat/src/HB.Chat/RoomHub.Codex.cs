using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace HB.Chat;

/// <summary>혼자 쓰는 Codex 지휘자 방: 한 턴 실행(codex app-server) · 승인 판정 · 화면 알림 · 대화 기록.</summary>
public sealed partial class RoomHub
{
    /// <summary>Codex app-server를 띄우는 방법을 바꿀 때 (테스트: 메모리 파이프). 기본은 Codex 실행 파일.</summary>
    public CodexProcessStarter? CodexAppServerFactory { get; init; }

    /// <summary>Codex 명령 승인 카드의 도구 이름 — Windows에서 Codex 셸은 PowerShell ("이 턴 동안 묻지 않기"를 쓸 수 있는 명령 카드).</summary>
    public const string CodexCommandTool = "PowerShell";

    /// <summary>Codex 편집 카드 · 기록의 도구 이름.</summary>
    public const string CodexEditTool = "Edit";

    private async Task<RunResult> RunCodexConductorAsync(Room room, Live live, string text, int generation, CancellationToken ct)
    {
        var o = options.Value;
        static RunResult Blocked(string error) => new(false, false, error, null, null, null, 0, 0, null) { NotStarted = true };
        RunResult Refused(RunResult r)
        {
            try { store.Update(room.Id, x => x with { LastRunAt = DateTimeOffset.Now, LastError = r.Error, RunStartedAt = null }); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { }
            return r;
        }
        // 워크트리 방: 실행 폴더는 워크트리 안, .mcp.json · Codex 허용은 원래 작업 폴더 (RoomPaths)
        if (RoomPaths.WhyNotRunnable(o, room, out var workspace) is { } notRunnable) return Refused(Blocked(notRunnable));
        var configDir = RoomPaths.ConfigDir(o, room)!;
        if (!new CodexSettings(() => o.DataFolder, o.WorkspacePath).Allowed(room.Workspace))
            return Refused(Blocked($"작업 폴더 '{room.Workspace}'에서는 Codex를 켜지 않았습니다 — 설정 화면의 'Codex'에서 고르세요."));
        var exe = o.ResolveCodex();
        if (exe is null && CodexAppServerFactory is null)
            return Refused(Blocked("Codex CLI를 찾지 못했습니다 — npm i -g @openai/codex 뒤 터미널에서 codex login (또는 설정 → 연결 → 경로(Chat:CodexPath))."));
        if (Worktrees is { } worktrees && room.Worktree is not null)
        {
            try
            {
                if (await worktrees.SyncBeforeRunAsync(room, configDir, ct) is { Notices.Count: > 0 } synced)
                    Notice(live, "워크트리 지시 · 설정 사본: " + string.Join(" / ", synced.Notices.Take(5)) + (synced.Notices.Count > 5 ? $" 외 {synced.Notices.Count - 5}개" : ""));
            }
            catch (OperationCanceledException)
            {
                // 앱을 끄느라 끊긴 것이면 아무것도 적지 않는다 (Record와 같음). RunStartedAt은 앞 실행의 것 — 아직 알리지 않았으니 둔다
                if (!_disposed)
                {
                    try { store.Update(room.Id, r => r with { LastRunAt = DateTimeOffset.Now, LastError = null }); }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { }
                }
                return new RunResult(false, true, "중지됨", null, null, null, 0, 0, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Refused(Blocked("워크트리 지시 · 설정 사본을 맞추지 못했습니다: " + ex.Message));
            }
        }

        var resources = new RunResources(_terminals);
        try
        {
            // hb-chat (앱 MCP): 이 실행 동안만 듣는 토큰 — 헤더로 실린다
            (string Url, string Token)? hbChat = null;
            if (_terminals is not null && !room.McpOff.Contains(TerminalMcp.Server) && SelfUrl?.Invoke() is { } self)
            {
                resources.TerminalToken = _terminals.Tokens.Issue(room.Id);
                hbChat = (self, resources.TerminalToken);
            }
            var agy = AgyOn(room, hbChat is not null);
            var baseOn = !room.McpOff.Contains(o.McpServer);
            var extra = RoomServers(room).Where(s => s != o.McpServer && s != TerminalMcp.Server && s != McpConfigFile.UnityServer && ClaudeArgs.IsServerName(s)).ToList();
            JsonObject picked;
            IReadOnlyList<string> missing;
            try { (picked, missing) = McpConfigFile.ResolveServers(configDir, baseOn ? [o.McpServer, .. extra] : extra, o.AppMcp is { } app ? app.Get : null); }
            catch (InvalidOperationException ex) { return Refused(Blocked(ex.Message)); }
            if (baseOn && missing.Contains(o.McpServer))
                return Refused(Blocked($"{Path.Combine(configDir, ".mcp.json")}에 mcpServers.{o.McpServer} 항목이 없습니다."));
            if (missing.Count > 0) Notice(live, $"작업 폴더 .mcp.json에도 앱 서버 목록에도 없는 연결은 빼고 돕니다: {string.Join(", ", missing)}");
            var set = CodexMcp.Build(room.Level, hbChat, agy,
                baseOn && picked[o.McpServer] is JsonObject orch ? (o.McpServer, orch) : null,
                [.. extra.Where(s => picked[s] is JsonObject).Select(s => (s, (JsonObject)picked[s]!))]);
            foreach (var warning in set.Warnings) Notice(live, warning);

            JsonObject? profile = null;
            if (room.Level == PermissionLevel.App)
            {
                (profile, var tooBig) = CodexPolicy.AppProfile(workspace);
                if (tooBig is not null) return Refused(Blocked(tooBig));
            }

            var attached = set.Servers.Select(p => p.Key).Where(n => n != TerminalMcp.Server && n != o.McpServer).ToList();
            var rules = CodexRoomRules.For(room.Level, hbChat is not null, hbChat is not null, agy, attached, o.MeasureUnityProjects())
                        + StickerRules.For(Stickers?.Options);
            var hash = RoomRules.Hash(rules);
            var thread = room.CodexThread;
            var noted = thread is not null && room.RulesHash != hash;
            var input = noted ? RoomRules.ChangedNote(rules) + text : text;

            // 여기부터는 말이 기록에 남는다 — 그 뒤 실패는 기록의 안내 줄로 (입력칸으로 돌려주지 않는다)
            var chat = new CodexChatLog(() => o.DataFolder);
            if (chat.Append(room.SessionId, CodexChatLog.User, text) is { } logError)
                return Refused(Blocked($"대화 기록을 쓰지 못했습니다: {logError}"));
            lock (live.Gate) ClearRunning(live);
            if (room.RunStartedAt is not null) Notice(live, "앞 실행이 앱 종료로 끊겼습니다 — 그 턴의 답은 없거나 일부만 남았을 수 있습니다.");
            try { store.Update(room.Id, r => r with { RunStartedAt = DateTimeOffset.Now }); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { }

            var (policy, sandbox) = CodexPolicy.ThreadSettings(room.Level);
            var spec = new CodexTurnSpec(workspace, string.IsNullOrWhiteSpace(room.Model) ? null : room.Model, room.Effort, policy, sandbox,
                thread, rules, input, CodexPolicy.Overrides, set.Env);
            // 새 스레드(developerInstructions)나 안내를 붙인 말이면 이번 턴이 규칙을 넘긴다
            var sendsRules = thread is null || noted;
            var host = new CodexHost(this, room, live, generation, workspace, set, profile, chat)
            {
                // 스레드와 넘긴 규칙은 턴이 시작되면 바로 남긴다 — 앱을 끄면 도는 턴의 끝을 기다리지 않아, 끝에 적으면 대화를 잃을 수 있다
                TurnStarted = id =>
                {
                    try { store.Update(room.Id, r => r with { CodexThread = id, RulesHash = sendsRules ? hash : r.RulesHash }); }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { }
                },
            };
            var starter = CodexAppServerFactory ?? ((args, cwd, env) => CodexAppServerProcess.Start(exe!, args, cwd, env));
            var outcome = await CodexConductor.RunAsync(spec, host, starter, ct);

            // 이어 가던 스레드를 Codex가 찾지 못함 — 세션 기록이 정말 없을 때만 잊는다 (인증 · 설정 오류에는 그대로)
            var lost = thread is not null && outcome.ResumeError is not null && CodexThreads.RolloutExists(o.CodexHomeDir(), thread) == false;
            var result = (lost ? outcome.Result with { Error = outcome.Result.Error + " — 이어 가던 Codex 대화를 찾지 못해 다음 말부터 새 대화로 시작합니다." } : outcome.Result)
                with { NotStarted = false };
            await host.FinishAsync(result, !result.Ok && !result.Cancelled ? $"실행 오류: {result.Error}" : null);
            var (inputTokens, outputTokens) = host.Tokens;
            // 앱을 끄느라 끊긴 턴은 "실행 중" 표시를 남겨 다음 말에 알린다 (Claude 방의 Record와 같음). 스레드 · 토큰은 그때도 저장한다
            var closedByApp = _disposed && result.Cancelled;
            try
            {
                store.Update(room.Id, r => r with
                {
                    LastRunAt = DateTimeOffset.Now,
                    LastError = result.Ok || result.Cancelled ? host.WriteError : result.Error,
                    RunStartedAt = closedByApp ? r.RunStartedAt : null,
                    CodexThread = lost ? null : outcome.Delivered ? outcome.ThreadId ?? r.CodexThread : r.CodexThread,
                    // 응답 없이 멈춘 턴: 새 스레드는 규칙을 이미 받았고(thread/start), 이어 가던 스레드는 안내를 받았는지 몰라 다음 말에 다시 붙인다
                    RulesHash = lost ? null : outcome.Delivered && thread is null ? hash : r.RulesHash,
                    CodexInputTokens = r.CodexInputTokens + inputTokens,
                    CodexOutputTokens = r.CodexOutputTokens + outputTokens,
                });
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { }
            return result;
        }
        finally
        {
            resources.Release();
        }
    }

    /// <summary>지금 방 단계가 실행을 띄운 단계보다 내려갔거나 방이 없어졌는지 (내리기는 바로 막힌다 — 올리기는 다음 턴부터).</summary>
    private bool CodexLowered(Room room, out Room? now)
    {
        now = store.Get(room.Id);
        return now is null || now.Level < room.Level;
    }

    /// <summary>
    /// Codex 서버 요청(승인 · 질문) 판정 → 답 result. 늘 지금 방 단계 · 세대를 먼저 보고, 카드에서 허용이 돌아온 직후에도 다시 본다 (그사이 내렸으면 거절).
    /// 거절 이유를 넘길 칸이 없어 화면 · 승인 기록에는 거절 줄을 남긴다 (규칙: 거절된 것은 다시 시도하지 않는다).
    /// </summary>
    private async Task<JsonNode> DecideCodexAsync(CodexHost host, string method, JsonObject p, CancellationToken ct)
    {
        var (room, live, generation) = (host.Room, host.Live, host.Generation);
        var decline = CodexConductor.DeclineFor(method)!;
        bool Alive()
        {
            lock (live.Gate) return RunAlive(live, generation);
        }
        if (!Alive()) return decline;
        switch (method)
        {
            case "item/commandExecution/requestApproval":
            {
                var command = (string?)p["command"] ?? "";
                var reason = (string?)p["reason"];
                if (room.Level == PermissionLevel.Read || CodexLowered(room, out _))
                {
                    HostDenied(room, live, generation, CodexCommandTool, command, "읽기 단계 · 권한을 내림", $"명령 {Short(command)}: 이 방 단계에서는 명령을 실행하지 않아 거절");
                    return decline;
                }
                if (string.IsNullOrWhiteSpace(command))
                {
                    HostDenied(room, live, generation, CodexCommandTool, "", "명령 없음", "명령: 실행할 명령이 비어 있어 거절");
                    return decline;
                }
                var escalated = room.Level == PermissionLevel.App || !string.IsNullOrWhiteSpace(reason);
                var cut = command.Length > ApprovalRequest.MaxSummaryChars;
                var card = new ApprovalRequest(CodexCommandTool, cut ? command[..ApprovalRequest.MaxSummaryChars] : command,
                    (escalated ? "Codex가 샌드박스 밖(네트워크 · 작업 폴더 밖 쓰기 가능)에서 이 명령을 실행하려고 합니다. " : "Codex가 이 명령을 실행하려고 합니다. ") +
                    ((string?)p["cwd"] is { Length: > 0 } cwd ? $"작업 위치: {cwd}. " : "") +
                    (string.IsNullOrWhiteSpace(reason) ? "" : $"Codex가 밝힌 까닭: {reason}"), Truncated: cut) { NoTurnAllow = escalated };
                var answer = await RequestApprovalAsync(room.Id, live, generation, card, ct);
                if (answer is not { Allow: true }) return decline;
                if (CodexLowered(room, out _))
                {
                    HostDenied(room, live, generation, CodexCommandTool, command, "허용 뒤 권한을 내림", $"명령 {Short(command)}: 허용한 사이 이 방 권한을 내려 거절");
                    return decline;
                }
                return new JsonObject { ["decision"] = "accept" };
            }
            case "item/fileChange/requestApproval":
            {
                var itemId = (string?)p["itemId"] ?? "";
                var paths = host.EditPaths(itemId);
                var shown = paths.Count > 0 ? string.Join("\n", paths) : "(경로 모름)";
                if (CodexLowered(room, out var now) || now is null)
                {
                    HostDenied(room, live, generation, CodexEditTool, shown, "권한을 내림", $"편집 {Short(shown)}: 이 방 권한을 내려 거절");
                    return decline;
                }
                // 판정은 실행을 띄운 단계로 — 내리기는 위에서 막고, 올리기는 다음 턴부터 (턴 도중 올려도 보호 범위가 줄지 않게)
                var (verdict, why) = JudgeCodexEdit(room.Level, host.Workspace, paths);
                if (verdict == CodexPolicy.EditVerdict.Deny)
                {
                    HostDenied(room, live, generation, CodexEditTool, shown, "고치지 않는 곳", $"편집 {Short(shown)}: {why} — 거절");
                    return decline;
                }
                if (verdict == CodexPolicy.EditVerdict.Allow) return new JsonObject { ["decision"] = "accept" };
                var reason = (string?)p["reason"];
                var cut = shown.Length > ApprovalRequest.MaxSummaryChars;
                var card = new ApprovalRequest(CodexEditTool, cut ? shown[..ApprovalRequest.MaxSummaryChars] : shown,
                    "Codex가 작업 폴더 밖 파일을 고치려고 합니다." + (string.IsNullOrWhiteSpace(reason) ? "" : $" Codex가 밝힌 까닭: {reason}"), Truncated: cut);
                var answer = await RequestApprovalAsync(room.Id, live, generation, card, ct);
                if (answer is not { Allow: true }) return decline;
                // 카드를 기다리는 사이 단계를 내렸거나 경로가 바뀌었으면(링크로 바꿈) 허용하지 않는다
                if (CodexLowered(room, out var after) || after is null || JudgeCodexEdit(room.Level, host.Workspace, paths) is { Verdict: CodexPolicy.EditVerdict.Deny } again
                    && HostDeniedThen(room, live, generation, shown, again.Why))
                    return decline;
                return new JsonObject { ["decision"] = "accept" };
            }
            case "mcpServer/elicitation/request":
                if (await DecideCodexToolAsync(host, p, ct)) return new JsonObject { ["action"] = "accept", ["content"] = new JsonObject() };
                host.McpDeclined(p);
                return decline;
            case "item/tool/requestUserInput":
                HostDenied(room, live, generation, "request_user_input", "", "질문 카드 없음", "질문: Codex 방은 질문 카드를 쓰지 않아 거절 — 채팅 글로 물어 주세요");
                return decline;
            default:
                HostDenied(room, live, generation, method, "", "받지 않는 요청", $"{method}: 받지 않는 요청이라 거절");
                return decline;
        }
    }

    private bool HostDeniedThen(Room room, Live live, int generation, string shown, string? why)
    {
        HostDenied(room, live, generation, CodexEditTool, shown, "허용 뒤 경로 바뀜", $"편집 {Short(shown)}: 허용 뒤 다시 보니 {why} — 거절");
        return true;
    }

    /// <summary>Codex 편집 판정 — 작업 폴더 밖은 명령 단계 쓰기 카드 길 · 앱 단계 쓰기 길 (Claude 방과 같은 보호 폴더 · 늘 허용 폴더 · 실측 전용 Unity).</summary>
    private (CodexPolicy.EditVerdict Verdict, string? Why) JudgeCodexEdit(PermissionLevel level, string workspace, IReadOnlyCollection<string> paths)
    {
        var o = options.Value;
        var guarded = o.AppWorkspaces is null ? WorkspaceStore.GuardedFolders(o, AppContext.BaseDirectory) : null;
        string? WhyNoWrite(string path) => o.AppWorkspaces is { } guard ? guard.WhyNoWrite(path, workspace) : WorkspaceStore.WhyNoWrite(path, guarded!, workspace);
        (WorkspaceStore.AppWriteRoute, string?) AppWrite(string path)
        {
            (WorkspaceStore.AppWriteRoute Route, string? Why) RouteWith(IEnumerable<string> allowed) =>
                o.AppWorkspaces is { } guard ? guard.AppWrite(path, workspace, null, allowed) : WorkspaceStore.AppWrite(path, guarded!, workspace, null, allowed);
            var route = RouteWith(o.AppWrites?.Folders() ?? []);
            return route.Route == WorkspaceStore.AppWriteRoute.Card && RouteWith(o.MeasureUnityProjects().Select(m => m.Path)).Route == WorkspaceStore.AppWriteRoute.AllowFolder
                ? (WorkspaceStore.AppWriteRoute.AllowFolder, null)
                : route;
        }
        return CodexPolicy.JudgeEdit(level, workspace, paths, new CodexPolicy.EditGuards(WhyNoWrite, AppWrite));
    }

    /// <summary>
    /// MCP 도구 승인(elicitation). 기본 서버는 run_mode 작업 모드 · 모르는 모드 · work_revert만 거절, 앱 단계 run_mode는 허용/거절 카드
    /// (모델 선택 카드는 입력을 고치는 카드라 띄우지 않는다),
    /// hb-chat은 Claude 방 판정(<see cref="DecideToolAsync"/>)의 카드를 그대로 쓰되 입력을 바꿔야 하는 허용은 거절, 방별 서버는 <see cref="DecideRoomServer"/>.
    /// 작업 모드 판정은 서버 이름이 아니라 도구 이름 + 이번 방이 붙인 기본 서버로 본다. 그 밖은 거절.
    /// </summary>
    private async Task<bool> DecideCodexToolAsync(CodexHost host, JsonObject p, CancellationToken ct)
    {
        var (room, live, generation) = (host.Room, host.Live, host.Generation);
        var meta = p["_meta"] as JsonObject;
        var server = (string?)p["serverName"] ?? "";
        var tool = (string?)meta?["tool_name"] ?? (string?)p["tool_name"] ?? "";
        var input = (meta?["tool_params"] ?? p["tool_params"]) is JsonObject args ? args.ToJsonString() : "{}";
        var original = host.Set.OriginalOf(server);
        var label = $"mcp__{original}__{(tool.Length > 0 ? tool : "?")}";
        bool Deny(string why, string line)
        {
            HostDenied(room, live, generation, label, "", why, $"{label}: {line}");
            return false;
        }
        if ((string?)meta?["codex_approval_kind"] != "mcp_tool_call" || tool.Length == 0) return Deny("도구 승인 요청이 아님", "도구 이름을 알 수 없는 요청이라 거절");
        if (CodexLowered(room, out var now) || now is null) return Deny("권한을 내림", "이 방 권한을 내려 거절");
        if (tool is ClaudeArgs.WorkRevertTool) return Deny("작업 모드 안 씀", "Codex 방은 작업 모드 되돌리기를 쓰지 않아 거절");
        if (server == host.Set.Orchestration)
        {
            if (tool != ClaudeArgs.RunModeTool) return true;
            var modes = ModeCatalog.Read(host.Workspace, options.Value.McpServer);
            if (modes.Find(ToolGate.ModeNameOf(input)) is not { Work: false } info)
                return Deny("작업 모드 · 모르는 모드", "Codex 방은 작업 모드를 쓰지 않습니다 (모드를 못 찾았거나 작업 모드) — 거절");
            if (room.Level != PermissionLevel.App) return true;
            // 앱 단계: 외부로 보내기 전 허용/거절 카드 (사용자 결정) — 승인 답은 입력을 바꿀 수 없어 모델 선택 카드 대신 그대로 보이기만 한다
            if (ModeCard.Build(input, modes, null) is not { } mode) return Deny("입력을 읽지 못함", "run_mode 입력을 읽지 못해 거절");
            var call = mode.Call;
            // 카드에 한 줄로 보일 값이라 모드에 없는 종류 · 줄바꿈이 든 에이전트 이름은 묻지 않고 거절한다 (카드 줄을 꾸밀 수 있다)
            if (call.Kind is not null && !mode.Kinds.Any(k => k.Name == call.Kind)) return Deny("모드에 없는 종류", $"{mode.Mode} 모드에 없는 종류(kind)라 거절");
            if (mode.Rows.Any(r => r.Pick.Any(char.IsControl))) return Deny("에이전트 이름이 이상함", "바꿀 에이전트 이름에 제어 문자가 있어 거절");
            string PickOf(string agent) => mode.Rows.FirstOrDefault(r => string.Equals(r.Agent, agent, StringComparison.OrdinalIgnoreCase))?.Pick ?? agent;
            var seconds = string.Join(", ", info.Steps.Where(s => s.Second).Select(s => PickOf(s.Agent)).Distinct(StringComparer.OrdinalIgnoreCase));
            var changed = mode.Running(null).Where(r => r.Effort is not null || !string.Equals(r.Pick, r.Agent, StringComparison.OrdinalIgnoreCase))
                .Select(r => $"{string.Join(" · ", r.Roles)}: " + (string.Equals(r.Pick, r.Agent, StringComparison.OrdinalIgnoreCase) ? r.Agent : $"{r.Agent} → {r.Pick}") +
                             (r.Effort is null ? "" : $" · 강도 {r.Effort}")).ToList();
            var summary = mode.Mode +
                (mode.Kinds.Count > 0 ? $"\n종류: {call.Kind ?? "기본"}" : "") +
                (mode.HasSecond || call.Second
                    ? "\n둘째 검토자: " + (call.Second ? "함께 부름" + (seconds.Length > 0 ? $" ({seconds})" : "") : "안 부름")
                    : "") +
                (changed.Count > 0 ? "\n바꾼 에이전트 · 강도:\n" + string.Join("\n", changed) : "") +
                (mode.Files.Count > 0 ? "\n보낼 파일:\n" + string.Join("\n", mode.Files) : "") + "\n\n" + mode.InputHead;
            var card = new ApprovalRequest(label, summary,
                $"Codex가 외부 에이전트 모드 {mode.Mode}를 부르려고 합니다 (파일 {mode.Files.Count}개 · 그림 {mode.Images}장" +
                (mode.InputCut ? $" · 입력은 앞 {ModeCard.InputHeadChars:N0}자만 보임" : "") + ")." +
                (string.IsNullOrWhiteSpace(mode.Reason) ? "" : $" Codex가 밝힌 까닭: {mode.Reason}"));
            var answer = await RequestApprovalAsync(room.Id, live, generation, card, ct);
            if (answer is not { Allow: true }) return false;
            return !CodexLowered(room, out _) || Deny("허용 뒤 권한을 내림", "허용한 사이 이 방 권한을 내려 거절");
        }
        if (tool == ClaudeArgs.RunModeTool) return Deny("작업 모드 안 씀", "기본 서버가 아닌 run_mode라 거절");
        if (original == TerminalMcp.Server && host.Set.Servers.ContainsKey(server))
        {
            var name = $"mcp__{TerminalMcp.Server}__{tool}";
            if (name is TerminalMcp.StartTool or TerminalMcp.BrowserOpenTool or AgyTools.RunTool or FileTools.ShowTool)
            {
                var decision = await DecideToolAsync(room, live, generation, new ToolPermission(Guid.NewGuid().ToString("N"), name, input, "{}"), ct, workspace: host.Workspace);
                var allowed = JsonNode.Parse(decision) is JsonObject d && (string?)d["behavior"] == "allow" ? d["updatedInput"] : null;
                // 승인 답은 입력을 바꿀 수 없다 — 허용이 입력을 고친 것이면(정규화 말고 다른 값) 거절하고 남긴 허용 표를 거둔다
                var same = allowed is not null && SameToolInput(name, input, allowed.ToJsonString());
                if (!same || CodexLowered(room, out _))
                {
                    if (name == TerminalMcp.StartTool && TerminalMcp.ParseStart(input) is var (tName, tCommand)) _terminals?.Tokens.TakeApproval(room.Id, tName, tCommand);
                    if (name == FileTools.ShowTool && _terminals is not null) FileTools.DropApprovals(_terminals.Tokens, room.Id);
                    return allowed is null ? false : Deny(same ? "허용 뒤 권한을 내림" : "입력을 바꿔야 함", same ? "허용한 사이 이 방 권한을 내려 거절" : "허용하려면 입력을 바꿔야 해 거절");
                }
                return true;
            }
            if (TerminalMcp.QuietTools.Contains(name) && ClaudeArgs.RunsCommands(room.Level) || MemoryTools.IsTool(tool)) return true;
            return Deny("쓰지 않는 도구", "Codex 방에서 쓰지 않는 앱 도구라 거절");
        }
        if (host.Set.Servers.ContainsKey(server) && original != TerminalMcp.Server && original != options.Value.McpServer)
        {
            var decision = DecideRoomServer(room, live, generation, new ToolPermission("", label, input, "{}"), original, null);
            return JsonNode.Parse(decision) is JsonObject d && (string?)d["behavior"] == "allow";
        }
        return Deny("모르는 서버", "이 방이 붙이지 않은 서버라 거절");
    }

    /// <summary>hb-chat 카드 허용 입력이 받은 입력과 같은 뜻인지 (주소 정규화 · 키 차례는 같은 것으로).</summary>
    internal static bool SameToolInput(string tool, string original, string allowed)
    {
        switch (tool)
        {
            case TerminalMcp.StartTool:
                return TerminalMcp.ParseStart(original) is { } a && TerminalMcp.ParseStart(allowed) is { } b && a == b;
            case TerminalMcp.BrowserOpenTool:
                return AgentBrowser.ParseUrl(TerminalMcp.ParseString(original, "url")) is { } u && TerminalMcp.ParseString(allowed, "url") == u.AbsoluteUri;
            case AgyTools.RunTool:
                return AgyTools.ParseRun(original) is var (r1, f1) && AgyTools.ParseRun(allowed) is var (r2, f2) && r1 == r2 && f1.SequenceEqual(f2);
            default:
                return JsonNode.DeepEquals(JsonNode.Parse(original), JsonNode.Parse(allowed));
        }
    }

    private static string Short(string text) => text.Length > 120 ? text[..120] + "…" : text;

    /// <summary>
    /// 한 턴의 화면 · 기록 처리 (실행기 호스트). 알림은 stdout 읽기 작업에서 오므로 가볍게 — 기록 줄은 채널로 넘겨 쓰기 작업이 쓴다
    /// (파일 쓰기가 승인 요청 · 턴 끝 받기를 막지 않게).
    /// </summary>
    private sealed class CodexHost(RoomHub hub, Room room, Live live, int generation, string workspace, CodexMcp.ServerSet set, JsonObject? profile, CodexChatLog chat)
        : ICodexTurnHost
    {
        public readonly Room Room = room;
        public readonly Live Live = live;
        public readonly int Generation = generation;
        public readonly string Workspace = workspace;
        public CodexMcp.ServerSet Set { get; private set; } = set;

        private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _editPaths = new(StringComparer.Ordinal);
        private readonly Channel<Action> _log = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Lock _gate = new();
        private readonly System.Text.StringBuilder _partial = new();
        private Task? _writer;
        private long _input, _output;
        private bool _turnBegan;
        private bool _toolsSinceMessage;

        /// <summary>턴이 시작된 것이 확인되면 스레드 번호로 부른다.</summary>
        public required Action<string> TurnStarted { get; init; }

        public void OnTurnStarted(string threadId) => TurnStarted(threadId);

        /// <summary>기록을 쓰지 못한 까닭 (방 오류로 남긴다). 없으면 null.</summary>
        public string? WriteError { get; private set; }

        public (long Input, long Output) Tokens => (Interlocked.Read(ref _input), Interlocked.Read(ref _output));

        public IReadOnlyList<string> EditPaths(string itemId) => _editPaths.TryGetValue(itemId, out var paths) ? paths : [];

        public (JsonObject? Config, IReadOnlySet<string> Expected, string? Refusal) ShapeConfig(JsonObject effective)
        {
            var (config, shaped, refusal) = CodexMcp.Shape(effective, Set, Room.Level, profile);
            if (shaped is not null) Set = shaped;
            return (config, Set.Servers.Select(p => p.Key).ToHashSet(StringComparer.Ordinal), refusal);
        }

        public Task<JsonNode> OnServerRequestAsync(string method, JsonObject p, CancellationToken ct) => hub.DecideCodexAsync(this, method, p, ct);

        public void OnNotification(string method, JsonObject p)
        {
            switch (method)
            {
                case "item/agentMessage/delta" when (string?)p["delta"] is { Length: > 0 } delta:
                    lock (_gate) _partial.Append(delta);
                    lock (Live.Gate)
                    {
                        if (Live.Generation != Generation) return;
                        hub.Broadcast(Live, AppendPartial(Live, delta));
                        hub.SetFace(Live, Face.Writing);
                    }
                    break;
                case "item/started" when p["item"] is JsonObject item:
                    Started(item);
                    break;
                case "item/completed" when p["item"] is JsonObject item:
                    Completed(item);
                    break;
                case "turn/started":
                    _turnBegan = true;
                    break;
                // 이어 가는 스레드를 열면 앞 턴 마지막 사용량이 한 번 더 온다 (실제 codex 0.179.0) — 턴이 시작되기 전 것은 더하지 않는다
                case "thread/tokenUsage/updated" when _turnBegan:
                    // last = 모델 호출 한 번 몫 — 한 턴에 여러 번 온다. total은 스레드 누적이라 더하지 않는다 (G3)
                    Interlocked.Add(ref _input, (long?)p["tokenUsage"]?["last"]?["inputTokens"] ?? 0);
                    Interlocked.Add(ref _output, (long?)p["tokenUsage"]?["last"]?["outputTokens"] ?? 0);
                    break;
                case "error" when p["willRetry"]?.GetValueKind() == JsonValueKind.True:
                    lock (Live.Gate)
                        if (Live.Generation == Generation) hub.Broadcast(Live, new LiveEvent("retry") { Text = $"Codex 재시도 ({(string?)p["error"]?["message"]})" });
                    break;
            }
        }

        private void Started(JsonObject item)
        {
            var type = (string?)item["type"];
            if (type == "agentMessage")
            {
                lock (Live.Gate)
                    if (Live.Generation == Generation && BlockGap(Live) is { } gap) hub.Broadcast(Live, gap);
                return;
            }
            if (type == "fileChange" && (string?)item["id"] is { } id)
            {
                var paths = new List<string>();
                foreach (var change in item["changes"] as JsonArray ?? [])
                {
                    if ((string?)change?["path"] is { Length: > 0 } path) paths.Add(path);
                    if ((string?)change?["kind"]?["move_path"] is { Length: > 0 } moved) paths.Add(moved);
                }
                _editPaths[id] = paths;
                foreach (var path in paths)
                    try { hub.Edits?.Add(Room.Id, Path.IsPathRooted(path) ? path : Path.Combine(Workspace, path), CodexEditTool); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
            if (Chip(item) is not { } tool) return;
            lock (Live.Gate)
            {
                if (Live.Generation != Generation) return;
                hub.Broadcast(Live, SetTool(Live, tool));
                hub.SetFace(Live, Face.Tool, tool.Name);
            }
        }

        private void Completed(JsonObject item)
        {
            if ((string?)item["type"] == "agentMessage")
            {
                var text = (string?)item["text"] ?? "";
                // 질문(확정 17): 답 글 아래에 제목 + 선택지로 붙인다
                // 선택지는 글(G5 실측) 또는 {label, description} 객체 — 다른 모양은 건너뛴다 (형 바꾸기 예외로 답 글이 빠지지 않게)
                static string? Label(JsonNode? node) => node switch
                {
                    JsonValue v when v.TryGetValue<string>(out var s) => s,
                    JsonObject o => Label(o["label"]),
                    _ => null,
                };
                foreach (var q in item["questions"] as JsonArray ?? [])
                {
                    if (Label(q?["title"]) is { } title) text += $"\n\n**{title}**";
                    foreach (var option in q?["options"] as JsonArray ?? [])
                        if (Label(option) is { } label) text += $"\n- {label}";
                }
                var narration = (string?)item["phase"] == "commentary";
                lock (_gate)
                {
                    _partial.Clear();
                    _toolsSinceMessage = false;
                }
                Write(CodexChatLog.Assistant, text, narration: narration);
                lock (Live.Gate)
                {
                    Live.PartialLogged = Live.Partial.Length;
                    hub.SetLogged(Live);
                }
                return;
            }
            if (Chip(item) is not { } tool) return;
            lock (_gate) _toolsSinceMessage = true;
            Write(CodexChatLog.Tools, tools: [tool.Name], targets: [tool.Detail]);
            RepeatHit? hit;
            lock (_repeats) hit = _repeats.CodexItem(item, tool.Name, tool.Detail);
            if (hit is not null) hub.RepeatAlert(Room, Live, Generation, hit);
        }

        /// <summary>
        /// 같은 도구 · 같은 오류 연속 실패 세기 (이 호스트는 턴마다 새로 — 턴을 넘어 세지 않는다). 알림은 stdout 읽기 작업 한 곳에서만 온다.
        /// MCP 승인 거절(<see cref="McpDeclined"/>)은 요청 처리 쪽에서 넣으므로 이 객체로 잠근다.
        /// </summary>
        private readonly RepeatFailures _repeats = new();

        /// <summary>앱이 거절한 MCP 승인(elicitation) — 그 호출이 실패로 끝나도 세지 않는다 (요청에 항목 id가 없어 서버 · 도구 · 인자로 맞춘다).</summary>
        public void McpDeclined(JsonObject p)
        {
            var meta = p["_meta"] as JsonObject;
            lock (_repeats) _repeats.Declined((string?)p["serverName"] ?? "", (string?)meta?["tool_name"] ?? (string?)p["tool_name"] ?? "", meta?["tool_params"] ?? p["tool_params"]);
        }

        /// <summary>도구 칩 (이름 · 짧은 대상). 도구 항목이 아니면 null.</summary>
        private ToolUse? Chip(JsonObject item) => (string?)item["type"] switch
        {
            "commandExecution" => new ToolUse(CodexCommandTool, Clip((string?)item["command"])),
            "fileChange" => new ToolUse(CodexEditTool, Clip(string.Join(", ", (item["changes"] as JsonArray ?? []).Select(c => (string?)c?["path"]).OfType<string>()))),
            "mcpToolCall" => new ToolUse($"mcp__{Set.OriginalOf((string?)item["server"] ?? "?")}__{(string?)item["tool"] ?? "?"}", null),
            "webSearch" => new ToolUse(ClaudeArgs.WebSearchTool, Clip((string?)item["query"])),
            _ => null,
        };

        private static string? Clip(string? text) => text is { Length: > 120 } ? text[..120] + "…" : text;

        private void Write(string kind, string? text = null, IReadOnlyList<string>? tools = null, IReadOnlyList<string?>? targets = null, bool narration = false)
        {
            lock (_gate) _writer ??= Task.Run(WriteLoopAsync);
            _log.Writer.TryWrite(() =>
            {
                if (chat.Append(Room.SessionId, kind, text, tools, targets, narration) is { } error && WriteError is null)
                {
                    WriteError = $"대화 기록을 쓰지 못했습니다: {error}";
                    hub.Notice(Live, WriteError);
                }
            });
        }

        private async Task WriteLoopAsync()
        {
            await foreach (var write in _log.Reader.ReadAllAsync()) write();
        }

        /// <summary>
        /// 턴 끝: 끝나지 않은 답 조각(중지 · 실패) 또는 답 없이 끝난 도구 묶음을 한 줄로 남기고, 그 뒤에 안내 줄(note — 실행 오류)을 남긴 다음
        /// 기록 쓰기가 다 끝날 때까지 기다린다.
        /// </summary>
        public async Task FinishAsync(RunResult result, string? note)
        {
            string partial;
            bool tools;
            lock (_gate)
            {
                partial = _partial.ToString();
                tools = _toolsSinceMessage;
            }
            if (!result.Ok && partial.Length > 0) Write(CodexChatLog.Partial, partial);
            else if (tools) Write(CodexChatLog.Assistant, "");
            if (note is not null) Write(CodexChatLog.Note, note);
            _log.Writer.TryComplete();
            Task? writer;
            lock (_gate) writer = _writer;
            if (writer is not null) await writer;
        }
    }
}
