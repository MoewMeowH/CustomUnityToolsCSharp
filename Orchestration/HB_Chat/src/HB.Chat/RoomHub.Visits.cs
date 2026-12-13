using System.Text.Json;
using System.Text.Json.Nodes;

namespace HB.Chat;

/// <summary>snapshot의 열린 외부 에이전트 호출 하나 (call = 도구 호출 id, agents = gpt · gemini).</summary>
public sealed record VisitView(string Call, IReadOnlyList<string> Agents);

/// <summary>
/// visit 알림: Claude 1:1 방에서 외부 에이전트 호출(run_mode · agy_run)이 허가되면 start, 결과 · 거절 · 실행 끝에 end를 방 구독자에게 보낸다
/// (놀이방 Agent Habitat가 기차 손님을 부른다). 단톡방 · 놀이터 구성원과 서브에이전트가 낸 호출은 보내지 않는다.
/// </summary>
public sealed partial class RoomHub
{
    private const string VisitGpt = "gpt";
    private const string VisitGemini = "gemini";

    /// <summary>허가 결정이 정해진 뒤: 허가된 외부 에이전트 호출이면 표에 넣고 start를 보낸다. 같은 호출이 다시 허가되면 보내지 않는다.</summary>
    private void StartVisit(Room room, Live live, int generation, ToolPermission ask, string decision, string? workspace)
    {
        var runMode = workspace is not null && ask.Tool == $"mcp__{options.Value.McpServer}__{ClaudeArgs.RunModeTool}";
        if (!runMode && ask.Tool != AgyTools.RunTool) return;
        if (room.GroupId is not null || GroupChat.IsPlaygroundMember(store, room)) return;
        if (VisitCall(ask.RequestJson) is not { } call || AllowedInput(decision) is not { } input) return;
        var agents = runMode ? VisitAgents(input, ModeCatalog.Read(workspace!, options.Value.McpServer)) : [VisitGemini];
        if (agents.Count == 0) return;
        lock (live.Gate)
        {
            // 턴이 이미 끝났으면(끼어들기 · 프로세스 끝은 세대를 올리지 않는다) 닫을 길이 없으니 보내지 않는다
            if (live.Generation != generation || live.Cts is null || !live.Visits.TryAdd(call, agents)) return;
            Broadcast(live, new LiveEvent("visit") { Call = call, Phase = "start", Agents = agents });
        }
    }

    /// <summary>승인 요청의 도구 호출 id. 서브에이전트가 낸 요청(agent_id)은 결과 줄이 오지 않아 null.</summary>
    private static string? VisitCall(string requestJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(requestJson);
            var e = doc.RootElement;
            if (e.TryGetProperty("agent_id", out var agent) && agent.ValueKind == JsonValueKind.String) return null;
            return e.TryGetProperty("tool_use_id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } s ? s : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>허가 결정(<see cref="PermissionDecision.Allow"/>)이면 돌려줄 입력, 거절이면 null.</summary>
    private static JsonObject? AllowedInput(string decision) =>
        JsonNode.Parse(decision) is JsonObject d && d["behavior"] is JsonValue b && b.TryGetValue<string>(out var behavior) && behavior == "allow"
            ? d["updatedInput"] as JsonObject
            : null;

    /// <summary>
    /// run_mode 입력의 모드 단계 에이전트에 agents 교체(from=to · *=to)를 적용한 계열 (gpt · gemini 순, 중복 없음).
    /// 한도 소진 대체(Fallback)는 보지 않는다 — 원래 계열로. 자료 보충 재질문(followUp)은 그 단계 에이전트 하나만 — 서버가 교체를 받지 않는다
    /// (앞 실행에서 교체했으면 실제와 다를 수 있음).
    /// </summary>
    internal static IReadOnlyList<string> VisitAgents(JsonObject input, ModeList list)
    {
        if (list.Find(input["mode"] is JsonValue m && m.TryGetValue<string>(out var name) ? name : null) is not { } mode) return [];
        var swaps = ModeCard.Pairs(input["agents"]);
        IEnumerable<string> agents = input["followUp"] is JsonObject follow
            ? follow["step"] is JsonValue stepValue && stepValue.TryGetValue<int>(out var step) && step >= 1 && step <= mode.Steps.Count ? [mode.Steps[step - 1].Agent] : []
            : mode.Steps.Select(s => ModeCard.Lookup(swaps, s.Agent) ?? ModeCard.Lookup(swaps, "*") ?? s.Agent);
        var kinds = agents
            .Select(a => list.Agent(a)?.Provider.ToLowerInvariant() switch
            {
                "codex" or "openai" or "openai-web" => VisitGpt,
                "agy" or "gemini" => VisitGemini,
                _ => null,
            })
            .ToHashSet();
        return [.. new[] { VisitGpt, VisitGemini }.Where(kinds.Contains)];
    }

    /// <summary>
    /// 실행 이벤트로 끝난 호출 (잠금 안, 세대 확인 뒤): 결과가 오면 end, 결과가 "백그라운드로 넘어감" 안내면 그 작업이 끝날 때 end,
    /// CLI가 거절했으면 end (<see cref="RunResultArrived"/>와 같은 규칙).
    /// </summary>
    private void EndVisitsOf(Live live, StreamEvent ev)
    {
        if (live.Visits.Count == 0) return;
        switch (ev)
        {
            case ToolImagesEvent results:
                foreach (var id in results.ToolUseIds)
                {
                    if (!live.Visits.ContainsKey(id)) continue;
                    if (results.BackgroundTasks.TryGetValue(id, out var task)) live.VisitTasks[task] = id;
                    else EndVisit(live, id);
                }
                break;
            case TaskEvent { Phase: "done" } done when live.VisitTasks.Remove(done.TaskId, out var call):
                EndVisit(live, call);
                break;
            case DeniedEvent { ToolUseId: { } denied }:
                EndVisit(live, denied);
                break;
        }
    }

    /// <summary>
    /// 실행 끝 (잠금 안): 남은 호출을 모두 end. keepBackground면 백그라운드로 넘어간 호출은 남긴다 — 쉬는 실행이 그 작업을 계속 돌린다.
    /// </summary>
    private void EndVisits(Live live, bool keepBackground)
    {
        foreach (var call in live.Visits.Keys.ToList())
            if (!keepBackground || !live.VisitTasks.ContainsValue(call)) EndVisit(live, call);
        if (!keepBackground) live.VisitTasks.Clear();
    }

    private void EndVisit(Live live, string call)
    {
        if (live.Visits.Remove(call)) Broadcast(live, new LiveEvent("visit") { Call = call, Phase = "end" });
    }

    /// <summary>snapshot의 열린 호출 목록. 없으면 null (키 없음).</summary>
    private static IReadOnlyList<VisitView>? SnapshotVisits(Live live) =>
        live.Visits.Count == 0 ? null : [.. live.Visits.Select(kv => new VisitView(kv.Key, kv.Value))];
}
